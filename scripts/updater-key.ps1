# Makes the key that signs DualNet updates, once:   scripts\updater-key.ps1
#
# The private half goes to ~\.dualnet\updater.key, outside the repository. Keep a copy in your password
# manager. Anyone who has it can sign updates, and without it every PC needs one update by hand.
# The public half goes to updates.json, and Build.ps1 puts it in the app.
# Run again, it only writes the public half of the existing key.
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'release-lib.ps1')
if(!(Test-Path -LiteralPath $KeyFile)){
 if((Get-UpdateSettings).publicKey){throw "updates.json already has a public key, but its private half isn't at $KeyFile. Restore your backup."}
 $null=New-Item -ItemType Directory -Force (Split-Path -Parent $KeyFile)
 $rsa=New-Object Security.Cryptography.RSACng 3072
 Write-Text $KeyFile $rsa.ToXmlString($true);$rsa.Dispose()
 Write-Host "Made $KeyFile. Back it up now."
}
$rsa=Open-UpdaterKey
$public=[Convert]::ToBase64String($rsa.ExportParameters($false).Modulus);$rsa.Dispose()
$file=Join-Path $Repo 'updates.json'
Write-Text $file ([regex]'("publicKey":\s*")[^"]*').Replace([IO.File]::ReadAllText($file),"`${1}$public",1)
Write-Host 'updates.json has the public key.'
