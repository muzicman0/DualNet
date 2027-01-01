param([string]$SignTool,[string]$SigningDlib,[string]$SigningMetadata)
$ErrorActionPreference='Stop'
Set-Location $PSScriptRoot
$cc="$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if(!(Test-Path $cc)){throw 'Requires 64-bit Windows .NET Framework compiler'}
if(($SigningDlib -or $SigningMetadata -or $SignTool) -and !($SignTool -and $SigningDlib -and $SigningMetadata)){throw 'Supply all three signing options or omit them all.'}
function Sign-ReleaseFile($file){
 if(!$SignTool){return}
 & $SignTool sign /v /fd SHA256 /tr http://timestamp.acs.microsoft.com /td SHA256 /dlib $SigningDlib /dmdf $SigningMetadata $file
 if($LASTEXITCODE){throw "Signing failed $file"}
 & $SignTool verify /pa /all /tw $file
 if($LASTEXITCODE){throw "Signature check failed $file"}
}
$null=New-Item -ItemType Directory -Force -Path payload
# version.txt is the only place for the version, and updates.json for where the app looks for a newer one.
$version=(Get-Content version.txt -Raw).Trim()
if($version -notmatch '^\d+\.\d+\.\d+$'){throw 'version.txt needs a version such as 0.8.0'}
$updates=Get-Content updates.json -Raw | ConvertFrom-Json
if($updates.feed -and ($updates.feed -notmatch '^https://[^\s"\\]+/latest\.json$' -or $updates.publicKey -notmatch '^[A-Za-z0-9+/]{512}$')){throw 'updates.json needs an https address that ends in /latest.json, and the public key from scripts\updater-key.ps1'}
Set-Content payload\Version.cs -Encoding ascii -Value "[assembly:System.Reflection.AssemblyVersion(`"$version.0`")]","static class ReleaseInfo {internal const string Feed=`"$($updates.feed)`",Key=`"$($updates.publicKey)`";}"
$files=@('DualNet.exe','Assistant.ps1','Connections.ps1','Transit.ps1','Devices.ps1','Pair.ps1','gateway.tpl','home.tpl','bootstrap.tpl','roam.tpl','peers.tpl','devices.tpl','pair.tpl','dualnet-policy.py','Guide.txt','lans.py','Subnets.ps1','AtHome.ps1','Gateway.ps1','Networks.ps1','gateway.py','Remove.ps1')
$sources='Desktop','Devices','Subnets','Connections','Added','Model','Theme','Wizard','Start','Script','Paths','Profile','Networks','Place','Updater','Updates' | ForEach-Object {"src\$_.cs"}
$sources+='payload\Version.cs'
$views='Theme','Shell','Dialog','Wizard','Start' | ForEach-Object {"/resource:src\ui\$_.xaml,ui.$_.xaml"}
$wpf=Join-Path (Split-Path $cc) WPF
$libs='PresentationFramework','PresentationCore','WindowsBase' | ForEach-Object {"/r:$wpf\$_.dll"}
& $cc /nologo /optimize+ /codepage:65001 /platform:x64 /target:winexe /win32manifest:src\App.manifest /win32icon:src\DualNet.ico /resource:src\DualNet.ico,DualNet.ico /out:payload\DualNet.exe /r:System.Xaml.dll $libs $views $sources
if($LASTEXITCODE){throw 'Application build failed'}
Sign-ReleaseFile 'payload\DualNet.exe'
$resources=@()
foreach($f in $files){
 if($f -ne 'DualNet.exe'){Copy-Item "src\$f" payload -Force}
 if($f.EndsWith('.ps1')){$null=[scriptblock]::Create((Get-Content "payload\$f" -Raw))}
 $resources+="/resource:payload\$f,dn.$f"
}
& $cc /nologo /optimize+ /platform:x64 /target:winexe /r:Microsoft.CSharp.dll /win32manifest:src\Desktop.manifest /win32icon:src\DualNet.ico /out:Setup.exe src\Setup.cs payload\Version.cs @resources
if($LASTEXITCODE){throw 'Installer build failed'}
Sign-ReleaseFile 'Setup.exe'
$p=Start-Process .\Setup.exe -ArgumentList '/verify' -PassThru -Wait
if($p.ExitCode){throw 'Installer extraction test failed'}
(Get-FileHash .\Setup.exe).Hash+'  Setup.exe' | Set-Content SHA256.txt -Encoding ascii
Get-Item Setup.exe | Select-Object Name,Length


