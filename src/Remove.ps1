# Removes the gateway and everything DualNet added to Windows, except the app and the user's own files.
# Setup.exe runs this elevated. It checks everything first, so a refusal leaves the gateway as it was.
# Errors are one sentence on standard output and exit code 1.
param([ValidateSet('All','Library')][string]$Mode='All')
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$pf=$env:ProgramFiles
$root="$pf\DualNetGateway"

function TaskOf([string]$kind){
 Get-ScheduledTask | Where-Object {$_.TaskName -eq "DualNet-$kind-v1" -and $_.TaskPath -eq '\'}
}
function Direct([string]$path){
 if((Test-Path -LiteralPath $path) -and (Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw "$path is redirected somewhere else."}
}
function Plan {
 # Only objects that setup recorded or marked are removed.
 $p=@{VM=$null;Switch=$null;Cloud=$false;Parts=@()}
 Direct $root
 $s=if(Test-Path "$root\setup.json"){Get-Content "$root\setup.json" -Raw | ConvertFrom-Json}
 if($s -and $s.Kind -ne 'cloud'){throw 'This gateway was set up by hand, so it has to be removed by hand.'}
 $p.Cloud=[bool]$s
 $p.Parts=@(foreach($k in 'AtHome','Networks','Subnets','Devices','Home'){
  $d="$pf\DualNet$k";Direct $d
  $t=TaskOf $k
  if(!(Test-Path $d) -and !$t){continue}
  if(!$s){throw 'This gateway was set up by hand, so it has to be removed by hand.'}
  if((Test-Path $d) -and !(Test-Path "$d\managed-by-setup")){throw "$d was not created by DualNet."}
  if($t -and $t.Actions.Arguments -notlike "*`"$d\*"){throw "Another program uses the task name DualNet-$k-v1."}
  $k
 })
 if(!$s -or !($s.VM -or $s.Switch)){return $p}
 if(!(Get-Command Get-VM -ErrorAction SilentlyContinue) -or (Get-Service vmms -ErrorAction SilentlyContinue).Status -ne 'Running'){throw 'Hyper-V is not running, so the gateway VM cannot be removed. Turn Hyper-V on and try again.'}
 $all=@(Get-VM)
 $p.VM=$all | Where-Object {$s.VM -and $_.Id.ToString() -eq $s.VM}
 $p.Switch=Get-VMSwitch | Where-Object {$s.Switch -and $_.Id.ToString() -eq $s.Switch}
 foreach($vm in $all){
  if($s.VM -and $vm.Id.ToString() -eq $s.VM){continue}
  if(@($vm.HardDrives | Where-Object {$_.Path -like "$root\*"}).Count -or ($p.Switch -and @($vm.NetworkAdapters | Where-Object {"$($_.SwitchId)" -eq $s.Switch}).Count)){throw "The VM named $($vm.Name) uses the gateway's disk or network. Change or remove it in Hyper-V Manager first."}
 }
 $p
}
function RemoveFolder([string]$dir,[string]$last){
 # The file that identifies the folder goes last, so an interrupted removal can be tried again.
 if(!(Test-Path $dir)){return}
 for($i=0;;$i++){
  try{
   Get-ChildItem -LiteralPath $dir -Force | Where-Object Name -ne $last | Remove-Item -Recurse -Force
   Remove-Item -LiteralPath $dir -Recurse -Force
   return
  }catch{
   # Windows can hold a file for a moment after its task or VM has stopped.
   if($i -ge 20){throw "$dir could not be deleted. Close anything that uses it and try again."}
   Start-Sleep -Milliseconds 500
  }
 }
}
function RemoveAll {
 $p=Plan
 foreach($k in $p.Parts){
  $t=TaskOf $k
  if($t){Stop-ScheduledTask -InputObject $t;Unregister-ScheduledTask -InputObject $t -Confirm:$false}
 }
 if($p.Parts -contains 'AtHome'){
  # Routes through the gateway go with its switch. The ones through the home router don't.
  Start-Sleep -Milliseconds 800
  Get-NetRoute -AddressFamily IPv4 -PolicyStore ActiveStore | Where-Object {$_.RouteMetric -eq 77 -and $_.NextHop -ne '0.0.0.0' -and $_.ValidLifetime.TotalSeconds -le 305} | Remove-NetRoute -Confirm:$false
 }
 if(Get-Command Get-DnsClientNrptRule -ErrorAction SilentlyContinue){
  Get-DnsClientNrptRule | Where-Object Comment -eq 'DualNet device names' | ForEach-Object {Remove-DnsClientNrptRule -Name $_.Name -Force}
 }
 if($p.VM){
  if($p.VM.State -notin 'Off','Saved'){Stop-VM -VM $p.VM -TurnOff -Force}
  Remove-VM -VM $p.VM -Force
 }
 if($p.Switch){Remove-VMSwitch -VMSwitch $p.Switch -Force}
 foreach($k in $p.Parts){RemoveFolder "$pf\DualNet$k" 'managed-by-setup'}
 if($p.Cloud){RemoveFolder $root 'setup.json'}
 elseif(Test-Path $root){
  # Left by a setup that never got as far as creating a gateway.
  if(Test-Path "$root\progress.txt"){Remove-Item -LiteralPath "$root\progress.txt" -Force}
  if(!(Get-ChildItem -LiteralPath $root -Force)){Remove-Item -LiteralPath $root}
 }
}
if($Mode -eq 'Library'){return}
try{RemoveAll}catch{"$($_.Exception.Message)" -replace '\s*[\r\n]+\s*',' ';exit 1}
