param([switch]$Test)
$ErrorActionPreference='Stop'
function PeerNumber([string]$value){
    $addr=[ipaddress]::Parse($value)
    $b=$addr.GetAddressBytes()
    if($b.Length -ne 4 -or $addr.ToString() -ne $value){throw 'Invalid IPv4'}
    [array]::Reverse($b)
    [bitconverter]::ToUInt32($b,0)
}
function Allowed($ip){
    $n=PeerNumber $ip
    return ($n -ge 0x64400000 -and $n -lt 0x64800000 -and $ip -notmatch '^100\.(100\.(0|100)|115\.(92|93))\.' -and $ip -notin '@EXEMPT@','@SELF@')
}
function Match-Prefix($ip,$prefix){
    $a,$len=$prefix.Split('/')
    if($len -eq '0'){return $false}
    $size=[math]::Pow(2,32-[int]$len)
    return [math]::Floor((PeerNumber $a)/$size) -eq [math]::Floor((PeerNumber $ip)/$size)
}
$mine=@{}
$gw='@GATE@'
$lease=@{ValidLifetime=[timespan]::FromMinutes(5);PreferredLifetime=[timespan]::FromMinutes(4)}
while($true){
 try{
    $want=@(Get-Content "$PSScriptRoot\approved.tsv" | Where-Object {$_} | ForEach-Object { $ip=$_.Split([char]9)[1]; if(Allowed $ip){$ip} })
    $nic=Get-NetIPAddress -IPAddress @HOST@ -AddressFamily IPv4
    if($nic.InterfaceAlias -ne 'vEthernet (DualNet-Transit)' -or $nic.PrefixLength -ne 30){throw 'Check transit NIC'}
    $routes=Get-NetRoute -AddressFamily IPv4 -PolicyStore ActiveStore
    $via=Find-NetRoute -RemoteIPAddress $gw | Where-Object DestinationPrefix
    $ready=$via.InterfaceIndex -eq $nic.InterfaceIndex -and $via.NextHop -eq '0.0.0.0'
    if($ready){ & "$env:windir\System32\ping.exe" -n 1 -w 1000 $gw | Out-Null; $ready=$LASTEXITCODE -eq 0 }
    foreach($ip in (@($want)+@($mine.Keys) | Sort-Object -Unique)){
        $paths=@($routes | Where-Object {Match-Prefix $ip $_.DestinationPrefix})
        $own=@($paths | Where-Object {$mine[$ip] -and $_.InstanceID -eq $mine[$ip].InstanceID -and $_.DestinationPrefix -eq "$ip/32" -and $_.RouteMetric -eq 75 -and $_.NextHop -eq $gw -and $_.InterfaceIndex -eq $nic.InterfaceIndex})
        if($ip -notin $want -or $paths.Count -gt $own.Count){
            if($own.Count){$own[0] | Remove-NetRoute -Confirm:$false}
            $mine.Remove($ip)
        }elseif($ready -and !$paths.Count){
            $mine[$ip]=New-NetRoute -DestinationPrefix "$ip/32" -NextHop $gw -InterfaceIndex $nic.InterfaceIndex -RouteMetric 75 -PolicyStore ActiveStore @lease
        }elseif($ready -and $own.Count -eq 1 -and $own[0].ValidLifetime.TotalSeconds -lt 180){
            $own[0] | Set-NetRoute @lease
        }
    }
 }catch{ $_.Exception.Message | Set-Content "$PSScriptRoot\last-error.txt" }
 Start-Sleep 10
}
