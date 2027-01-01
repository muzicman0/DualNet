# Checks updates from both ends: the release scripts sign and publish, and the app's own code reads the result
# from a small web server on this PC. Uses a throwaway key and a temporary folder.
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'scripts\release-lib.ps1')
$dir=Join-Path ([IO.Path]::GetTempPath()) "DualNetUpdateTest-$([guid]::NewGuid().ToString('N'))"
$probe=@'
public static class UpdateProbe {
 static string Say(System.Exception e){return "refused: "+e.Message;}
 public static string Check(string feed,string key,string now){
  try{var r=Updater.Check(feed,key,new System.Version(now));return r==null?"current":r.Version+"|"+r.Notes;}catch(System.Exception e){return Say(e);}
 }
 public static string Download(string feed,string key,string folder){
  try{
   using(var f=Updater.Download(Updater.Check(feed,key,new System.Version("0.0.1.0")),folder)){
    bool locked=false;try{System.IO.File.WriteAllText(f.Name,"x");}catch(System.IO.IOException){locked=true;}
    bool kept=false;try{System.IO.File.Move(f.Name,f.Name+".x");}catch(System.IO.IOException){kept=true;}
    return System.IO.Path.GetFileName(f.Name)+"|"+f.Length+"|"+locked+"|"+kept;
   }
  }catch(System.Exception e){return Say(e);}
 }
}
'@
Add-Type -TypeDefinition ([IO.File]::ReadAllText("$PSScriptRoot\src\Updater.cs")+$probe) -ReferencedAssemblies System.Core,System.Web.Extensions
$count=0
function Check([string]$name,$got,[string]$want){
 if("$got" -notlike $want){throw "${name}: '$got' instead of '$want'"}
 $script:count++
}
$server=$null
try{
 $null=New-Item -ItemType Directory $dir,"$dir\share","$dir\down"
 $rsa=New-Object Security.Cryptography.RSACng 3072;$other=New-Object Security.Cryptography.RSACng 3072
 $key=[Convert]::ToBase64String($rsa.ExportParameters($false).Modulus)
 $pick=New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback,0);$pick.Start();$port=$pick.LocalEndpoint.Port;$pick.Stop()
 $server=Start-Job -ArgumentList "$dir\share",$port {
  param($root,$port)
  $l=New-Object Net.HttpListener;$l.Prefixes.Add("http://localhost:$port/");$l.Start()
  while($true){
   $c=$l.GetContext();if($c.Request.Url.AbsolutePath -eq '/stop'){$c.Response.Close();$l.Stop();return};$f=Join-Path $root ([IO.Path]::GetFileName($c.Request.Url.AbsolutePath))
   try{if($c.Request.Url.AbsolutePath -eq '/moved/latest.json'){$c.Response.Redirect('/latest.json')}elseif(Test-Path -LiteralPath $f -PathType Leaf){$b=[IO.File]::ReadAllBytes($f);$c.Response.OutputStream.Write($b,0,$b.Length)}else{$c.Response.StatusCode=404}}catch{}
   $c.Response.Close()
  }
 }
 $site="http://localhost:$port";$feed="$site/latest.json"
 $until=(Get-Date).AddSeconds(30)
 while($true){try{$null=Get-Served $feed;break}catch{if((Get-Date) -gt $until){throw};Start-Sleep -Milliseconds 200}}
 [Net.ServicePointManager]::SecurityProtocol='Tls'   # What the app starts with.
 Check 'nothing published' ([UpdateProbe]::Check($feed,$key,'0.8.0.0')) 'refused: The update server answered 404.'

 Check 'TLS 1.2' ([Net.ServicePointManager]::SecurityProtocol) 'Tls12'
 $exe="$dir\share\setup.exe";[IO.File]::WriteAllBytes($exe,(New-Object byte[] 70000))
 $notes="$([char]0x2022) Faster`r`n$([char]0x2022) `"Quotes`" & <tags>"
 function Put([string]$json){Write-Text "$dir\share\latest.json" $json}
 $good=New-Manifest $exe '0.9.0' $notes "$site/setup.exe" $rsa
 Put $good
 Check 'newer' ([UpdateProbe]::Check($feed,$key,'0.8.0.0')) "0.9.0|$([char]0x2022) Faster`n$([char]0x2022) `"Quotes`" & <tags>"
 Check 'same' ([UpdateProbe]::Check($feed,$key,'0.9.0.0')) 'current'
 Check 'older' ([UpdateProbe]::Check($feed,$key,'0.10.0.0')) 'current'
 Check 'redirect' ([UpdateProbe]::Check("$site/moved/latest.json",$key,'0.8.0.0')) 'refused: The update server answered 302.'
 Check 'plain HTTP elsewhere' ([UpdateProbe]::Check('http://example.com/latest.json',$key,'0.8.0.0')) 'refused:*address*'
 $got=[UpdateProbe]::Download($feed,$key,"$dir\down");Check 'download, held' $got 'DualNet-Setup-0.9.0.exe|70000|True|True'

 $signed='refused: The update isn''t signed*'
 Put (New-Manifest $exe '0.9.0' $notes "$site/setup.exe" $other);Check 'other key' ([UpdateProbe]::Check($feed,$key,'0.8.0.0')) $signed
 foreach($edit in @(@('version','0.9.9'),@('notes','Other'),@('size',70001),@('sha256',('0'*64)),@('signature',''),@('signature','AAAA'))){
  $m=$good | ConvertFrom-Json;$m.($edit[0])=$edit[1];Put ($m | ConvertTo-Json)
  Check "changed $($edit[0])" ([UpdateProbe]::Check($feed,$key,'0.8.0.0')) $signed
 }
 foreach($edit in @(@('version','0.9'),@('version',"0.9.0`n"),@('sha256','x'),@('size',-1))){
  $m=$good | ConvertFrom-Json;$m.($edit[0])=$edit[1];Put ($m | ConvertTo-Json)
  Check "bad $($edit[0])" ([UpdateProbe]::Check($feed,$key,'0.8.0.0')) "refused:*can't be read."
 }
 $m=$good | ConvertFrom-Json;$m.url='https://example.com/setup.exe';Put ($m | ConvertTo-Json)
 Check 'other server' ([UpdateProbe]::Check($feed,$key,'0.8.0.0')) 'refused:*address*'
 foreach($bad in '','[]','null','<html>'){Put $bad;Check "answer '$bad'" ([UpdateProbe]::Check($feed,$key,'0.8.0.0')) "refused:*can't be read."}
 Put ('{"a":"'+('x'*300000)+'"}');Check 'huge answer' ([UpdateProbe]::Check($feed,$key,'0.8.0.0')) 'refused:*more than expected.'

 Put $good
 $b=New-Object byte[] 70000;$b[5]=1;[IO.File]::WriteAllBytes($exe,$b)
 Check 'changed installer' ([UpdateProbe]::Download($feed,$key,"$dir\down")) "refused: The download doesn't match*"
 [IO.File]::WriteAllBytes($exe,(New-Object byte[] 69999));Check 'short installer' ([UpdateProbe]::Download($feed,$key,"$dir\down")) "refused: The download doesn't match*"
 [IO.File]::WriteAllBytes($exe,(New-Object byte[] 70001));Check 'long installer' ([UpdateProbe]::Download($feed,$key,"$dir\down")) 'refused:*more than expected.'
 Check 'nothing left behind' @(Get-ChildItem "$dir\down").Count '0'

 # The whole publishing script, with this build.
 $version=Get-ReleaseVersion;$setup="$PSScriptRoot\Setup.exe"
 if((Test-Path $setup) -and (Get-Item $setup).VersionInfo.FileVersion -eq "$version.0"){
  Remove-Item "$dir\share\*";Write-Text "$dir\test.key" $rsa.ToXmlString($true);$before=$env:DUALNET_UPDATER_KEY
  try{
   $env:DUALNET_UPDATER_KEY="$dir\test.key"
   & "$PSScriptRoot\scripts\publish-release.ps1" -ShareFolder "$dir\share" -Feed $feed -Wait 20 6>$null
   Check 'published' ([UpdateProbe]::Check($feed,$key,'0.0.1.0')) "$version|*"
   Check 'published download' ([UpdateProbe]::Download($feed,$key,"$dir\down")) "DualNet-Setup-$version.exe|$((Get-Item $setup).Length)|True|True"
   Put (New-Manifest $setup '99.0.0' 'x' "$site/x" $rsa)
   $stopped='';try{& "$PSScriptRoot\scripts\publish-release.ps1" -ShareFolder "$dir\share" -Feed $feed -Wait 5 6>$null}catch{$stopped="$_"}
   Check 'never replaces a newer release' $stopped 'The share already offers 99.0.0.'
  }finally{$env:DUALNET_UPDATER_KEY=$before}
 }else{Write-Host 'Publishing was not tested, because Setup.exe is not built for this version.'}

 $log="# Changelog`n`n## Unreleased $Dash 1.0.1`n`n- One`n`n## 1.0.0 $Dash May 1, 2026`n`n- Zero`n"
 $next=Step-Changelog $log '1.0.1'
 Check 'changelog section' (Get-Section $next '1.0.1') '- One'
 Check 'changelog keeps the rest' (Get-Section $next '1.0.0') '- Zero'
 Check 'changelog starts again' (Get-Section $next 'Unreleased') ''
 Check 'changelog names the next' ($next -match "## Unreleased $Dash 1\.0\.2") 'True'
 $stopped='';try{$null=Step-Changelog $next '1.0.2'}catch{$stopped="$_"};Check 'empty changelog' $stopped 'Write what changed*'
 if(!(Get-ReleaseNotes $version)){throw "CHANGELOG.md has no section for $version"}
 Write-Host "$count update checks passed"
}finally{
 # Stop-Job would wait forever for the server's next request.
 if($server){try{$null=Get-Served "$site/stop"}catch{};$null=Wait-Job $server -Timeout 10;Remove-Job $server -Force}
 if(Test-Path $dir){Remove-Item -LiteralPath $dir -Recurse -Force}
}
