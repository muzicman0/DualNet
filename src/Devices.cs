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
 static string Route(string s){
  try{
   var r=Paths.Best(s);
   if(r.bits==0)return "No route";
   return r.bits==32&&r.hop.ToString()==Profile.Gateway&&r.metric==(Legacy(s)?74:75)?"Routed":"Conflict";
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
  OnClick("refresh",delegate{Run("Refresh");});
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
  Get<TextBlock>("deviceCount").Text=devices.Count==0?"":(SecondaryReady?online+" of "+devices.Count+" online  ·  Updated ":"Last known list. "+Gateway.Name+" isn't connected in DualNet, so device status is unknown.  ·  ")+updated.ToString(updated.Date==DateTime.Today?"h:mm tt":"MMM d, h:mm tt");
  var empty=Get<TextBlock>("noDevices");Show(empty,shown==0);
  empty.Text=devices.Count>0?"No devices match.":"No devices yet. Refresh to load them from "+Gateway.Name+".";
 }
 // Replaces the list. Network headings and the network filter appear only when more than one network has devices.
 internal void Fill(IEnumerable<DeviceItem> items){
  var list=Get<ListBox>("deviceList");var selected=list.SelectedItem as DeviceItem;string id=selected==null?null:selected.Id;
  devices.Clear();
  foreach(var d in items){d.PropertyChanged+=delegate{State();};devices.Add(d);}
  var groups=networks.Where(n=>devices.Any(d=>d.Network==n)).Select(n=>n.Name).ToList();
  var filter=Get<ComboBox>("networkFilter");
  loading=true;filter.ItemsSource=new[]{"All networks"}.Concat(groups).ToList();filter.SelectedIndex=0;loading=false;
  Show(filter,groups.Count>1);
  view.GroupDescriptions.Clear();if(groups.Count>1)view.GroupDescriptions.Add(new PropertyGroupDescription("Group"));
  Filter();
  if(id!=null)list.SelectedItem=view.Cast<DeviceItem>().FirstOrDefault(d=>d.Id==id);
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
  var data=File.ReadAllLines(file).Select(l=>l.Split('\t')).Where(a=>a.Length==5&&Eligible(a[1])&&Regex.IsMatch(a[0],@"^[a-zA-Z0-9_-]{1,80}$")).ToList();
  if(data.Count==0)throw new Exception("The gateway returned no usable devices.");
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
  updated=File.GetLastWriteTime(file);
  Fill(items.OrderByDescending(d=>d.Missing).ThenByDescending(d=>d.Online).ThenBy(d=>d.Name,StringComparer.OrdinalIgnoreCase));
 }

 void Run(string mode){
  if(busy||testing||!SecondaryReady||mode=="Refresh"&&Dirty)return;
  bool apply=mode=="Apply";
  busy=true;work=apply?"apply":"devices";State();
  Script.Run("Devices.ps1",mode,!Profile.Paired,0,delegate(bool success,string output){
   if(closing)return;
   busy=false;work="";next=DateTime.Now.AddMinutes(2);
   try{
    if(!success){
     fresh=false;
     Alert(apply?"The changes may be incomplete. Discard them, refresh, and check each device.":"Couldn't refresh devices. Showing the last known list.",true,"devices");
    }else{
     Populate(Inventory,policy);fresh=true;Quiet("devices");
     if(apply)Alert("Changes applied. Routes can take about 10 seconds to update.");
    }
   }catch(Exception e){fresh=false;Alert(e.Message,true,"devices");}
   State();
  });
 }
 internal string[] Plan(){
  var rows=new List<string>();
  foreach(var d in devices){
   if(!d.Editable||!d.Allowed)continue;
   string path=testing?d.Path:Route(d.Ip);
   if(path=="Conflict"||path=="Unknown")throw new Exception("Check the existing route for "+d.Name+" ("+d.Ip+") before allowing access.");
   string tcp=d.Tcp.Trim(),udp=d.Udp.Trim();
   if(tcp==""&&udp=="")throw new Exception("Enter at least one TCP or UDP port for "+d.Name+".");
   rows.Add(d.Id+"\t"+(tcp==""?"-":Ports(tcp))+"\t"+(udp==""?"-":Ports(udp)));
  }
  return rows.ToArray();
 }
 void ApplyDevices(){
  if(!fresh||busy||!DevicesDirty)return;
  if(!Profile.Paired){Alert("Finish network setup before applying changes.",true);return;}
  try{
   var plan=Plan();
   var allowed=devices.Where(d=>d.Editable&&d.Allowed).Select(d=>d.Name+"  ("+d.Ip+")\n"+d.Ports).ToArray();
   int missing=devices.Count(d=>d.Missing);
   string text=(allowed.Length==0?"No devices will be reachable from this PC.":"This PC will be able to reach:\n\n"+string.Join("\n\n",allowed)+"\n\nAll other devices lose access.")
    +(missing==0?"":" That includes "+missing+" missing device"+(missing==1?".":"s."))+" Subnets aren't affected.";
   if(!Theme.Ask(window,"Apply device access?",text,"Apply"))return;
   File.WriteAllLines(PathTo("pending.tsv"),plan,System.Text.Encoding.ASCII);Run("Apply");
  }catch(Exception e){Alert(e.Message,true);}
 }
}
