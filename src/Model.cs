using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Media;

// Items the window binds to. Tone is ok, warn, busy or off and selects the status color.
abstract class Item:INotifyPropertyChanged {
 public event PropertyChangedEventHandler PropertyChanged;
 // An empty name tells WPF that every property may have changed.
 internal void Changed(string name=""){
  var handler=PropertyChanged;if(handler!=null)handler(this,new PropertyChangedEventArgs(name));
 }
 protected void Set<T>(ref T field,T value){
  if(EqualityComparer<T>.Default.Equals(field,value))return;
  field=value;Changed();
 }
}

class RouteItem {
 public string Cidr{get;set;}
 public string Status{get;set;}
 public string Tone{get;set;}
 internal bool Local; // Reached without DualNet or Tailscale, at home.
}

class SubnetItem:Item {
 string status="",tone="off";bool selected,editable;
 public string Cidr{get;set;}
 public bool Optional{get;set;}      // Main and primary subnets have no switch.
 internal bool Original,Missing;
 internal string UsedBy;             // Another network that already has this range.
 public string Status{get{return status;}set{Set(ref status,value);}}
 public string Tone{get{return tone;}set{Set(ref tone,value);}}
 public bool Selected{get{return selected;}set{Set(ref selected,value);}}
 public bool Editable{get{return editable;}set{Set(ref editable,value);}}
 internal bool Dirty{get{return Optional&&Selected!=Original;}}
}

// One tailnet. The first is the native Windows client. Every other one is reached through the gateway.
class NetworkItem:Item {
 static readonly string[] tints={"#3B6FD4","#0F8A6D","#8A56C9","#C2571A","#B83A6B","#4F7A1E"};
 readonly int index;
 string name,edit,status="Checking...",tone="busy",result="";bool can,change,expanded;
 internal string State="Checking";
 internal string Id="";        // The gateway's name for a network added after setup.
 internal AddedNetwork Info;
 internal bool Added{get{return Id!="";}}
 internal bool Local; // At home, with every listed subnet reached through the home router.
 internal string Cause=""; // Why it isn't connected, in a few words.
 string detail="";
 public string Detail{get{return detail==""?Kind:detail;}set{Set(ref detail,value);}}
 internal int Losses;internal bool Seen;
 internal NetworkItem(int position,string label){
  index=position;name=edit=label;
  Routes=new ObservableCollection<RouteItem>();Subnets=new ObservableCollection<SubnetItem>();
 }
 internal bool IsPrimary{get{return index==0;}}
 internal string Verb{get{return Added?"":IsPrimary?"Primary":"Secondary";}}
 public string Name{get{return name;}set{name=value;edit=value;Changed();}}
 public string EditName{get{return edit;}set{Set(ref edit,value);}}
 public string Initial{get{return name==""?"?":name.Substring(0,1).ToUpperInvariant();}}
 public Brush Tint{get{return (Brush)new BrushConverter().ConvertFromString(tints[index%tints.Length]);}}
 public string Kind{get{return IsPrimary?"Connected by Tailscale on this PC":"Connected through the gateway VM"+(Info!=null&&Info.Tailnet!=""?"  ·  "+Info.Tailnet:"");}}
 public string SubnetNote{get{return Added&&Subnets.Count==0?"No subnets offered. You can still allow single devices on the Devices page.":!IsPrimary?"Routed through the gateway VM.":Subnets.Count==0?"None listed. Add them under Settings > Network setup.":"Managed by Tailscale on this PC.";}}
 public string Status{get{return status;}set{Set(ref status,value);}}
 public string Tone{get{return tone;}set{Set(ref tone,value);}}
 public string TestResult{get{return result;}set{Set(ref result,value);}}
 public bool CanTest{get{return !IsPrimary&&!Added;}}
 public bool CanRemove{get{return Added;}}
 public bool CanChange{get{return change;}set{Set(ref change,value);}}
 public bool CanToggle{get{return can;}set{Set(ref can,value);}}
 public bool Expanded{get{return expanded;}set{Set(ref expanded,value);}}
 public bool IsOn{get{return Desktop.CanDisconnect(State)||State=="Connecting";}}
 public ObservableCollection<RouteItem> Routes{get;private set;}
 public ObservableCollection<SubnetItem> Subnets{get;private set;}
 internal bool NeedsSignIn{get{return State=="Sign in"||State=="Paused (Sign in)"||State=="Different account";}}
 internal void Show(List<RouteItem> items){
  Func<IEnumerable<RouteItem>,string> key=list=>string.Join("\n",list.Select(r=>r.Cidr+"|"+r.Status+"|"+r.Tone));
  if(key(items)==key(Routes))return;
  Routes.Clear();foreach(var r in items)Routes.Add(r);
 }
}

