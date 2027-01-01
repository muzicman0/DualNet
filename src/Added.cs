using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

// What Networks.ps1 last reported about one network that was added after setup.
class AddedNetwork {
 internal string Id,Name,State,Tailnet;
 internal string[] Subnets,Offered;
 internal readonly Dictionary<string,string> Trouble=new Dictionary<string,string>(); // Subnet or address, and why it's inactive.
 internal readonly Dictionary<string,string[]> Access=new Dictionary<string,string[]>(); // "id\tip" and its TCP and UDP ports.
 static string[] List(string s,char by){return s.Split(new[]{by},StringSplitOptions.RemoveEmptyEntries);}
 internal static List<AddedNetwork> Read(string file){
  var result=new List<AddedNetwork>();
  if(!File.Exists(file))return result;
  foreach(var line in File.ReadAllLines(file)){
   var a=line.Split('\t');
   if(a.Length!=8||!Regex.IsMatch(a[0],"^t[1-9][0-9]*$"))continue;
   var n=new AddedNetwork{Id=a[0],Name=a[1],State=a[2],Tailnet=a[3],Subnets=List(a[4],','),Offered=List(a[5],',')};
   foreach(var t in List(a[6],',')){int at=t.IndexOf('=');if(at>0)n.Trouble[t.Substring(0,at)]=t.Substring(at+1);}
   foreach(var p in List(a[7],';')){var d=p.Split(' ');if(d.Length==4)n.Access[d[0]+"\t"+d[1]]=new[]{d[2],d[3]};}
   result.Add(n);
  }
  return result;
 }
}

// Networks beyond the first two: their cards, subnets and names. Networks.ps1 does the work.
partial class Desktop {
 IEnumerable<NetworkItem> AddedOnes{get{return networks.Where(n=>n.Added);}}
 string AddedFile{get{return PathTo("added.tsv");}}

 // Matches the cards to the saved list. Without live the states in it are old, so they aren't shown.
 internal void LoadAdded(bool live,string file=null){
  List<AddedNetwork> rows;
  try{rows=AddedNetwork.Read(file??AddedFile);}catch(IOException){return;} // The script is replacing it. The next check reads it.
  foreach(var gone in AddedOnes.Where(n=>rows.All(r=>r.Id!=n.Id)).ToList()){
   networks.Remove(gone);
   if(devices.Any(d=>d.Network==gone))Fill(devices.Where(d=>d.Network!=gone).ToList());
  }
  foreach(var row in rows){
   var n=networks.FirstOrDefault(x=>x.Id==row.Id);
   if(n==null){
    n=new NetworkItem(Math.Max(2,int.Parse(row.Id.Substring(1))),row.Name){Id=row.Id};
    n.PropertyChanged+=delegate{NamesChanged();};networks.Add(n);
   }
   if(n.Name!=row.Name)n.Name=row.Name;
   bool changed=n.Info==null||!n.Info.Subnets.SequenceEqual(row.Subnets)||!n.Info.Offered.SequenceEqual(row.Offered);
   n.Info=row;
   if(live)Observe(n,row.State);
   // Leaves choices alone that haven't been applied yet.
   if(changed&&!n.Subnets.Any(s=>s.Dirty))FillSubnets(n);
  }
 }
 void FillSubnets(NetworkItem n){
  n.Subnets.Clear();
  foreach(var cidr in n.Info.Subnets.Union(n.Info.Offered).OrderBy(c=>c)){
   bool on=n.Info.Subnets.Contains(cidr);
   // An offline network reports no offers, which says nothing about the subnet.
   var s=new SubnetItem{Cidr=cidr,Optional=true,Original=on,Selected=on,Missing=n.Info.State=="Connected"&&!n.Info.Offered.Contains(cidr)};
   s.PropertyChanged+=delegate{State();};n.Subnets.Add(s);
  }
  n.Changed();
 }
 void PollAdded(){
  foreach(var n in AddedOnes.ToList()){
   bool up=n.State=="Connected";var routes=new List<RouteItem>();
   foreach(var cidr in n.Info.Subnets){
    string status=Networks.Route(cidr),why;bool ok=status=="Via DualNet";
    string how=status=="Local path"?place.Direct(Profile.Str(Profile.Range(cidr)[0]+1)):null;
    if(how!=null)routes.Add(AtHome(cidr,how));
    else if(!up)routes.Add(Entry(cidr,"Not connected","off"));
    else if(n.Info.Trouble.TryGetValue(cidr,out why))routes.Add(Entry(cidr,"The gateway isn't using this subnet","warn"));
    else routes.Add(Entry(cidr,ok?"Available":status=="No route"?"Waiting for a route":status=="Unknown"?"Route unavailable":"Another route is in use",ok?"ok":"warn"));
   }
   Describe(n,routes,false);
  }
 }
 // Every subnet in use, with the network that uses it. Choices count before they are applied.
 internal IEnumerable<KeyValuePair<string,string>> InUse(NetworkItem except){
  foreach(var n in networks)if(n!=except)foreach(var s in n.Subnets)
   if(!s.Optional||s.Original||s.Selected)yield return new KeyValuePair<string,string>(s.Cidr,n.Name);
 }
 static bool Crosses(string a,string b){
  try{var x=Profile.Range(a);var y=Profile.Range(b);return x[0]<=y[1]&&y[0]<=x[1];}catch{return false;}
 }
 // Only the subnet that overlaps another network is held back. The rest of its network stays available.
 void MarkConflicts(){
  foreach(var n in networks.Where(x=>!x.IsPrimary)){
   var used=InUse(n).ToList();
   foreach(var s in n.Subnets){
    string by=!s.Optional||s.Selected||s.Original?null:used.Where(u=>Crosses(u.Key,s.Cidr)).Select(u=>u.Value).FirstOrDefault();
    if(by!=null)s.Status="Already used by "+by;
    else if(s.UsedBy!=null)s.Status="Not allowed";
    s.UsedBy=by;
   }
  }
 }

