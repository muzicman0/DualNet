using System;
using System.IO;
using System.Linq;

// Local display names and the approved additional subnets.
static class Networks {
 static readonly string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DualNet");
 static readonly string names=Path.Combine(root,"names.txt");
 static readonly string policy=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),@"DualNetSubnets\approved.txt");
 internal static string[] Names={"Work","Home"};
 internal static void LoadNames(){
  try{var a=File.ReadAllLines(names);if(a.Length==2&&a.All(s=>s.Length>0&&s.Length<=20))Names=a;}catch{}
 }
 internal static void SaveNames(string[] wanted){
  wanted=wanted.Select(s=>s.Trim()).ToArray();
  if(wanted.Any(s=>s=="")||wanted.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=wanted.Length)throw new Exception("Give each network a different name.");
  Directory.CreateDirectory(root);File.WriteAllLines(names,wanted);LoadNames();
 }
 internal static string[] Approved(){
  try{return File.ReadAllLines(policy).Select(x=>x.Trim()).Where(x=>x.Length>0&&x!=Profile.Home).Distinct().ToArray();}
  catch(FileNotFoundException){return new string[0];}
  catch(DirectoryNotFoundException){return new string[0];}
 }
 internal static string[] Offered(){return File.ReadAllLines(Path.Combine(root,"networks.txt")).Where(x=>x!="").ToArray();}
 internal static string Route(string cidr){
  try{
   uint host=Profile.Range(cidr)[0]+1;
   var r=Paths.Best(Profile.Str(host));
   if(r.bits==0)return "No route";
   if(r.network+"/"+r.bits==cidr&&(r.metric==76||r.metric==78)&&r.hop.ToString()==Profile.Gateway)return "Via DualNet";
   return r.hop.ip==0?"Local path":"Other path";
  }catch{return "Unknown";}
 }
}
