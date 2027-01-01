# Offline checks for one-click setup. Creates nothing outside a temporary folder.
param([string]$Mode)
if($Mode -eq 'Fail'){Write-Host 'The reason';Write-Host 'More';exit 1}
$ErrorActionPreference='Stop'
. "$PSScriptRoot\src\Gateway.ps1" Library
function Assert($ok,[string]$what){if(!$ok){throw "Failed: $what"}}
function Refuses([scriptblock]$do,[string]$what){$threw=$false;try{$null=& $do}catch{$threw=$true};Assert $threw $what}

Assert ((HostOf '172.29.239.2') -eq '172.29.239.1') 'host address'
foreach($bad in '172.29.239.1','8.8.8.2','172.29.239.02','10.0.0.2;id','','172.32.0.2'){Refuses {HostOf $bad} "gateway address $bad"}
Assert (Covers '172.16.0.0/12' '172.29.239.0') 'wide route covers link'
Assert (Covers '172.29.239.1/32' '172.29.239.0') 'host route on link'
Assert (!(Covers '172.29.240.0/24' '172.29.239.0')) 'neighbour does not cover link'
function Get-NetRoute($AddressFamily){'0.0.0.0/0','128.0.0.0/1','172.16.0.0/12','10.0.0.0/8' | ForEach-Object {[pscustomobject]@{DestinationPrefix=$_}}}
Assert ((FreeLink) -eq '192.168.239.2') 'free link skips used ranges'

$foot=VhdFooter 3GB
$sum=0;for($i=0;$i -lt 512;$i++){if($i -lt 64 -or $i -ge 68){$sum+=$foot[$i]}}
$stored=[byte[]]$foot[67..64]
Assert ($foot.Length -eq 512 -and [BitConverter]::ToUInt32($stored,0) -eq 4294967295-$sum) 'VHD checksum'
Assert ([BitConverter]::ToUInt64([byte[]]$foot[55..48],0) -eq 3GB) 'VHD size'

