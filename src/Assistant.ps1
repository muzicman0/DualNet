param([ValidateSet('Start','Existing','Upgrade','Machine','Routes','Test','StopRoutes')][string]$Action='Start')
$ErrorActionPreference='Stop'
. "$PSScriptRoot\Transit.ps1"
$root=Join-Path $env:LOCALAPPDATA DualNet
$profileFile=Join-Path $root desktop.ini
$bin="$env:windir\System32\OpenSSH"
function Num($s){
 $ip=[ipaddress]::Parse($s)
 if($ip.ToString() -cne $s -or $ip.GetAddressBytes().Length -ne 4){throw 'Invalid IPv4'}
 $b=$ip.GetAddressBytes();[array]::Reverse($b);[bitconverter]::ToUInt32($b,0)
}
function ToIP([uint32]$n){
 $b=[bitconverter]::GetBytes($n);[array]::Reverse($b);[ipaddress]::new($b).ToString()
}
function Validate {
 $lan,$bits=$cfg[0].Split('/')
 if($cfg[0] -notmatch '^[0-9.]+/([89]|[12][0-9]|30)$'){throw 'Invalid prefix'}
 $n=Num $lan
 $size=[math]::Pow(2,32-[int]$bits)
 $r=Num $cfg[1];$g=Num $cfg[2]
 if(($n%$size) -or $r -le $n -or $r -ge $n+$size-1 -or $g%4 -ne 2 -or ($g -ge $n -and $g -lt $n+$size)){throw 'Network settings conflict'}
 foreach($v in @($n,($n+$size-1),$g)){
  if((ToIP $v) -notmatch '^(10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.)'){throw 'Use RFC1918 networks'}
 }
 if($cfg[3] -and ((Num $cfg[3]) -lt 0x64400000 -or (Num $cfg[3]) -ge 0x64800000)){throw 'Invalid Tailscale IP'}
 $script:tokens=@{LAN=$cfg[0];PROBE=$cfg[1];GATE=$cfg[2];HOST=(ToIP ($g-1));LINK="$(ToIP ($g-2))/30";BASE=(ToIP ($g-2));LINKNUM=($g-2);BITS=$bits;NUMBER=$n;RANGE="$(ToIP ($n+1))-$(ToIP ($n+$size-2))";EXEMPT='';SELF=$cfg[3]}
}
function Render($name,$to){
 $s=Get-Content "$PSScriptRoot\$name.tpl" -Raw
 foreach($k in $tokens.Keys){if($k -ne 'SELF' -or $name -ne 'devices'){$s=$s.Replace("@$k@",[string]$tokens[$k])}}
 [IO.File]::WriteAllText($to,($s -replace "\r",""),[Text.UTF8Encoding]::new($false))
}
function Elevate($mode){
 $p=Start-Process "$PSHOME\powershell.exe" -ArgumentList ('-NoProfile -ExecutionPolicy RemoteSigned -File "'+$PSCommandPath+'" '+$mode) -Verb RunAs -Wait -PassThru
 if($p.ExitCode){throw "Windows step $mode failed. Retry from Network setup."}
}
function Machine {
 if(!(Get-Command Get-VMSwitch -ErrorAction SilentlyContinue)){throw 'Enable Hyper-V including management tools in Windows Features and reboot.'}
 $json="$env:ProgramFiles\DualNetGateway\setup.json"
 if(!(Test-Path $json)){
   Render gateway "$PSScriptRoot\CreateGateway.ps1"
   & "$PSScriptRoot\CreateGateway.ps1" Menu
 }
 $state=Get-Content $json -Raw | ConvertFrom-Json
 $vm=Get-VM -Id ([guid]$state.VM)
 if($vm.Name -ne 'DualNet-Gateway' -or $state.Stage -ne 'Ready for Debian installation'){throw 'Check VM setup state'}
 if(!(Get-NetIPAddress -IPAddress $tokens.HOST -ErrorAction SilentlyContinue)){throw 'Transit address differs from existing VM'}
 Start-Process "$env:windir\System32\vmconnect.exe" -ArgumentList 'localhost','DualNet-Gateway'
 if($vm.State -eq 'Off'){Start-VM -VM $vm | Out-Null}
 Start-Sleep 3
 Get-VMNetworkAdapter -VM $vm | Format-Table SwitchName,MacAddress
 Read-Host 'Use Default Switch as primary. Press Enter to continue in the original window'
}
function Routes {
 if($Action -eq 'StopRoutes'){
   if((Read-Host 'Type STOP to stop managed routing. VM and config will remain.') -cne 'STOP'){return}
 }else{
   if(!$cfg[3]){throw 'Pair first'}
   if(Test-Path "$env:ProgramFiles\DualNetHome\paused-v1.txt"){throw 'Reconnect the secondary network before repairing routing tasks.'}
   $null=Get-DualNetTransit $cfg[2]
 }
 if($Action -eq 'StopRoutes'){
   & "$PSScriptRoot\AtHome.ps1" Remove
   if(Test-Path "$env:ProgramFiles\DualNetAtHome\AtHome.ps1"){throw 'Could not remove the at-home task'}
   & "$PSScriptRoot\Networks.ps1" Uninstall
   if(Test-Path "$env:ProgramFiles\DualNetNetworks\Networks.ps1"){throw 'Could not remove the task for added networks'}
 }
 foreach($kind in 'Home','Devices','Subnets'){
    if($kind -eq 'Subnets' -and $Action -ne 'StopRoutes'){continue}
    $d=Join-Path $env:ProgramFiles "DualNet$kind"
    $task="DualNet-$kind-v1"
    $name=if($kind -eq 'Home'){'RouteManager.ps1'}else{'DeviceRoutes.ps1'}
    $existing=Get-ScheduledTask | Where-Object {$_.TaskName -eq $task -and $_.TaskPath -eq '\'}
    if((Test-Path $d) -and !(Test-Path "$d\managed-by-setup")){throw 'Existing installation detected. Use import.'}
    if($existing -and $existing.Actions.Arguments -notlike "*$d\$name*"){throw 'Unexpected task'}
    if($Action -eq 'StopRoutes'){
      if($existing){Stop-ScheduledTask -InputObject $existing;Unregister-ScheduledTask -InputObject $existing -Confirm:$false}
      continue
    }
    if(!$existing){
       $null=New-Item -ItemType Directory -Force -Path $d
       Copy-Item "$PSScriptRoot\Transit.ps1" "$d\Transit.ps1" -Force
       'DualNet' | Set-Content "$d\managed-by-setup"
       if($kind -eq 'Home'){Render roam "$d\$name"}else{Render peers "$d\$name";if(!(Test-Path "$d\approved.tsv")){[IO.File]::WriteAllText("$d\approved.tsv",'')}}
       $a=New-ScheduledTaskAction -Execute "$PSHOME\powershell.exe" -Argument ('-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "'+$d+'\'+$name+'"')
       $opt=New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit ([timespan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
       Register-ScheduledTask -TaskName $task -Action $a -Trigger (New-ScheduledTaskTrigger -AtStartup) -Settings $opt -User SYSTEM -RunLevel Highest | Out-Null
    }
    if(!$existing -or $existing.State -ne 'Running'){Start-ScheduledTask -TaskName $task}
 }
}
try{
 if($Action -eq 'StopRoutes'){Routes;return}
 if($Action -eq 'Test'){
   $cfg=@('192.168.44.0/24','192.168.44.1','172.29.239.2','100.92.3.7','','')
   Validate
   if($tokens.RANGE -ne '192.168.44.1-192.168.44.254'){throw 'Bad range'}
   foreach($n in 'gateway','peers','roam','bootstrap','devices','pair','home'){
      Render $n "$PSScriptRoot\$n.check"
      if($n -in 'gateway','peers','roam'){$null=[scriptblock]::Create([IO.File]::ReadAllText("$PSScriptRoot\$n.check"))}
   }
   'Template tests passed';return
 }
 $cfg=Get-Content $profileFile
 Validate
 if($Action -eq 'Upgrade'){
   if(!(Test-Path "$root\Key\paired")){throw 'Pair first'}
   $json="$env:ProgramFiles\DualNetGateway\setup.json"
   $made=if(Test-Path $json){Get-Content $json -Raw | ConvertFrom-Json}
   if($made.Kind -eq 'cloud' -and $made.Gate -eq $cfg[2]){
     Write-Host 'Updating the gateway program, Debian and Tailscale. Approve the Windows prompt to continue.'
     $out=& "$PSScriptRoot\Gateway.ps1" Update
     if($LASTEXITCODE){throw ($out -join ' ')}
     return
   }
   Write-Host 'Update the restricted helper to allow Tailscale up and down with the existing key.'
   Write-Host 'Close this window to cancel before sudo approves the update.'
   Write-Host 'To continue, enter your Debian login password if prompted, then approve the update with sudo.'
   $dest="dualnet@$($cfg[2])"
   # Send the helper as data in the same SSH session that provides a terminal for sudo.
   $helperData=[Convert]::ToBase64String([IO.File]::ReadAllBytes("$PSScriptRoot\dualnet-policy.py"))
   # The explicit mktemp template keeps the path free of shell metacharacters.
   $install='umask 077; temp=$(mktemp /tmp/dualnet-helper.XXXXXXXX) || exit 1; trap ''rm -f -- $temp'' EXIT; printf %s ''{0}'' | base64 -d > $temp && sudo /usr/bin/python3 -I $temp setup' -f $helperData
   & "$bin\ssh.exe" -o StrictHostKeyChecking=yes -t $dest $install
   if($LASTEXITCODE){throw 'Helper update failed'}
   & "$bin\ssh.exe" -F none -o BatchMode=yes -o IdentitiesOnly=yes -o StrictHostKeyChecking=yes -i "$root\Key\DualNet-Policy-v1" -T $dest connection-check
   if($LASTEXITCODE){throw 'Helper verification failed'}
   return
 }
 if($Action -eq 'Machine'){Machine;return}
 if($Action -eq 'Routes'){Routes;return}
 if(!(Test-Path "$bin\ssh.exe")){throw 'Install Windows OpenSSH Client from Optional Features.'}
 if(Test-Path "$root\Key\paired"){
   if(!(Test-Path "$env:ProgramFiles\DualNetHome\RouteManager.ps1") -or (Test-Path "$env:ProgramFiles\DualNetHome\managed-by-setup")){Elevate Routes}
   return
 }
 if($Action -eq 'Existing'){
   $privateLink=Get-DualNetTransit $cfg[2] -VirtualBox
   $path=Find-NetRoute -RemoteIPAddress $cfg[2] | Where-Object DestinationPrefix
   if($path.InterfaceIndex -ne $privateLink.InterfaceIndex -or $path.NextHop -ne '0.0.0.0'){
     throw 'Resolve the overlapping Windows route to the Debian gateway before continuing.'
   }
   Write-Host 'Start the Debian VM with its NAT adapter and dedicated host-only adapter. See the VirtualBox instructions in the guide.'
 }else{
   Elevate Machine
   Write-Host 'Install Debian 13 using Default Switch, user dualnet, blank root password, SSH server and standard utilities only.'
   Write-Host 'Eject ISO before rebooting. Log in and run ip -br addr. Replace eth1 below with your transit NIC if different.'
   Write-Host "sudo ip addr add $($cfg[2])/30 dev eth1"
   Write-Host 'sudo ip link set eth1 up'
 }
 Write-Host 'ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub'
 Read-Host 'Press Enter to connect. Compare the SSH fingerprint with the console before accepting'
 $target='dualnet@'+$cfg[2]
 & "$bin\ssh.exe" -o HostKeyAlgorithms=ssh-ed25519 -o StrictHostKeyChecking=ask $target 'id -un'
 if($LASTEXITCODE){throw 'Gateway SSH did not connect'}
 $stage=Join-Path $root 'Bootstrap'
 $null=New-Item -Type Directory -Path $stage -Force
 foreach($n in 'devices','home','bootstrap'){Render $n "$stage\$n.tpl"}
 Render pair "$stage\pair-gateway.sh"
 Copy-Item "$PSScriptRoot\dualnet-policy.py" $stage -Force
 & "$bin\scp.exe" -o StrictHostKeyChecking=yes "$stage\devices.tpl" "$stage\home.tpl" "$stage\bootstrap.tpl" "$PSScriptRoot\lans.py" "$PSScriptRoot\dualnet-policy.py" ($target+':./')
 if($LASTEXITCODE){throw 'Gateway upload failed'}
 & "$bin\ssh.exe" -t -o StrictHostKeyChecking=yes $target 'sudo bash ./bootstrap.tpl'
 if($LASTEXITCODE){throw 'Gateway bootstrap failed'}
 $self=& "$bin\ssh.exe" -o StrictHostKeyChecking=yes $target 'tailscale ip -4'
 if($LASTEXITCODE){throw 'Check guest Tailscale session'}
 $cfg[3]=$self.Trim();Validate
 $cfg | Set-Content $profileFile -Encoding ascii
 & "$PSScriptRoot\Pair.ps1" -cfg $cfg -stage $stage
 if(!(Test-Path "$root\Key\paired")){throw 'Pairing not completed.'}
 Elevate Routes
 'Setup complete'
}catch{Write-Host $_.Exception.Message -ForegroundColor Yellow;if($Action -ne 'Test'){Read-Host 'Press Enter to return'};exit 1}
