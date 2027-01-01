# Networks added after setup. Each one is another tailnet inside the gateway VM that Gateway.ps1 created.
# One Windows task routes all of their subnets and devices, apart from the tasks of the first gateway network.
# Routes, Names and Uninstall run elevated, Monitor runs as SYSTEM and the rest run as the user.
# Errors are one sentence and exit code 1.
param([ValidateSet('List','Add','Login','Poll','Subnets','Devices','Inventory','Up','Down','Rename','Remove','NamesOn','NamesOff','UpdatesOn','UpdatesOff','Routes','Names','Uninstall','Monitor','Library')][string]$Do='List',
 [string]$Id,[string]$Label,[string]$List,[string]$Link,[string]$Domains,[switch]$Again)
$ErrorActionPreference='Stop'
$dir="$env:ProgramFiles\DualNetNetworks"
$task='DualNet-Networks-v1'
$metric=78

# --- Routes --------------------------------------------------------------

# First and last address as numbers. Anything but an exact IPv4 network is refused.
function Span([string]$prefix){
 $s,$b=$prefix.Split('/')
 $a=[ipaddress]::Parse($s).GetAddressBytes()
 if($a.Length -ne 4 -or ([ipaddress]$s).ToString() -cne $s -or $b -notmatch '^\d{1,2}$' -or [int]$b -gt 32){throw "Invalid network: $prefix"}
 [array]::Reverse($a)
 $lo=[double][bitconverter]::ToUInt32($a,0);$size=[math]::Pow(2,32-[int]$b)
 if($lo%$size){throw "Invalid network: $prefix"}
 $lo;$lo+$size-1
}
# A private subnet, or one Tailscale device.
function Routable([string]$prefix){
 try{$lo,$hi=Span $prefix}catch{return $false}
 $bits=[int]$prefix.Split('/')[1]
 if($bits -eq 32){return $lo -ge 0x64400000L -and $lo -lt 0x64800000L -and $prefix -notmatch '^100\.(100\.(0|100)|115\.(92|93))\.'}
 if($bits -lt 8 -or $bits -gt 30){return $false}
 foreach($p in '10.0.0.0/8','172.16.0.0/12','192.168.0.0/16'){$from,$to=Span $p;if($lo -ge $from -and $hi -le $to){return $true}}
 $false
}
# What to add, renew and remove. Any other route that touches a network wins, such as a local one.
function Decide($want,$routes,[string]$gate,[int]$index,[bool]$ready){
 $own=@{};$other=New-Object Collections.ArrayList
 $result=@{Add=@();Renew=@();Remove=@()}
 foreach($r in $routes){
  if($r.DestinationPrefix -eq '0.0.0.0/0'){continue}
  if($r.InterfaceIndex -eq $index -and $r.NextHop -eq $gate -and $r.RouteMetric -eq $metric -and $r.ValidLifetime.TotalSeconds -le 305){$own[$r.DestinationPrefix]=$r}
  else{$null=$other.Add((Span $r.DestinationPrefix))}
 }
 foreach($p in $own.Keys){if($p -notin $want){$result.Remove+=$own[$p]}}
 foreach($p in $want){
  $lo,$hi=Span $p;$taken=$false
  foreach($o in $other){if($lo -le $o[1] -and $o[0] -le $hi){$taken=$true;break}}
  $r=$own[$p]
  if($taken){if($r){$result.Remove+=$r}}
  elseif($ready -and !$r){$result.Add+=$p}
  elseif($ready -and $r.ValidLifetime.TotalSeconds -lt 180){$result.Renew+=$r}
 }
 $result
}
function Watch {
 . "$PSScriptRoot\Transit.ps1"
 $gate=(Get-Content "$PSScriptRoot\gateway.txt" -Raw).Trim()
 $lease=@{PreferredLifetime=[timespan]::FromMinutes(4);ValidLifetime=[timespan]::FromMinutes(5)}
 while($true){
  try{
   $want=@(Get-Content "$PSScriptRoot\approved.txt" | Where-Object {Routable $_})
   $adapter=Get-DualNetTransit $gate
   $direct=Find-NetRoute -RemoteIPAddress $gate | Where-Object DestinationPrefix
   $ready=$direct.InterfaceIndex -eq $adapter.InterfaceIndex -and $direct.NextHop -eq '0.0.0.0'
   if($ready){& "$env:windir\System32\ping.exe" -n 1 -w 900 $gate | Out-Null;$ready=$LASTEXITCODE -eq 0}
   $todo=Decide $want @(Get-NetRoute -AddressFamily IPv4 -PolicyStore ActiveStore) $gate $adapter.InterfaceIndex $ready
   foreach($r in $todo.Remove){$r | Remove-NetRoute -Confirm:$false}
   foreach($r in $todo.Renew){$r | Set-NetRoute @lease}
   foreach($p in $todo.Add){$null=New-NetRoute -DestinationPrefix $p -InterfaceIndex $adapter.InterfaceIndex -NextHop $gate -RouteMetric $metric -PolicyStore ActiveStore @lease}
  }catch{$_.Exception.Message | Set-Content "$PSScriptRoot\last-error.txt"}
  Start-Sleep 8
 }
}
if($Do -eq 'Monitor'){Watch;return}

