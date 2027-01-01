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
 function Ask($request){
  $null=$sent.Add(($request | ConvertTo-Json -Compress -Depth 6))
  '{"ok":true,"tailnets":[{"id":"t1","main":"10.1.0.0/16","subnets":["10.1.0.0/16"],"peers":[]},{"id":"t2","main":null,"subnets":["10.9.0.0/16"],"peers":[{"id":"n1","ip":"100.80.1.2","tcp":[22],"udp":[]}]}]}' | ConvertFrom-Json
 }
 function Elevated([string]$file,[string]$arguments){$null=$asked.Add("$file $arguments")}
 $Subnet='10.1.0.0/16';$Extra='10.2.0.0/24,10.3.0.0/24';$AtHome=$true
 Choose
 $policy=($sent[-1] | ConvertFrom-Json)
 Assert ($policy.op -eq 'policy' -and ($policy.networks.t1.subnets -join ' ') -eq '10.1.0.0/16 10.2.0.0/24 10.3.0.0/24') 'several subnets approved'
 Assert ($sent[-1].Contains('"tcp":[22]') -and $sent[-1].Contains('"udp":[]') -and $sent[-1].Contains('"subnets":["10.9.0.0/16"]')) 'other network unchanged'
 Assert (((Get-Content "$user\subnets.next") -join ' ') -eq '10.2.0.0/24 10.3.0.0/24' -and (Test-Path "$user\Key\paired")) 'extra subnets saved'
 Assert ($asked.Count -eq 1 -and $asked[0] -eq 'Gateway.ps1 Connect -Extra yes -AtHome') 'one Windows approval'
 $Extra='';$sent.Clear();Choose
 Assert ($sent[-1].Contains('"subnets":["10.1.0.0/16"]') -and !(Get-Content "$user\subnets.next")) 'single subnet stays a list'

 # The elevated part reports progress and passes on the first line of a failure.
 $steps=New-Object Collections.ArrayList
 function Step([int]$percent,[string]$text){$null=$steps.Add($percent)}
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

$version=[regex]::Match([IO.File]::ReadAllText("$PSScriptRoot\src\gateway.py"),"(?m)^VERSION = '([\d.]+)'").Groups[1].Value
Assert ($version -and [IO.File]::ReadAllText("$PSScriptRoot\src\Connections.ps1").Contains("`$bundledGatewayVersion='$version'")) 'bundled gateway version matches'
'Setup tests passed.'