 void AddNetwork(NetworkItem again){
  if(busy||Dirty||testing||Theme.Open>0)return;
  generation++;checking=false;busy=true;work="add";State(); // Anything a running check finds is out of date by then.
  var used=InUse(again).ToList();string leftover;bool done;
  try{done=global::Start.Add(window,again,networks.Select(n=>n.Name).ToArray(),used,out leftover);}finally{busy=false;work="";}
  Action finish=delegate{busy=false;work="";checkAfter=next=DateTime.MinValue;LoadAdded(false);Poll();};
  if(leftover==null){if(done)Alert(again==null?"Network added. To reach single devices on it, use the Devices page.":again.Name+" is signed in.");finish();return;}
  // Closing the window before the end leaves nothing behind.
  busy=true;work="add";State();
  Script.Run("Networks.ps1","Remove -Id "+leftover,false,0,delegate(bool success,string output){
   if(closing)return;
   if(!success)Alert("The network wasn't fully added. Remove it from the Overview page.",true);
   finish();
  });
 }
 void RemoveNetwork(NetworkItem n){
  if(busy||Dirty||testing||Theme.Open>0)return;
  if(!Theme.Ask(window,"Remove "+n.Name+"?","This PC can no longer reach its subnets and devices, and the gateway signs out of it. Your other networks aren't affected.","Remove"))return;
  generation++;checking=false;busy=true;work="link";n.State="Removing";
  if(n.Info.Subnets.Length+n.Info.Access.Count>0||File.Exists(PathTo("device-names")))Alert("Approve the Windows prompt to continue.",false,"link");
  Poll();
  Script.Run("Networks.ps1","Remove -Id "+n.Id,false,0,delegate(bool success,string output){
   if(closing)return;
   busy=false;work="";checkAfter=DateTime.MinValue;
   if(success){
    LoadAdded(true);
    bool signedOut=output.IndexOf("signedOut=True",StringComparison.OrdinalIgnoreCase)>=0;
    Alert(signedOut?n.Name+" was removed.":n.Name+" was removed, but the gateway couldn't sign out of it. Delete the gateway from that network's Tailscale admin console.",!signedOut);
   }else{n.State="Checking";Alert(output==""?n.Name+" wasn't removed.":output,true,"link");}
   Poll();
  });
 }

 void NamesChanged(){Show(Get<UIElement>("saveNames"),networks.Any(x=>x.EditName.Trim()!=x.Name));}
 // The first two names are kept on this PC. The gateway keeps the others.
 void SaveNames(){
  if(busy||testing)return;
  var names=networks.Select(n=>n.EditName.Trim()).ToList();
  if(names.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=names.Count)throw new Exception("Give each network a different name.");
  var renamed=AddedOnes.Where(n=>n.EditName.Trim()!=n.Name).ToList();
  foreach(var n in renamed)CheckName(n.EditName.Trim());
  Networks.SaveNames(names.Take(2).ToArray());
  for(int i=0;i<2;i++)networks[i].Name=Networks.Names[i];
  Rename(renamed,0);
 }
 internal static void CheckName(string name){
  if(!Regex.IsMatch(name,@"^\w[\w .&()'-]{0,19}$"))throw new Exception("Start the name with a letter or number. Use up to 20 letters, numbers, spaces and . & ( ) ' -");
 }
 void Rename(List<NetworkItem> list,int i){
  if(i==list.Count){busy=false;work="";LoadAdded(false);NamesChanged();Filter();Poll();Alert("Names saved.");return;}
  generation++;checking=false;busy=true;work="names";State();
  Script.Run("Networks.ps1","Rename -Id "+list[i].Id+" -Label \""+list[i].EditName.Trim()+"\"",false,60000,delegate(bool success,string output){
   if(closing)return;
   if(success){list[i].Name=list[i].EditName.Trim();Rename(list,i+1);return;}
   busy=false;work="";Poll();Alert(output==""?"The name wasn't saved.":output,true);
  });
 }
}
