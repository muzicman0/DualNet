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
