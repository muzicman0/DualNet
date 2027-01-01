# One-click gateway setup. Build, HyperV, Upgrade, Helper and Connect run elevated; the rest run as the user.
# Answers are key=value lines on standard output. Errors are one sentence and exit code 1.
param([ValidateSet('Check','EnableHyperV','Create','Login','Poll','Choose','Update','Library','HyperV','Build','Upgrade','Helper','Connect')][string]$Mode='Check',
 [string]$Gate,[string]$Name,[string]$Subnet,[string]$Extra,[string]$Key,[string]$Device,[switch]$Change,[switch]$AtHome,[string]$Zones)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$sys="$env:windir\System32"
$bin="$sys\OpenSSH"
$root="$env:ProgramFiles\DualNetGateway"
$user="$env:LOCALAPPDATA\DualNet"
$vmName='DualNet-Gateway'
$switchName='DualNet-Transit'
$image='debian-13-genericcloud-amd64.tar.xz'
$imageBase='https://cloud.debian.org/images/cloud/trixie/latest/'

# --- Shared --------------------------------------------------------------

function HostOf([string]$gate){
 if($gate -notmatch '^\d{1,3}(\.\d{1,3}){3}$' -or ([ipaddress]$gate).ToString() -ne $gate){throw 'Invalid gateway address.'}
 $b=([ipaddress]$gate).GetAddressBytes()
 if($b[3]%4 -ne 2 -or $gate -notmatch '^(10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.)'){throw 'Invalid gateway address.'}
 $b[3]--;([ipaddress]::new($b)).ToString()
}
function Saved {
 if(Test-Path "$root\setup.json"){Get-Content "$root\setup.json" -Raw | ConvertFrom-Json}
}
function Elevated([string]$file,[string]$arguments){
 $begun=Get-Date
 try{$p=Start-Process "$sys\WindowsPowerShell\v1.0\powershell.exe" -ArgumentList ('-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "'+$PSScriptRoot+'\'+$file+'" '+$arguments) -WindowStyle Hidden -Verb RunAs -PassThru -Wait}
 catch{throw 'Windows needs your approval to continue. Nothing was changed.'}
 if($p.ExitCode){
  $last=if((Test-Path "$root\progress.txt") -and (Get-Item "$root\progress.txt").LastWriteTime -ge $begun){(Get-Content "$root\progress.txt" -Raw).Trim()}
  if($last -like 'error|*'){throw $last.Substring(6)}
  throw 'The Windows step did not finish. Try again.'
 }
}
function NewKey([string]$path,[string]$label){
 & "$bin\ssh-keygen.exe" -q -t ed25519 -N '""' -C $label -f $path
 if($LASTEXITCODE){throw 'Could not create an SSH key.'}
}

# --- Device names --------------------------------------------------------

# Windows sends lookups below a network's own domain to the gateway. Each of these rules carries this comment.
$ruleMark='DualNet device names'
function Rules {
 foreach($r in Get-DnsClientNrptRule){
  foreach($n in $r.Namespace){[pscustomobject]@{Zone="$n".TrimStart('.');Exact="$n" -notlike '.*';Own=$r.Comment -eq $ruleMark;Name=$r.Name;Server=@($r.NameServers) -join ','}}
 }
}
# The domains to send. One that another program already handles, such as Tailscale on this PC, is left alone.
function ZonesOf($rows){
 $taken=@(Rules | Where-Object {!$_.Own -and !$_.Exact} | ForEach-Object Zone)
 @($rows | ForEach-Object {"$($_.suffix)"} | Where-Object {(Zone $_) -and $_ -notin $taken} | Sort-Object -Unique) -join ','
}
function Zone([string]$s){$s -cmatch '^([a-z0-9-]{1,63}\.){1,6}(ts|tailscale)\.net$'}
function RulesMatch([string]$zones){
 $now=@(Rules | Where-Object Own | ForEach-Object {"$($_.Zone)=$($_.Server)"} | Sort-Object) -join ','
 $now -eq (@($zones -split ',' | Where-Object {$_} | ForEach-Object {"$_=$Gate"} | Sort-Object) -join ',')
}
# Elevated. "none" removes every rule.
function SetRules([string]$zones){
 $null=HostOf $Gate
 $want=@($zones -split ',' | Where-Object {$_ -and $_ -ne 'none'})
 foreach($z in $want){if(!(Zone $z)){throw 'Invalid device domain.'}}
 foreach($r in @(Rules | Where-Object Own)){
  if($r.Zone -in $want -and $r.Server -eq $Gate){$want=@($want | Where-Object {$_ -ne $r.Zone});continue}
  Remove-DnsClientNrptRule -Name $r.Name -Force
 }
 foreach($z in $want){Add-DnsClientNrptRule -Namespace ".$z" -NameServers $Gate -Comment $ruleMark -DisplayName 'DualNet'}
 Clear-DnsClientCache
}

# --- As the user ---------------------------------------------------------

function FreeLink {
 # A private /30 that no current route covers. Default routes, including a VPN's two halves, don't count.
 $used=@((Get-NetRoute -AddressFamily IPv4).DestinationPrefix | Where-Object {[int]$_.Split('/')[1] -ge 8})
 foreach($base in '172.29.239.0','172.30.241.0','10.239.77.0','192.168.239.0'){
  if(!($used | Where-Object {Covers $_ $base})){return $base -replace '0$','2'}
 }
 throw 'No free private address range was found for the gateway.'
}
function Covers([string]$prefix,[string]$base){
 $ip,$bits=$prefix.Split('/')
 $size=[math]::Pow(2,32-[math]::Min(30,[int]$bits))
 $n=foreach($x in $ip,$base){$b=([ipaddress]$x).GetAddressBytes();[array]::Reverse($b);[math]::Floor([bitconverter]::ToUInt32($b,0)/$size)}
 $n[0] -eq $n[1]
}
function Check {
 $s=Saved
 'free={0}' -f ([IO.DriveInfo]$env:ProgramFiles.Substring(0,1)).AvailableFreeSpace
 $os=Get-CimInstance Win32_OperatingSystem
 'memory={0}' -f ($os.TotalVisibleMemorySize*1KB);'unused={0}' -f ($os.FreePhysicalMemory*1KB)
 if($s -and $s.Kind -ne 'cloud'){'state=older';return}
 if(!(Test-Path "$bin\ssh.exe")){'state=no-ssh';return}
 if($s -and $s.Stage -eq 'Ready'){'state=created';"gate=$($s.Gate)";return}
 if(!(Get-Service vmms -ErrorAction SilentlyContinue) -or !(Get-Command Get-VMSwitch -ErrorAction SilentlyContinue)){
  if($os.OperatingSystemSKU -in 98,99,100,101){'state=home-edition'}
  elseif(!(Get-CimInstance Win32_ComputerSystem).HypervisorPresent -and !(Get-CimInstance Win32_Processor | Where-Object VirtualizationFirmwareEnabled)){'state=no-virtualization'}
  else{'state=no-hyperv'}
  return
 }
 'state=ready'
 "gate=$(if($s){$s.Gate}else{FreeLink})"
}
function UserKey {
 $dir="$user\Key"
 $null=New-Item -ItemType Directory -Force -Path $dir
 if((Get-Item $dir).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Unexpected key folder.'}
 $sid=[Security.Principal.WindowsIdentity]::GetCurrent().User
 $acl=New-Object Security.AccessControl.DirectorySecurity
 $acl.SetOwner($sid);$acl.SetAccessRuleProtection($true,$false)
 $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
 (Get-Item -LiteralPath $dir -Force).SetAccessControl($acl)   # Set-Acl fails on a second run.
 $file="$dir\DualNet-Policy-v1"
 if(!(Test-Path $file)){NewKey $file 'DualNet-Policy-v1'}
 ((Get-Content "$file.pub" -Raw).Trim() -split ' ')[1]
}
function PinHost([string]$known="$env:USERPROFILE\.ssh\known_hosts"){
 # The host key was generated on this PC, so the first connection is already verified.
 $line="$Gate "+(Get-Content "$root\host.pub" -Raw).Trim()
 if($line -notmatch '^[\d.]+ ssh-ed25519 [A-Za-z0-9+/]{68}$'){throw 'The gateway key file is damaged.'}
 $old=if(Test-Path $known){[IO.File]::ReadAllText($known)}else{$null=New-Item -ItemType Directory -Force (Split-Path $known);''}
 if(($old -split "\r?\n") -ccontains $line){return}
 if($old){
  # Native stderr would stop the script, and this command reports there.
  $ErrorActionPreference='Continue'
  & "$bin\ssh-keygen.exe" -R $Gate -f $known 2>&1 | Out-Null
  $ErrorActionPreference='Stop'
  $old=[IO.File]::ReadAllText($known)
 }
 if($old -and !$old.EndsWith("`n")){$old+="`n"}
 [IO.File]::WriteAllText($known,$old+$line+"`n",[Text.UTF8Encoding]::new($false))
}
function Ask($request){
 $null=HostOf $Gate
 $ErrorActionPreference='Continue'
 # PowerShell pipes text to programs as ASCII, so other letters in names go as JSON escapes.
 $json=[regex]::Replace(($request | ConvertTo-Json -Compress -Depth 6),'[^\x00-\x7f]',{param($m)'\u{0:x4}' -f [int][char]$m.Value})
 $raw=$json | & "$bin\ssh.exe" -F none -T -o BatchMode=yes -o StrictHostKeyChecking=yes -o IdentitiesOnly=yes -o ConnectTimeout=5 -o ServerAliveInterval=5 -o ServerAliveCountMax=6 -i "$user\Key\DualNet-Policy-v1" "dualnet@$Gate" 2>$null
 $ErrorActionPreference='Stop'
 $answer=try{($raw -join "`n") | ConvertFrom-Json}catch{}
 if(!$answer){throw 'The gateway VM is not answering. Check that it is running in Hyper-V.'}
 if(!$answer.ok){throw $answer.error}
 $answer
}
function Create {
 $null=HostOf $Gate
 $key=UserKey
 $label=($env:COMPUTERNAME.ToLowerInvariant() -replace '[^a-z0-9]+','-').Trim('-')
 Elevated 'Gateway.ps1' "Build -Gate $Gate -Key $key -Device $(('dualnet-'+$label).TrimEnd('-'))"
 PinHost
 for($i=0;;$i++){try{$null=Ask @{op='status'};break}catch{if($i -ge 5){throw};Start-Sleep 2}}
}
function First {
 # The gateway's single-network commands act on the same one.
 @((Ask @{op='status'}).tailnets | Sort-Object {!$_.main},id)[0]
}
function Login {
 $t=First
 $id=if($t){$t.id}else{(Ask @{op='add';name=$Name}).id}
 $r=Ask @{op='login';id=$id;change=[bool]$Change}
 "url=$($r.loginUrl)"
}
function Poll {
 $t=First
 if(!$t){throw 'The gateway has no network yet.'}
 Tell $t @()
}
# "Same" means that Windows or another network on the gateway already uses this tailnet.
function Tell($t,$others){
 $state=$t.state
 if($state -eq 'Running'){
  $mine=try{& "$env:ProgramFiles\Tailscale\tailscale.exe" status --json 2>$null | Out-String | ConvertFrom-Json}catch{}
  if($mine.CurrentTailnet.Name -and $mine.CurrentTailnet.Name -eq $t.tailnet){$state='Same'}
  if($t.tailnet -and $t.tailnet -in @($others | ForEach-Object tailnet)){$state='Same'}
  if($state -eq 'Running' -and @($t.inactive.PSObject.Properties.Value) -contains 'different-account'){$state='Different'}
 }
 "state=$state";"url=$($t.loginUrl)";"tailnet=$($t.tailnet)";"address=$($t.address)"
 "subnets=$(@($t.available | Where-Object {[int]$_.Split('/')[1] -le 30}) -join ',')"
}
function Choose {
 # The profile is already saved. Once this is recorded, Network setup can add missing route tasks by itself.
 $id=(First).id
 $more=@($Extra -split ',' | Where-Object {$_ -and $_ -ne $Subnet})
 $null=Ask @{op='main';id=$id;subnet=$Subnet}
 # The gateway replaces every network's approvals at once, so the others go back unchanged.
 $wanted=@{}
 $rows=@((Ask @{op='status'}).tailnets)
 foreach($t in $rows){$wanted[$t.id]=@{subnets=@($t.subnets);peers=@($t.peers)}}
 $wanted[$id].subnets=@($Subnet)+$more
 $null=Ask @{op='policy';networks=$wanted}
 [IO.File]::WriteAllLines("$user\subnets.next",[string[]]$more,[Text.Encoding]::ASCII)
 # Device names start on. Running setup again keeps the choice made since.
 if(!(Test-Path "$user\Key\paired")){'1' | Set-Content "$user\device-names"}
 $zones=if(Test-Path "$user\device-names"){ZonesOf $rows}
 'paired' | Set-Content "$user\Key\paired"
 Elevated 'Gateway.ps1' ('Connect'+$(if($more -or (Test-Path "$env:ProgramFiles\DualNetSubnets\approved.txt")){' -Extra yes'})+$(if($AtHome){' -AtHome'})+$(if($zones){" -Gate $Gate -Zones $zones"}))
}

# --- Elevated ------------------------------------------------------------

function Step([int]$percent,[string]$text){
 for($i=0;;$i++){
  # The app may be reading the file at this moment.
  try{[IO.File]::WriteAllText("$root\progress.txt","$percent|$text");return}catch{if($i -ge 20){throw};Start-Sleep -Milliseconds 50}
 }
}
function Record($values){
 foreach($k in $values.Keys){$script:state[$k]=$values[$k]}
 [IO.File]::WriteAllText("$root\setup.json",($script:state | ConvertTo-Json))
}
function Protect([string]$dir,[string[]]$sids){
 $null=New-Item -ItemType Directory -Force -Path $dir
 $acl=New-Object Security.AccessControl.DirectorySecurity
 $acl.SetAccessRuleProtection($true,$false)
 foreach($sid in $sids){$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]$sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))}
 (Get-Item -LiteralPath $dir -Force).SetAccessControl($acl)   # Set-Acl fails on a second run.
}
function Discard {
 # Removes an attempt that never finished. Only recorded objects are touched, and no account was signed in yet.
 $s=Saved
 if(!$s){return}
 if($s.Kind -ne 'cloud' -or $s.Stage -eq 'Ready'){throw 'A gateway VM already exists on this PC.'}
 $vm=Get-VM | Where-Object {$s.VM -and $_.Id.ToString() -eq $s.VM}
 if($vm){
  if($vm.State -ne 'Off'){Stop-VM -VM $vm -TurnOff -Force}
  Remove-VM -VM $vm -Force
 }
 $switch=Get-VMSwitch | Where-Object {$s.Switch -and $_.Id.ToString() -eq $s.Switch}
 if($switch){Remove-VMSwitch -VMSwitch $switch -Force}
 foreach($d in 'work','vm','admin'){if(Test-Path "$root\$d"){Remove-Item -LiteralPath "$root\$d" -Recurse -Force}}
 Remove-Item -LiteralPath "$root\setup.json"
}
function GetImage([string]$work){
 $curl="$sys\curl.exe"
 $sums=& $curl -fsSL --proto '=https' --proto-redir '=https' --max-time 45 --retry 2 ($imageBase+'SHA512SUMS')
 if($LASTEXITCODE){throw 'Could not reach the Debian download server. Check your internet connection.'}
 $want=@($sums | Where-Object {$_ -match "^[0-9a-f]{128}\s+\*?$([regex]::Escape($image))$"}) -replace '\s.*'
 if($want.Count -ne 1){throw 'The Debian checksum list has changed. Look for a DualNet update.'}
 $head=& $curl -fsSIL --proto '=https' --proto-redir '=https' --max-time 30 ($imageBase+$image)
 $size=@($head | Where-Object {$_ -match '^content-length:\s*(\d+)'} | ForEach-Object {[long]($_ -replace '\D')}) | Select-Object -Last 1
 $file="$work\$image"
 $p=Start-Process $curl -ArgumentList ("-fsSL --proto =https --proto-redir =https --retry 3 -o `"$file`" $imageBase$image") -WindowStyle Hidden -PassThru
 $null=$p.Handle   # Keeps the exit code readable.
 while(!$p.WaitForExit(700)){
  $have=if(Test-Path $file){([IO.FileInfo]$file).Length}else{0}
  $part=if($size){[math]::Min(1,$have/$size)}else{0}
  Step (5+35*$part) "Downloading Debian ($([math]::Round($have/1MB))$(if($size){" of $([math]::Round($size/1MB))"}) MB)"
 }
 if($p.ExitCode){throw 'The Debian download was interrupted. Try again.'}
 Step 40 'Checking the download'
 if((Get-FileHash $file -Algorithm SHA512).Hash -ne $want[0]){throw 'The Debian download did not match its checksum. Try again.'}
 Step 43 'Unpacking Debian'
 & "$sys\tar.exe" -xf $file -C $work disk.raw
 if($LASTEXITCODE){throw 'Could not unpack the Debian image.'}
}
function BigEndian([uint64]$v,[int]$n){$b=[BitConverter]::GetBytes($v);[array]::Reverse($b);,[byte[]]$b[(8-$n)..7]}
function VhdFooter([uint64]$size){
 $foot=New-Object byte[] 512
 $sectors=[math]::Min($size/512,65535*16*255)
 $track=if($sectors -ge 65535*16*63){255}else{63}
 $parts=@{0=[Text.Encoding]::ASCII.GetBytes('conectix');8=BigEndian 2 4;12=BigEndian 0x10000 4;16=[byte[]](,0xFF*8)
  24=BigEndian ([uint64]([DateTime]::UtcNow-[DateTime]'2000-01-01').TotalSeconds) 4;28=[Text.Encoding]::ASCII.GetBytes('dnet')
  32=BigEndian 0x10000 4;36=[Text.Encoding]::ASCII.GetBytes('Wi2k');40=BigEndian $size 8;48=BigEndian $size 8
  56=BigEndian ([math]::Floor([math]::Floor($sectors/$track)/16)) 2;58=[byte[]](16,$track);60=BigEndian 2 4;68=[guid]::NewGuid().ToByteArray()}
 foreach($at in $parts.Keys){[array]::Copy([byte[]]$parts[$at],0,$foot,$at,([byte[]]$parts[$at]).Length)}
 $sum=0;foreach($b in $foot){$sum+=$b}
 [array]::Copy((BigEndian ([uint64](4294967295-$sum)) 4),0,$foot,64,4)
 ,$foot
}
function MakeDisk([string]$work,[string]$disk){
 # A fixed VHD is the raw disk plus a footer. Hyper-V can convert that without other tools.
 Step 47 'Copying the disk'
 $in=[IO.File]::OpenRead("$work\disk.raw")
 try{
  if($in.Length%1MB){throw 'Unexpected Debian image size.'}
  $out=[IO.File]::Create("$work\disk.vhd")
  try{$in.CopyTo($out,4MB);$foot=VhdFooter $in.Length;$out.Write($foot,0,512)}finally{$out.Dispose()}
 }finally{$in.Dispose()}
 Step 51 'Converting the disk for Hyper-V'
 Convert-VHD -Path "$work\disk.vhd" -DestinationPath $disk -VHDType Dynamic
 Resize-VHD -Path $disk -SizeBytes 16GB
}
function SeedFiles($macs){
 $hostKey=((Get-Content "$root\admin\host") | ForEach-Object {"    $_"}) -join "`n"
 $program=[Convert]::ToBase64String([IO.File]::ReadAllBytes("$PSScriptRoot\gateway.py"))
 $dash={param($m) (($m -split '(..)' | Where-Object {$_}) -join ':').ToLowerInvariant()}
 @{'meta-data'="instance-id: dualnet-$([guid]::NewGuid())`nlocal-hostname: dualnet-gateway`n"
 'network-config'=@"
version: 2
ethernets:
  uplink:
    match: {macaddress: "$(& $dash $macs[0])"}
    set-name: uplink
    dhcp4: true
    dhcp6: false
  transit:
    match: {macaddress: "$(& $dash $macs[1])"}
    set-name: transit
    dhcp4: false
    dhcp6: false
    addresses: [$Gate/30]
"@
 'user-data'=@"
#cloud-config
users:
  - name: dualnet
    shell: /bin/bash
    lock_passwd: true
  - name: dualnet-admin
    shell: /bin/bash
    lock_passwd: true
    sudo: "ALL=(ALL) NOPASSWD:ALL"
    ssh_authorized_keys: ['from="$(HostOf $Gate)" $((Get-Content "$root\admin\admin.pub" -Raw).Trim())']
disable_root: true
ssh_pwauth: false
ssh_deletekeys: true
ssh_keys:
  ed25519_private: |
$hostKey
  ed25519_public: $((Get-Content "$root\admin\host.pub" -Raw).Trim())
write_files:
  - path: /usr/local/lib/dualnet/gateway.py
    encoding: b64
    content: $program
  - path: /usr/local/sbin/dualnet-firstboot
    permissions: '0755'
    content: |
      #!/bin/bash
      set -euo pipefail
      trap 'echo failed > /run/dualnet-setup' ERR
      echo packages > /run/dualnet-setup
      export DEBIAN_FRONTEND=noninteractive
      base=https://pkgs.tailscale.com/stable/debian
      get() { curl -fsSL --proto =https --connect-timeout 10 --retry 8 --retry-all-errors --retry-delay 2 "`$1" -o "`$2"; }
      get `$base/trixie.noarmor.gpg /usr/share/keyrings/tailscale-archive-keyring.gpg
      get `$base/trixie.tailscale-keyring.list /etc/apt/sources.list.d/tailscale.list
      echo update > /run/dualnet-setup
      apt-get -o Acquire::Retries=5 update
      echo install > /run/dualnet-setup
      apt-get -o Acquire::Retries=5 install -y nftables tailscale
      echo gateway > /run/dualnet-setup
      /usr/bin/python3 -I /usr/local/lib/dualnet/gateway.py install uplink transit $Gate $Device "ssh-ed25519 $Key"
runcmd:
  - [/usr/local/sbin/dualnet-firstboot]
"@}
}
function MakeSeed([string]$folder,[string]$iso,$files){
 $null=New-Item -ItemType Directory -Force -Path $folder
 foreach($n in $files.Keys){[IO.File]::WriteAllText("$folder\$n",($files[$n] -replace "`r",''),[Text.UTF8Encoding]::new($false))}
 if(!('DualNetIso' -as [type])){Add-Type -TypeDefinition @"
using System;using System.IO;using System.Runtime.InteropServices;using System.Runtime.InteropServices.ComTypes;
public static class DualNetIso{public static void Save(object s,string p,int block,int total){IStream i=(IStream)s;byte[] b=new byte[block];IntPtr n=Marshal.AllocHGlobal(4);
try{using(FileStream o=File.Create(p)){for(int k=0;k<total;k++){i.Read(b,block,n);o.Write(b,0,Marshal.ReadInt32(n));}}}finally{Marshal.FreeHGlobal(n);}}}
"@}
 $fs=New-Object -ComObject IMAPI2FS.MsftFileSystemImage
 $fs.FileSystemsToCreate=3;$fs.VolumeName='CIDATA'
 $fs.Root.AddTree($folder,$false)
 $r=$fs.CreateResultImage()
 [DualNetIso]::Save($r.ImageStream,$iso,$r.BlockSize,$r.TotalBlocks)
}
function PrivateLink {
 if(Get-VMSwitch | Where-Object Name -eq $switchName){throw "A Hyper-V switch named $switchName already exists. Rename or remove it, then try again."}
 $switch=New-VMSwitch -Name $switchName -SwitchType Internal
 Record @{Switch=$switch.Id.ToString()}
 $nic=$null
 for($i=0;$i -lt 30 -and !$nic;$i++){Start-Sleep -Milliseconds 500;$nic=Get-NetAdapter -Name "vEthernet ($switchName)" -ErrorAction SilentlyContinue}
 if(!$nic){throw 'Windows did not create the private network adapter. Try again.'}
 $null=New-NetIPAddress -InterfaceIndex $nic.ifIndex -IPAddress (HostOf $Gate) -PrefixLength 30
}
function MakeVM([string]$disk,[string]$iso,$macs){
 $vm=New-VM -Name $vmName -Generation 2 -MemoryStartupBytes 1GB -VHDPath $disk -SwitchName 'Default Switch' -Path "$root\vm"
 Record @{VM=$vm.Id.ToString()}
 Set-VM -VM $vm -AutomaticStartAction Start -AutomaticStopAction ShutDown -AutomaticCheckpointsEnabled $false -CheckpointType Disabled -StaticMemory -ProcessorCount 1
 Get-VMNetworkAdapter -VM $vm | Set-VMNetworkAdapter -StaticMacAddress $macs[0]
 Add-VMNetworkAdapter -VM $vm -Name Transit -SwitchName $switchName -StaticMacAddress $macs[1]
 Add-VMDvdDrive -VM $vm -Path $iso
 Set-VMFirmware -VM $vm -EnableSecureBoot On -SecureBootTemplate MicrosoftUEFICertificateAuthority -FirstBootDevice (Get-VMHardDiskDrive -VM $vm)
 Start-VM -VM $vm
 $vm
}
function FreshMacs {
 $used=@((Get-VMNetworkAdapter -All).MacAddress)
 $made=@()
 while($made.Count -lt 2){$m='00155D{0:X6}' -f (Get-Random -Minimum 1 -Maximum 0xFFFFFF);if($m -notin $used+$made){$made+=$m}}
 $made
}
function Admin([string]$command){
 # Relative paths, because OpenSSH splits this option at the space in Program Files.
 Push-Location "$root\admin"
 $ErrorActionPreference='Continue'
 try{& "$bin\ssh.exe" -n -F none -T -o BatchMode=yes -o IdentitiesOnly=yes -o StrictHostKeyChecking=yes -o UserKnownHostsFile=known_hosts -o ConnectTimeout=3 -o ServerAliveInterval=10 -i admin "dualnet-admin@$Gate" $command 2>$null}
 finally{Pop-Location}
}
function WaitForGateway {
 # What the gateway's first start reports in /run/dualnet-setup.
 $work=@{packages=66,'Adding the Tailscale package source';update=72,'Getting the Debian package lists';install=78,'Installing Tailscale';gateway=92,'Starting the gateway program'}
 $started=Get-Date;$percent=0
 while($true){
  $seconds=((Get-Date)-$started).TotalSeconds
  $stage=(Admin 'if sudo test -f /var/lib/dualnet/ready; then echo ready; else cat /run/dualnet-setup; fi') -join ''
  if($stage -eq 'ready'){return}
  if($stage -eq 'failed'){throw 'The gateway VM could not install its software. Check your internet connection, then try again.'}
  if($seconds -gt $(if($stage){600}else{180})){throw 'The gateway VM did not finish starting. Try again.'}
  $now=if($work[$stage]){$work[$stage]}elseif(!$percent){61,'Starting Debian. The first start takes the longest.'}
  if($now){$percent=[math]::Max($percent,$now[0]);Step $percent $now[1]}
  Start-Sleep 2
 }
}
function Build {
 $null=HostOf $Gate
 if($Key -notmatch '^[A-Za-z0-9+/]{68}$'){throw 'Invalid key.'}
 if($Device -notmatch '^[a-z0-9]([a-z0-9-]{0,40}[a-z0-9])?$'){throw 'Invalid device name.'}
 $null=New-Item -ItemType Directory -Force -Path $root
 Step 1 'Checking Hyper-V'
 Import-Module Hyper-V
 Discard
 if(Get-VM | Where-Object Name -eq $vmName){throw "A Hyper-V VM named $vmName already exists. Rename or remove it, then try again."}
 if(!(Get-VMSwitch | Where-Object Name -eq 'Default Switch')){throw 'Hyper-V has no Default Switch yet. Restart Windows, then try again.'}
 if(([IO.DriveInfo]$root.Substring(0,1)).AvailableFreeSpace -lt 12GB){throw 'Setup needs 12 GB of free space on the Windows drive. About 2 GB stays in use.'}
 $script:state=[ordered]@{Kind='cloud';VM='';Switch='';Gate=$Gate;Stage='Creating'}
 Record @{}
 $admins='S-1-5-32-544','S-1-5-18'
 Protect "$root\admin" $admins
 Protect "$root\work" $admins
 Protect "$root\vm" ($admins+'S-1-5-83-0')   # Hyper-V's own group for running VMs.
 NewKey "$root\admin\admin" 'dualnet-admin'
 NewKey "$root\admin\host" 'dualnet-gateway'
 $public=((Get-Content "$root\admin\host.pub" -Raw).Trim() -split ' ')[0..1] -join ' '
 [IO.File]::WriteAllText("$root\host.pub",$public)
 [IO.File]::WriteAllText("$root\admin\known_hosts","$Gate $public`n")
 Step 5 'Downloading Debian'
 GetImage "$root\work"
 MakeDisk "$root\work" "$root\vm\gateway.vhdx"
 Step 55 'Creating the gateway'
 $macs=FreshMacs
 MakeSeed "$root\work\seed" "$root\vm\seed.iso" (SeedFiles $macs)
 foreach($f in "$root\admin\host","$root\work"){Remove-Item -LiteralPath $f -Recurse -Force}
 Step 57 'Creating a private network for the gateway'
 PrivateLink
 Step 59 'Creating the virtual machine'
 $vm=MakeVM "$root\vm\gateway.vhdx" "$root\vm\seed.iso" $macs
 Step 60 'Starting the gateway'
 WaitForGateway
 # The setup disc holds the gateway's private host key, so it goes as soon as it has been used.
 Get-VMDvdDrive -VM $vm | Remove-VMDvdDrive
 Remove-Item -LiteralPath "$root\vm\seed.iso" -Force
 Record @{Stage='Ready'}
 Step 100 'The gateway is ready'
}
# Puts the gateway program that came with this version of DualNet in place.
function SendProgram {
 Push-Location "$root\admin"
 $ErrorActionPreference='Continue'
 try{& "$bin\scp.exe" -q -F none -o BatchMode=yes -o IdentitiesOnly=yes -o StrictHostKeyChecking=yes -o UserKnownHostsFile=known_hosts -o ConnectTimeout=8 -i admin "$PSScriptRoot\gateway.py" "dualnet-admin@${Gate}:gateway.py" 2>$null}
 finally{Pop-Location;$ErrorActionPreference='Stop'}
 if($LASTEXITCODE){throw 'The gateway VM is not answering. Connect the network, then try again.'}
 $null=Admin 'sudo /usr/bin/python3 -I ./gateway.py update'
 if($LASTEXITCODE){throw 'The gateway program could not be updated.'}
}
# Run by the installer. Only the program, because nobody is waiting for Debian's packages there.
function Helper {
 $s=Saved
 if($s.Kind -ne 'cloud' -or $s.Stage -ne 'Ready'){return}
 $script:Gate=$s.Gate
 $pattern="(?m)^VERSION = '(\d+\.\d+\.\d+)'"
 $has=[regex]::Match((@(Admin 'grep -m1 ^VERSION /usr/local/sbin/dualnet-gateway') -join "`n"),$pattern).Groups[1].Value
 if(!$has){throw 'The gateway VM is not answering.'}
 if([version]$has -lt [version][regex]::Match([IO.File]::ReadAllText("$PSScriptRoot\gateway.py"),$pattern).Groups[1].Value){SendProgram}
}
function Upgrade {
 $s=Saved
 if($s.Kind -ne 'cloud' -or $s.Stage -ne 'Ready'){throw 'This gateway was not created by one-click setup.'}
 $script:Gate=$s.Gate
 Step 5 'Updating the gateway'
 SendProgram
 Step 40 'Updating Debian and Tailscale'
 $null=Admin 'sudo /usr/local/sbin/dualnet-gateway upgrade'
 if($LASTEXITCODE){throw 'The gateway program was updated, but its Debian packages were not. Check its internet connection.'}
 Step 100 'The gateway is up to date'
}
function Part([string]$file,[string]$mode,[string]$trouble){
 # These scripts end with exit, so each gets its own process.
 $out=@(& "$sys\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "$PSScriptRoot\$file" $mode)
 if($LASTEXITCODE){throw "$trouble $($out | Where-Object {$_} | Select-Object -First 1)".Trim()}
}
function Connect {
 Step 10 'Adding the main route'
 Part 'Assistant.ps1' 'Routes' 'Windows could not add the route.'
 if($Extra){
  Step 45 'Adding the other subnets'
  Part 'Subnets.ps1' 'Install' 'Windows could not add the other subnets.'
 }
 Step 70 'Applying your home router choice'
 if($AtHome){Part 'AtHome.ps1' 'Install' 'Windows could not set up your home router.'}
 elseif(Test-Path "$env:ProgramFiles\DualNetAtHome\AtHome.ps1"){Part 'AtHome.ps1' 'Remove' 'Windows could not turn off your home router.'}
 # Everything else works without names, and the switch in Settings can add them later.
 if($Zones){try{SetRules $Zones}catch{}}
 Step 100 'Finishing'
}
function HyperV {
 $null=New-Item -ItemType Directory -Force -Path $root
 Step 1 'Turning on Hyper-V'
 $null=Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart
}

if($Mode -eq 'Library'){return}
try{
 switch($Mode){
  'Check'{Check}
  'EnableHyperV'{Elevated 'Gateway.ps1' 'HyperV'}
  'Create'{Create}
  'Login'{Login}
  'Poll'{Poll}
  'Choose'{Choose}
  'Update'{Elevated 'Gateway.ps1' 'Upgrade'}
  default{& $Mode}
 }
}catch{
 if($Mode -in 'HyperV','Build','Upgrade','Connect'){try{[IO.File]::WriteAllText("$root\progress.txt",'error|'+$_.Exception.Message)}catch{}}
 $_.Exception.Message
 exit 1
}
