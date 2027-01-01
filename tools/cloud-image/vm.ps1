param([string]$W)
$ErrorActionPreference='Stop'
Import-Module Hyper-V
if(Get-VM | ? Name -eq 'DualNet-Proof'){throw 'exists'}
if(!(Get-VMSwitch | ? Name -eq 'DualNet-Proof-Transit')){$null=New-VMSwitch -Name 'DualNet-Proof-Transit' -SwitchType Internal}
$vm=New-VM -Name 'DualNet-Proof' -Generation 2 -MemoryStartupBytes 1GB -VHDPath "$W\disk.vhdx" -SwitchName 'Default Switch' -Path "$W\vm"
Set-VM -VM $vm -AutomaticStartAction Nothing -AutomaticCheckpointsEnabled $false -CheckpointType Disabled -StaticMemory -ProcessorCount 1
Get-VMNetworkAdapter -VM $vm | Set-VMNetworkAdapter -StaticMacAddress 00155D770001
Add-VMNetworkAdapter -VM $vm -Name Transit -SwitchName 'DualNet-Proof-Transit' -StaticMacAddress 00155D770002
Add-VMDvdDrive -VM $vm -Path "$W\seed.iso"
Set-VMFirmware -VM $vm -EnableSecureBoot On -SecureBootTemplate MicrosoftUEFICertificateAuthority -FirstBootDevice (Get-VMHardDiskDrive -VM $vm)
Set-VMComPort -VM $vm -Number 1 -Path '\\.\pipe\dualnet-proof'
'VM created'
