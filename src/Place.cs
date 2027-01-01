using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

// Where this PC is right now: at home behind a remembered router, somewhere else, or without a network.
// A router is recognized by its address and hardware (MAC) address. Both can be copied, so this never grants
// access. AtHome.ps1 applies the same rule when the user chose to use their router at home. Keep them in step.
class Place {
 internal class Router {
  internal string Ip,Mac="";internal uint Index;
  internal string Id{get{return Ip+" "+Mac;}}
 }
 internal bool Online=true;    // Some adapter has a router.
 internal Router Home;         // The remembered router this PC is behind, if any.
 internal Router Current;      // The router in use, for remembering.
 internal bool Defined;        // A home router is remembered, whether or not this PC is behind it.
 internal bool Unknown;        // No home is remembered, and the router in use was never marked as not home.
 internal bool Likely;         // Unknown, but the home router's address answers without DualNet.
 List<Router> homes=new List<Router>(); // Wi-Fi and Ethernet can both lead home.
 List<Router> seen=new List<Router>();
 internal bool? GatewayAlive;  // Whether the gateway VM answers a ping.
 string signature;DateTime when;bool missed;

 static readonly string file=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),@"DualNet\home-networks.txt");
 // Each line is "yes" or "no", the router address and its MAC address.
 internal static Dictionary<string,bool> Load(){
  var known=new Dictionary<string,bool>();
  try{foreach(var line in File.ReadAllLines(file)){var a=line.Split(' ');if(a.Length==3&&(a[0]=="yes"||a[0]=="no"))known[a[1]+" "+a[2]]=a[0]=="yes";}}catch(IOException){}
  return known;
 }
 internal static void Remember(Router r,bool home){var known=Load();known[r.Id]=home;Save(known);}
 // Works away from home too. Routers marked as not home stay that way.
 internal static void Forget(){Save(Load().Where(k=>!k.Value).ToDictionary(k=>k.Key,k=>k.Value));}
 static void Save(Dictionary<string,bool> known){
  Directory.CreateDirectory(Path.GetDirectoryName(file));
  File.WriteAllLines(file,known.Select(k=>(k.Value?"yes ":"no ")+k.Key));
 }

 [DllImport("iphlpapi.dll")] static extern int SendARP(uint target,uint source,byte[] mac,ref int length);
 static string Mac(string ip){
  var mac=new byte[6];int length=6;
  return SendARP(BitConverter.ToUInt32(IPAddress.Parse(ip).GetAddressBytes(),0),0,mac,ref length)==0&&length==6?BitConverter.ToString(mac):"";
 }
 static bool Answers(string ip){
  try{using(var p=new Ping())return p.Send(ip,1200).Status==IPStatus.Success;}catch{return false;}
 }
 static List<Router> Routers(){
  var found=new List<Router>();
  foreach(var nic in NetworkInterface.GetAllNetworkInterfaces()){
   if(nic.OperationalStatus!=OperationalStatus.Up)continue;
   try{
    var p=nic.GetIPProperties();
    foreach(var g in p.GatewayAddresses)
     if(g.Address.AddressFamily==AddressFamily.InterNetwork&&!g.Address.Equals(IPAddress.Any))found.Add(new Router{Ip=g.Address.ToString(),Index=(uint)p.GetIPv4Properties().Index});
   }catch(NetworkInformationException){} // The adapter went away or has no IPv4.
  }
  return found;
 }
 // One router has a different address on each of its VLANs, but usually the same MAC address.
 // Virtual router (VRRP/CARP) MAC addresses repeat between sites, so those also need the same IP address.
 internal static bool IsHome(Router r,Dictionary<string,bool> known){
  bool home;
  if(r.Mac=="")return false;
  if(known.TryGetValue(r.Id,out home))return home;
  return !r.Mac.StartsWith("00-00-5E")&&known.Any(k=>k.Value&&k.Key.EndsWith(" "+r.Mac));
 }
 // Slow. Runs on a worker thread. Returns the previous answer while it is still recent.
 internal static Place Look(Place last,bool force){
  var routers=Routers();
  string signature=string.Join(",",routers.Select(r=>r.Index+"-"+r.Ip));
  bool same=last!=null&&last.signature==signature;
  if(same&&!force&&(DateTime.UtcNow-last.when).TotalSeconds<15)return last;
  foreach(var r in routers)r.Mac=Mac(r.Ip);
  var place=new Place{signature=signature,when=DateTime.UtcNow,Online=routers.Count>0,GatewayAlive=Answers(Profile.Gateway)};
  var known=Load();
  place.seen=routers;place.homes=routers.Where(r=>IsHome(r,known)).ToList();place.Home=place.homes.FirstOrDefault();
  // One unanswered request on the same network isn't enough to say that the PC left.
  if(place.Home==null&&same&&!force&&last.Home!=null&&!last.missed&&routers.Any(r=>r.Ip==last.Home.Ip&&r.Mac=="")){place.Home=last.Home;place.homes=last.homes;place.missed=true;}
  string hop="";try{hop=Paths.Best("1.1.1.1").hop.ToString();}catch{}
  place.Current=place.Home??routers.Where(r=>r.Mac!="").OrderByDescending(r=>r.Ip==hop).FirstOrDefault();
  place.Defined=known.ContainsValue(true);
  place.Unknown=!place.Defined&&place.Current!=null&&!known.ContainsKey(place.Current.Id);
  if(place.Unknown)try{
   var r=Paths.Best(Profile.Probe);
   place.Likely=r.index==place.Current.Index&&(r.hop.ip==0||r.hop.ToString()==place.Current.Ip)&&Answers(Profile.Probe);
  }catch{}
  return place;
 }
 // How an address is reached at home without DualNet or Tailscale. Null when it isn't.
 internal string Direct(string ip){
  if(Home==null)return null;
  try{
   var r=Paths.Best(ip);
   if(r.hop.ip==0)return homes.Any(h=>h.Index==r.index)?"On this local network":null;
   return homes.Any(h=>h.Index==r.index&&h.Ip==r.hop.ToString())?"Through your home router":null;
  }catch{return null;}
 }
 internal string Report(){
  return "At home: "+(Home!=null?"yes":Unknown?"not answered":Defined?"no, remembered elsewhere":"no")+"   gateway VM answers: "+(GatewayAlive==null?"not checked":GatewayAlive.Value?"yes":"no")
   +string.Concat(seen.Select(r=>"\r\nRouter "+r.Ip+"  "+(r.Mac==""?"no hardware address":r.Mac)+"  interface "+r.Index+(homes.Contains(r)?"  (home)":"")));
 }
}
