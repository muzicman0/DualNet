# A whole DualNet release, after scripts\bump-version.ps1:   scripts\release.ps1
#
# Checks that everything is committed and pushed, runs the tests, builds and signs Setup.exe, and
# publishes it. Installed copies are offered it within about two hours.
#
# Windows shows who published the installer if it's signed with Azure Artifact Signing. That needs az login
# and three lines in ~\.dualnet\release.env (names may have any prefix, so another app's file can be copied):
#   DUALNET_SIGN_ENDPOINT=   DUALNET_SIGN_ACCOUNT=   DUALNET_SIGN_PROFILE=
# It uses two signatures. -Unsigned releases without it, and Windows then says "Unknown publisher".
param([switch]$Unsigned,[string]$ShareFolder='W:\devSCW\DualNet Updates')
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'release-lib.ps1')
$version=Get-ReleaseVersion;$settings=Get-UpdateSettings

function Get-SigningOptions{
 $file=Join-Path $HOME '.dualnet\release.env';$set=@{}
 if(Test-Path -LiteralPath $file){foreach($line in [IO.File]::ReadAllLines($file)){if($line -match '^\s*\w*SIGN_(ENDPOINT|ACCOUNT|PROFILE)\s*=\s*(.+?)\s*$'){$set[$Matches[1]]=$Matches[2].Trim('"',"'")}}}
 if($set.Count -ne 3){throw "Azure signing isn't set up in $file. See the top of this script, or use -Unsigned."}
 $tool=Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue | Where-Object {$_.Directory.Parent.Name -match '^\d+(\.\d+)+$' -and [version]$_.Directory.Parent.Name -ge [version]'10.0.22621.0'} | Sort-Object {[version]$_.Directory.Parent.Name} | Select-Object -Last 1
 if(!$tool){throw 'The Windows SDK signing tools (10.0.22621 or later) are not installed.'}
 $clientVersion='1.0.128';$folder=Join-Path $env:LOCALAPPDATA "DualNet-build\signing\$clientVersion";$dlib=Join-Path $folder 'bin\x64\Azure.CodeSigning.Dlib.dll'
 if(!(Test-Path -LiteralPath $dlib)){
  $null=New-Item -ItemType Directory -Force $folder;$zip=Join-Path $folder 'client.zip'
  (New-Object Net.WebClient).DownloadFile("https://api.nuget.org/v3-flatcontainer/microsoft.artifactsigning.client/$clientVersion/microsoft.artifactsigning.client.$clientVersion.nupkg",$zip)
  Expand-Archive -LiteralPath $zip -DestinationPath $folder -Force;Remove-Item -LiteralPath $zip
 }
 $who=Get-AuthenticodeSignature -LiteralPath $dlib
 if($who.Status -ne 'Valid' -or $who.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation'){throw "Microsoft didn't sign $dlib, so it wasn't used. Delete that folder to fetch it again."}
 $metadata=Join-Path $folder 'metadata.json'
 Write-Text $metadata (@{Endpoint=$set.ENDPOINT;CodeSigningAccountName=$set.ACCOUNT;CertificateProfileName=$set.PROFILE;ExcludeCredentials=@('ManagedIdentityCredential','WorkloadIdentityCredential','SharedTokenCacheCredential','VisualStudioCredential','VisualStudioCodeCredential','AzurePowerShellCredential','AzureDeveloperCliCredential','InteractiveBrowserCredential')} | ConvertTo-Json)
 @('-SignTool',$tool.FullName,'-SigningDlib',$dlib,'-SigningMetadata',$metadata)
}

Push-Location $Repo
try{
 if(git status --porcelain){throw 'There are uncommitted changes. Commit and push them first.'}
 $branch="$(git rev-parse --abbrev-ref HEAD)".Trim();git fetch --quiet origin $branch;if($LASTEXITCODE){throw 'GitHub could not be reached.'}
 if([int](git rev-list --count "origin/$branch..HEAD")){throw 'Some commits are not pushed yet. Push them first.'}
 if(!(Get-ReleaseNotes $version)){throw "CHANGELOG.md has no section for $version. Run scripts\bump-version.ps1."}
 if(!(Test-Path -LiteralPath $ShareFolder -PathType Container)){throw "The share folder isn't there: $ShareFolder"}
 $served=Get-Served $settings.feed
 if($served){$live=([Text.Encoding]::UTF8.GetString($served) | ConvertFrom-Json).version;if([version]$live -ge [version]$version){throw "The share already offers $live. Run scripts\bump-version.ps1 first."}}
 (Open-UpdaterKey).Dispose()
 $signing=@();if(!$Unsigned){$signing=Get-SigningOptions}
 Write-Host "Releasing DualNet $version";Write-Host (Get-ReleaseNotes $version)

 # A module path from PowerShell 7 would hide the Windows modules from Windows PowerShell.
 $modules=$env:PSModulePath;$env:PSModulePath=[Environment]::GetEnvironmentVariable('PSModulePath','Machine')
 try{
  $shell="$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
  Write-Host 'Building...'
  & $shell -NoProfile -ExecutionPolicy RemoteSigned -File .\Build.ps1 @signing;if($LASTEXITCODE){throw 'The build failed.'}
  Write-Host 'Testing...'
  $logs=Join-Path ([IO.Path]::GetTempPath()) "dualnet-tests-$([guid]::NewGuid().ToString('N'))";$null=New-Item -ItemType Directory $logs
  $runs=foreach($t in 'SetupTests.ps1','ConnectionTests.ps1','UpdateTests.ps1','GatewayTests.py','TailnetTests.py','MacTests.py'){
   $exe=$shell;$with="-NoProfile -ExecutionPolicy RemoteSigned -File .\$t";if($t -like '*.py'){$exe='python';$with=$t}
   $p=Start-Process $exe $with -PassThru -NoNewWindow -RedirectStandardOutput "$logs\$t.txt" -RedirectStandardError "$logs\$t.err"
   $null=$p.Handle   # Otherwise Windows PowerShell loses the exit code.
   @{Name=$t;Process=$p}
  }
  foreach($r in $runs){$r.Process.WaitForExit()}
  $bad=@($runs | Where-Object {$_.Process.ExitCode} | ForEach-Object {$_.Name})
  if($bad){throw "These tests failed: $($bad -join ', '). Output: $logs"}
  Remove-Item -LiteralPath $logs -Recurse
 }finally{$env:PSModulePath=$modules}
 & (Join-Path $PSScriptRoot 'publish-release.ps1') -ShareFolder $ShareFolder
}finally{Pop-Location}
