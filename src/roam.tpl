param([switch]$Test)
$ErrorActionPreference='Stop'
function Decide($others,$owned,$direct,$ready,$stable){
 if($others){
   if($owned){return 'Withdraw'}
   if($direct){return 'Local'}
   return 'Overlap'
 }
 if($owned){if($ready){return 'Renew'};return 'Grace'}
 if($ready -and $stable){return 'Add'}
 return 'Wait'
}
function Overlaps($prefix){
    $ip,$len=$prefix.Split('/')
    if([int]$len -eq 0){return $false}
    $size=[math]::Pow(2,32-[math]::Min(@BITS@,[int]$len))
    $b=[ipaddress]::Parse($ip).GetAddressBytes()
    [array]::Reverse($b)
    return [math]::Floor([bitconverter]::ToUInt32($b,0)/$size) -eq [math]::Floor(@NUMBER@/$size)
}
function Report($message){
 if($message -ne $script:last -or (Get-Date) -gt $script:heartbeat){
    "$(Get-Date -Format s) $message" | Set-Content "$PSScriptRoot\status.txt"
    $script:last=$message
    $script:heartbeat=(Get-Date).AddSeconds(20)
 }
}
$gw='@GATE@'
$lease=@{ValidLifetime=[timespan]::FromMinutes(5);PreferredLifetime=[timespan]::FromMinutes(4)}
$history=''
$checkAt=Get-Date
$previous=Get-Date
$localState='Local network unverified'
while($true){
 try{
    $now=Get-Date
    $routes=@(Get-NetRoute -AddressFamily IPv4 -PolicyStore ActiveStore)
    if(!$routes.Count){throw 'No active routes'}
    $nic=@(Get-NetIPAddress -AddressFamily IPv4 | Where-Object {$_.IPAddress -eq '@HOST@' -and $_.InterfaceAlias -eq 'vEthernet (DualNet-Transit)' -and $_.PrefixLength -eq 30})
    $paths=@($routes|Where-Object {Overlaps $_.DestinationPrefix})
    $own=@($paths|Where-Object {$nic.Count -eq 1 -and $_.DestinationPrefix -eq '@LAN@' -and $_.NextHop -eq $gw -and $_.InterfaceIndex -eq $nic[0].InterfaceIndex -and $_.RouteMetric -eq 73 -and $_.ValidLifetime.TotalSeconds -le 305})
    if($own.Count -gt 1){throw 'Ambiguous transit routes'}
    $other=$paths.Count -gt $own.Count
    $direct=@($paths | Where-Object {$_.DestinationPrefix -eq '@LAN@' -and $_.NextHop -eq '0.0.0.0'})
    $defaults=@($routes|Where-Object DestinationPrefix -eq '0.0.0.0/0')
    $network=(@($defaults+$direct|ForEach-Object {"$($_.InterfaceIndex)-$($_.NextHop)"}|Sort-Object) -join ',')
    $stable=$network -eq $history -and ($now-$previous).TotalSeconds -lt 15
    if(!$stable){$checkAt=$now;$localState='Local network unverified'}
    $history=$network;$previous=$now
    $ready=$false
    if(!$other -and $nic.Count -eq 1 -and $defaults.Count){
        $via=Find-NetRoute -RemoteIPAddress $gw | Where-Object DestinationPrefix
        if($via.InterfaceIndex -eq $nic[0].InterfaceIndex -and $via.NextHop -eq '0.0.0.0'){
            & "$env:SystemRoot\System32\ping.exe" -n 1 -w 1100 $gw | Out-Null
            $ready=$LASTEXITCODE -eq 0
        }
    }
    switch(Decide $other ($own.Count -eq 1) ($direct.Count -eq 1) $ready $stable){
      Withdraw {$own[0] | Remove-NetRoute -Confirm:$false; Report 'Yielded to another home subnet route';$checkAt=$now}
      Local {
        if($now -ge $checkAt){
            $localState='Local network unverified'
            if((Test-Path "$PSScriptRoot\home.sha256") -and ($defaults | Where-Object {$_.InterfaceIndex -eq $direct[0].InterfaceIndex -and $_.NextHop -eq '@PROBE@'})){
                $null=& "$PSScriptRoot\HomeIdentity.exe" verify
                if($LASTEXITCODE -eq 0){$localState="Verified OPNsense direct on interface $($direct[0].InterfaceIndex)"}
            }
            $checkAt=$now.AddSeconds(30)
        }
        Report $localState
      }
      Overlap {Report 'Existing subnet route. DualNet standing by.'}
      Add {
        $null=New-NetRoute -DestinationPrefix '@LAN@' -NextHop $gw -InterfaceIndex $nic[0].InterfaceIndex -RouteMetric 73 -PolicyStore ActiveStore @lease
        Report 'Home route installed after network change'
      }
      Renew {
        if($own[0].ValidLifetime.TotalSeconds -lt 180){$own[0] | Set-NetRoute @lease}
        Report 'Home route active via @GATE@'
      }
      Grace {Report 'Waiting for transit recovery. Lease will expire if unavailable.'}
      Wait {Report 'Waiting for a stable network and gateway'}
    }
 }catch{Report $_.Exception.Message}
 Start-Sleep 4
}
