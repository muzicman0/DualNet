using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

// The Devices page: inventory, access editing and Devices.ps1.
partial class Desktop {
 internal readonly ObservableCollection<DeviceItem> devices=new ObservableCollection<DeviceItem>();
 ICollectionView view;
 internal bool fresh;           // True after a successful refresh in this session. Editing needs it.
 string work="";                // What is running: link, devices, subnets or apply.
 DateTime next=DateTime.MinValue,updated;
 string Inventory{get{return PathTo("inventory.tsv");}}
 bool DevicesDirty{get{return devices.Any(d=>d.Dirty);}}
 bool Dirty{get{return DevicesDirty||SubnetsDirty;}}

 static bool Legacy(string ip){return ip==Profile.Exempt;}
 static bool Eligible(string s){
  IPAddress a;if(!IPAddress.TryParse(s,out a)||a.ToString()!=s)return false;
  var b=a.GetAddressBytes();
  return b.Length==4&&b[0]==100&&b[1]>=64&&b[1]<128&&s!=Profile.Self&&!Regex.IsMatch(s,@"^100\.(100\.(0|100)|115\.(92|93))\.");
 }
 // Changes need a current list from the device's own network.
 bool freshAdded;
 bool Current(NetworkItem n){return n.State=="Connected"&&(n.Added?freshAdded:fresh);}
 bool AnyReady{get{return networks.Any(n=>!n.IsPrimary&&n.State=="Connected");}}
 static string Route(DeviceItem d){return Route(d.Ip,d.Network.Added);}
 static string Route(string s,bool added=false){
  try{
   var r=Paths.Best(s);
   if(r.bits==0)return "No route";
   return r.bits==32&&r.hop.ToString()==Profile.Gateway&&r.metric==(added?78:Legacy(s)?74:75)?"Routed":"Conflict";
  }catch{return "Unknown";}
 }
 internal static string Ports(string s){
  var ns=new SortedSet<int>();
  foreach(var t in s.Split(',')){
   int n;if(!int.TryParse(t.Trim(),out n)||n<1||n>65535)throw new Exception("Use ports 1 through 65535, separated by commas.");
   ns.Add(n);
  }
  if(ns.Count>32)throw new Exception("Choose at most 32 ports per device.");
  return string.Join(",",ns);
 }

