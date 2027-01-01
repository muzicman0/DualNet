using System;
using System.Net;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
[assembly: AssemblyTitle("DualNet")]
[assembly: AssemblyVersion("0.7.0.0")]
[assembly: AssemblyProduct("DualNet")]
// Selects current WPF behavior, including per-monitor scaling.
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]
class Profile {
 internal static string Home="",Network="",Gateway="172.29.239.2",Probe="",Self="",Exempt="";
 internal static int Bits;
 internal static string[] Work={},Targets={};
 static string Root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DualNet");
 static string file=Path.Combine(Root,"desktop.ini");
 static string PF=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
 static string script=Path.Combine(PF,@"DualNetHome\RouteManager.ps1");
 internal static bool Paired{get{return File.Exists(Path.Combine(Root,@"Key\paired"));}}
 // One-click setup made the gateway, rather than a person following the guide.
 internal static bool OneClick{get{try{return Regex.IsMatch(File.ReadAllText(Path.Combine(PF,@"DualNetGateway\setup.json")),"\"Kind\":\\s*\"cloud\"");}catch{return false;}}}
 internal static bool Ready{get{return Paired&&File.Exists(script);}}
 static uint Num(string s){
  IPAddress ip;if(!IPAddress.TryParse(s,out ip)||ip.ToString()!=s||ip.GetAddressBytes().Length!=4)throw new Exception("Use dotted IPv4 addresses.");
  var a=ip.GetAddressBytes();Array.Reverse(a);return BitConverter.ToUInt32(a,0);
 }
 internal static string Str(uint n){var a=BitConverter.GetBytes(n);Array.Reverse(a);return new IPAddress(a).ToString();}
 internal static uint[] Range(string s){
  var p=s.Split('/');int b;
  if(p.Length!=2||!int.TryParse(p[1],out b)||b<8||b>30||p[1]!=b.ToString())throw new Exception("Enter a private IPv4 subnet with a prefix from /8 to /30.");
  uint n=Num(p[0]),end=n+((1u<<(32-b))-1);
  if(end<n||(n&(end-n))!=0||!((n>>24)==10||((n>>20)==0xac1&&b>=12)||((n>>16)==0xc0a8&&b>=16)))throw new Exception("Use a private network address with host bits set to zero.");
  return new[]{n,end};
 }
 internal static void Set(string home,string router,string transit,string self,string special,string primary){
  var range=Range(home);uint p=Num(router),g=Num(transit);
  if(p<=range[0]||p>=range[1])throw new Exception("The router or test address must be inside "+home+".");
  if((g&3)!=2)throw new Exception("The transit VM must have the second usable address of a /30.");
  var t=Range(Str(g-2)+"/30");
  if(range[0]<=t[1]&&range[1]>=t[0])throw new Exception("Choose a separate transit network.");
  foreach(var ip in new[]{self,special})if(ip!=""&&(Num(ip)>>22)!=401)throw new Exception("Invalid Tailscale IPv4 address.");
  var w=primary.Split(new[]{',',' ',';'},StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
  var list=new List<string>();
  foreach(var prefix in w){
   var r=Range(prefix);if((r[0]<=range[1]&&r[1]>=range[0])||(r[0]<=t[1]&&r[1]>=t[0]))throw new Exception("The primary and secondary networks must not overlap.");
   list.Add(Str(r[0]+1));
  }
  Work=w;Targets=list.ToArray();Home=home;Probe=router;Gateway=transit;Self=self;Exempt=special;
  Network=home.Split('/')[0];Bits=int.Parse(home.Split('/')[1]);
 }
 internal static bool Load(){
  try{var a=File.ReadAllLines(file);Set(a[0],a[1],a[2],a[3],a[4],a[5]);return true;}catch{return false;}
 }
 static void Import(){
  if(!File.Exists(script))return;
  var s=File.ReadAllText(script);
  string cidr=Regex.Match(s,@"DestinationPrefix -eq '([\d./]+)'").Groups[1].Value;
  string gw=Regex.Match(s,@"\$gw='([\d.]+)'").Groups[1].Value;
  string router=Regex.Match(s,@"NextHop -eq '([\d.]+)'").Groups[1].Value;
  string dev=Path.Combine(PF,@"DualNetDevSSH\PeerManager.ps1");
  string legacy=File.Exists(dev)?Regex.Match(File.ReadAllText(dev),@"New-NetRoute -DestinationPrefix '([\d.]+)/32'").Groups[1].Value:"";
  if(router=="0.0.0.0")router=Regex.Matches(s,@"NextHop -eq '([\d.]+)'").Cast<Match>().Last().Groups[1].Value;
  string peers=Path.Combine(PF,@"DualNetDevices\DeviceRoutes.ps1");
  string self="";
  if(File.Exists(peers)) self=Regex.Match(File.ReadAllText(peers),@"-notin '[^']+','([\d.]+)'").Groups[1].Value;
  Set(cidr,router,gw,self,legacy,"");
 }
 internal static string Discover(){
  var result=new List<string>();
  try{
   var p=Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"route.exe"),"print -4"){UseShellExecute=false,RedirectStandardOutput=true,CreateNoWindow=true});
   foreach(string line in p.StandardOutput.ReadToEnd().Split('\n')){
    var m=Regex.Match(line,@"^\s*([\d.]+)\s+([\d.]+)\s+100\.100\.100\.100\s+");
    if(!m.Success)continue;
    try{var s=m.Groups[1].Value+"/"+Convert.ToString((long)Num(m.Groups[2].Value),2).Count(x=>x=='1');Range(s);result.Add(s);}catch{}
   }
   p.Dispose();
  }catch{}
  return string.Join(", ",result.Distinct());
 }
 internal static void Guide(){Process.Start(new ProcessStartInfo("notepad.exe","\""+Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"Guide.txt")+"\""){UseShellExecute=true});}
 internal static bool Installed{get{return File.Exists(script)||Paired;}}
 // Reads settings from an installation made before desktop.ini existed. Returns a message when that fails.
 internal static string TryImport(){
  if(Home=="")try{Import();}catch(Exception e){return "Could not import the existing settings. "+e.Message;}
  return "";
 }
 internal static void Save(){
  Directory.CreateDirectory(Root);
  File.WriteAllLines(file,new[]{Home,Probe,Gateway,Self,Exempt,string.Join(",",Work)},System.Text.Encoding.ASCII);
 }
}
