# Shared by the other release scripts, which dot-source it. Works in Windows PowerShell 5.1 and PowerShell 7.
$script:Repo=Split-Path -Parent $PSScriptRoot
$script:KeyFile=if($env:DUALNET_UPDATER_KEY){$env:DUALNET_UPDATER_KEY}else{Join-Path $HOME '.dualnet\updater.key'}
$script:Dash=[string][char]0x2014   # Typed here, Windows PowerShell would misread it.
function Write-Text([string]$path,[string]$text){[IO.File]::WriteAllText($path,$text,(New-Object Text.UTF8Encoding($false)))}
function Get-ReleaseVersion{[IO.File]::ReadAllText((Join-Path $Repo 'version.txt')).Trim()}
function Get-UpdateSettings{[IO.File]::ReadAllText((Join-Path $Repo 'updates.json')) | ConvertFrom-Json}

# The text under "## <heading>", up to the next section. $null if there's no such section.
function Get-Section([string]$text,[string]$heading){
 $m=[regex]::Match($text,'(?ms)^## '+[regex]::Escape($heading)+'(?: '+$Dash+'[^\r\n]*)?\r?\n(.*?)(?=^## |\z)')
 if($m.Success){($m.Groups[1].Value -replace "`r`n","`n").Trim()}else{$null}
}
function Get-ReleaseNotes([string]$version){
 $body=Get-Section ([IO.File]::ReadAllText((Join-Path $Repo 'CHANGELOG.md'))) $version
 if($body){$body=($body -replace '\*\*|`','') -replace '(?m)^- ',"$([char]0x2022) "}
 $body
}
# Gives the changes under Unreleased to $version, and starts a new Unreleased.
function Step-Changelog([string]$text,[string]$version){
 if(!(Get-Section $text 'Unreleased')){throw "Write what changed under 'Unreleased' in CHANGELOG.md first. The app shows it with the update."}
 if($null -ne (Get-Section $text $version)){throw "CHANGELOG.md already has a section for $version."}
 $v=[version]$version;$next="$($v.Major).$($v.Minor).$($v.Build+1)"
 $date=(Get-Date).ToString('MMMM d, yyyy',[Globalization.CultureInfo]::InvariantCulture)
 $nl=if($text.Contains("`r`n")){"`r`n"}else{"`n"}
 ([regex]'(?m)^## Unreleased[^\r\n]*').Replace($text,"## Unreleased $Dash $next$nl$nl## $version $Dash $date",1)
}

# Updater.cs checks the same text.
function Get-SignedBytes([string]$version,[long]$size,[string]$hash,[string]$notes){
 [Text.Encoding]::UTF8.GetBytes("DualNet update v1`n$version`n$size`n$hash`n$($notes -replace "`r`n","`n")")
}
function Open-UpdaterKey([string]$file=$KeyFile){
 if(!(Test-Path -LiteralPath $file)){throw "The updater key isn't at $file. Restore your backup. A new key would mean that every PC needs one update by hand."}
 $rsa=New-Object Security.Cryptography.RSACng
 $rsa.FromXmlString([IO.File]::ReadAllText($file).Trim());$rsa
}
# The manifest for an installer, signed. Returns its JSON.
function New-Manifest([string]$installer,[string]$version,[string]$notes,[string]$url,$rsa){
 $hash=Get-BytesHash ([IO.File]::ReadAllBytes($installer));$size=(Get-Item -LiteralPath $installer).Length
 $notes=$notes -replace "`r`n","`n"
 $signature=$rsa.SignData((Get-SignedBytes $version $size $hash $notes),[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
 [ordered]@{version=$version;notes=$notes;pub_date=(Get-Date).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");url=$url;size=$size;sha256=$hash;signature=[Convert]::ToBase64String($signature)} | ConvertTo-Json
}
# What the public sees at an address, as bytes. $null if it isn't there.
function Get-Served([string]$url){
 $web=New-Object Net.WebClient
 try{$web.Headers['Cache-Control']='no-cache';,$web.DownloadData($url)}
 catch{$e=$_.Exception;while($e -and !($e -is [Net.WebException])){$e=$e.InnerException};if($e.Response -and [int]$e.Response.StatusCode -eq 404){$null}else{throw}}
 finally{$web.Dispose()}
}
function Get-BytesHash([byte[]]$bytes){$h=[Security.Cryptography.SHA256]::Create();try{[BitConverter]::ToString($h.ComputeHash($bytes)).Replace('-','').ToLowerInvariant()}finally{$h.Dispose()}}
