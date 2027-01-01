param([ValidateSet('Status','Maintenance','PrimaryUp','PrimaryDown','SecondaryUp','SecondaryDown','Pause','Resume','Boot','Recover','Test')][string]$Mode='Status')
$ErrorActionPreference='Stop'
. "$PSScriptRoot\Transit.ps1"
$pf=$env:ProgramFiles
$root="$env:LOCALAPPDATA\DualNet"
$marker="$pf\DualNetHome\paused-v1.txt"
$exe="$pf\Tailscale\tailscale.exe"
$ssh="$env:windir\System32\OpenSSH\ssh.exe"
$managers=@{'Home'='RouteManager.ps1';'DevSSH'='PeerManager.ps1';'Devices'='DeviceRoutes.ps1';'Subnets'='DeviceRoutes.ps1'}
function Owned($r,$gateway,$index,$kinds){
 if($r.DestinationPrefix -eq '0.0.0.0/0'){return $false}
 if($r.NextHop -ne $gateway -or $r.InterfaceIndex -ne $index -or $r.ValidLifetime.TotalSeconds -gt 305){return $false}
 $k=switch([int]$r.RouteMetric){73{'Home'}74{'DevSSH'}75{'Devices'}76{'Subnets'}default{return $false}}
 return ($k -in $kinds -and (($k -in 'Devices','DevSSH') -eq ($r.DestinationPrefix -like '*/32')))
}
function Transit {
 Get-DualNetTransit $gw
}
function Manage($resume){
 $source=[IO.File]::ReadAllText("$pf\DualNetHome\RouteManager.ps1")
 if(!$source.Contains(('$gw=' + "'$gw'"))){throw 'Check installed gateway address'}
 $nic=Transit
 $tasks=@{}
 $all=Get-ScheduledTask -TaskPath '\'
 foreach($kind in $managers.Keys){
  $path="$pf\DualNet$kind\$($managers[$kind])"
  if(!(Test-Path $path)){continue}
  $pattern='(?i)(?:^|\s)-File\s+"?'+[regex]::Escape($path)+'"?(?:\s|$)'
  $list=@($all | Where-Object {$_.Actions.Count -eq 1 -and $_.Actions[0].Arguments -match $pattern})
  if($list.Count -ne 1){throw "Check task for $kind"}
  $tasks[$kind]=$list[0]
 }
 if(Test-Path $marker){
   $saved=@(Get-Content $marker)
   if($saved[0] -ne $gw){throw 'Different suspended gateway'}
 }elseif($resume){return}
 else{
   $saved=@($gw)+@($tasks.Keys | Where-Object {$tasks[$_].State -ne 'Disabled'})
   [IO.File]::WriteAllLines($marker,[string[]]$saved)
 }
 foreach($kind in ($saved | Select-Object -Skip 1)){
   $t=$tasks[$kind]
   if(!$t){throw 'Missing route manager'}
   if($resume){
     $null=Enable-ScheduledTask -InputObject $t
     if($t.State -ne 'Running'){Start-ScheduledTask -InputObject $t}
   }else{
     $null=Disable-ScheduledTask -InputObject $t
     Stop-ScheduledTask -InputObject $t
   }
 }
 if($resume){Remove-Item -LiteralPath $marker;return}
 Start-Sleep -Milliseconds 800
 $routes=@(Get-NetRoute -AddressFamily IPv4 -PolicyStore ActiveStore | Where-Object {Owned $_ $gw $nic.InterfaceIndex $tasks.Keys})
 foreach($r in $routes){$r | Remove-NetRoute -Confirm:$false}
 if(Get-NetRoute -AddressFamily IPv4 -PolicyStore ActiveStore | Where-Object {Owned $_ $gw $nic.InterfaceIndex $tasks.Keys}){throw 'Routes still present'}
}
function Admin($action){
 $p=Start-Process "$PSHOME\powershell.exe" -ArgumentList ('-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "'+$PSCommandPath+'" '+$action) -WindowStyle Hidden -Verb RunAs -PassThru -Wait
 if($p.ExitCode){throw "Windows $action failed. Check gateway, route tasks and administrator access."}
}
function StateOf($secondary){
 try{
   if($secondary){$raw=& $ssh @opts $dest inventory 2>$null}
   else{$raw=& $exe status --json 2>$null}
   if(!$raw){return 'Unavailable'}
   $v=($raw -join [Environment]::NewLine) | ConvertFrom-Json
   if($v.BackendState -in 'NeedsLogin','NeedsMachineAuth'){return 'Sign in'}
   if($v.BackendState -eq 'Stopped'){return 'Disconnected'}
   if($v.BackendState -ne 'Running'){return 'Reconnecting'}
   if($secondary -and (!$cfg[3] -or $cfg[3] -notin $v.Self.TailscaleIPs)){return 'Wrong gateway'}
   if($v.Self.Online -eq $false){return 'Offline'}
   return 'Connected'
 }catch{return 'Unavailable'}
}
function ReleaseNumber([string]$version) {
 return [regex]::Match($version, '\d+\.\d+\.\d+').Value
}
# True once a restart has waited a week, because a PC that sleeps every night never gives the gateway one.
function LongWait([bool]$waiting) {
 $seen="$root\restart-waiting"
 if(!$waiting){if(Test-Path $seen){Remove-Item -LiteralPath $seen -ErrorAction Ignore};return $false}
 if(!(Test-Path $seen)){try{[IO.File]::WriteAllText($seen,'')}catch{};return $false}
 (Get-Item -LiteralPath $seen).LastWriteTime -lt (Get-Date).AddDays(-7)
}
function MaintenanceReport([string]$desktopVersion) {
 $attention=$false;$old=$false;$waits=$false
 $bundledHelperVersion='0.7.0'
 $bundledGatewayVersion='1.2.1'
 $lines=@("DualNet Desktop $desktopVersion")
 $windowsVersion=''
 try{
   $windows=(& $exe status --json 2>$null | Out-String) | ConvertFrom-Json
   $windowsVersion=ReleaseNumber $windows.Version
 }catch{}
 if($windowsVersion){
   $lines+="Windows Tailscale $windowsVersion"
   if($windows.ClientVersion.LatestVersion -and !$windows.ClientVersion.RunningLatest){
     $lines+="Windows Tailscale update $($windows.ClientVersion.LatestVersion) is available."
     $attention=$true
   }elseif(!$windows.ClientVersion){
     $lines+='Windows Tailscale update status is unavailable.'
   }
 }else{$lines+='Windows Tailscale version is unavailable.'}

 $lines+=''
 $gateway=$null
 try{$gateway=(& $ssh @opts $dest maintenance 2>$null | Out-String) | ConvertFrom-Json}catch{}
 if(!$gateway.helperVersion){
   $inventory=$null
   try{$inventory=(& $ssh @opts $dest inventory 2>$null | Out-String) | ConvertFrom-Json}catch{}
   if($inventory.Version){
     $linuxVersion=ReleaseNumber $inventory.Version
     $lines+="Debian Tailscale $linuxVersion"
     if($windowsVersion -and $linuxVersion -and $windowsVersion -ne $linuxVersion){
       $lines+='Windows and Debian are running different Tailscale versions.'
     }
     $attention=$old=$true
     $lines+='The gateway responds but maintenance status is unavailable. Choose Settings > Update gateway helper.'
   }else{$lines+='Gateway maintenance status is unavailable. Check the VM and pairing.'}
 }else{
   # One-click gateways run a newer program that reports its own version.
   if($gateway.gatewayVersion){$installed=$gateway.gatewayVersion;$bundled=$bundledGatewayVersion}else{$installed=$gateway.helperVersion;$bundled=$bundledHelperVersion}
   $lines+="Gateway helper $installed"
   if([version]$installed -lt [version]$bundled){
     $attention=$old=$true
     $lines+='A newer helper is included with this desktop. Use Settings > Update gateway helper.'
   }elseif($installed -ne $bundled){
     $lines+='The gateway helper is newer than the one bundled with this desktop.'
   }
   $linuxVersion=ReleaseNumber $gateway.tailscaleInstalled
   if($linuxVersion){$lines+="Debian Tailscale $linuxVersion (installed package)"}else{$lines+='Debian Tailscale version is unavailable.'}
   if($windowsVersion -and $linuxVersion -and $windowsVersion -ne $linuxVersion){
     $lines+='Windows and Debian are running different Tailscale versions.'
   }
   # With automatic updates on, a waiting update is only worth a look if the last try failed.
   $alone=$gateway.autoUpdate -and !$gateway.updateFailed
   if($gateway.autoUpdate){$lines+='Automatic gateway updates are on.'}
   if($gateway.lastUpdate){$lines+="Last gateway update: $([DateTimeOffset]::FromUnixTimeSeconds($gateway.lastUpdate).LocalDateTime.ToString('g'))."}
   if($gateway.updateFailed){
     $attention=$true
     $lines+='The last gateway update failed. Check the gateway internet connection.'
   }
   if($gateway.tailscaleUpdate){
     if(!$alone){$attention=$true}
     $lines+="Debian Tailscale update $($gateway.tailscaleCandidate) is available."
   }
   if($null -eq $gateway.debianUpdates){
     $lines+='Debian APT update status is unavailable.'
   }elseif($gateway.debianUpdates -gt 0){
     if(!$alone){$attention=$true}
     $lines+="$($gateway.debianUpdates) other APT package update(s) available."
   }else{$lines+='No other APT package updates found.'}
   $lines+='Debian update checks use the VM''s cached package lists.'
   $late=LongWait ([bool]$gateway.rebootRequired)
   if($gateway.rebootRequired){
     if(!$gateway.autoUpdate){$attention=$true;$lines+='Gateway reboot required. Reboot during a maintenance window.'}
     elseif($late){$attention=$true;$lines+='The gateway has waited over a week for its overnight restart. Leave this PC on overnight, or restart the DualNet-Gateway VM in Hyper-V Manager.'}
     else{$waits=$true;$lines+='The gateway restarts by itself overnight if this PC is on. You don''t need to do anything.'}
   }elseif($gateway.differentBootKernel){
     $attention=$true
     $lines+="Gateway reboot suggested. The default kernel is $($gateway.bootKernel) and the running kernel is $($gateway.runningKernel)."
   }else{$lines+='No gateway reboot signal detected.'}
 }
 if($old){'helper'}elseif($attention){'attention'}elseif($waits){'waiting'}else{'normal'}   # helper also means attention.
 $lines
}
function Native($verb){
 $info=New-Object Diagnostics.ProcessStartInfo
 $info.FileName=$exe
 $info.Arguments=$verb
 $info.UseShellExecute=$false
 $info.CreateNoWindow=$true
 $info.RedirectStandardOutput=$true
 $info.RedirectStandardError=$true
 $p=[Diagnostics.Process]::Start($info)
 try{
   $null=$p.StandardOutput.ReadToEndAsync()
   $null=$p.StandardError.ReadToEndAsync()
   if(!$p.WaitForExit(22000)){$p.Kill();throw 'Check Tailscale sign-in.'}
   if($p.ExitCode){throw 'Check the Windows Tailscale client and sign-in.'}
 }finally{$p.Dispose()}
}
function Control($verb){
 try{$v=& $ssh @opts $dest "connection-$verb" 2>$null}
 catch{throw 'Gateway command failed. Choose Settings > Update gateway helper, then retry.'}
 if($LASTEXITCODE -or ($v -join '') -cne 'OK'){throw 'Gateway command failed. Check pairing and update the gateway helper.'}
}
function BootVM {
 $privateLink=Transit
 if($privateLink.InterfaceAlias -ne 'vEthernet (DualNet-Transit)'){throw 'Start Debian in VirtualBox, then retry Connect.'}
 $json="$pf\DualNetGateway\setup.json"
 if(Test-Path $json){$vm=Get-VM -Id ([guid](Get-Content $json -Raw | ConvertFrom-Json).VM)}
 else{
  $alias=$privateLink.InterfaceAlias
  $switch=([regex]::Match($alias,'^vEthernet \((.+)\)$')).Groups[1].Value
  if(!$switch -or (Get-VMSwitch -Name $switch).SwitchType -ne 'Internal'){throw 'Check internal switch'}
  $vm=@(Get-VM | Where-Object {$switch -in $_.NetworkAdapters.SwitchName})
  if($vm.Count -ne 1){throw 'Start gateway manually'}
  $vm=$vm[0]
 }
 if($vm.State -in 'Off','Saved'){Start-VM -VM $vm | Out-Null}
}
function SignIn {
 $json="$pf\DualNetGateway\setup.json"
 if(!(Test-Path $json) -or (Get-Content $json -Raw | ConvertFrom-Json).Kind -ne 'cloud'){throw 'Sign in to Tailscale from the Debian console, then reconnect.'}
 $link=(& "$PSScriptRoot\Gateway.ps1" Login -Gate $gw -Name Secondary) -join ''
 if($link -notmatch '^url=(https://login\.tailscale\.com/[\w/?=&.%-]+)$'){throw 'The gateway could not open a sign-in page. Try again in a minute.'}
 Start-Process $Matches[1]
 throw 'Sign in to that network in the browser, then switch it on again.'
}
function SetConnection($Mode){
 $secondary=$Mode.StartsWith('Secondary')
 $up=$Mode.EndsWith('Up')
 $verb=if($up){'up'}else{'down'}
 if($secondary){
  $before=StateOf $true
  if($before -eq 'Unavailable' -and $up){
    if((Transit).InterfaceAlias -ne 'vEthernet (DualNet-Transit)'){throw 'Start Debian in VirtualBox and check its private SSH connection.'}
    Admin Boot
    for($i=0;$i -lt 15 -and $before -eq 'Unavailable';$i++){Start-Sleep 2;$before=StateOf $true}
  }
  if($before -eq 'Sign in'){SignIn}
  if($before -in 'Wrong gateway','Unavailable'){throw 'Cannot verify gateway. Check the VM and SSH pairing.'}
  if(!$cfg[3]){throw 'Pair the gateway first.'}
  Control check
  if(!$up){Admin Pause}
  if(!$up -or $before -ne 'Connected'){Control $verb}
 }else{
  Native $verb
 }
 for($i=0;$i -lt 6;$i++){
  $state=StateOf $secondary
  if($up -and $state -eq 'Connected'){
    if($secondary -and (Test-Path $marker)){Admin Resume}
    'Connected';return
  }
  if(!$up -and $state -eq 'Disconnected'){'Disconnected';return}
  if($state -in 'Sign in','Wrong gateway'){break}
  Start-Sleep 1
 }
 throw "Could not verify requested state ($state). Check Tailscale and retry."
}
if($Mode -eq 'Test'){
 $r=@{NextHop='192.168.55.2';InterfaceIndex=8;ValidLifetime=[timespan]::FromMinutes(5)}
 foreach($m in 73..76){
  $r.RouteMetric=$m
  $r.DestinationPrefix=if($m -in 74,75){'100.90.12.3/32'}else{'192.168.22.0/24'}
  if(!(Owned $r $r.NextHop 8 $managers.Keys) -or (Owned $r $r.NextHop 3 $managers.Keys) -or (Owned $r '192.168.55.1' 8 $managers.Keys)){throw 'Route ownership failure'}
 }
 $r.ValidLifetime=[timespan]::FromDays(1)
 if(Owned $r $r.NextHop 8 $managers.Keys){throw 'Permanent route'}
 'Connection route tests passed';return
}
try{
 $cfg=Get-Content "$root\desktop.ini"
 $gw=$cfg[2]
 if($gw -notmatch '^\d+(\.\d+){3}$' -or ([ipaddress]$gw).ToString() -ne $gw){throw 'Check gateway address'}
 $dest="dualnet@$gw"
 $opts=@('-F','none','-T','-o','BatchMode=yes','-o','StrictHostKeyChecking=yes','-o','ConnectTimeout=4','-o','ServerAliveInterval=4','-o','ServerAliveCountMax=2','-o','IdentitiesOnly=yes','-i',"$root\Key\DualNet-Policy-v1")
 switch($Mode){
  'Maintenance'{
   $desktopVersion=ReleaseNumber ([Diagnostics.FileVersionInfo]::GetVersionInfo("$PSScriptRoot\DualNet.exe").FileVersion)
   MaintenanceReport $desktopVersion
   return
  }
  'Pause'{Manage $false;return}
  'Resume'{Manage $true;return}
  'Boot'{BootVM;return}
  'Recover'{
   if((Test-Path $marker) -or (StateOf $true) -ne 'Unavailable'){throw 'Recovery skipped.'}
   if((Transit).InterfaceAlias -ne 'vEthernet (DualNet-Transit)'){throw 'Start Debian in VirtualBox and check its private SSH connection.'}
   Admin Boot
   'Reconnecting';return
  }
  'Status'{
   $w=StateOf $false
   $h=StateOf $true
   if((Test-Path $marker) -and $h -ne 'Disconnected'){$h="Paused ($h)"}
   "$w|$h"
   # Networks added after setup live in the same VM. "added" means their list was saved for the app.
   $json="$pf\DualNetGateway\setup.json"
   if($h -notlike '*Unavailable*' -and (Test-Path $json) -and (Get-Content $json -Raw | ConvertFrom-Json).Kind -eq 'cloud'){
    $null=& "$PSScriptRoot\Networks.ps1" List
    if($LASTEXITCODE -eq 0){'added'}
   }
   return
  }
 }
 SetConnection $Mode
}catch{
 if($Mode -like 'Secondary*' -and (Test-Path $marker)){'Routes paused. '+$_.Exception.Message}
 else{$_.Exception.Message}
 exit 1
}