$temp=Join-Path ([IO.Path]::GetTempPath()) "dualnet-tests-$PID"
$root="$temp\gateway dir"
$null=New-Item -ItemType Directory -Path "$root\admin"
try{
 NewKey "$root\admin\host" 'test'
 NewKey "$root\admin\admin" 'test'
 $Gate='172.29.239.2';$Device='dualnet-test';$Key='A'*68
 $seed=SeedFiles @('00155D0A0B0C','00155D0A0B0D')
 Assert ($seed['network-config'] -match '00:15:5d:0a:0b:0c' -and $seed['network-config'] -match '\[172\.29\.239\.2/30\]') 'network seed'
 $data=$seed['user-data']
 Assert ($data -match 'from="172\.29\.239\.1" ssh-ed25519 ' -and $data -match 'gateway\.py install uplink transit 172\.29\.239\.2 dualnet-test "ssh-ed25519 A{68}"') 'user seed'
 Assert ($data.Contains('"$1" -o "$2"') -and $data.Contains('get $base/trixie.noarmor.gpg')) 'seed keeps shell variables'
 $program=[regex]::Match($data,'content: ([A-Za-z0-9+/=]{1000,})').Groups[1].Value
 Assert ($program -ceq [Convert]::ToBase64String([IO.File]::ReadAllBytes("$PSScriptRoot\src\gateway.py"))) 'seed carries the gateway program'

 $public=((Get-Content "$root\admin\host.pub" -Raw).Trim() -split ' ')[0..1] -join ' '
 [IO.File]::WriteAllText("$root\host.pub",$public)
 $other=((Get-Content "$root\admin\admin.pub" -Raw).Trim() -split ' ')[0..1] -join ' '
 $known="$temp\ssh\known_hosts"
 PinHost $known
 Assert ([IO.File]::ReadAllText($known) -ceq "$Gate $public`n") 'first pin'
 [IO.File]::WriteAllText($known,"example.com $other`n$Gate $other")
 PinHost $known;PinHost $known
 Assert ([IO.File]::ReadAllText($known).Replace("`r",'') -ceq "example.com $other`n$Gate $public`n") 'replaced pin keeps other hosts'

 $root="$temp\state";$null=New-Item -ItemType Directory $root
 '{"Kind":"cloud","Stage":"Ready"}' | Set-Content "$root\setup.json"
 Refuses {Discard} 'finished gateway is never discarded'
 '{"VM":"x","Stage":"Ready for Debian installation"}' | Set-Content "$root\setup.json"
 Refuses {Discard} 'manual gateway is never discarded'
 # Choosing subnets keeps the other networks' approvals and asks Windows once.
 $user="$temp\user";$null=New-Item -ItemType Directory "$user\Key"
 $sent=New-Object Collections.ArrayList;$asked=New-Object Collections.ArrayList
 function Get-DnsClientNrptRule{$script:nrpt}
 $script:nrpt=@()
 function Ask($request){
  $null=$sent.Add(($request | ConvertTo-Json -Compress -Depth 6))
  '{"ok":true,"tailnets":[{"id":"t1","main":"10.1.0.0/16","suffix":"tail12.ts.net","subnets":["10.1.0.0/16"],"peers":[]},{"id":"t2","main":null,"suffix":"","subnets":["10.9.0.0/16"],"peers":[{"id":"n1","ip":"100.80.1.2","tcp":[22],"udp":[]}]}]}' | ConvertFrom-Json
 }
 function Elevated([string]$file,[string]$arguments){$null=$asked.Add("$file $arguments")}
 $Subnet='10.1.0.0/16';$Extra='10.2.0.0/24,10.3.0.0/24';$AtHome=$true
 Choose
 $policy=($sent[-1] | ConvertFrom-Json)
 Assert ($policy.op -eq 'policy' -and ($policy.networks.t1.subnets -join ' ') -eq '10.1.0.0/16 10.2.0.0/24 10.3.0.0/24') 'several subnets approved'
 Assert ($sent[-1].Contains('"tcp":[22]') -and $sent[-1].Contains('"udp":[]') -and $sent[-1].Contains('"subnets":["10.9.0.0/16"]')) 'other network unchanged'
 Assert (((Get-Content "$user\subnets.next") -join ' ') -eq '10.2.0.0/24 10.3.0.0/24' -and (Test-Path "$user\Key\paired")) 'extra subnets saved'
 Assert ($asked.Count -eq 1 -and $asked[0] -eq 'Gateway.ps1 Connect -Extra yes -AtHome -Gate 172.29.239.2 -Zones tail12.ts.net') 'one Windows approval'
 Assert (Test-Path "$user\device-names") 'device names start on'
 Remove-Item "$user\device-names"
 $Extra='';$sent.Clear();Choose
 Assert ($asked[-1] -notlike '*Zones*' -and !(Test-Path "$user\device-names")) 'setup keeps device names off'
 Assert ($sent[-1].Contains('"subnets":["10.1.0.0/16"]') -and !(Get-Content "$user\subnets.next")) 'single subnet stays a list'

 # The elevated part reports progress and passes on the first line of a failure.
 $steps=New-Object Collections.ArrayList
 function Step([int]$percent,[string]$text){$null=$steps.Add($percent)}
 $Zones=''
 $parts=New-Object Collections.ArrayList;$realPart=${function:Part}
 function Part([string]$file,[string]$mode,[string]$trouble){$null=$parts.Add("$file $mode")}
 $Extra='yes';Connect
 Assert (($parts -join ',') -eq 'Assistant.ps1 Routes,Subnets.ps1 Install,AtHome.ps1 Install' -and ($steps -join ',') -eq '10,45,70,100') 'route steps'
 ${function:Part}=$realPart
 $why='';try{Part '..\SetupTests.ps1' 'Fail' 'Trouble.'}catch{$why=$_.Exception.Message}
 Assert ($why -eq 'Trouble. The reason') 'failure reason'

 # Each state the first start reports has a step, in increasing order.
 $script:queue=[Collections.Queue]@('','packages','update','','install','gateway','ready')
 function Admin($command){$script:queue.Dequeue()}
 function Start-Sleep($Seconds){}
 foreach($m in [regex]::Matches($data,'echo (\w+) > /run/dualnet-setup')){Assert ($m.Groups[1].Value -in 'packages','update','install','gateway','failed') 'known first start state'}
 $steps.Clear();WaitForGateway
 Assert (($steps -join ',') -eq '61,66,72,78,92') 'first start progress'
}finally{Remove-Item -LiteralPath $temp -Recurse -Force}

