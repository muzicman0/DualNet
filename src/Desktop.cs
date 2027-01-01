using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing=System.Drawing;
using Forms=System.Windows.Forms;

// The window, its pages and the tray icon. Connections.cs, Devices.cs and Subnets.cs hold the work behind each page.
partial class Desktop {
 internal readonly Window window;
 internal readonly ObservableCollection<NetworkItem> networks=new ObservableCollection<NetworkItem>();
 readonly Forms.NotifyIcon tray=new Forms.NotifyIcon();
 readonly DispatcherTimer clock=new DispatcherTimer{Interval=TimeSpan.FromSeconds(5)};
 readonly string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DualNet");
 readonly string policy=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"DualNetDevices","approved.tsv");
 const string run=@"Software\Microsoft\Windows\CurrentVersion\Run";
 static readonly string exe=Assembly.GetExecutingAssembly().Location;
 readonly bool testing;
 bool busy,closing,pinging;
 Drawing.Icon yes,no,maintenanceIcon;
 Action noticeRun;DateTime noticeUntil;string noticeTopic;

 T Get<T>(string name) where T:class{return (T)window.FindName(name);}
 void OnClick(string name,Action action){Get<ButtonBase>(name).Click+=delegate{action();};}
 static void Show(UIElement e,bool visible){e.Visibility=visible?Visibility.Visible:Visibility.Collapsed;}
 string PathTo(string name){return Path.Combine(root,name);}

 // Problems stay until dismissed or resolved. Everything else fades out on its own.
 void Alert(string text,bool bad=false,string topic=null,string action=null,Action work=null){
  Get<TextBlock>("noticeText").Text=text;noticeTopic=topic;noticeRun=work;
  var icon=Get<TextBlock>("noticeIcon");icon.Text=bad?"\uE7BA":"\uE946";icon.SetResourceReference(TextBlock.ForegroundProperty,bad?"Warn":"Accent");
  var button=Get<Button>("noticeAction");button.Content=action;Show(button,action!=null);
  noticeUntil=bad?DateTime.MaxValue:DateTime.Now.AddSeconds(7);
  Show(Get<Border>("notice"),true);
 }
 void Quiet(string topic=null){if(topic==null||topic==noticeTopic)Show(Get<Border>("notice"),false);}

 internal void Go(string page){
  foreach(var name in new[]{"Overview","Devices","Subnets","Settings"}){
   Show(Get<UIElement>("page"+name),name==page);
   if(name==page)Get<RadioButton>("nav"+name).IsChecked=true;
  }
  if(page=="Subnets")FirstLook();
 }

 internal void State(){
  bool devicesDirty=DevicesDirty,subnetsDirty=SubnetsDirty,idle=!busy&&!devicesDirty&&!subnetsDirty;
  MarkConflicts();
  foreach(var n in networks){
   n.CanToggle=idle&&n.State!="Checking"&&n.State!="Wrong gateway";
   foreach(var s in n.Subnets)s.Editable=(n.Added?n.State=="Connected":found)&&!busy&&!devicesDirty&&s.UsedBy==null;
  }
  var refresh=Get<Button>("refresh");refresh.IsEnabled=idle&&AnyReady;refresh.Content=work=="devices"?"Refreshing...":"Refresh";
  var why=Get<TextBlock>("refreshNote");
  why.Text=busy||Gateway.State=="Checking"?"":devicesDirty||subnetsDirty?"To refresh, apply or discard your changes first.":AnyReady?"":"Refresh is unavailable because "+Gateway.Name+" isn't connected"+(Gateway.Cause==""?".":": "+Gateway.Cause.TrimEnd('.')+".");
  Show(why,why.Text!="");
  var find=Get<Button>("findSubnets");find.IsEnabled=idle&&AnyReady;find.Content=work=="subnets"?"Checking...":"Check for new subnets";
  var item=Get<ListBox>("deviceList").SelectedItem as DeviceItem;var owner=item==null?Gateway:item.Network;
  bool editable=!busy&&!subnetsDirty&&Current(owner);
  Get<UIElement>("editor").IsEnabled=editable;Show(Get<UIElement>("editor"),item!=null&&item.Editable);
  var note=Get<TextBlock>("editorNote");
  note.Text=busy?"":owner.State!="Connected"?"Connect "+owner.Name+" to change access.":subnetsDirty?"Apply or discard your subnet changes first.":!editable?"Refresh the list to change access.":"";
  Show(note,note.Text!=""&&item!=null&&item.Editable);
  Show(Get<UIElement>("saveBar"),devicesDirty||subnetsDirty);
  int count=devicesDirty?devices.Count(d=>d.Dirty):networks.Sum(n=>n.Subnets.Count(s=>s.Dirty));
  Get<TextBlock>("saveText").Text=busy&&work=="apply"?"Applying changes...":count+(devicesDirty?" device":" subnet")+(count==1?" has":"s have")+" unsaved changes";
  Get<Button>("apply").IsEnabled=!busy&&(devicesDirty?devices.All(d=>!d.Dirty||d.Error==""&&Current(d.Network)):subnetsDirty&&networks.All(n=>!n.Subnets.Any(s=>s.Dirty)||n.State=="Connected"&&(n.Added||found)));
  Get<Button>("discard").IsEnabled=!busy;
  var add=Get<Button>("addNetwork");add.IsEnabled=idle&&Gateway.State!="Checking"&&Gateway.State!="Unavailable"&&Gateway.State!="Wrong gateway";Show(add,testing||oneClick);
  foreach(var n in AddedOnes)n.CanChange=idle;
  Get<Button>("upgrade").IsEnabled=Get<Button>("helperUpdate").IsEnabled=Get<Button>("setup").IsEnabled=idle;
  Get<ToggleButton>("optRouter").IsEnabled=idle&&Profile.Ready;
  Get<ToggleButton>("optNames").IsEnabled=Get<ToggleButton>("optUpdates").IsEnabled=idle&&Gateway.State!="Checking"&&Gateway.State!="Unavailable"&&Gateway.State!="Wrong gateway";
  var maintenance=Get<Button>("maintenance");maintenance.IsEnabled=!busy&&!wantDetails;maintenance.Content=wantDetails?"Checking...":"View status";
  Show(Get<UIElement>("settingsDot"),maintenanceAttention);Show(Get<UIElement>("helperPrompt"),helperOld);
 }

 readonly bool oneClick=Profile.OneClick; // Only the gateway VM that setup creates can hold more networks.
 Place place=new Place();bool looking,lookAgain;string wasReady="";
 // Checks which network this PC is on without holding up the window.
 void Locate(bool force=false){
  if(testing||closing)return;
  if(looking){lookAgain|=force;return;}
  looking=true;var last=place;
  ThreadPool.QueueUserWorkItem(delegate{
   Place now=null;try{now=Place.Look(last,force);}catch{} // Keep the last answer.
   window.Dispatcher.BeginInvoke(new Action(delegate{
    looking=false;if(closing)return;
    if(now!=null&&now!=place)At(now);
    if(lookAgain){lookAgain=false;Locate(true);}
   }));
  });
 }
 internal void At(Place now){
  place=now;
  Ask();
  Get<TextBlock>("homeText").Text=place.Home!=null?"You're on it now. DualNet won't ask about other networks."
   :place.Defined?"Already set, so DualNet won't ask about other networks. If this network also leads home, such as Wi-Fi and Ethernet with different routers, add it."
   :"Remember your home router so DualNet can tell being at home from being offline.";
  var button=Get<Button>("homeButton");button.Content=place.Defined?"Add this network":"Remember this network";button.IsEnabled=place.Current!=null;
  Show(button,place.Home==null);Show(Get<UIElement>("homeForget"),place.Defined);
  if(!testing)Poll();
 }
 // Asks only while no home is remembered, once per router, and only when the answer would change something.
 void Ask(){
  bool router=Paths.RouterAtHome;
  Get<TextBlock>("homePromptText").Text=(router?"If you say yes, DualNet uses your router instead of the gateway VM whenever you're here.":"DualNet will show when you're at home.")+" It won't ask on other networks. You can change this in Settings.";
  Show(Get<UIElement>("homePrompt"),place.Likely||place.Unknown&&(router||networks.Any(n=>n.Tone=="warn"||n.Tone=="off")));
 }
 void Remember(bool home){
  if(place.Current==null||testing)return;
  try{Place.Remember(place.Current,home);Show(Get<UIElement>("homePrompt"),false);Locate(true);}catch(Exception e){Alert(e.Message,true);}
 }
 void ForgetHome(){
  if(testing||Theme.Open>0||!Theme.Ask(window,"Forget your home network?",(place.Home==null?"You're not on it now, so you can only add it back once you're home. ":"")+"DualNet will ask again on the next network that could be your home.","Forget"))return;
  try{Place.Forget();Locate(true);}catch(Exception e){Alert(e.Message,true);}
 }
 // Adds or removes the Windows task that uses the home router while at home.
 void UseRouter(bool on){
  if(busy||testing)return;
  busy=true;work="router";Alert("Approve the Windows prompt to continue.",false,"router");State();ShowRouter();
  Script.Run("AtHome.ps1",on?"Enable":"Disable",false,0,delegate(bool success,string output){
   busy=false;work="";if(closing)return;
   if(success)Alert(on?"At home, your router now handles these subnets. Routes can take about 15 seconds to update.":"DualNet uses the gateway VM everywhere again.",false,"router");
   else Alert(output==""?"The at-home setting didn't change.":output,true,"router");
   ShowRouter();Poll();
  });
 }
 // Settings that Networks.ps1 changes on the gateway or in Windows. Files in the data folder show what is on.
 void GatewayOption(string name,string verb,string on,string off){
  Show(Get<UIElement>(name+"Row"),testing||oneClick);
  Get<ToggleButton>(name).Click+=delegate{
   bool want=On(name);ShowGatewayOptions();
   if(busy||testing||Dirty)return;
   generation++;checking=false;busy=true;work="option";
   if(name=="optNames")Alert("Approve the Windows prompt to continue.",false,"option");
   State();
   Script.Run("Networks.ps1",verb+(want?"On":"Off"),false,0,delegate(bool success,string output){
    busy=false;work="";if(closing)return;
    if(success)Alert(want?on:off,false,"option");else Alert(output==""?"The setting didn't change.":output,true,"option");
    maintenanceAfter=DateTime.MinValue;ShowGatewayOptions();Poll();
   });
  };
 }
 void ShowGatewayOptions(){
  if(testing||work=="option")return;
  Get<ToggleButton>("optNames").IsChecked=File.Exists(PathTo("device-names"));
  Get<ToggleButton>("optUpdates").IsChecked=File.Exists(PathTo("auto-update"));
 }
 void ShowRouter(){
  if(work=="router"){Get<TextBlock>("routerText").Text="Waiting for Windows...";return;}
  bool on=Paths.RouterAtHome;string log=on?Paths.AtHomeLog():"";
  Get<ToggleButton>("optRouter").IsChecked=on;
  Get<TextBlock>("routerText").Text=!on?"Sends "+Gateway.Name+" subnets to your home router instead of the gateway VM while you're at home. Your router must be able to reach them. Windows asks for approval."
   :log==""?"The Windows task isn't reporting. Turn this off and on again to repair it.":log;
 }
 static RouteItem Entry(string cidr,string status,string tone){return new RouteItem{Cidr=cidr,Status=status,Tone=tone};}
 static RouteItem AtHome(string cidr,string how){return new RouteItem{Cidr=cidr,Status=how,Tone="ok",Local=true};}
 void Poll(){
  // The primary network uses routes owned by the Windows Tailscale client.
  var primary=networks[0];var routes=new List<RouteItem>();
  for(int i=0;i<Profile.Work.Length;i++){
   bool active=false;
   try{var r=Paths.Best(Paths.work[i]);active=r.hop.ToString()=="100.100.100.100"&&r.network+"/"+r.bits==Profile.Work[i];}catch{}
   bool on=primary.State=="Connected";string how=active?null:place.Direct(Paths.work[i]);
   routes.Add(how!=null?AtHome(Profile.Work[i],how):Entry(Profile.Work[i],!on?"Not connected":active?"Available":"No route from Tailscale",!on?"off":active?"ok":"warn"));
  }
  Describe(primary,routes,false);

  // The gateway network has one main subnet and any number of approved additions.
  bool direct=false,local=false;string main="Waiting for a route",tone="warn";routes=new List<RouteItem>();
  try{
   var r=Paths.Best(Profile.Probe);
   if(Paths.Managed(r)){main="Available";tone="ok";}
   else{
    string log=Paths.Log();DateTime when;
    direct=r.bits==Profile.Bits&&r.hop.ip==0&&log.EndsWith("Verified OPNsense direct on interface "+r.index)
     &&DateTime.TryParse(log.Split(' ')[0],out when)&&Math.Abs((DateTime.Now-when).TotalSeconds)<45;
    string how=direct?"On this local network":place.Direct(Profile.Probe);
    if(how!=null){main=how;tone="ok";local=true;}
    else if(r.bits>0)main=r.bits==Profile.Bits&&r.hop.ip==0?"Local network, not verified":"Another route is in use";
   }
  }catch{main="Route unavailable";}
  bool up=SecondaryReady;
  routes.Add(local?AtHome(Profile.Home,main):Entry(Profile.Home,up?main:"Not connected",up?tone:"off"));
  try{
   foreach(string cidr in Networks.Approved()){
    string status=Networks.Route(cidr);bool ok=status=="Via DualNet";
    string how=ok?null:place.Direct(Profile.Str(Profile.Range(cidr)[0]+1));
    routes.Add(how!=null?AtHome(cidr,how):Entry(cidr,!up?"Not connected":ok?"Available":status=="No route"?"Waiting for a route":status=="Unknown"?"Route unavailable":"Another route is in use",!up?"off":ok?"ok":"warn"));
   }
  }catch{routes.Add(Entry("Additional subnets","The saved list can't be read","warn"));}
  Describe(Gateway,routes,direct);
  PollAdded();
  Ask();ShowRouter();ShowGatewayOptions();

  foreach(var d in devices)if(!d.Missing)d.Path=Route(d);
  string ready=string.Join("|",networks.Where(n=>n.State=="Connected").Select(n=>n.Verb+n.Id));
  if(ready!=wasReady){wasReady=ready;foreach(var d in devices)d.Changed();Filter();}
  Summarize();
  if(started){CheckLinks();Locate();}
  State();
 }

 // Turns a raw connection state into one short sentence.
 internal void Describe(NetworkItem n,List<RouteItem> routes,bool direct){
  // The home router only takes over for the first gateway network, and Tailscale's own routes.
  bool home=direct||place.Home!=null&&!n.Added,settled=true;
  int bad=routes.Count(r=>r.Tone=="warn");string text,tone="warn";
  switch(n.State){
   case "Connected":
    text=bad==0?"Connected":routes.Count==1?"Connected, but its subnet isn't available":"Connected, but "+bad+" of "+routes.Count+" subnets "+(bad==1?"isn't":"aren't")+" available";
    if(bad==0)tone="ok";break;
   case "Disconnected":text="Off";tone="off";break;
   case "Offline":text=place.Online?"Signed in, but can't reach Tailscale":"This PC has no network connection";break;
   case "Sign in":case "Paused (Sign in)":text="Sign-in required";break;
   case "Unavailable":text=n.IsPrimary?"Tailscale isn't responding on this PC":place.GatewayAlive==null?"Gateway isn't responding":place.GatewayAlive==true?"Gateway VM is running, but DualNet can't sign in to it":"Gateway VM is off or unreachable";break;
   case "Different account":text="Signed in with a different account";break;
   case "Wrong gateway":text="The gateway's identity doesn't match";break;
   default:
    if(n.State.StartsWith("Paused"))text="Paused";
    else{text=n.State+"...";tone="busy";settled=false;}
    break;
  }
  // At home the router does the work, so a network that was turned off isn't a problem. A failed one still is: devices need it.
  n.Local=home&&settled&&n.State!="Connected"&&n.State!="Wrong gateway"&&routes.Count>0&&routes.All(r=>r.Local);
  n.Detail=n.Local?"You're at home, so this traffic uses your router instead of DualNet.\nDualNet connection: "+text:"";
  n.Cause=n.State=="Connected"?"":text;
  bool chosen=n.State=="Disconnected"||n.State.StartsWith("Paused");
  if(n.Local){
   text="At home, using your router"+(chosen?"":"  ·  "+(n.State=="Offline"?"can't reach Tailscale":n.Cause.Substring(0,1).ToLowerInvariant()+n.Cause.Substring(1)));
   tone=chosen?"ok":"warn";
  }
  else if(home&&settled)text+="  ·  at home";
  n.Status=text;n.Tone=tone;n.Show(routes);n.Changed();
  foreach(var s in n.Subnets){
   var r=routes.FirstOrDefault(x=>x.Cidr==s.Cidr);
   s.Status=s.Missing?"The gateway no longer offers this subnet. Turn it off to remove it.":r!=null?r.Status:"Not allowed";
   s.Tone=s.Missing?"warn":r!=null?r.Tone:"off";
  }
 }
 internal void Summarize(){
  var trouble=networks.Where(n=>n.Tone=="warn").ToList();var off=networks.Where(n=>n.Tone=="off").ToList();
  bool home=place.Home!=null||networks.Any(n=>n.Local);
  Get<TextBlock>("headline").Text=!place.Online?"This PC is offline":trouble.Count==1?trouble[0].Name+" needs attention":trouble.Count>1?trouble.Count+" networks need attention"
   :networks.Any(n=>n.State=="Checking")?"Checking your networks...":networks.Any(n=>n.Tone=="busy")?"Updating your networks...":home?"You're at home"
   :off.Count==networks.Count?"Your networks are off":off.Count==1?off[0].Name+" is off":off.Count>1?off.Count+" networks are off":"You're connected";
  tray.Icon=maintenanceAttention?maintenanceIcon:networks.All(n=>n.Tone=="ok")?yes:no;
  string summary=(maintenanceAttention?"Maintenance • ":"")+string.Join(" | ",networks.Select(n=>n.Name+" "+(n.Local&&n.Tone=="ok"?"at home":n.State)));
  tray.Text=summary.Substring(0,Math.Min(63,summary.Length));
 }

 void Probe(NetworkItem n){
  if(pinging)return;
  try{
   bool home=place.Direct(Profile.Probe)!=null;
   if(!home&&!Paths.Managed(Paths.Best(Profile.Probe))){n.TestResult="This network isn't reached through DualNet right now.";return;}
   pinging=true;n.TestResult="Testing...";
   var p=new Ping();
   p.PingCompleted+=delegate(object o,PingCompletedEventArgs e){
    pinging=false;
    n.TestResult=e.Error==null&&!e.Cancelled&&e.Reply!=null&&e.Reply.Status==IPStatus.Success?Profile.Probe+" replied in "+e.Reply.RoundtripTime+" ms"+(home?" over your home network":""):"No reply from "+Profile.Probe+(Profile.OneClick?". It may ignore pings. You can test another address in Settings > Network setup.":"");
    p.Dispose();
   };
   p.SendAsync(Profile.Probe,3000,null);
  }catch(Exception e){pinging=false;n.TestResult=e.Message;}
 }

 // A toggle backed by a marker file in the DualNet data folder.
 void Option(string name,string marker,bool onWhenPresent,Action changed=null){
  var box=Get<ToggleButton>(name);
  box.IsChecked=File.Exists(PathTo(marker))==onWhenPresent;
  box.Click+=delegate{
   try{if((box.IsChecked==true)==onWhenPresent)File.WriteAllText(PathTo(marker),"1");else File.Delete(PathTo(marker));if(changed!=null)changed();}
   catch(Exception e){box.IsChecked=!box.IsChecked;Alert(e.Message,true);}
  };
 }
 bool On(string name){return Get<ToggleButton>(name).IsChecked==true;}
 void Settings(){
  Get<ItemsControl>("nameList").ItemsSource=networks;
  foreach(var n in networks)n.PropertyChanged+=delegate{NamesChanged();};
  OnClick("saveNames",delegate{
   try{SaveNames();}catch(Exception e){Alert(e.Message,true);}
  });
  Option("optConfirm","skip-confirmation",false);
  Option("optRecover","retry-gateway",true);
  Option("optRefresh","manual-refresh",false,delegate{next=DateTime.Now;});
  OnClick("homeYes",delegate{Remember(true);});OnClick("homeNo",delegate{Remember(false);});
  OnClick("homeButton",delegate{Remember(true);});OnClick("homeForget",delegate{ForgetHome();});
  Get<ToggleButton>("optRouter").Click+=delegate{UseRouter(!Paths.RouterAtHome);};
  GatewayOption("optNames","Names","Device names are on. New devices can take about 15 seconds.","Device names are off.");
  GatewayOption("optUpdates","Updates","The gateway now updates itself overnight.","Automatic updates are off.");
  var startup=Get<ToggleButton>("optStartup");
  try{using(var key=Registry.CurrentUser.OpenSubKey(run)){
   var old=key==null?null:key.GetValue("DualNetMonitor") as string;
   startup.IsChecked=old!=null&&old.IndexOf(exe,StringComparison.OrdinalIgnoreCase)>=0;
  }}catch{startup.IsEnabled=false;}
  startup.Click+=delegate{
   try{AtSignIn(startup.IsChecked==true);}catch{startup.IsChecked=!startup.IsChecked;Alert("Windows didn't allow the sign-in setting to change.",true);}
  };
  OnClick("maintenance",delegate{if(testing)return;wantDetails=true;State();CheckLinks();});
  foreach(var name in new[]{"upgrade","helperUpdate"})OnClick(name,delegate{if(!testing&&!busy&&!Dirty)Execute("Upgrade",null);});
  Get<TextBlock>("helperText").Text="The gateway still runs the helper from an older version. Updating takes a few minutes, and connections may drop for a few seconds."+(testing||oneClick?" Windows asks for approval.":" It may ask for the Debian password.");
  Get<TextBlock>("upgradeText").Text=testing||oneClick?"Setup normally does this when it updates DualNet. Also installs Tailscale and Debian updates.":"Needed once after some DualNet updates. May ask for the Debian password.";
  OnClick("setup",delegate{
   if(busy||Dirty||!Wizard.Show(window))return;
   LoadSubnets(null);checkAfter=next=DateTime.MinValue;Poll();
  });
  OnClick("guide",delegate{try{Profile.Guide();}catch(Exception e){Alert(e.Message,true);}});
  OnClick("routes",delegate{
   string report=Paths.Report()+"\r\n"+string.Join("\r\n",networks.Select(n=>n.Name+": "+n.State))+"\r\n"+place.Report();
   if(Theme.Ask(window,"Route diagnostics",report,"Copy","Close"))
    try{Clipboard.SetText(report);Alert("Copied. The text includes private addresses.");}catch{Alert("The clipboard is in use. Try again.",true);}
  });
  var version=Assembly.GetExecutingAssembly().GetName().Version;
  Get<TextBlock>("version").Text="DualNet "+version.ToString(3)+" preview"+Built();
 }

 // The compiler's own time stamp, because test builds share a version number.
 static string Built(){
  try{
   using(var f=new BinaryReader(File.OpenRead(Assembly.GetExecutingAssembly().Location))){
    f.BaseStream.Position=0x3C;f.BaseStream.Position=f.ReadInt32()+8;
    return "  ·  built "+new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc).AddSeconds(f.ReadUInt32()).ToLocalTime().ToString("MMM d, h:mm tt");
   }
  }catch{return "";}
 }
 [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
 static Drawing.Icon Badge(int red,int green,int blue){
  using(var bmp=new Drawing.Bitmap(32,32)){
   using(var g=Drawing.Graphics.FromImage(bmp))using(var back=new Drawing.SolidBrush(Drawing.Color.FromArgb(red,green,blue)))using(var pen=new Drawing.Pen(Drawing.Color.White,2.4f))using(var shape=new Drawing.Drawing2D.GraphicsPath()){
    g.SmoothingMode=Drawing.Drawing2D.SmoothingMode.AntiAlias;
    shape.AddArc(1,1,14,14,180,90);shape.AddArc(17,1,14,14,270,90);shape.AddArc(17,17,14,14,0,90);shape.AddArc(1,17,14,14,90,90);shape.CloseFigure();
    g.FillPath(back,shape);g.DrawLine(pen,12,19,20,13);g.DrawEllipse(pen,6,16,7,7);g.DrawEllipse(pen,19,8,7,7);
   }
   IntPtr h=bmp.GetHicon();try{return (Drawing.Icon)Drawing.Icon.FromHandle(h).Clone();}finally{DestroyIcon(h);}
  }
 }
 void Tray(){
  var menu=new Forms.ContextMenuStrip();tray.ContextMenuStrip=menu;
  tray.MouseClick+=delegate(object o,Forms.MouseEventArgs e){if(e.Button==Forms.MouseButtons.Left)Open();};
  // Rebuilt each time so that it always lists the current networks.
  Action fill=delegate{
   menu.Items.Clear();menu.Items.Add("Open DualNet",null,delegate{Open();});menu.Items.Add(new Forms.ToolStripSeparator());
   foreach(var each in networks){
    var n=each;var entry=new Forms.ToolStripMenuItem(n.Name.Replace("&","&&")+"   ("+n.Status.Replace("&","&&")+")",null,delegate{Toggle(n);}){Checked=n.IsOn,Enabled=n.CanToggle};
    menu.Items.Add(entry);
   }
   bool ready=networks.All(n=>n.CanToggle);
   menu.Items.Add("Connect all",null,delegate{All(true);}).Enabled=ready&&networks.Any(n=>n.State!="Connected");
   menu.Items.Add("Disconnect all",null,delegate{All(false);}).Enabled=ready&&networks.Any(n=>CanDisconnect(n.State));
   menu.Items.Add(new Forms.ToolStripSeparator());menu.Items.Add("Exit app (keep routing)",null,delegate{ExitApp();});
  };
  menu.Opening+=delegate(object o,System.ComponentModel.CancelEventArgs e){fill();e.Cancel=false;};
 }

 internal void Open(){
  window.Show();if(window.WindowState==WindowState.Minimized)window.WindowState=WindowState.Normal;
  window.Activate();Tick();
 }
 void Tick(){
  if(closing)return;
  if(DateTime.Now>=noticeUntil)Quiet();
  Poll();
  if(window.IsVisible&&window.WindowState!=WindowState.Minimized&&Profile.Paired&&On("optRefresh")&&!busy&&!Dirty&&Theme.Open==0&&DateTime.Now>=next)Refresh();
 }

 [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int RegisterWindowMessage(string name);
 static readonly int setupExit=RegisterWindowMessage("DualNet.Desktop.ExitForSetup.v1");
 // Setup asks the app to close before it replaces files. 1 = closing, 2 = unsaved edits, 3 = busy.
 IntPtr Hook(IntPtr handle,int message,IntPtr w,IntPtr l,ref bool handled){
  if(setupExit==0||message!=setupExit)return IntPtr.Zero;
  handled=true;
  if(closing)return (IntPtr)1;
  if(Dirty)return (IntPtr)2;
  if(busy||pinging||Theme.Open>0)return (IntPtr)3;
  clock.Stop();closing=true;
  window.Dispatcher.BeginInvoke(new Action(Finish));
  return (IntPtr)1;
 }
 void Finish(){closing=true;clock.Stop();tray.Visible=false;tray.Dispose();Application.Current.Shutdown();}
 void ExitApp(){
  if(Theme.Open>0){Open();return;}
  if(busy){Open();Alert("Wait for the current operation to finish, then exit.");return;}
  if(Dirty&&!Theme.Ask(window,"Discard your changes?","You have changes that haven't been applied.","Discard and exit"))return;
  Finish();
 }

 internal Desktop(bool test=false){
  testing=test;Networks.LoadNames();
  window=Theme.Window("Shell");
  window.Width=Math.Min(window.Width,SystemParameters.WorkArea.Width-40);window.Height=Math.Min(window.Height,SystemParameters.WorkArea.Height-40);
  for(int i=0;i<Networks.Names.Length;i++)networks.Add(new NetworkItem(i,Networks.Names[i]));
  yes=Badge(0,109,95);no=Badge(190,105,20);maintenanceIcon=Badge(114,67,179);
  using(var s=System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("DualNet.ico"))window.Icon=BitmapFrame.Create(s,BitmapCreateOptions.None,BitmapCacheOption.OnLoad);
  foreach(var name in new[]{"Overview","Devices","Subnets","Settings"}){var page=name;Get<RadioButton>("nav"+page).Checked+=delegate{Go(page);};}
  OnClick("noticeClose",delegate{Quiet();});
  OnClick("noticeAction",delegate{var work=noticeRun;Quiet();if(work!=null)work();});
  OnClick("apply",delegate{if(DevicesDirty)ApplyDevices();else ApplySubnets();});
  OnClick("discard",delegate{
   foreach(var d in devices)d.Revert();
   foreach(var s in networks.SelectMany(n=>n.Subnets))s.Selected=s.Original;
   next=DateTime.Now;State();
  });
  var list=Get<ItemsControl>("networkList");list.ItemsSource=networks;
  list.AddHandler(ButtonBase.ClickEvent,new RoutedEventHandler(delegate(object o,RoutedEventArgs e){
   var source=(FrameworkElement)e.OriginalSource;var n=source.DataContext as NetworkItem;string tag=source.Tag as string;
   if(tag=="ToggleNetwork"){
    Toggle(n);
    // The switch follows the real connection, not the click.
    ((ToggleButton)source).GetBindingExpression(ToggleButton.IsCheckedProperty).UpdateTarget();
   }else if(tag=="Ping")Probe(n);
   else if(tag=="Remove")RemoveNetwork(n);
  }));
  Get<ItemsControl>("subnetGroups").ItemsSource=networks;
  if(testing)foreach(var n in networks)n.State="Connected";
  DevicePage();SubnetPage();Settings();Tray();
  window.Closing+=delegate(object o,System.ComponentModel.CancelEventArgs e){if(!closing){e.Cancel=true;window.Hide();}};
  window.PreviewKeyDown+=delegate(object o,KeyEventArgs e){
   if(e.Key==Key.F&&Keyboard.Modifiers==ModifierKeys.Control){Go("Devices");window.UpdateLayout();Get<TextBox>("search").Focus();e.Handled=true;}
  };
  OnClick("addNetwork",delegate{AddNetwork(null);});
  LoadSubnets(null);if(!testing&&oneClick)LoadAdded(false);Poll();
 }
 static void AtSignIn(bool on){
  using(var key=Registry.CurrentUser.CreateSubKey(run)){
   if(on)key.SetValue("DualNetMonitor","\""+exe+"\" /tray");else key.DeleteValue("DualNetMonitor",false);
  }
 }
 bool started;
 void Start(bool hidden){
  var handle=new WindowInteropHelper(window).EnsureHandle(); // Setup needs a window to talk to even in tray mode.
  HwndSource.FromHwnd(handle).AddHook(Hook);
  try{if(File.Exists(Inventory)||File.Exists(PathTo("added-inventory.tsv")))Populate(Inventory,policy);}catch(Exception e){Alert(e.Message,true);}
  started=true;tray.Visible=true;clock.Tick+=delegate{Tick();};clock.Start();
  if(hidden)Poll();else Open();
 }

 [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int process);
 [STAThread] static void Main(string[] args){
  bool first;
  using(var guard=new Mutex(true,@"Local\DualNetDesktopV2",out first))
  using(var show=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\DualNetDesktopShow")){
   // Opening the app again brings the running window forward.
   if(!first){if(!args.Contains("/tray")){AllowSetForegroundWindow(-1);show.Set();}return;}
   var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
   Theme.Start();
   bool fresh=!Profile.Load()||!Profile.Ready;
   if((fresh||args.Contains("/setup"))&&!Wizard.Show(null))return;
   // On by default, but only the first time, so a later choice in Settings stays.
   if(fresh)try{AtSignIn(true);}catch{}
   var desktop=new Desktop();
   app.DispatcherUnhandledException+=delegate(object o,DispatcherUnhandledExceptionEventArgs e){e.Handled=true;desktop.Alert(e.Exception.Message,true);};
   app.SessionEnding+=delegate{desktop.closing=true;};
   ThreadPool.RegisterWaitForSingleObject(show,delegate{app.Dispatcher.BeginInvoke(new Action(delegate{if(!desktop.closing)desktop.Open();}));},null,-1,false);
   desktop.Start(args.Contains("/tray"));
   app.Run();
  }
 }
}
