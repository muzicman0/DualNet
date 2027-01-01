# Simulate Windows managers without invoking Task Scheduler, SSH or Tailscale.
$ErrorActionPreference='Stop'
. "$PSScriptRoot\src\Connections.ps1" Test
& {
 $adapterDescription='VirtualBox Host-Only Ethernet Adapter #2'
 $privateInterface=[pscustomobject]@{InterfaceAlias='Renamed VM link';InterfaceIndex=8}
 $matches=@($privateInterface)
 function Get-NetIPAddress($AddressFamily,$IPAddress,$PrefixLength,$ErrorAction) {
  if($AddressFamily -ne 'IPv4' -or $IPAddress -ne '192.168.55.1' -or $PrefixLength -ne 30){throw 'Incorrect private address lookup'}
  $matches
 }
 function Get-NetAdapter($InterfaceIndex,$ErrorAction) {
  if($InterfaceIndex -ne 8){throw 'Incorrect interface lookup'}
  [pscustomobject]@{InterfaceDescription=$adapterDescription}
 }
 function Assert-TransitRejected([switch]$VirtualBox) {
  try{$null=Get-DualNetTransit '192.168.55.2' -VirtualBox:$VirtualBox}
  catch{return}
  throw 'Unsafe adapter was accepted'
 }
 if((Get-DualNetTransit '192.168.55.2' -VirtualBox).InterfaceIndex -ne 8){throw 'VirtualBox lookup failed'}
 $adapterDescription='Physical Ethernet Adapter'
 Assert-TransitRejected
 $privateInterface.InterfaceAlias='vEthernet (DualNet-Transit)'
 if((Get-DualNetTransit '192.168.55.2').InterfaceIndex -ne 8){throw 'Hyper-V lookup failed'}
 Assert-TransitRejected -VirtualBox
 $matches=@($privateInterface,$privateInterface)
 Assert-TransitRejected
 $matches=@()
 Assert-TransitRejected
 'VirtualBox and Hyper-V transit lookup tests passed'
}
$pf=Join-Path ([IO.Path]::GetTempPath()) ("DualNet-test-"+[guid]::NewGuid())
$gw='192.168.55.2'
$marker="$pf\DualNetHome\paused-v1.txt"
$fake=@()
function Transit { [pscustomobject]@{InterfaceIndex=8} }
function Get-ScheduledTask($TaskPath){$fake}
function Disable-ScheduledTask($InputObject){$InputObject.State='Disabled'}
function Stop-ScheduledTask($InputObject){$InputObject.Stopped=$true}
function Enable-ScheduledTask($InputObject){$InputObject.State='Ready'}
function Start-ScheduledTask($InputObject){$InputObject.State='Running'}
function Get-NetRoute($AddressFamily,$PolicyStore){$simulated | Where-Object {!$_.Removed}}
function Remove-NetRoute($Confirm){process{$_.Removed=$true}}
try{
 foreach($k in $managers.Keys){
  $d="$pf\DualNet$k"
  $null=New-Item -Type Directory -Path $d -Force
  $file="$d\$($managers[$k])"
  Set-Content $file ('$gw='+"'$gw'")
  $fake+=[pscustomobject]@{Kind=$k;Actions=@(@{Arguments=('-NoProfile -File "'+$file+'"')});State=if($k -eq 'DevSSH'){'Disabled'}else{'Running'};Stopped=$false}
 }
 $simulated=foreach($metric in 73,75,76,80){
  [pscustomobject]@{NextHop=$gw;InterfaceIndex=8;ValidLifetime=[timespan]::FromSeconds(90);RouteMetric=$metric;DestinationPrefix=if($metric -eq 75){'100.92.3.7/32'}else{'192.168.22.0/24'};Removed=$false}
 }
 Manage $false
 if(!(Test-Path $marker) -or ($fake | Where-Object State -ne 'Disabled')){throw 'Suspension failed'}
 if(@(Get-NetRoute).Count -ne 1 -or (Get-NetRoute).RouteMetric -ne 80){throw 'Wrong routes removed'}
 Manage $false
 Manage $true
 if((Test-Path $marker) -or @($fake | Where-Object State -eq 'Running').Count -ne 3 -or ($fake | Where-Object Kind -eq 'DevSSH').Stopped){throw 'Restore failed'}
 'Pause, retry, selective removal and resume passed'
}finally{
 foreach($k in $managers.Keys){
  $d="$pf\DualNet$k"
  if(Test-Path "$d\$($managers[$k])"){Remove-Item -LiteralPath "$d\$($managers[$k])"}
  if($k -eq 'Home' -and (Test-Path $marker)){Remove-Item -LiteralPath $marker}
  if(Test-Path $d){[IO.Directory]::Delete($d)}
 }
 if(Test-Path $pf){[IO.Directory]::Delete($pf)}
}

