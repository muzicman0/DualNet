param([ValidateSet('Enable','Disable','Install','Remove','Monitor','Test')][string]$Mode='Test')
# Uses the home router instead of the gateway VM while this PC is at home.
# At home, a task adds a leased route through the router for each secondary subnet. The existing route
# managers withdraw their own routes when they see it, and put them back once it is gone.
# The leases expire within five minutes if this task stops.
$ErrorActionPreference='Stop'
$dir="$env:ProgramFiles\DualNetAtHome"
$task='DualNet-AtHome-v1'
$metric=77
$lease=@{ValidLifetime=[timespan]::FromMinutes(5);PreferredLifetime=[timespan]::FromMinutes(4)}
$approved="$env:ProgramFiles\DualNetSubnets\approved.txt"
function RangeOf($prefix){
 $s,$b=$prefix.Split('/')
 $bytes=[ipaddress]::Parse($s).GetAddressBytes();[array]::Reverse($bytes)
 $size=[math]::Pow(2,32-[int]$b)
 $lo=[math]::Floor([bitconverter]::ToUInt32($bytes,0)/$size)*$size
 $lo;$lo+$size-1
}
function Overlap($a,$b){$i,$j=RangeOf $a;$k,$l=RangeOf $b;$i -le $l -and $k -le $j}
function IsPrivate($p){$p -match '^(10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.)[0-9.]+/([89]|[12]\d|30)$'}
# The app writes "yes" or "no", the router address and its MAC address.
function ReadRouters($path){
 $known=@{}
 foreach($line in @(Get-Content -LiteralPath $path -TotalCount 200 -ErrorAction SilentlyContinue)){
  if($line -match '^(yes|no) ([\d.]{7,15}) ([0-9A-F]{2}(?:-[0-9A-F]{2}){5})$'){$known["$($Matches[2]) $($Matches[3])"]=$Matches[1] -eq 'yes'}
 }
 $known
}
# Same rule as Place.cs. One router can have several addresses, but virtual router MAC addresses repeat between sites.
function IsHome($ip,$mac,$known){
 if(!$mac){return $false}
 if($known.ContainsKey("$ip $mac")){return $known["$ip $mac"]}
 if($mac.StartsWith('00-00-5E')){return $false}
 return @($known.Keys | Where-Object {$known[$_] -and $_.EndsWith(" $mac")}).Count -gt 0
}
function Ping1($ip){& "$env:SystemRoot\System32\ping.exe" -n 1 -w 1000 $ip | Out-Null}
function MacOf($route,$fresh){
 $at=@{InterfaceIndex=$route.InterfaceIndex;IPAddress=$route.NextHop;ErrorAction='SilentlyContinue'}
 # A new network can reuse the old router address, so don't trust a cached answer after a change.
 if($fresh){Remove-NetNeighbor @at -Confirm:$false}
 foreach($try in 1,2){
  $n=@(Get-NetNeighbor @at | Where-Object {"$($_.State)" -notin 'Unreachable','Incomplete' -and $_.LinkLayerAddress -match '^[0-9A-F]{2}(-[0-9A-F]{2}){5}$' -and $_.LinkLayerAddress -ne '00-00-00-00-00-00'})
  if($n.Count){return $n[0].LinkLayerAddress.ToUpper()}
  if($try -eq 1){Ping1 $route.NextHop}
 }
 ''
}
function Mine($r){
 $r.RouteMetric -eq $metric -and $r.NextHop -notin '0.0.0.0',$gw -and $r.ValidLifetime.TotalSeconds -le 305 -and (IsPrivate $r.DestinationPrefix)
}
function Report($message){
 if($message -ne $script:last -or (Get-Date) -gt $script:heartbeat){
  "$(Get-Date -Format s) $message" | Set-Content "$PSScriptRoot\status.txt"
  $script:last=$message;$script:heartbeat=(Get-Date).AddSeconds(20)
 }
}
$history='';$previous=[datetime]::MinValue;$router=$null;$misses=0
function Step($want,$known){
 $now=Get-Date
 $routes=@(Get-NetRoute -AddressFamily IPv4 -PolicyStore ActiveStore)
 $defaults=@($routes | Where-Object {$_.DestinationPrefix -eq '0.0.0.0/0' -and $_.NextHop -ne '0.0.0.0'} | Sort-Object {$_.RouteMetric+$_.InterfaceMetric})
 $network=@($defaults | ForEach-Object {"$($_.InterfaceIndex)-$($_.NextHop)"}) -join ','
 # A long gap means the PC slept, and it may have woken up somewhere else.
 $moved=$network -ne $script:history -or ($now-$script:previous).TotalSeconds -gt 15
 $script:history=$network
 if($moved){$script:router=$null;$script:misses=0}
 $found=$null;$unsure=$false
 foreach($d in $defaults){
  $mac=MacOf $d $moved
  if(!$mac){$unsure=$true}elseif(IsHome $d.NextHop $mac $known){$found=$d;break}
 }
 if($found){$script:router=$found;$script:misses=0}
 elseif(!$unsure -or ++$script:misses -gt 2){$script:router=$null}
 $script:previous=Get-Date
 $home1=$script:router
 $mine=@($routes | Where-Object {Mine $_})
 $used=0
 foreach($p in (@($want)+@($mine | ForEach-Object DestinationPrefix) | Sort-Object -Unique)){
  $ours=@($mine | Where-Object DestinationPrefix -eq $p)
  # A local, Tailscale or other route wins. DualNet's own gateway routes are the ones to replace.
  $other=@($routes | Where-Object {$_.DestinationPrefix -ne '0.0.0.0/0' -and !(Mine $_) -and !($_.NextHop -eq $gw -and $_.RouteMetric -in 73,76) -and (Overlap $p $_.DestinationPrefix)})
  $keep=$home1 -and $p -in $want -and !$other.Count
  $good=@($ours | Where-Object {$keep -and $_.NextHop -eq $home1.NextHop -and $_.InterfaceIndex -eq $home1.InterfaceIndex})
  foreach($r in $ours){if($r -notin $good){$r | Remove-NetRoute -Confirm:$false}}
  if(!$keep){continue}
  $used++
  if(!$good.Count){$null=New-NetRoute -DestinationPrefix $p -InterfaceIndex $home1.InterfaceIndex -NextHop $home1.NextHop -RouteMetric $metric -PolicyStore ActiveStore @lease}
  elseif($good[0].ValidLifetime.TotalSeconds -lt 180){$good[0] | Set-NetRoute @lease}
 }
 if($home1){"At home. $used of $(@($want).Count) subnets use router $($home1.NextHop)."+$(if($used -lt @($want).Count){' The rest already have another route.'})}elseif($known.Values -notcontains $true){'On. It starts once you remember your home network.'}
 else{'Away from home. The gateway VM handles its subnets.'}
}
if($Mode -eq 'Test'){return}
function Elevate($action){
 $p=Start-Process "$PSHOME\powershell.exe" -ArgumentList ('-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "'+$PSCommandPath+'" '+$action) -WindowStyle Hidden -Verb RunAs -PassThru -Wait
 if($p.ExitCode){throw 'Windows could not change the at-home setting. Nothing else was changed. Try again.'}
}
function FindTask {
 $t=Get-ScheduledTask | Where-Object {$_.TaskName -eq $task -and $_.TaskPath -eq '\'}
 if($t -and $t.Actions.Arguments -notlike "*$dir\AtHome.ps1*"){throw 'Unexpected task'}
 $t
}
function Uninstall {
 $t=FindTask
 if($t){Stop-ScheduledTask -InputObject $t;Unregister-ScheduledTask -InputObject $t -Confirm:$false;Start-Sleep -Milliseconds 800}
 if(Test-Path "$dir\settings.txt"){
  $gw=(Get-Content "$dir\settings.txt")[0]
  Get-NetRoute -AddressFamily IPv4 -PolicyStore ActiveStore | Where-Object {Mine $_} | Remove-NetRoute -Confirm:$false
 }
 foreach($f in 'AtHome.ps1','settings.txt','status.txt','managed-by-setup'){if(Test-Path "$dir\$f"){Remove-Item -LiteralPath "$dir\$f"}}
 if((Test-Path $dir) -and !(Get-ChildItem -LiteralPath $dir -Force)){Remove-Item -LiteralPath $dir}
}
try{
 switch($Mode){
  'Enable'{Elevate Install;'On';return}
  'Disable'{Elevate Remove;'Off';return}
  'Remove'{
   if((Test-Path $dir) -and !(Test-Path "$dir\managed-by-setup")){throw 'Existing folder'}
   Uninstall;return
  }
  'Install'{
   $state="$env:LOCALAPPDATA\DualNet"
   $cfg=Get-Content -LiteralPath "$state\desktop.ini"
   if(!(IsPrivate $cfg[0]) -or $cfg[2] -notmatch '^\d{1,3}(\.\d{1,3}){3}$'){throw 'Finish network setup first'}
   if((Test-Path $dir) -and !(Test-Path "$dir\managed-by-setup")){throw 'Existing folder'}
   Uninstall
   try{
    $null=New-Item -ItemType Directory -Force -Path $dir
    'DualNet' | Set-Content "$dir\managed-by-setup"
    [IO.File]::WriteAllLines("$dir\settings.txt",[string[]]@($cfg[2],$cfg[0],"$state\home-networks.txt"))
    Copy-Item -LiteralPath $PSCommandPath "$dir\AtHome.ps1" -Force
    $a=New-ScheduledTaskAction -Execute "$PSHOME\powershell.exe" -Argument ('-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "'+$dir+'\AtHome.ps1" Monitor')
    $opt=New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit ([timespan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
    $null=Register-ScheduledTask -TaskName $task -Action $a -Trigger (New-ScheduledTaskTrigger -AtStartup) -Settings $opt -User SYSTEM -RunLevel Highest
    Start-ScheduledTask -TaskName $task
    for($i=0;$i -lt 30 -and !(Test-Path "$dir\status.txt");$i++){Start-Sleep 1}
    if(!(Test-Path "$dir\status.txt")){throw 'The task did not start'}
   }catch{Uninstall;throw}
   return
  }
  'Monitor'{
   $gw,$lan,$routers=Get-Content "$PSScriptRoot\settings.txt"
   while($true){
    try{
     $want=@($lan)+@(Get-Content -LiteralPath $approved -ErrorAction SilentlyContinue | Where-Object {IsPrivate $_})
     Report (Step @($want | Sort-Object -Unique) (ReadRouters $routers))
    }catch{Report "Problem: $($_.Exception.Message)"}
    Start-Sleep 5
   }
  }
 }
}catch{$_.Exception.Message;exit 1}