# Networks added after setup
$temp=Join-Path ([IO.Path]::GetTempPath()) ('dualnet-networks-'+[guid]::NewGuid());$null=New-Item -ItemType Directory $temp
try{
 . "$PSScriptRoot\src\Networks.ps1" Library
 $user=$temp;$dir="$temp\installed";$Gate='172.29.239.2'
 Assert ((Routable '10.3.0.0/24') -and (Routable '100.90.1.4/32') -and !(Routable '10.3.0.1/24') -and !(Routable '8.8.8.0/24') -and !(Routable '100.100.100.100/32') -and !(Routable '0.0.0.0/0') -and !(Routable '10.3.0.4/32')) 'routable'
 function Route($p,$hop,$i,$m,$s){[pscustomobject]@{DestinationPrefix=$p;NextHop=$hop;InterfaceIndex=$i;RouteMetric=$m;ValidLifetime=[timespan]::FromSeconds($s)}}
 $routes=@((Route '0.0.0.0/0' '10.9.9.1' 3 0 9999999),(Route '10.4.0.0/24' $Gate 7 78 290),(Route '10.5.0.0/24' $Gate 7 78 100),(Route '10.6.0.0/24' $Gate 7 78 290),(Route '10.7.0.0/25' '0.0.0.0' 3 256 9999999),(Route '10.7.0.0/24' $Gate 7 78 290))
 $d=Decide @('10.3.0.0/24','10.4.0.0/24','10.5.0.0/24','10.7.0.0/24') $routes $Gate 7 $true
 Assert (($d.Add -join ' ') -eq '10.3.0.0/24' -and ($d.Renew.DestinationPrefix -join ' ') -eq '10.5.0.0/24' -and (($d.Remove.DestinationPrefix | Sort-Object) -join ' ') -eq '10.6.0.0/24 10.7.0.0/24') 'route decisions'
 $d=Decide @('10.3.0.0/24') $routes $Gate 7 $false
 Assert (!$d.Add.Count -and !$d.Renew.Count) 'nothing is added while the gateway is away'
 $script:status='{"version":"1.1.0","tailnets":[{"id":"t2","name":"Client lab","state":"Running","online":true,"tailnet":"client.example","main":"","available":["10.3.0.0/24","100.90.1.4/32"],"subnets":["10.3.0.0/24"],"peers":[{"id":"z","ip":"100.90.1.4","tcp":[22,80],"udp":[]}],"inactive":{}},{"id":"t1","name":"Secondary","state":"Running","online":true,"tailnet":"home.example","main":"10.1.0.0/16","available":["10.1.0.0/16"],"subnets":["10.1.0.0/16"],"peers":[],"inactive":{}},{"id":"t3","name":"Parents","state":"NeedsLogin","online":false,"tailnet":"","main":"","available":[],"subnets":[],"peers":[],"inactive":{}}]}'
 $sent=New-Object Collections.ArrayList;$asked=New-Object Collections.ArrayList
 function Ask($request){$null=$sent.Add(($request | ConvertTo-Json -Compress -Depth 6));if($request.op -eq 'status'){$script:status | ConvertFrom-Json}else{[pscustomobject]@{signedOut=$true}}}
 function Elevated([string]$file,[string]$arguments){$null=$asked.Add("$file $arguments")}
 # Windows rules for device names, next to the ones of Tailscale on this PC.
 function Get-DnsClientNrptRule{$script:nrpt}
 function Remove-DnsClientNrptRule($Name,[switch]$Force){$script:nrpt=@($script:nrpt | Where-Object Name -ne $Name)}
 function Add-DnsClientNrptRule($Namespace,$NameServers,$Comment,$DisplayName){$script:nrpt+=[pscustomobject]@{Name="new$Namespace";Namespace=@($Namespace);NameServers=@($NameServers);Comment=$Comment}}
 function Clear-DnsClientCache{}
 function Mine{(@($script:nrpt | Where-Object Comment | ForEach-Object {$_.Namespace}) | Sort-Object) -join ' '}
 $tailscale=[pscustomobject]@{Name='ts';Namespace=@('.tail77.ts.net','.100.in-addr.arpa');NameServers=@('100.100.100.100','fd7a::53');Comment=$null}
 $script:nrpt=@($tailscale)
 $named=@('tail34.ts.net','tail12.ts.net','tail77.ts.net','','com','ts.net','x.ts.net.evil.com','tail12.ts.net') | ForEach-Object {[pscustomobject]@{suffix=$_}}
 Assert ((ZonesOf $named) -eq 'tail12.ts.net,tail34.ts.net' -and (ZonesOf @()) -eq '') 'domains to send'
 Assert ((RulesMatch '') -and !(RulesMatch 'tail12.ts.net')) 'rules missing'
 SetRules 'tail12.ts.net,tail34.ts.net'
 Assert ((Mine) -eq '.tail12.ts.net .tail34.ts.net' -and (RulesMatch 'tail34.ts.net,tail12.ts.net')) 'rules added'
 SetRules 'tail34.ts.net';Assert ((Mine) -eq '.tail34.ts.net' -and $script:nrpt.Count -eq 2) 'rule removed'
 $script:nrpt[1].NameServers=@('172.29.1.2');Assert (!(RulesMatch 'tail34.ts.net')) 'old gateway address noticed'
 SetRules 'tail34.ts.net';Assert (RulesMatch 'tail34.ts.net') 'old gateway address replaced'
 Refuses {SetRules 'com'} 'whole top-level domain'
 SetRules 'none';Assert ($script:nrpt.Count -eq 1 -and $script:nrpt[0].Name -eq 'ts') 'only own rules go'
 Remember (Rows)
 $lines=@(Get-Content "$user\added.tsv")
 Assert ($lines.Count -eq 2 -and $lines[0] -ceq "t2`tClient lab`tConnected`tclient.example`t10.3.0.0/24`t10.3.0.0/24`t`tz 100.90.1.4 22,80 -" -and $lines[1] -ceq "t3`tParents`tSign in`t`t`t`t`t") 'saved list'
 [IO.File]::WriteAllLines("$user\added-inventory.tsv",[string[]]@("t2`told","t3`tkept","t9`tgone"));Inventory
 Assert (((Get-Content "$user\added-inventory.tsv") -join ' ') -eq "t3`tkept") 'signed-out network keeps its last device list'
 $Id='t2';Approve 'subnets' @('10.3.0.0/24','10.8.0.0/24')
 $policy=@($sent | Where-Object {$_ -like '*"op":"policy"*'})[-1]
 $p=($policy | ConvertFrom-Json).networks
 Assert (($p.t2.subnets -join ' ') -eq '10.3.0.0/24 10.8.0.0/24' -and ($p.t1.subnets -join ' ') -eq '10.1.0.0/16' -and $p.t2.peers[0].ip -eq '100.90.1.4' -and $policy.Contains('"t3":{') -and $policy.Contains('"subnets":[]')) 'whole policy sent'
 Assert ($asked.Count -eq 1 -and ((Get-Content "$user\routes.next") -join ' ') -eq '10.3.0.0/24 10.8.0.0/24 100.90.1.4/32') 'only added networks are routed here'
 $null=New-Item -ItemType Directory $dir;Copy-Item "$user\routes.next" "$dir\approved.txt"
 Approve 'subnets' @('10.3.0.0/24','10.8.0.0/24');Assert ($asked.Count -eq 1) 'no prompt without a route change'
 [IO.File]::WriteAllLines("$user\added.next",[string[]]@("z`t100.90.1.4`t22`t53"));$sent.Clear();Approve 'peers' @(PendingDevices)
 Assert (($sent -join '').Contains('"tcp":[22]') -and ($sent -join '').Contains('"udp":[53]')) 'device ports'
 # Device names ask Windows only when the domains change.
 $why='';try{UseNames $true}catch{$why=$_.Exception.Message};Assert ($why -like '*needs an update*' -and !(Test-Path "$user\device-names")) 'names need the newer gateway'
 $why='';try{UseUpdates $true}catch{$why=$_.Exception.Message};Assert ($why -like '*needs an update*') 'updates need the newer gateway'
 $before=$script:status
 $script:status=$before.Replace('"version":"1.1.0",','"version":"1.2.1","autoUpdate":false,').Replace('"id":"t2",','"id":"t2","suffix":"tail12.ts.net",').Replace('"id":"t1",','"id":"t1","suffix":"tail34.ts.net",')
 [IO.File]::WriteAllLines("$dir\approved.txt",[string[]]@('10.3.0.0/24','100.90.1.4/32'))
 $asked.Clear();UseNames $true
 Assert (($asked -join '|') -eq 'Networks.ps1 Names -Link 172.29.239.2 -Domains tail12.ts.net,tail34.ts.net' -and (Test-Path "$user\device-names")) 'names on'
 SetRules 'tail12.ts.net,tail34.ts.net';UseNames $true;Assert ($asked.Count -eq 1) 'no prompt without a name change'
 $asked.Clear();$rows=Rows;$map=Map $rows;$map.Remove('t2');WindowsRoutes $map 't1' $rows
 Assert ($asked.Count -eq 1 -and $asked[0] -like '*Routes -Link *' -and $asked[0] -like '* -Domains tail34.ts.net') 'one prompt for routes and names'
 function Elevated([string]$file,[string]$arguments){throw 'Declined'}
 $why='';try{UseNames $false}catch{$why=$_.Exception.Message};Assert ($why -eq 'Declined' -and (Test-Path "$user\device-names")) 'declined switch goes back'
 function Elevated([string]$file,[string]$arguments){$null=$asked.Add("$file $arguments")}
 $asked.Clear();UseNames $false;Assert ($asked[0] -like '*-Domains none' -and !(Test-Path "$user\device-names")) 'names off'
 $script:nrpt=@();$sent.Clear();UseUpdates $true
 Assert ($sent[-1] -match '"op":"updates"' -and $sent[-1] -match '"on":true' -and $sent[-1] -match '"hour":\d+' -and (Test-Path "$user\auto-update")) 'updates on'
 Remember (Rows);Assert (!(Test-Path "$user\auto-update")) 'the gateway decides what the switch shows'
 $script:status=$before
 # A declined prompt puts the gateway back as it was.
 function Elevated([string]$file,[string]$arguments){throw 'Declined'}
 $sent.Clear();$why='';try{Approve 'subnets' @()}catch{$why=$_.Exception.Message}
 $policies=@($sent | Where-Object {$_ -like '*"op":"policy"*'})
 Assert ($why -eq 'Declined' -and $policies.Count -eq 2 -and ($policies[1] | ConvertFrom-Json).networks.t2.subnets[0] -eq '10.3.0.0/24') 'declined change undone'
 $why='';$Id='t1';try{Approve 'subnets' @()}catch{$why=$_.Exception.Message};Assert ($why -like 'That network no longer*') 'first network is not managed here'
 function Elevated([string]$file,[string]$arguments){$null=$asked.Add("$file $arguments")}
 $Id='t2';$sent.Clear();$out=Remove
 Assert ($out -eq 'signedOut=True' -and ($sent -join '') -match '"confirm":"Client lab"' -and !(Get-Content "$user\routes.next")) 'remove'
}finally{Remove-Item -LiteralPath $temp -Recurse -Force}

