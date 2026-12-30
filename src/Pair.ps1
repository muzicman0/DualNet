param([string[]]$cfg,[string]$stage,[switch]$Remove)
$ErrorActionPreference='Stop'
$bin="$env:windir\System32\OpenSSH"
$dest="dualnet@$($cfg[2])"
$dir=Join-Path $env:LOCALAPPDATA 'DualNet\Key'
$key=Join-Path $dir 'DualNet-Policy-v1'
$flag=Join-Path $dir 'paired'
$opts=@('-o','StrictHostKeyChecking=yes','-o','ConnectTimeout=8')
Set-Location $stage
if($Remove){
    & "$bin\ssh.exe" @opts -t $dest 'bash ~/pair-gateway.sh remove'
    if($LASTEXITCODE){throw 'Revocation failed.'}
    if(Test-Path $flag){Remove-Item -LiteralPath $flag}
    'Key revoked. Local key retained for re-pairing.'
    exit
}
Write-Host 'One-time setup for DualNet. This creates a dedicated local SSH key.'
Write-Host 'Debian will allow inventory, connection control and reviewed policy updates with no sudo password.'
Write-Host 'Only the public key and setup scripts are copied to the gateway.'
if((Read-Host 'Type PAIR to continue') -cne 'PAIR'){exit}
$null=New-Item -Type Directory -Path $dir -Force
if((Get-Item $dir).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Unexpected key directory'}
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User
$acl=New-Object Security.AccessControl.DirectorySecurity
$acl.SetOwner($sid)
$acl.SetAccessRuleProtection($true,$false)
$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
Set-Acl -LiteralPath $dir -AclObject $acl
if(!(Test-Path $key)){
    $process=Start-Process "$bin\ssh-keygen.exe" -ArgumentList ('-q -t ed25519 -N "" -C DualNet-Policy-v1 -f "'+$key+'"') -Wait -PassThru -NoNewWindow
    if($process.ExitCode){throw 'Key creation failed'}
}
if(!(Test-Path "$key.pub")){throw 'Public key missing'}
Write-Host '1. Upload the public key and helper files (Debian login).'
& "$bin\scp.exe" @opts .\pair-gateway.sh .\dualnet-policy.py "$key.pub" "${dest}:./"
if($LASTEXITCODE){throw 'Upload failed'}
Write-Host '2. Install the restricted helper (Debian login, then sudo).'
& "$bin\ssh.exe" @opts -t $dest 'bash ~/pair-gateway.sh'
if($LASTEXITCODE){throw 'Setup failed'}
$opts+=@('-F','none','-o','BatchMode=yes','-o','IdentitiesOnly=yes','-i',$key)
$json=& "$bin\ssh.exe" @opts $dest inventory
if($LASTEXITCODE){throw 'Key verification failed'}
$ts=($json -join "`n") | ConvertFrom-Json
if($cfg[3] -notin $ts.Self.TailscaleIPs){throw 'Unexpected gateway'}
'paired' | Set-Content $flag
Write-Host 'Paired. Refresh devices in DualNet. No existing routes were changed.' -ForegroundColor Green