class DeviceItem:Item {
 bool allowed,savedAllowed;string tcp="",udp="",savedTcp="",savedUdp="",path="";
 internal string Id,Host="",Dns="",Os="";
 internal bool Online,Shared,Missing;
 internal bool Legacy; // Managed by an older, separate route task. DualNet only displays it.
 internal NetworkItem Network;
 public string Name{get;set;}
 public string Ip{get;set;}
 public string Group{get{return Network.Name;}}
 public bool Allowed{get{return allowed;}set{Set(ref allowed,value);}}
 public string Tcp{get{return tcp;}set{Set(ref tcp,value);}}
 public string Udp{get{return udp;}set{Set(ref udp,value);}}
 internal string Path{get{return path;}set{Set(ref path,value);}}
 internal bool Editable{get{return !Legacy&&!Missing;}}
 static string Squash(string s){return Regex.Replace(s,@"\s","");}
 internal bool Dirty{get{return Editable&&(allowed!=savedAllowed||allowed&&(Squash(tcp)!=Squash(savedTcp)||Squash(udp)!=Squash(savedUdp)));}}
 internal void Load(bool on,string t,string u){
  allowed=savedAllowed=on;tcp=savedTcp=t.Replace(",",", ");udp=savedUdp=u.Replace(",",", ");Changed();
 }
 internal void Revert(){allowed=savedAllowed;tcp=savedTcp;udp=savedUdp;Changed();}
 internal string Ports{get{
  return string.Join("  ·  ",new[]{tcp.Trim()==""?"":"TCP "+tcp.Trim(),udp.Trim()==""?"":"UDP "+udp.Trim()}.Where(s=>s!=""));
 }}
 // Presence and routes mean nothing while the gateway is disconnected. The list is then only the last known one.
 bool Live{get{return Network.State=="Connected";}}
 bool Trouble{get{return Missing||Live&&Editable&&savedAllowed&&!Dirty&&path!="Routed";}}
 public string Tone{get{return Missing?"warn":Live&&Online?"ok":"off";}}
 public string Presence{get{return Missing?"Missing":!Live?"Status unknown":Online?"Online":"Offline";}}
 public string Access{get{
  if(Missing)return "Needs review";
  if(Legacy)return "Managed separately";
  if(Dirty)return "Not applied yet";
  if(!allowed)return "";
  return Trouble?"Not routed":Ports;
 }}
 string OsName{get{
  switch(Os.ToLowerInvariant()){
   case "linux":return "Linux";case "windows":return "Windows";case "macos":return "macOS";case "ios":return "iOS";case "android":return "Android";
   default:return Os=="-"?"":Os;
  }
 }}
 static string Join(params string[] parts){return string.Join("  ·  ",parts.Where(s=>!string.IsNullOrEmpty(s)));}
 bool Renamed{get{return Host!=""&&!Host.Equals(Name,StringComparison.OrdinalIgnoreCase);}}
 public string Subtitle{get{return Join(OsName,Shared?"Shared":"",Renamed?Host:"");}}
 public string About{get{return Join(Group,OsName,Presence,Shared?"Shared with you":"")+(Renamed?"\nHost name: "+Host:"")+(Dns==""?"":"\n"+Dns);}}
 public string Hint{get{
  if(Missing)return "This device left the network or its ID changed. Its access is removed the next time you apply changes.";
  if(Legacy)return "Access to this device is managed by an earlier setup, so it can't be changed here.";
  if(Live&&path=="Conflict")return "Another route on this PC already covers this address. Resolve it before allowing access.";
  if(!Trouble)return "";
  return "This device has access but isn't routed right now. Routes can take about 10 seconds to appear.";
 }}
 public string Error{get{
  if(!allowed)return "";
  if(tcp.Trim()==""&&udp.Trim()=="")return "Enter at least one TCP or UDP port.";
  try{if(tcp.Trim()!="")Desktop.Ports(tcp);if(udp.Trim()!="")Desktop.Ports(udp);return "";}catch(Exception e){return e.Message;}
 }}
 internal bool Matches(string q){
  return new[]{Name,Host,Dns,Ip,Os,Presence,Shared?"Shared":"",Group}.Any(s=>s.IndexOf(q,StringComparison.OrdinalIgnoreCase)>=0);
 }
}
