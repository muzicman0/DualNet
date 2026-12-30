param([ValidateSet('Preview','Menu','Test')][string]$Mode='Preview')
$ErrorActionPreference='Stop'
$name='DualNet-Gateway'
$net='DualNet-Transit'
$root=Join-Path $env:ProgramFiles 'DualNetGateway'
$state=Join-Path $root 'setup.json'
$disk=Join-Path $root 'gateway.vhdx'
function Get-Media($lines){
    $list=@(foreach($line in $lines){
        if($line -match '^([a-fA-F0-9]{128})\s+\*?(debian-\d+(?:\.\d+)+-amd64-netinst\.iso)$'){
            [pscustomobject]@{Hash=$Matches[1];File=$Matches[2]}
        }
    })
    if($list.Count -ne 1){throw 'Expected exactly one Debian amd64 netinst checksum'}
    $list[0]
}
function Assert-Free($prefixes){
    if(!$prefixes){throw 'Missing routes'}
    foreach($p in $prefixes){
        $ip,$bits=$p.Split('/')
        if($bits -eq '0'){continue}
        $bytes=[ipaddress]::Parse($ip).GetAddressBytes()
        [array]::Reverse($bytes)
        $size=[math]::Pow(2,32-[math]::Min(30,[int]$bits))
        if([math]::Floor([bitconverter]::ToUInt32($bytes,0)/$size) -eq [math]::Floor(@LINKNUM@.0/$size)){throw "Transit overlaps $p"}
    }
}
@"
Create a stopped Generation 2 VM ($name), 1 CPU, 1 GB RAM for installation,
16 GB dynamic disk under $root, Debian stable amd64 netinst ISO
downloaded from Debian and checked against their HTTPS SHA512SUMS.
Use Default Switch for internet and a new internal switch $net
with @HOST@/30 on Windows. No home routes, forwarding or DNS changes.
Rollback removes only recorded VM and switch, retaining disk and ISO.
"@
if($Mode -eq 'Preview'){return}
if(!([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))){throw 'Run as administrator'}
Import-Module Hyper-V
if(Test-Path $state){
    $s=Get-Content $state -Raw | ConvertFrom-Json
    $s | Format-List
    if((Read-Host 'Type ROLLBACK to remove the stopped VM and switch, or Enter to exit') -cne 'ROLLBACK'){return}
    $v=Get-VM | Where-Object {$_.Name -eq $name -and $_.Id.ToString() -eq $s.VM}
    $w=Get-VMSwitch | Where-Object {$_.Name -eq $net -and $_.Id.ToString() -eq $s.Switch}
    if($v){
        if($v.State -ne 'Off'){throw 'Shut down the guest before rollback'}
        Remove-VM -VM $v -Force
    }
    if($w){
        if(Get-VM | Get-VMNetworkAdapter | Where-Object SwitchName -eq $net){throw 'Another VM is attached'}
        Remove-VMSwitch -VMSwitch $w -Force
    }
    Rename-Item $state ('rollback-'+[guid]::NewGuid()+'.json')
    'Rollback complete. Disk and media retained.'
    return
}
function Check-Host {
    if(Get-VM | Where-Object Name -eq $name){throw 'VM name already used'}
    if(Get-VMSwitch | Where-Object Name -eq $net){throw 'Switch name already used'}
    $null=Get-VMSwitch -Name 'Default Switch'
    if(Test-Path $disk){throw 'Existing disk preserved. Archive it before retrying.'}
    Assert-Free (Get-NetRoute -AddressFamily IPv4).DestinationPrefix
}
Check-Host
if((Read-Host 'Type CREATE to download Debian and create the stopped VM, or Enter to cancel') -cne 'CREATE'){return}
$base='https://cdimage.debian.org/debian-cd/current/amd64/iso-cd/'
$lines=& "$env:windir\System32\curl.exe" -L --proto-redir '=https' -fsS --max-time 45 ($base+'SHA512SUMS')
if($LASTEXITCODE){throw 'Checksum download failed'}
$m=Get-Media $lines
$null=New-Item -ItemType Directory -Path $root -Force
$iso=Join-Path $root $m.File
if(!(Test-Path $iso)){
    & "$env:windir\System32\curl.exe" -L --proto-redir '=https' -f --progress-bar --retry 2 -o "$iso.part" ($base+$m.File)
    if($LASTEXITCODE){throw 'ISO download failed'}
    if((Get-FileHash "$iso.part" -Algorithm SHA512).Hash -ne $m.Hash){throw 'ISO checksum mismatch'}
    Move-Item -LiteralPath "$iso.part" -Destination $iso
}
if((Get-FileHash $iso -Algorithm SHA512).Hash -ne $m.Hash){throw 'ISO checksum mismatch'}
Check-Host
$s=[ordered]@{VM='';Switch='';Media=$iso;Stage='Starting'}
function Save-Stage($label){
    $s.Stage=$label
    $s | ConvertTo-Json | Set-Content $state

}
Save-Stage 'Prepared'
$v=New-VM -Name $name -Generation 2 -MemoryStartupBytes 1GB -NewVHDPath $disk -NewVHDSizeBytes 16GB -SwitchName 'Default Switch'
$s.VM=$v.Id.ToString()
Save-Stage 'VM created'
Set-VM -VM $v -AutomaticStartAction Start -AutomaticStopAction ShutDown
$dvd=Add-VMDvdDrive -VM $v -Path $iso -Passthru
Set-VMFirmware -VM $v -EnableSecureBoot On -SecureBootTemplate MicrosoftUEFICertificateAuthority -FirstBootDevice $dvd
$w=New-VMSwitch -Name $net -SwitchType Internal
$s.Switch=$w.Id.ToString()
Save-Stage 'Transit created'
Add-VMNetworkAdapter -VM $v -SwitchName $net -Name Transit
$nic=$null
for($i=0;$i -lt 20 -and !$nic;$i++){
    Start-Sleep -Seconds 1
    $nic=Get-NetAdapter -Name "vEthernet ($net)" -ErrorAction SilentlyContinue
}
if(!$nic){throw 'Transit adapter did not appear'}
$null=New-NetIPAddress -InterfaceIndex $nic.ifIndex -IPAddress @HOST@ -PrefixLength 30
Save-Stage 'Ready for Debian installation'
'VM created and left off. Run this launcher again for rollback options.'

