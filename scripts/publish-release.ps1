# Puts Setup.exe on the update share and offers it. scripts\release.ps1 runs this last.
#
# The installer goes first. latest.json, which running copies read, goes last, so that nothing is
# offered before all of it is served.
param([string]$ShareFolder='W:\devSCW\DualNet Updates',[string]$Installer,[string]$Feed,[int]$Wait=600)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'release-lib.ps1')
$version=Get-ReleaseVersion;$settings=Get-UpdateSettings
if(!$Feed){$Feed=$settings.feed};if(!$Installer){$Installer=Join-Path $Repo 'Setup.exe'}
if($Feed -notmatch '/latest\.json$'){throw 'updates.json has no update address.'}
if(!(Test-Path -LiteralPath $ShareFolder -PathType Container)){throw "The share folder isn't there: $ShareFolder"}
$built=(Get-Item -LiteralPath $Installer).VersionInfo.FileVersion
if($built -ne "$version.0"){throw "$Installer is version $built, not $version. Build it again."}
$notes=Get-ReleaseNotes $version;if(!$notes){throw "CHANGELOG.md has no section for $version."}
$served=Get-Served $Feed
if($served){$live=([Text.Encoding]::UTF8.GetString($served) | ConvertFrom-Json).version;if([version]$live -gt [version]$version){throw "The share already offers $live."}}
$rsa=Open-UpdaterKey
if(!$env:DUALNET_UPDATER_KEY -and [Convert]::ToBase64String($rsa.ExportParameters($false).Modulus) -ne $settings.publicKey){throw "The key doesn't match updates.json, so no PC would accept this update."}

# Copies a file to the share, then waits until the server returns the same bytes.
function Publish([string]$from,[string]$name){
 $want=Get-BytesHash ([IO.File]::ReadAllBytes($from));$url=($Feed -replace 'latest\.json$','')+$name
 Write-Host "Copying $name";Copy-Item -LiteralPath $from -Destination (Join-Path $ShareFolder $name) -Force
 $until=(Get-Date).AddSeconds($Wait)
 while($true){
  $got=try{Get-Served $url}catch{$null}
  if($got -and (Get-BytesHash $got) -eq $want){break}
  if((Get-Date) -gt $until){throw "$name isn't served correctly yet: $url"}
  Start-Sleep -Seconds 3
 }
 $url
}
$url=Publish $Installer "DualNet_${version}_x64-setup.exe"
$manifest=Join-Path ([IO.Path]::GetTempPath()) "dualnet-$([guid]::NewGuid().ToString('N')).json"
try{Write-Text $manifest (New-Manifest $Installer $version $notes $url $rsa);$null=Publish $manifest 'latest.json'}
finally{$rsa.Dispose();Remove-Item -LiteralPath $manifest -ErrorAction Ignore}
Write-Host "DualNet $version is live: $Feed" -ForegroundColor Green