# --- Elevated ------------------------------------------------------------

. "$PSScriptRoot\Gateway.ps1" Library   # Ask, Elevated, HostOf, $root and $user.
function FindTask {
 $t=Get-ScheduledTask | Where-Object {$_.TaskName -eq $task -and $_.TaskPath -eq '\'}
 if($t -and $t.Actions.Arguments -notlike "*$dir\Networks.ps1*"){throw 'Another program uses the name of a DualNet task.'}
 if((Test-Path $dir) -and !(Test-Path "$dir\managed-by-setup")){throw 'The DualNetNetworks folder in Program Files was not created by DualNet.'}
 $t
}
function Uninstall {
 $t=FindTask
 if($t){Stop-ScheduledTask -InputObject $t;Unregister-ScheduledTask -InputObject $t -Confirm:$false;Start-Sleep -Milliseconds 800}
 if(Test-Path "$dir\gateway.txt"){
  $gate=(Get-Content "$dir\gateway.txt" -Raw).Trim()
  Get-NetRoute -AddressFamily IPv4 -PolicyStore ActiveStore | Where-Object {$_.NextHop -eq $gate -and $_.RouteMetric -eq $metric -and $_.ValidLifetime.TotalSeconds -le 305} | Remove-NetRoute -Confirm:$false
 }
 foreach($f in 'Networks.ps1','Transit.ps1','gateway.txt','approved.txt','next.txt','last-error.txt','managed-by-setup'){if(Test-Path "$dir\$f"){Remove-Item -LiteralPath "$dir\$f"}}
 if((Test-Path $dir) -and !(Get-ChildItem -LiteralPath $dir -Force)){Remove-Item -LiteralPath $dir}
}
function Names {$script:Gate=$Link;SetRules $Domains}
function Routes {
 $null=HostOf $Link
 if($Domains){Names}
 $want=@([IO.File]::ReadAllLines($List) | Where-Object {$_})
 foreach($p in $want){if(!(Routable $p)){throw "$p can't be routed."}}
 if(!$want.Count){Uninstall;return}
 $t=FindTask
 $null=New-Item -ItemType Directory -Force -Path $dir
 'DualNet' | Set-Content "$dir\managed-by-setup"
 $same=$t -and (Test-Path "$dir\gateway.txt") -and (Get-Content "$dir\gateway.txt" -Raw).Trim() -eq $Link
 foreach($f in 'Networks.ps1','Transit.ps1'){
  if(!(Test-Path "$dir\$f") -or (Get-FileHash "$dir\$f").Hash -ne (Get-FileHash "$PSScriptRoot\$f").Hash){$same=$false;Copy-Item -LiteralPath "$PSScriptRoot\$f" "$dir\$f" -Force}
 }
 $Link | Set-Content "$dir\gateway.txt" -Encoding ascii
 [IO.File]::WriteAllLines("$dir\next.txt",[string[]]$want,[Text.Encoding]::ASCII)
 Move-Item "$dir\next.txt" "$dir\approved.txt" -Force
 if(!$t){
  $a=New-ScheduledTaskAction -Execute "$sys\WindowsPowerShell\v1.0\powershell.exe" -Argument ('-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "'+$dir+'\Networks.ps1" Monitor')
  $opt=New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([timespan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
  $null=Register-ScheduledTask -TaskName $task -Action $a -Trigger (New-ScheduledTaskTrigger -AtStartup) -Settings $opt -User SYSTEM -RunLevel Highest
 }elseif(!$same){Stop-ScheduledTask -InputObject $t}
 if(!$same -or $t.State -ne 'Running'){Start-ScheduledTask -TaskName $task}
}

# --- As the user ---------------------------------------------------------

function Rows {$script:answer=Ask @{op='status'};,@($script:answer.tailnets)}
# The network from first-time setup has its own scripts and tasks. Everything else here was added.
function MainId($rows){@($rows | Sort-Object {!$_.main},id)[0].id}
function Pick($rows){
 $t=@($rows | Where-Object id -eq $Id)[0]
 if(!$t -or $Id -eq (MainId $rows)){throw 'That network no longer exists on the gateway.'}
 $t
}
function StateOf($t){
 switch($t.state){
  'Running'{
   if(@($t.inactive.PSObject.Properties.Value) -contains 'different-account'){'Different account'}elseif($t.online){'Connected'}else{'Offline'}
  }
  'Stopped'{'Disconnected'}
  {$_ -in 'NeedsLogin','NeedsMachineAuth'}{'Sign in'}
  default{'Reconnecting'}
 }
}
function WriteLines([string]$name,[string[]]$lines){
 [IO.File]::WriteAllLines("$user\$name.new",$lines,[Text.UTF8Encoding]::new($false))
 Move-Item -LiteralPath "$user\$name.new" "$user\$name" -Force
}
# The app's switches follow these files.
function Mark([string]$name,[bool]$on){
 if($on){if(!(Test-Path "$user\$name")){'1' | Set-Content "$user\$name"}}
 elseif(Test-Path "$user\$name"){Remove-Item -LiteralPath "$user\$name"}
}
# What the app shows: id, name, state, tailnet, allowed subnets, offered subnets, problems, allowed devices.
function Remember($rows){
 $first=MainId $rows
 Mark 'auto-update' ([bool]$script:answer.autoUpdate)
 WriteLines 'added.tsv' @(foreach($t in $rows){
  if($t.id -eq $first){continue}
  $offered=@($t.available | Where-Object {$_ -and [int]$_.Split('/')[1] -le 30})
  $trouble=@($t.inactive.PSObject.Properties | ForEach-Object {"$($_.Name)=$($_.Value)"})
  $ports={param($p)if(@($p).Count){@($p) -join ','}else{'-'}}
  $peers=@($t.peers | Where-Object {$_} | ForEach-Object {@($_.id,$_.ip,(& $ports $_.tcp),(& $ports $_.udp)) -join ' '})
  @($t.id,$t.name,(StateOf $t),$t.tailnet,(@($t.subnets) -join ','),($offered -join ','),($trouble -join ','),($peers -join ';')) -join "`t"
 })
}
function Map($rows){
 $m=@{}
 foreach($t in $rows){$m[$t.id]=@{subnets=@($t.subnets);peers=@($t.peers)}}
 $m
}
# Asks Windows for approval only when the routes of the added networks or the device domains change.
function WindowsRoutes($map,[string]$first,$rows){
 $want=@(foreach($k in $map.Keys){
  if($k -eq $first){continue}
  $map[$k].subnets;$map[$k].peers | ForEach-Object {"$($_.ip)/32"}
 }) | Where-Object {$_ -and $_ -ne '/32'} | Sort-Object -Unique
 $now=@(Get-Content "$dir\approved.txt" -ErrorAction SilentlyContinue | Where-Object {$_} | Sort-Object -Unique)
 $zones=if(Test-Path "$user\device-names"){ZonesOf @($rows | Where-Object {$map.ContainsKey($_.id)})}
 $rules=if(!(RulesMatch $zones)){" -Domains $(if($zones){$zones}else{'none'})"}
 if((@($want) -join ',') -eq ($now -join ',')){
  if($rules){Elevated 'Networks.ps1' "Names -Link $Gate$rules"}
  return
 }
 WriteLines 'routes.next' @($want)
 Elevated 'Networks.ps1' ('Routes -Link '+$Gate+' -List "'+$user+'\routes.next"'+$rules)
}
function Newer([string]$field){
 if(!$script:answer.PSObject.Properties[$field]){throw 'The gateway needs an update first. Choose Update gateway helper, then try again.'}
}
function UseNames([bool]$on){
 $rows=Rows
 if($on){Newer 'autoUpdate'}   # Arrived together with device names.
 Mark 'device-names' $on
 try{WindowsRoutes (Map $rows) (MainId $rows) $rows}catch{Mark 'device-names' (!$on);throw}
}
function UseUpdates([bool]$on){
 $null=Rows;Newer 'autoUpdate'
 # The gateway's clock runs in UTC.
 $null=Ask @{op='updates';on=$on;hour=[datetime]::Today.AddHours(2).ToUniversalTime().Hour}
 Mark 'auto-update' $on
}
# Replaces one network's subnets or devices. The gateway takes every network's approvals at once.
function Approve([string]$part,$items){
 $rows=Rows;$null=Pick $rows
 $old=Map $rows;$new=Map $rows
 $new[$Id][$part]=@($items)
 $null=Ask @{op='policy';networks=$new}
 try{WindowsRoutes $new (MainId $rows) $rows}
 catch{$why=$_.Exception.Message;try{$null=Ask @{op='policy';networks=$old}}catch{};throw $why}
 Remember (Rows)
}
function PendingDevices {
 foreach($line in [IO.File]::ReadAllLines("$user\added.next")){
  if(!$line){continue}
  if($line -notmatch '^[A-Za-z0-9_-]{1,80}\t100\.\d+\.\d+\.\d+\t[-\d,]+\t[-\d,]+$'){throw 'Invalid device.'}
  $f=$line.Split("`t")
  @{id=$f[0];ip=$f[1];tcp=@(if($f[2] -ne '-'){$f[2].Split(',') | ForEach-Object {[int]$_}});udp=@(if($f[3] -ne '-'){$f[3].Split(',') | ForEach-Object {[int]$_}})}
 }
}
function Inventory {
 $clean={param($s)[string]$s -replace '[\x00-\x1f]',' '}
 $rows=Rows;$first=MainId $rows
 $last=@(Get-Content "$user\added-inventory.tsv" -Encoding UTF8 -ErrorAction SilentlyContinue)
 WriteLines 'added-inventory.tsv' @(foreach($t in $rows){
  if($t.id -eq $first){continue}
  if($t.state -ne 'Running'){$last | Where-Object {$_.StartsWith("$($t.id)`t")};continue}   # The last known list.
  $peers=try{(Ask @{op='inventory';id=$t.id}).peers}catch{}
  foreach($p in $peers){if($p.id){@($t.id,$p.id,$p.ip,(& $clean $p.host),(& $clean $p.dns),(& $clean $p.os),$p.online,$p.shared) -join "`t"}}
 })
 Remember $rows
}
function Switch-To([string]$verb,[string]$goal){
 $rows=try{Rows}catch{
  if($verb -ne 'up'){throw}
  Elevated 'Connections.ps1' 'Boot'
  for($i=0;;$i++){Start-Sleep 2;try{Rows;break}catch{if($i -ge 15){throw}}}
 }
 $null=Pick $rows
 $null=Ask @{op=$verb;id=$Id}
 for($i=0;$i -lt 8;$i++){
  $rows=Rows;$now=StateOf (Pick $rows)
  if($now -eq $goal){break}
  Start-Sleep 1
 }
 Remember $rows
 if($now -ne $goal){throw "The gateway didn't finish switching this network. Its state is: $now."}
 $goal
}
function Remove {
 $rows=Rows;$t=Pick $rows;$map=Map $rows
 $map.Remove($Id)
 WindowsRoutes $map (MainId $rows) $rows
 "signedOut=$((Ask @{op='remove';id=$Id;confirm=$t.name}).signedOut)"
 Remember (Rows)
}

if($Do -eq 'Library'){return}
try{
 if($Do -notin 'Routes','Names','Uninstall'){$Gate=@(Get-Content -LiteralPath "$user\desktop.ini")[2]}
 switch($Do){
  'List'{Remember (Rows)}
  'Add'{"id=$((Ask @{op='add';name=$Label}).id)"}
  'Login'{$null=Pick (Rows);"url=$((Ask @{op='login';id=$Id;change=[bool]$Again}).loginUrl)"}
  'Poll'{$rows=Rows;$t=Pick $rows;Tell $t @($rows | Where-Object id -ne $Id)}
  'Subnets'{Approve 'subnets' @($List -split ',' | Where-Object {$_})}
  'Devices'{Approve 'peers' @(PendingDevices)}
  'NamesOn'{UseNames $true}
  'NamesOff'{UseNames $false}
  'UpdatesOn'{UseUpdates $true}
  'UpdatesOff'{UseUpdates $false}
  'Up'{Switch-To 'up' 'Connected'}
  'Down'{Switch-To 'down' 'Disconnected'}
  'Rename'{$null=Pick (Rows);$null=Ask @{op='rename';id=$Id;name=$Label};Remember (Rows)}
  default{& $Do}
 }
}catch{
 if($Do -in 'Routes','Names'){try{[IO.File]::WriteAllText("$root\progress.txt",'error|'+$_.Exception.Message)}catch{}}
 $_.Exception.Message
 exit 1
}