# Full removal, with Windows replaced by lists.
. "$PSScriptRoot\src\Remove.ps1" Library
$temp=Join-Path ([IO.Path]::GetTempPath()) ('DualNetTest-'+[guid]::NewGuid().ToString('N'))
try{
 $pf=$temp;$root="$pf\DualNetGateway"
 $vmId=[guid]::NewGuid();$switchId=[guid]::NewGuid()
 $did=New-Object Collections.ArrayList
 function Get-Service($Name){[pscustomobject]@{Status=$service}}
 function Get-ScheduledTask {$tasks}
 function Get-VM {$vms}
 function Get-VMSwitch {$switches}
 function Get-NetRoute($AddressFamily,$PolicyStore){$live}
 function Remove-NetRoute {param([Parameter(ValueFromPipeline)]$Route,[switch]$Confirm)process{$null=$did.Add("route $($Route.DestinationPrefix)")}}
 function Get-DnsClientNrptRule{$rules}
 function Remove-DnsClientNrptRule($Name,[switch]$Force){$null=$did.Add("rule $Name");$script:rules=@($rules | Where-Object Name -ne $Name)}
 function Stop-ScheduledTask($InputObject){}
 function Unregister-ScheduledTask($InputObject,[switch]$Confirm){$null=$did.Add("task $($InputObject.TaskName)");$script:tasks=@($tasks | Where-Object TaskName -ne $InputObject.TaskName)}
 function Stop-VM($VM,[switch]$TurnOff,[switch]$Force){$null=$did.Add("stop $($VM.Name)")}
 function Remove-VM($VM,[switch]$Force){$null=$did.Add("vm $($VM.Name)")}
 function Remove-VMSwitch($VMSwitch,[switch]$Force){$null=$did.Add("switch $($VMSwitch.Name)")}
 function NewVM($name,$id,$disk,$net){[pscustomobject]@{Name=$name;Id=$id;State='Running';HardDrives=@([pscustomobject]@{Path=$disk});NetworkAdapters=@([pscustomobject]@{SwitchId=$net})}}
 function NewTask($kind,$folder){[pscustomobject]@{TaskName="DualNet-$kind-v1";TaskPath='\';Actions=[pscustomobject]@{Arguments="-File `"$folder\x.ps1`" Monitor"}}}
 function Fresh {
  if(Test-Path $pf){Remove-Item -LiteralPath $pf -Recurse -Force}
  foreach($d in 'DualNet','DualNetAtHome','DualNetHome','DualNetGateway\vm','DualNetGateway\admin','Other'){$null=New-Item -ItemType Directory "$pf\$d";'x' | Set-Content "$pf\$d\file.txt"}
  foreach($d in 'AtHome','Home'){'DualNet' | Set-Content "$pf\DualNet$d\managed-by-setup"}
  @{Kind='cloud';VM="$vmId";Switch="$switchId";Gate='172.29.239.2';Stage='Ready'} | ConvertTo-Json | Set-Content "$root\setup.json"
  $script:service='Running'
  $script:rules=@([pscustomobject]@{Name='ours';Comment='DualNet device names'},[pscustomobject]@{Name='ts';Comment=$null})
  $script:tasks=@((NewTask AtHome "$pf\DualNetAtHome"),(NewTask Home "$pf\DualNetHome"),[pscustomobject]@{TaskName='Backup';TaskPath='\';Actions=$null})
  $script:vms=@((NewVM 'DualNet-Gateway' $vmId "$root\vm\gateway.vhdx" $switchId),(NewVM 'Lab' ([guid]::NewGuid()) 'D:\lab.vhdx' ([guid]::NewGuid())))
  $script:switches=@([pscustomobject]@{Name='DualNet-Transit';Id=$switchId},[pscustomobject]@{Name='Lab';Id=[guid]::NewGuid()})
  $script:live=@((Route '10.1.0.0/16' '10.9.9.1' 3 77 290),(Route '10.2.0.0/16' '10.9.9.1' 3 77 9999999),(Route '10.3.0.0/16' '10.9.9.1' 3 5 290))
  $did.Clear()
 }
 function Route($p,$hop,$i,$m,$s){[pscustomobject]@{DestinationPrefix=$p;NextHop=$hop;InterfaceIndex=$i;RouteMetric=$m;ValidLifetime=[timespan]::FromSeconds($s)}}
 function Untouched([string]$what){
  $why='';try{RemoveAll}catch{$why=$_.Exception.Message}
  Assert ($why -and !$did.Count -and (Test-Path "$root\vm\file.txt") -and (Test-Path "$pf\DualNetHome\file.txt")) $what
  $why
 }
 Fresh;RemoveAll
 Assert (($did -join ', ') -eq 'task DualNet-AtHome-v1, task DualNet-Home-v1, route 10.1.0.0/16, rule ours, stop DualNet-Gateway, vm DualNet-Gateway, switch DualNet-Transit') 'everything recorded is removed, and nothing else'
 Assert (((Get-ChildItem $pf).Name -join ' ') -eq 'DualNet Other') 'only the gateway folders go'
 $did.Clear();RemoveAll;Assert (!$did.Count) 'a second run finds nothing'
 Fresh;$vms=@($vms[1]);$switches=@($switches[1]);$tasks=@($tasks[2]);RemoveAll
 Assert (!($did -match 'vm|switch|task') -and !(Test-Path $root)) 'an interrupted removal can finish'
 Fresh;'{"Kind":"manual"}' | Set-Content "$root\setup.json";Assert ((Untouched 'manual gateway') -like '*by hand*') 'manual gateway message'
 Fresh;Remove-Item "$root\setup.json";Assert ((Untouched 'gateway without a record') -like '*by hand*') 'unrecorded gateway message'
 Fresh;Remove-Item "$pf\DualNetHome\managed-by-setup";$null=Untouched 'unmarked folder'
 Fresh;$tasks[1]=NewTask Home 'C:\Elsewhere';$null=Untouched 'another program owns the task'
 Fresh;$service='Stopped';$null=Untouched 'Hyper-V is off'
 Fresh;$vms+=NewVM 'Copy' ([guid]::NewGuid()) "$root\vm\copy.vhdx" ([guid]::NewGuid());Assert ((Untouched 'another VM uses the folder') -like '*Copy*') 'names the other VM'
 Fresh;$vms+=NewVM 'Guest' ([guid]::NewGuid()) 'D:\g.vhdx' $switchId;$null=Untouched 'another VM uses the switch'
 Fresh;Remove-Item -LiteralPath "$pf\DualNetHome" -Recurse;$null=New-Item -ItemType Junction "$pf\DualNetHome" -Target "$pf\Other"
 $why='';try{RemoveAll}catch{$why=$_.Exception.Message};Assert ($why -like '*redirected*' -and !$did.Count -and (Test-Path "$pf\Other\file.txt")) 'redirected folder'
 [IO.Directory]::Delete("$pf\DualNetHome")
}finally{if(Test-Path $temp){Remove-Item -LiteralPath $temp -Recurse -Force}}

# What the installer does to a gateway's program.
& {
 $ErrorActionPreference='Stop';$sent=0;$has='';$kind='cloud'
 function Saved {[pscustomobject]@{Kind=$kind;Stage='Ready';Gate='172.29.239.2'}}
 function Admin($command){$script:lookedUp=$command;if($has){"VERSION = '$has'"}}
 function SendProgram {$script:sent++}
 $PSScriptRoot="$PSScriptRoot\src"
 foreach($case in @('1.2.0',1),@('1.0.10',1),@('99.0.0',0)){$has=$case[0];$script:sent=0;Helper;Assert ($script:sent -eq $case[1]) "installer with gateway $has"}
 $has='';$script:sent=0;Refuses {Helper} 'silent gateway';Assert ($script:sent -eq 0) 'silent gateway is left alone'
 $has='1.0.0';$kind='manual';Helper;Assert ($script:sent -eq 0) 'manual gateway is left alone'
}

$version=[regex]::Match([IO.File]::ReadAllText("$PSScriptRoot\src\gateway.py"),"(?m)^VERSION = '([\d.]+)'").Groups[1].Value
Assert ($version -and [IO.File]::ReadAllText("$PSScriptRoot\src\Connections.ps1").Contains("`$bundledGatewayVersion='$version'")) 'bundled gateway version matches'
'Setup tests passed.'
