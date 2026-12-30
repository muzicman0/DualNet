param([ValidateSet('List','Enable','Apply','Install','Monitor','Test')][string]$Mode)
$ErrorActionPreference='Stop'
. "$PSScriptRoot\Transit.ps1"
$dir="$env:ProgramFiles\DualNetSubnets"
$task='DualNet-Subnets-v1'
$root=Join-Path $env:LOCALAPPDATA DualNet
$bin="$env:windir\System32\OpenSSH"
function RangeOf($prefix){
 $s,$b=$prefix.Split('/')
 $a=[ipaddress]::Parse($s)
 if($a.ToString() -cne $s -or $a.GetAddressBytes().Length -ne 4){throw 'Bad network'}
 $bytes=$a.GetAddressBytes()
 [array]::Reverse($bytes)
 $n=[bitconverter]::ToUInt32($bytes,0)
 $size=[math]::Pow(2,32-[int]$b)
 $lo=[math]::Floor($n/$size)*$size
 return @($lo,($lo+$size-1))
}
function CheckPrivate($p){
 if($p -notmatch '^(10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.)[0-9.]+/([89]|[12]\d|30)$'){throw 'Private networks only'}
 $a,$b=RangeOf $p
 if(($p.StartsWith('172.') -and $b -gt 0xac1fffffL) -or ($p.StartsWith('192.') -and $b -gt 0xc0a8ffffL)){throw 'Outside private network'}
 $start=RangeOf ($p.Split('/')[0]+'/32')
 if($start[0] -ne $a){throw 'Not a network boundary'}
}
function Overlap($a,$b){$i,$j=RangeOf $a;$k,$l=RangeOf $b;return $i -le $l -and $k -le $j}
function ReadList($path){
 $entries=@(Get-Content -LiteralPath $path | Where-Object {$_})
 if($entries.Count -gt 32){throw 'Up to 32 subnets'}
 $seen=@($cfg[0],($cfg[2]+'/30'))
 foreach($p in $entries){
   CheckPrivate $p
   foreach($q in $seen){if(Overlap $p $q){throw "Overlap with $q"}}
   $seen+=$p
   $p
 }
}
if($Mode -eq 'Test'){
 foreach($p in '10.16.0.0/12','172.23.4.0/24','192.168.10.0/24'){CheckPrivate $p}
 foreach($p in '100.64.0.0/10','192.168.0.0/12','172.16.0.0/8','10.0.1.0/16','0.0.0.0/0'){
   $bad=$false;try{CheckPrivate $p}catch{$bad=$true};if(!$bad){throw "Accepted $p"}
 }
 if(!(Overlap '10.16.0.0/12' '10.18.0.1/32') -or (Overlap '10.16.0.0/12' '10.32.0.0/16')){throw 'Overlap check failed'}
 'Subnet tests passed';return
}
if($Mode -eq 'Monitor'){
 $gw=(Get-Content "$PSScriptRoot\gateway.txt" -Raw).Trim()
 $lease=@{PreferredLifetime=[timespan]::FromMinutes(4);ValidLifetime=[timespan]::FromMinutes(5)}
 while($true){
  try{
   $want=@(Get-Content "$PSScriptRoot\approved.txt"|Where-Object {$_})
   $adapter=Get-DualNetTransit $gw
   $all=@(Get-NetRoute -AddressFamily IPv4 -PolicyStore ActiveStore | Where-Object DestinationPrefix -ne '0.0.0.0/0')
   $own=@($all|Where-Object {$_.InterfaceIndex -eq $adapter.InterfaceIndex -and $_.NextHop -eq $gw -and $_.RouteMetric -eq 76 -and $_.ValidLifetime.TotalSeconds -le 305})
   $direct=Find-NetRoute -RemoteIPAddress $gw | Where-Object DestinationPrefix
   $ready=$direct.InterfaceIndex -eq $adapter.InterfaceIndex -and $direct.NextHop -eq '0.0.0.0'
   if($ready){& "$env:windir\System32\ping.exe" -n 1 -w 900 $gw | Out-Null;$ready=$LASTEXITCODE -eq 0}
   foreach($p in (@($want)+@($own|ForEach-Object DestinationPrefix)|Sort-Object -Unique)){
    CheckPrivate $p
    $ours=@($own|Where-Object DestinationPrefix -eq $p)
    $paths=@($all|Where-Object {Overlap $p $_.DestinationPrefix})
    if($p -notin $want -or $paths.Count -gt $ours.Count){
     if($ours.Count -eq 1){$ours[0] | Remove-NetRoute -Confirm:$false}
    }elseif($ready -and !$paths.Count){
     $null=New-NetRoute -DestinationPrefix $p -InterfaceIndex $adapter.InterfaceIndex -NextHop $gw -RouteMetric 76 -PolicyStore ActiveStore @lease
    }elseif($ready -and $ours.Count -eq 1 -and $ours[0].ValidLifetime.TotalSeconds -lt 180){$ours[0] | Set-NetRoute @lease}
   }
  }catch{$_.Exception.Message | Set-Content "$PSScriptRoot\last-error.txt"}
  Start-Sleep 8
 }
}
try {
 $cfg=Get-Content "$root\desktop.ini"
 $gw=$cfg[2]
 if($gw -notmatch '^\d{1,3}(\.\d{1,3}){3}$' -or ([ipaddress]$gw).ToString() -ne $gw){throw 'Invalid transit'}
 $dest='dualnet@'+$gw
 $opts=@('-F','none','-o','StrictHostKeyChecking=yes','-o','ConnectTimeout=8')
 if($Mode -eq 'Enable'){
    if((Read-Host 'Add subnet management to this gateway? Type ENABLE') -cne 'ENABLE'){exit 1}
    & "$bin\scp.exe" @opts "$PSScriptRoot\lans.py" "$PSScriptRoot\dualnet-policy.py" ($dest+':./')
    if($LASTEXITCODE){throw 'Upload failed'}
    & "$bin\ssh.exe" @opts -t $dest 'sudo /usr/bin/python3 -I ./lans.py install'
    if($LASTEXITCODE){throw 'Gateway update failed'}
    return
 }
 $opts+=@('-o','BatchMode=yes','-o','IdentitiesOnly=yes','-i',"$root\Key\DualNet-Policy-v1")
 if($Mode -eq 'List'){
   $json=& "$bin\ssh.exe" @opts $dest networks
   if($LASTEXITCODE){exit 3}
   $networks=@(foreach($r in (($json -join ' ')|ConvertFrom-Json)){
     if($r.dev -ne 'tailscale0' -or !$r.dst -or $r.dst -eq $cfg[0]){continue}
     try{CheckPrivate $r.dst;$r.dst}catch{continue}
   })
   [IO.File]::WriteAllLines("$root\networks.txt",[string[]]$networks,[Text.Encoding]::ASCII)
   return
 }
 $selected=@(ReadList "$root\subnets.next")
 if($Mode -eq 'Apply'){
   @('DUALNET-LANS-1')+$selected+@('END') | & "$bin\ssh.exe" @opts -T $dest policy
   if($LASTEXITCODE){throw 'Gateway rejected this list. Discover again.'}
   $p=Start-Process "$PSHOME\powershell.exe" -ArgumentList ('-NoProfile -ExecutionPolicy RemoteSigned -File "'+$PSCommandPath+'" Install') -Verb RunAs -Wait -PassThru
   if($p.ExitCode){throw 'Gateway changed, but Windows update incomplete. Retry.'}
   return
 }
 $t=Get-ScheduledTask | Where-Object {$_.TaskName -eq $task -and $_.TaskPath -eq '\'}
 if(!$t){
   if((Test-Path $dir) -and !(Test-Path "$dir\managed-by-setup")){throw 'Existing subnet folder'}
   $null=New-Item -Type Directory -Force -Path $dir
   'DualNet' | Set-Content "$dir\managed-by-setup"
   Copy-Item "$PSScriptRoot\Transit.ps1" "$dir\Transit.ps1" -Force
   Copy-Item $PSCommandPath "$dir\DeviceRoutes.ps1" -Force
   $gw | Set-Content "$dir\gateway.txt" -Encoding ascii
   $a=New-ScheduledTaskAction -Execute "$PSHOME\powershell.exe" -Argument ('-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "'+$dir+'\DeviceRoutes.ps1" Monitor')
   $opt=New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([timespan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
   Register-ScheduledTask -TaskName $task -Action $a -Trigger (New-ScheduledTaskTrigger -AtStartup) -Settings $opt -User SYSTEM -RunLevel Highest | Out-Null
 }elseif($t.Actions.Arguments -notlike "*$dir\DeviceRoutes.ps1*"){throw 'Unexpected task'}
 [IO.File]::WriteAllLines("$dir\next.txt",[string[]]$selected,[Text.Encoding]::ASCII)
 Move-Item "$dir\next.txt" "$dir\approved.txt" -Force
 if(!$t -or $t.State -ne 'Running'){Start-ScheduledTask -TaskName $task}
}catch{if($Mode -ne 'List'){Write-Host $_.Exception.Message;Read-Host 'Press Enter'};exit 1}