 void DevicePage(){
  view=CollectionViewSource.GetDefaultView(devices);
  view.Filter=delegate(object o){
   var d=(DeviceItem)o;int show=Get<ComboBox>("show").SelectedIndex;var only=Get<ComboBox>("networkFilter").SelectedItem as string;
   return (show!=1||d.Allowed||d.Missing)&&(show!=2||d.Online)&&(Get<ComboBox>("networkFilter").SelectedIndex<1||d.Group==only)&&d.Matches(Get<TextBox>("search").Text.Trim());
  };
  var list=Get<ListBox>("deviceList");list.ItemsSource=view;
  list.SelectionChanged+=delegate{
   var panel=Get<Border>("panel");panel.DataContext=list.SelectedItem;Show(panel,list.SelectedItem!=null);State();
  };
  var search=Get<TextBox>("search");search.TextChanged+=delegate{Filter();};
  search.KeyDown+=delegate(object o,KeyEventArgs e){if(e.Key==Key.Escape){search.Clear();e.Handled=true;}};
  Get<ComboBox>("show").SelectionChanged+=delegate{Filter();};
  Get<ComboBox>("networkFilter").SelectionChanged+=delegate{if(!loading)Filter();};
  OnClick("refresh",delegate{Refresh();});
  OnClick("panelClose",delegate{list.SelectedItem=null;});
  OnClick("copyIp",delegate{
   var d=list.SelectedItem as DeviceItem;if(d==null)return;
   try{Clipboard.SetText(d.Ip);Alert("Address copied.");}catch{Alert("The clipboard is in use. Try again.",true);}
  });
  Filter();
 }
 bool loading;
 internal void Filter(){
  view.Refresh();
  int shown=view.Cast<object>().Count(),online=devices.Count(d=>d.Online);
  var away=networks.Where(n=>n.State!="Connected"&&devices.Any(d=>d.Network==n)).Select(n=>n.Name).ToList();
  bool none=devices.All(d=>d.Network.State!="Connected");
  string unknown=string.Join(" and ",away)+(away.Count==1?" isn't":" aren't")+" connected in DualNet, so device status is unknown.  ·  ";
  Get<TextBlock>("deviceCount").Text=devices.Count==0?"":(away.Count==0?online+" of "+devices.Count+" online  ·  Updated ":(none?"Last known list. ":"")+unknown)+updated.ToString(updated.Date==DateTime.Today?"h:mm tt":"MMM d, h:mm tt");
  var empty=Get<TextBlock>("noDevices");Show(empty,shown==0);
  empty.Text=devices.Count>0?"No devices match.":"No devices yet. Refresh to load them from "+Gateway.Name+".";
 }
 // Replaces the list. Network headings and the network filter appear only when more than one network has devices.
 internal void Fill(IEnumerable<DeviceItem> items){
  var list=Get<ListBox>("deviceList");var selected=list.SelectedItem as DeviceItem;string id=selected==null?null:selected.Id;var owner=selected==null?null:selected.Network;
  devices.Clear();
  foreach(var d in items){d.PropertyChanged+=delegate{State();};devices.Add(d);}
  var groups=networks.Where(n=>devices.Any(d=>d.Network==n)).Select(n=>n.Name).ToList();
  var filter=Get<ComboBox>("networkFilter");
  loading=true;filter.ItemsSource=new[]{"All networks"}.Concat(groups).ToList();filter.SelectedIndex=0;loading=false;
  Show(filter,groups.Count>1);
  view.GroupDescriptions.Clear();if(groups.Count>1)view.GroupDescriptions.Add(new PropertyGroupDescription("Group"));
  Filter();
  if(id!=null)list.SelectedItem=view.Cast<DeviceItem>().FirstOrDefault(d=>d.Id==id&&d.Network==owner);
  State();
 }
 static Dictionary<string,string[]> Access(string file){
  var result=new Dictionary<string,string[]>();
  if(File.Exists(file))foreach(string line in File.ReadAllLines(file)){
   var a=line.Split('\t');if(a.Length==3||a.Length==4)result[a[0]+"\t"+a[1]]=new[]{a[2],a.Length==4?a[3]:"-"};
  }
  return result;
 }
 internal void Populate(string file,string approved){
  var names=new Dictionary<string,string[]>();string metadata=Path.Combine(Path.GetDirectoryName(file),"aliases.tsv");
  if(File.Exists(metadata))foreach(var line in File.ReadAllLines(metadata)){var a=line.Split('\t');if(a.Length==4)names[a[0]+"\t"+a[1]]=a;}
  var saved=Access(approved);
  string cache=PathTo("ports.tsv");
  if(approved==policy&&File.Exists(cache)&&File.GetLastWriteTimeUtc(cache)>=File.GetLastWriteTimeUtc(approved))
   foreach(var pair in Access(cache))if(saved.ContainsKey(pair.Key))saved[pair.Key]=pair.Value;
  var data=(File.Exists(file)?File.ReadAllLines(file):new string[0]).Select(l=>l.Split('\t')).Where(a=>a.Length==5&&Eligible(a[1])&&Regex.IsMatch(a[0],@"^[a-zA-Z0-9_-]{1,80}$")).ToList();
  if(data.Count==0&&!AddedOnes.Any())throw new Exception("The gateway returned no usable devices.");
  Func<string,string> port=s=>s=="-"?"":s;
  var items=new List<DeviceItem>();
  foreach(var a in data){
   string id=a[0]+"\t"+a[1];string[] spec,meta;bool known=saved.TryGetValue(id,out spec),legacy=Legacy(a[1]);
   var d=new DeviceItem{Id=id,Ip=a[1],Host=a[2],Name=a[2],Os=a[3],Online=a[4]=="True",Legacy=legacy,Network=Gateway,Path=Route(a[1])};
   if(names.TryGetValue(id,out meta)){d.Dns=meta[2];d.Shared=meta[3]=="True";string alias=meta[2].Split('.')[0];if(alias!="")d.Name=alias;}
   d.Load(known||legacy,known?port(spec[0]):"22",known?port(spec[1]):"");
   items.Add(d);saved.Remove(id);
  }
  foreach(var s in saved){
   var d=new DeviceItem{Id=s.Key,Ip=s.Key.Split('\t')[1],Name=s.Key.Split('\t')[1],Missing=true,Network=Gateway};
   d.Load(false,port(s.Value[0]),port(s.Value[1]));items.Add(d);
  }
  string extra=Path.Combine(Path.GetDirectoryName(file),"added-inventory.tsv");
  foreach(var n in AddedOnes)AddDevices(n,extra,items);
  updated=File.GetLastWriteTime(File.Exists(file)?file:extra);
  Fill(items.OrderByDescending(d=>d.Missing).ThenByDescending(d=>d.Online).ThenBy(d=>d.Name,StringComparer.OrdinalIgnoreCase));
 }

