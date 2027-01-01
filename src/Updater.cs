using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

// Finds, checks and downloads new versions. scripts\publish-release.ps1 writes the other end.
// The signature covers the version, the installer's size and hash, and the notes. The address isn't
// covered, because whatever it serves has to match the hash.
static class Updater {
 internal class Release {
  internal Version Version;
  internal string Notes="",Hash="",Name="";
  internal Uri Address;
  internal long Size;
 }
 const int MaxManifest=256*1024,MaxInstaller=200*1024*1024;

 // Returns null when this version is current.
 internal static Release Check(string feed,string key,Version current){
  var address=Address(feed,null);
  byte[] bytes;
  using(var memory=new MemoryStream()){Fetch(address,memory,MaxManifest);bytes=memory.ToArray();}
  return Read(new UTF8Encoding(false,true).GetString(bytes),address,key,current);
 }
 internal static Release Read(string json,Uri feed,string key,Version current){
  Dictionary<string,object> m;
  try{m=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(json.TrimStart('\uFEFF'));}
  catch(Exception){throw new InvalidDataException("The update server's answer can't be read.");}
  Func<string,string> text=name=>{object v;return m!=null&&m.TryGetValue(name,out v)?Convert.ToString(v,System.Globalization.CultureInfo.InvariantCulture):"";};
  string version=text("version"),notes=text("notes").Replace("\r\n","\n"),hash=text("sha256"),size=text("size");
  if(!Regex.IsMatch(version,@"\A\d{1,5}\.\d{1,5}\.\d{1,5}\z")||!Regex.IsMatch(hash,@"\A[0-9a-f]{64}\z")||!Regex.IsMatch(size,@"\A[1-9]\d{0,8}\z"))
   throw new InvalidDataException("The update server's answer can't be read.");
  if(!Signed(version,size,hash,notes,text("signature"),key))throw new CryptographicException("The update isn't signed with DualNet's key, so it was ignored.");
  var found=new Version(version);
  if(found<=new Version(current.Major,current.Minor,Math.Max(0,current.Build)))return null;
  return new Release{Version=found,Notes=notes.Trim(),Hash=hash,Size=long.Parse(size),Name="DualNet-Setup-"+version+".exe",Address=Address(text("url"),feed)};
 }
 static bool Signed(string version,string size,string hash,string notes,string signature,string key){
  try{
   using(var rsa=new RSACng()){
    rsa.ImportParameters(new RSAParameters{Modulus=Convert.FromBase64String(key),Exponent=new byte[]{1,0,1}});
    return rsa.VerifyData(Encoding.UTF8.GetBytes("DualNet update v1\n"+version+"\n"+size+"\n"+hash+"\n"+notes),Convert.FromBase64String(signature),HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
   }
  }catch(FormatException){return false;}catch(CryptographicException){return false;}
 }
 // Downloads come from the server that the app was built for. Plain HTTP is only for tests on this PC.
 static Uri Address(string text,Uri feed){
  Uri u;
  if(!Uri.TryCreate(text,UriKind.Absolute,out u)||u.Scheme!="https"&&!(u.Scheme=="http"&&u.IsLoopback)||feed!=null&&u.Host!=feed.Host)
   throw new InvalidDataException("The update's address isn't allowed.");
  return u;
 }
 static void Fetch(Uri address,Stream target,long most){
  // An app built with plain csc otherwise offers only SSL 3 and TLS 1.0, which servers refuse.
  ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;
  var request=(HttpWebRequest)WebRequest.Create(address);
  request.Timeout=20000;request.ReadWriteTimeout=30000;request.AllowAutoRedirect=false;request.KeepAlive=false;
  request.CachePolicy=new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
  try{
   using(var response=(HttpWebResponse)request.GetResponse()){
    if(response.StatusCode!=HttpStatusCode.OK)throw new IOException("The update server answered "+(int)response.StatusCode+".");
    using(var source=response.GetResponseStream()){
     var buffer=new byte[65536];long total=0;int read;
     while((read=source.Read(buffer,0,buffer.Length))>0){
      total+=read;if(total>most)throw new InvalidDataException("The update server sent more than expected.");
      target.Write(buffer,0,read);
     }
    }
   }
  }catch(WebException e){
   var answer=e.Response as HttpWebResponse;
   throw new IOException(answer==null?"The update server can't be reached.":"The update server answered "+(int)answer.StatusCode+".",e);
  }
 }
 // Returns the checked installer, held open so that nothing can replace it before it starts.
 internal static FileStream Download(Release release,string folder){
  Clean(folder);Directory.CreateDirectory(folder);
  string path=Path.Combine(folder,release.Name);
  try{using(var file=new FileStream(path,FileMode.Create,FileAccess.Write,FileShare.None))Fetch(release.Address,file,Math.Min(release.Size,MaxInstaller));}
  catch{try{File.Delete(path);}catch(IOException){}throw;}
  var held=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
  try{
   string hash;using(var h=SHA256.Create())hash=BitConverter.ToString(h.ComputeHash(held)).Replace("-","").ToLowerInvariant();
   if(held.Length!=release.Size||hash!=release.Hash)throw new CryptographicException("The download doesn't match the signed update, so it wasn't installed.");
   return held;
  }catch{held.Dispose();try{File.Delete(path);}catch(IOException){}throw;}
 }
 // Setup can still be running from here just after an update. The next check tries again.
 internal static void Clean(string folder){
  if(!Directory.Exists(folder))return;
  foreach(var f in Directory.GetFiles(folder,"DualNet-Setup-*.exe"))try{File.Delete(f);}catch(IOException){}catch(UnauthorizedAccessException){}
 }
}