# Mock every external operation for connection state transitions.
$cfg=@('192.168.22.0/24','192.168.22.1','192.168.55.2','100.92.3.7')
$marker=Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
$events=New-Object 'Collections.Generic.List[string]'
function StateOf($secondary){$script:backend}
function Native($verb){$events.Add("Windows $verb");$script:backend=if($verb -eq 'up'){'Connected'}else{'Disconnected'}}
function Admin($action){
 $events.Add($action)
 if($action -eq 'Pause'){Set-Content -LiteralPath $marker -Value 'paused'}
 if($action -eq 'Resume'){Remove-Item -LiteralPath $marker}
}
function Control($verb){
 $events.Add("Gateway $verb")
 if($verb -eq 'check' -and $legacy){throw 'Missing helper'}
 if($verb -eq 'up'){$script:backend='Connected'}
 if($verb -eq 'down'){$script:backend='Disconnected'}
}
try{
 $backend='Connected';$legacy=$true
 try{SetConnection SecondaryDown;throw 'Legacy check skipped'}catch{if($_.Exception.Message -ne 'Missing helper'){throw}}
 if($events.Count -ne 1 -or (Test-Path $marker)){throw 'Paused before preflight'}
 $events.Clear();$legacy=$false
 if((SetConnection SecondaryDown) -ne 'Disconnected' -or !(Test-Path $marker)){throw 'Not suspended'}
 if((SetConnection SecondaryUp) -ne 'Connected' -or (Test-Path $marker)){throw 'Not restored'}
 if(($events -join ',') -ne 'Gateway check,Pause,Gateway down,Gateway check,Gateway up,Resume'){throw 'Unexpected gateway sequence'}
 $events.Clear()
 $null=SetConnection PrimaryDown
 $null=SetConnection PrimaryUp
 if(($events -join ',') -ne 'Windows down,Windows up'){throw 'Unexpected primary sequence'}
 'Independent connection sequences and legacy helper preflight passed'
}finally{if(Test-Path $marker){Remove-Item -LiteralPath $marker}}