 // The gateway keeps the approvals of an added network, so they come with its status.
 static void AddDevices(NetworkItem n,string file,List<DeviceItem> items){
  Func<string,string> port=s=>s=="-"?"":s;
  var saved=new Dictionary<string,string[]>(n.Info.Access);
  if(File.Exists(file))foreach(var a in File.ReadAllLines(file).Select(l=>l.Split('\t'))){
   if(a.Length!=8||a[0]!=n.Id||!Eligible(a[2])||!Regex.IsMatch(a[1],@"^[a-zA-Z0-9_-]{1,80}$"))continue;
   string id=a[1]+"\t"+a[2],alias=a[4].Split('.')[0];string[] spec;bool known=saved.TryGetValue(id,out spec);
   var d=new DeviceItem{Id=id,Ip=a[2],Host=a[3],Name=alias==""?a[3]:alias,Dns=a[4],Os=a[5],Online=a[6]=="True",Shared=a[7]=="True",Network=n,Path=Route(a[2],true)};
   d.Load(known,known?port(spec[0]):"22",known?port(spec[1]):"");
   items.Add(d);saved.Remove(id);
  }
  // Without a list from this network there is no telling whether a device left it.
  foreach(var s in saved){
   string ip=s.Key.Split('\t')[1];bool left=n.State=="Connected";
   var d=new DeviceItem{Id=s.Key,Ip=ip,Name=ip,Missing=left,Network=n,Path=Route(ip,true)};
   d.Load(!left,port(s.Value[0]),port(s.Value[1]));items.Add(d);
  }
 }

