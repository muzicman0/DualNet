param([ValidateSet('Refresh','Apply','Install','Sample')][string]$Mode='Refresh')
$ErrorActionPreference='Stop'
$dir=Join-Path $env:ProgramFiles DualNetDevices
$state=Join-Path $env:LOCALAPPDATA DualNet
$ssh="$env:windir\System32\OpenSSH\ssh.exe"
$profileData=Get-Content -LiteralPath "$state\desktop.ini"
$gw=$profileData[2]
if($gw -notmatch '^\d{1,3}(\.\d{1,3}){3}$' -or ([ipaddress]$gw).ToString() -ne $gw){throw 'Invalid gateway'}
$dest="dualnet@$gw" 
$task='DualNet-Devices-v1'
$opts=@('-o','StrictHostKeyChecking=yes','-o','ConnectTimeout=8')
$key=Join-Path $state 'Key\DualNet-Policy-v1'
$paired=Test-Path (Join-Path $state 'Key\paired')
if($paired){$opts+=@('-F','none','-o','BatchMode=yes','-o','IdentitiesOnly=yes','-i',$key)}
try{
 if($Mode -eq 'Install'){
    $lines=@(Get-Content -LiteralPath "$state\pending.tsv" | Where-Object {$_})
    foreach($line in $lines){
      if($line -notmatch '^[a-zA-Z0-9_-]{1,80}\t100\.\d+\.\d+\.\d+\t[-\d,]+\t[-\d,]+$'){throw 'Invalid configuration'}
    }
    $installed=Get-ScheduledTask | Where-Object {$_.TaskName -eq $task -and $_.TaskPath -eq '\'}
    if(!$installed -or $installed.Actions.Arguments -notlike "*$dir\DeviceRoutes.ps1*"){throw 'Finish gateway setup first'}
    [IO.File]::WriteAllLines("$dir\next.tsv",[string[]]$lines,[Text.Encoding]::ASCII)
    Move-Item "$dir\next.tsv" "$dir\approved.tsv" -Force
    if(!$installed -or $installed.State -ne 'Running'){Start-ScheduledTask -TaskName $task}
    exit 0
 }
 if($Mode -eq 'Apply'){
    if($paired){
        $lines=@(Get-Content -LiteralPath "$state\pending.tsv" | Where-Object {$_})
        @('DUALNET-V2') + $lines + @('END') | & $ssh @opts -T $dest policy
        if($LASTEXITCODE){throw 'Restricted update failed. Verify pairing and the selected peers.'}
        if(Test-Path "$dir\approved.tsv"){
            $old=@(Get-Content "$dir\approved.tsv" | Where-Object {$_} | ForEach-Object {($_ -split "`t")[1]} | Sort-Object)
            $new=@($lines | ForEach-Object {($_ -split "`t")[1]} | Sort-Object)
            if(($old -join ',') -eq ($new -join ',')){
                [IO.File]::WriteAllLines("$state\ports.tsv",[string[]]$lines,[Text.Encoding]::ASCII)
                exit 0
            }
        }
    }else{throw 'Pair the gateway before applying changes.'}
    $proc=Start-Process "$PSHOME\powershell.exe" -ArgumentList ('-NoProfile -ExecutionPolicy RemoteSigned -File "' + $PSCommandPath + '" Install') -Verb RunAs -Wait -PassThru
    if($proc.ExitCode){throw 'Gateway updated but Windows update failed. Retry Apply.'}
    Copy-Item "$state\pending.tsv" "$state\ports.tsv" -Force
    exit 0
 }
 if($Mode -eq 'Sample'){
    $state="$PSScriptRoot\..\..\work"
    $ts=Get-Content "$state\sample.json" -Raw | ConvertFrom-Json
 }else{
    $null=New-Item -ItemType Directory -Path $state -Force
    if(!$paired){throw "Pair the gateway in Network setup."}; $json=& $ssh @opts $dest inventory
    if($LASTEXITCODE){throw 'Could not get gateway inventory'}
    $ts=($json -join "`n") | ConvertFrom-Json
 }
 if($ts.BackendState -ne 'Running' -or ($profileData[3] -and $profileData[3] -notin $ts.Self.TailscaleIPs)){throw 'Unexpected gateway identity or disconnected tailnet'}
 $suffix=([string]$ts.CurrentTailnet.MagicDNSSuffix).TrimEnd('.')
 if(!$suffix){$suffix=([string]$ts.MagicDNSSuffix).TrimEnd('.')}
 if(!$suffix){$suffix=(([string]$ts.Self.DNSName).TrimEnd('.') -replace '^[^.]+\.','')}
 $aliases=New-Object 'System.Collections.Generic.List[string]'
 $rows=foreach($prop in $ts.Peer.PSObject.Properties){
    $p=$prop.Value
    if($p.ShareeNode){continue}
    $ip=$p.TailscaleIPs | Where-Object {$_ -match '^100\.\d+\.\d+\.\d+$'} | Select-Object -First 1
    if(!$ip -or $p.ID -notmatch '^[a-zA-Z0-9_-]{1,80}$'){continue}
    $dns=([string]$p.DNSName -replace '[\r\n\t]','').TrimEnd('.')
    $shared=([bool]$p.AltSharerUserID -or ($suffix -and $dns.Contains('.') -and !$dns.EndsWith('.'+$suffix,[StringComparison]::OrdinalIgnoreCase)))
    $aliases.Add((@($p.ID,$ip,$dns,$shared) -join "`t"))
    @($p.ID,$ip,($p.HostName -replace '[\r\n\t]',' '),$p.OS,$p.Online) -join "`t"
 }
 if(!$rows){throw 'No eligible peers'}
 [IO.File]::WriteAllLines("$state\aliases.tsv",$aliases.ToArray(),[Text.Encoding]::UTF8)
 [IO.File]::WriteAllLines("$state\inventory.tsv",[string[]]$rows,[Text.Encoding]::UTF8)
 exit 0
}catch{
 Write-Host $_.Exception.Message -ForegroundColor Yellow
 if(!$paired -and $Mode -ne 'Sample'){Read-Host 'Press Enter to return'}
 exit 1
}