# At-home routing with simulated routes, routers and time.
. "$PSScriptRoot\src\AtHome.ps1" Test
$gw='192.168.55.2'
$lan='192.168.22.0/24';$extra='10.40.0.0/16';$want=@($lan,$extra)
$mac='AA-BB-CC-00-11-22'
$clock=[datetime]'2026-01-01'
$table=New-Object Collections.ArrayList
function Get-Date {$script:clock}
function NewRoute($prefix,$hop,$index,$m){[pscustomobject]@{DestinationPrefix=$prefix;NextHop=$hop;InterfaceIndex=$index;RouteMetric=$m;InterfaceMetric=20;ValidLifetime=[timespan]::FromMinutes(5)}}
function Get-NetRoute($AddressFamily,$PolicyStore){@($table)}
function New-NetRoute($DestinationPrefix,$InterfaceIndex,$NextHop,$RouteMetric,$PolicyStore,$ValidLifetime,$PreferredLifetime){$null=$table.Add((NewRoute $DestinationPrefix $NextHop $InterfaceIndex $RouteMetric))}
function Remove-NetRoute($Confirm){process{$table.Remove($_)}}
function Set-NetRoute($ValidLifetime,$PreferredLifetime){process{$_.ValidLifetime=$ValidLifetime}}
function Remove-NetNeighbor($InterfaceIndex,$IPAddress,$Confirm,$ErrorAction){}
function Get-NetNeighbor($InterfaceIndex,$IPAddress,$ErrorAction){if($script:answer){[pscustomobject]@{State='Reachable';LinkLayerAddress=$script:answer}}}
function Ping1($ip){}
function Tick($known,$seconds=5){$script:clock=$script:clock.AddSeconds($seconds);$script:text=Step $want $known;@($table | Where-Object RouteMetric -eq 77)}
function Assert($ok,$what){if(!$ok){throw "At home: $what"}}
$yes=@{"192.168.1.1 $mac"=$true}
foreach($r in (NewRoute '0.0.0.0/0' '192.168.1.1' 5 0),(NewRoute '192.168.1.0/24' '0.0.0.0' 5 256),(NewRoute $lan $gw 8 73),(NewRoute $extra $gw 8 76),(NewRoute '100.90.12.3/32' $gw 8 75)){$null=$table.Add($r)}
$answer=$mac
Assert (!@(Tick @{}).Count) 'used an unknown router'
Assert ($text -like 'On. It starts once*') 'wrong status without a home'
$r=@(Tick $yes)
Assert ($r.Count -eq 2 -and !($r | Where-Object {$_.NextHop -ne '192.168.1.1' -or $_.InterfaceIndex -ne 5})) 'did not use the home router'
Assert ($text -like 'At home. 2 of 2 *') 'wrong status'
# The installed managers' own checks must see these routes and yield.
$roam=[IO.File]::ReadAllText("$PSScriptRoot\src\roam.tpl").Replace('@BITS@','24').Replace('@NUMBER@','3232241152')
$tree=[Management.Automation.Language.Parser]::ParseInput($roam,[ref]$null,[ref]$null)
foreach($f in $tree.FindAll({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -in 'Overlaps','Decide'},$true)){. ([scriptblock]::Create($f.Extent.Text))}
$paths=@($table | Where-Object {Overlaps $_.DestinationPrefix})
Assert ($paths.Count -eq 2 -and (Decide ($paths.Count -gt 1) $true $false $true $true) -eq 'Withdraw') 'main route would not yield'
Assert ((Decide $true $false $false $true $true) -eq 'Overlap') 'main route would return at home'
$null=$table.Remove(@($table | Where-Object RouteMetric -eq 73)[0])
Assert (@(Tick $yes).Count -eq 2) 'changed when the other managers yielded'
@($table | Where-Object RouteMetric -eq 77)[0].ValidLifetime=[timespan]::FromSeconds(100)
Assert (!(Tick $yes | Where-Object {$_.ValidLifetime.TotalSeconds -lt 180})) 'lease not renewed'
$answer=''
Assert (@(Tick $yes).Count -eq 2) 'left after one missed answer'
Assert (@(Tick $yes).Count -eq 2) 'left after two missed answers'
Assert (!@(Tick $yes).Count) 'kept a silent router'
$answer=$mac;Assert (@(Tick $yes).Count -eq 2) 'did not come back'
$answer='';Assert (!@(Tick $yes 60).Count) 'trusted the old network after sleep'
$answer=$mac;Assert (@(Tick $yes).Count -eq 2) 'did not recover after sleep'
$answer='AA-BB-CC-99-99-99'
Assert (!@(Tick $yes).Count) 'trusted a different router at the same address'
Assert ($text -like 'Away from home*') 'wrong away status'
$answer=$mac
Assert (!@(Tick @{"192.168.1.1 $mac"=$false}).Count) 'ignored a no'
Assert (!@(Tick @{}).Count) 'ignored Forget'
Assert (@(Tick @{"192.168.9.1 $mac"=$true}).Count -eq 2) 'missed the same router on another address'
$answer='00-00-5E-00-01-01'
Assert (!@(Tick @{"192.168.9.1 $answer"=$true}).Count) 'accepted a virtual router address elsewhere'
Assert (@(Tick @{"192.168.1.1 $answer"=$true}).Count -eq 2) 'rejected the exact virtual router'
$answer=$mac
# Directly connected, a Tailscale route, and an unapproved subnet are all left alone.
$null=$table.Add((NewRoute $lan '0.0.0.0' 5 256));$null=$table.Add((NewRoute '10.40.3.0/24' '100.100.100.100' 9 0))
Assert (!@(Tick $yes).Count) 'competed with another route'
$table.RemoveAt($table.Count-1);$table.RemoveAt($table.Count-1)
Assert (@(Tick $yes).Count -eq 2) 'did not resume'
$want=@($lan);Assert (@(Tick $yes).Count -eq 1) 'kept a removed subnet'
Assert (@($table | Where-Object RouteMetric -eq 75).Count -eq 1) 'touched device routes'
$list=[IO.Path]::GetTempFileName()
try{
 Set-Content -LiteralPath $list -Value "yes 192.168.1.1 $mac","no 10.0.0.1 $mac","yes 1.1.1.1 $mac extra",'yes ; rm'
 $k=ReadRouters $list
 Assert ($k.Count -eq 2 -and $k["192.168.1.1 $mac"] -and !$k["10.0.0.1 $mac"]) 'misread the router list'
}finally{Remove-Item -LiteralPath $list}
'At-home routing, roaming, sleep and yielding passed'
# What asks for attention in Settings.
& {
 $root=Join-Path ([IO.Path]::GetTempPath()) ("DualNet-test-"+[guid]::NewGuid());$null=New-Item -ItemType Directory $root
 $exe='FakeTailscale';$ssh='FakeGateway';$opts=@();$dest='x'
 function FakeTailscale {'{"Version":"1.2.3","ClientVersion":{"RunningLatest":true}}'}
 function FakeGateway {$report | ConvertTo-Json}
 function Expect([string]$flag,[string]$when){$got=@(MaintenanceReport '0.7.0')[0];if($got -ne $flag){throw "Maintenance, ${when}: $got instead of $flag"}}
 $report=@{helperVersion='0.7.0';gatewayVersion='99.0.0';autoUpdate=$true;updateFailed=$false;debianUpdates=0;tailscaleInstalled='1.2.3';rebootRequired=$false}
 try{
  Expect 'normal' 'up to date'
  $report.rebootRequired=$true;Expect 'waiting' 'restart tonight';Expect 'waiting' 'asked again'
  (Get-Item "$root\restart-waiting").LastWriteTime=(Get-Date).AddDays(-8);Expect 'attention' 'restart is a week late'
  $report.rebootRequired=$false;Expect 'normal' 'restarted'
  $report.rebootRequired=$true;Expect 'waiting' 'the next restart starts a new week'
  $report.updateFailed=$true;Expect 'attention' 'update failed';$report.updateFailed=$false
  $report.autoUpdate=$false;Expect 'attention' 'restart by hand';$report.autoUpdate=$true
  $report.gatewayVersion='1.0.0';Expect 'helper' 'old helper'
 }finally{Remove-Item -LiteralPath $root -Recurse -Force}
 'Maintenance attention passed'
}