 void Refresh(){
  if(busy||testing||!AnyReady||Dirty)return;
  busy=true;work="devices";State();
  bool added=AddedOnes.Any(n=>n.State=="Connected");
  Action<bool,bool> done=delegate(bool first,bool second){
   if(closing)return;
   busy=false;work="";next=DateTime.Now.AddMinutes(2);
   if(SecondaryReady)fresh=first;
   freshAdded=added&&second;
   try{
    if(second&&added)LoadAdded(false);
    Populate(Inventory,policy);
    if(first&&second)Quiet("devices");else Alert("Couldn't refresh devices. Showing the last known list.",true,"devices");
   }catch(Exception e){fresh=freshAdded=false;Alert(e.Message,true,"devices");}
   State();
  };
  Action<bool> then=delegate(bool first){
   if(added)Script.Run("Networks.ps1","Inventory",false,120000,delegate(bool success,string output){done(first,success);});
   else done(first,true);
  };
  if(SecondaryReady)Script.Run("Devices.ps1","Refresh",!Profile.Paired,0,delegate(bool success,string output){then(success);});
  else then(true);
 }
 internal string[] Plan(NetworkItem network=null){
  network=network??Gateway;
  var rows=new List<string>();
  foreach(var d in devices){
   if(!d.Editable||!d.Allowed||d.Network!=network)continue;
   var twin=devices.FirstOrDefault(x=>x!=d&&x.Ip==d.Ip&&x.Allowed&&!x.Missing);
   if(twin!=null)throw new Exception(d.Ip+" is a device on both "+d.Group+" and "+twin.Group+". Allow only one of them.");
   string path=testing?d.Path:Route(d);
   if(path=="Conflict"||path=="Unknown")throw new Exception("Check the existing route for "+d.Name+" ("+d.Ip+") before allowing access.");
   string tcp=d.Tcp.Trim(),udp=d.Udp.Trim();
   if(tcp==""&&udp=="")throw new Exception("Enter at least one TCP or UDP port for "+d.Name+".");
   rows.Add(d.Id+"\t"+(tcp==""?"-":Ports(tcp))+"\t"+(udp==""?"-":Ports(udp)));
  }
  return rows.ToArray();
 }
 void ApplyDevices(){
  if(busy||testing||!DevicesDirty)return;
  if(!Profile.Paired){Alert("Finish network setup before applying changes.",true);return;}
  try{
   var changed=networks.Where(n=>devices.Any(d=>d.Dirty&&d.Network==n)).ToList();
   if(!changed.All(Current))return;
   var plans=changed.Select(n=>Plan(n)).ToList();
   bool several=networks.Count(n=>devices.Any(d=>d.Network==n))>1;string names=string.Join(" and ",changed.Select(n=>n.Name));
   var allowed=devices.Where(d=>d.Editable&&d.Allowed&&changed.Contains(d.Network)).Select(d=>d.Name+"  ("+d.Ip+")\n"+d.Ports).ToArray();
   int missing=devices.Count(d=>d.Missing&&changed.Contains(d.Network));
   string text=(allowed.Length==0?"No devices"+(several?" on "+names:"")+" will be reachable from this PC.":"This PC will be able to reach:\n\n"+string.Join("\n\n",allowed)+"\n\nAll other devices"+(several?" on "+names:"")+" lose access.")
    +(missing==0?"":" That includes "+missing+" missing device"+(missing==1?".":"s."))+" Subnets aren't affected.";
   if(!Theme.Ask(window,"Apply device access?",text,"Apply"))return;
   generation++;checking=false;busy=true;work="apply";State();
   ApplyStep(changed,plans,0);
  }catch(Exception e){Alert(e.Message,true);}
 }
 // One network at a time, then the list is read again.
 void ApplyStep(List<NetworkItem> changed,List<string[]> plans,int i){
  if(i==changed.Count){Applied(true,"");return;}
  var n=changed[i];
  try{File.WriteAllLines(PathTo(n.Added?"added.next":"pending.tsv"),plans[i],System.Text.Encoding.ASCII);}catch(Exception e){Applied(false,e.Message);return;}
  Script.Run(n.Added?"Networks.ps1":"Devices.ps1",n.Added?"Devices -Id "+n.Id:"Apply",false,0,delegate(bool success,string output){
   if(closing)return;
   if(success)ApplyStep(changed,plans,i+1);else Applied(false,n.Added?output:"");
  });
 }
 void Applied(bool success,string why){
  busy=false;work="";next=DateTime.Now.AddMinutes(2);checkAfter=DateTime.MinValue;
  try{
   if(success){LoadAdded(false);Populate(Inventory,policy);Quiet("devices");Alert("Changes applied. Routes can take about 10 seconds to update.");}
   else{fresh=freshAdded=false;Alert((why==""?"":why+" ")+"The changes may be incomplete. Discard them, refresh, and check each device.",true,"devices");}
  }catch(Exception e){fresh=freshAdded=false;Alert(e.Message,true,"devices");}
  State();
 }
}
