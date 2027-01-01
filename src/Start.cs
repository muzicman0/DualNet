using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

// One-click setup: creates the gateway VM, signs it in and picks the subnets to reach. Gateway.ps1 does the work.
class Start {
 static readonly string progress=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),@"DualNetGateway\progress.txt");
 readonly Window w=Theme.Window("Start");
 readonly DispatcherTimer timer=new DispatcherTimer(),clock=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
 readonly TextBlock heading,intro,step,error,elapsed,consent;readonly Button ok,other,manual;
 readonly ProgressBar bar;readonly StackPanel subnets,stages;readonly Grid specs;readonly ToggleButton atHome;readonly TextBox primary;
 const string signTitle="Sign in to the other network";
 const string signIn="Your browser opens the Tailscale sign-in page. Use the account for the network you want to add, not the one Windows uses. A private browser window helps if you're already signed in.";
 Action next,second,tick;
 string gate="",address="",link="";
 bool running,opened,closed;
 DateTime clockStart;
 // Each subnet the other network offers, with its switch. The first one that is on becomes the main subnet.
 readonly List<KeyValuePair<string,ToggleButton>> offered=new List<KeyValuePair<string,ToggleButton>>();
 // Where each part begins, in the percentages that Gateway.ps1 reports.
 static readonly int[] starts={0,43,55,60,65};
 static readonly string[] parts={"Download Debian","Prepare the disk","Create the virtual machine","Start it for the first time","Install Tailscale"};
 internal bool Manual;
 // Adding a network to the existing gateway, or signing one in again. Networks.ps1 does that work.
 bool adding,changed;string id="",name="";int empty;NetworkItem again;
 string[] names;List<KeyValuePair<string,string>> used=new List<KeyValuePair<string,string>>();

 internal static bool Show(Window owner,out bool manual){
  var s=new Start();
  if(owner!=null&&owner.IsVisible){s.w.Owner=owner;s.w.WindowStartupLocation=WindowStartupLocation.CenterOwner;}
  s.Check();
  Theme.Open++;
  try{bool done=s.w.ShowDialog()==true;manual=s.Manual;return done;}finally{Theme.Open--;}
 }
 // leftover is a network that was created but not finished.
 internal static bool Add(Window owner,NetworkItem again,string[] names,List<KeyValuePair<string,string>> used,out string leftover){
  var s=new Start();s.w.Owner=owner;s.w.WindowStartupLocation=WindowStartupLocation.CenterOwner;
  s.Adding(again,names,used);
  Theme.Open++;
  try{bool done=s.w.ShowDialog()==true;leftover=!done&&again==null&&s.id!=""?s.id:null;return done;}finally{Theme.Open--;}
 }
 internal void Adding(NetworkItem network,string[] taken,List<KeyValuePair<string,string>> inUse){
  adding=true;again=network;names=taken;used=inUse;w.Title=network==null?"Add a network":"Sign in";See((UIElement)w.FindName("firstOnly"),false);
  if(network!=null){id=network.Id;name=network.Name;SignIn();return;}
  Name("");
 }
 void Name(string trouble){
  Page("Add a network","Connect this PC to another Tailscale network through the gateway you already have. Your other networks stay connected.","Continue",Named,"",null);
  See((UIElement)w.FindName("naming"),true);Fail(trouble);((TextBox)w.FindName("label")).Focus();
 }
 void Named(){
  name=((TextBox)w.FindName("label")).Text.Trim();
  try{
   Desktop.CheckName(name);
   if(names.Contains(name,StringComparer.OrdinalIgnoreCase))throw new Exception("That name is already used.");
  }catch(Exception e){Fail(e.Message);return;}
  // The window can't close until the gateway answers, so that a new network is never forgotten.
  Busy("Preparing the gateway\u2026",false);Fail("");ok.IsEnabled=false;running=true;
  Run("Add -Label \""+name+"\"",delegate(Dictionary<string,string> v){running=false;id=v["id"];SignIn();},delegate(string e){running=false;ok.IsEnabled=true;Name(e);});
 }
 internal Start(){
  Func<string,object> f=w.FindName;
  heading=(TextBlock)f("heading");intro=(TextBlock)f("intro");step=(TextBlock)f("step");error=(TextBlock)f("error");
  ok=(Button)f("ok");other=(Button)f("other");manual=(Button)f("manual");bar=(ProgressBar)f("bar");
  subnets=(StackPanel)f("subnets");stages=(StackPanel)f("stages");specs=(Grid)f("specRows");atHome=(ToggleButton)f("atHome");
  elapsed=(TextBlock)f("elapsed");consent=(TextBlock)f("consent");primary=(TextBox)f("primary");
  ok.Click+=delegate{if(next!=null)next();};other.Click+=delegate{if(second!=null)second();};
  manual.Click+=delegate{Manual=true;w.Close();};
  clock.Tick+=delegate{var t=DateTime.UtcNow-clockStart;elapsed.Text=(int)t.TotalMinutes+":"+t.Seconds.ToString("00");};
  timer.Tick+=delegate{if(tick!=null)tick();};
  // The Windows step can't be cancelled halfway, so the window stays until it ends.
  w.Closing+=delegate(object o,System.ComponentModel.CancelEventArgs e){if(running)e.Cancel=true;};
  w.Closed+=delegate{closed=true;timer.Stop();clock.Stop();};
 }
 static string First(string cidr){try{return Profile.Str(Profile.Range(cidr)[0]+1);}catch{return "";}}
 static void See(UIElement e,bool on){e.Visibility=on?Visibility.Visible:Visibility.Collapsed;}
 // Every page is the same window with different text. Empty button text hides the button.
 void Page(string title,string text,string button,Action go,string side,Action sideGo){
  timer.Stop();tick=null;clock.Stop();elapsed.Text=consent.Text="";
  heading.Text=title;intro.Text=text;ok.Content=button;AutomationProperties.SetName(ok,button);next=go;other.Content=side;second=sideGo;
  See(ok,button!="");See(other,side!="");See(manual,false);
  foreach(var part in new[]{"work","naming","choose","specs","stages"})See((UIElement)w.FindName(part),false);
  Fail("");
 }
 // Marks the button with the Windows shield and says what is about to happen.
 void Asks(){
  string button=(string)ok.Content;
  var icon=new TextBlock{Text="\uEA18",FontSize=14,Margin=new Thickness(0,0,8,0)};icon.SetResourceReference(FrameworkElement.StyleProperty,"Icon");
  var row=new StackPanel{Orientation=Orientation.Horizontal};row.Children.Add(icon);row.Children.Add(new TextBlock{Text=button});
  ok.Content=row;consent.Text="Windows will ask for your permission when you choose "+button+".";
 }
 void Clock(){if(clock.IsEnabled)return;clockStart=DateTime.UtcNow;elapsed.Text="0:00";clock.Start();}
 static TextBlock Line(string text,string style){var t=new TextBlock{Text=text,TextWrapping=TextWrapping.Wrap};if(style!="")t.SetResourceReference(FrameworkElement.StyleProperty,style);return t;}
 static string Size(string bytes){double n;return double.TryParse(bytes,out n)&&n>0?(n/1073741824).ToString(n<10737418240?"0.0":"0")+" GB":"";}
 void Specs(Dictionary<string,string> v){
  string free=Size(Value(v,"free")),memory=Size(Value(v,"memory"));
  string[,] rows={{"Memory","1 GB, reserved while it runs",memory==""?"":"This PC has "+memory},{"Disk space","12 GB during setup, then about 2 GB",free==""?"":free+" free"},
   {"Processor","1 virtual processor",""},{"Download","About 250 MB",""},{"Startup","The VM starts with Windows. The app opens in the tray when you sign in.",""}};
  specs.Children.Clear();specs.RowDefinitions.Clear();
  for(int i=0;i<rows.GetLength(0);i++){
   specs.RowDefinitions.Add(new RowDefinition());
   for(int c=0;c<3;c++){
    var cell=Line(rows[i,c],c==1?"":"Muted");cell.FontSize=13;cell.Margin=new Thickness(c==2?12:0,3,0,3);
    Grid.SetRow(cell,i);Grid.SetColumn(cell,c);if(c==1&&rows[i,2]=="")Grid.SetColumnSpan(cell,2);specs.Children.Add(cell);
   }
  }
  See((UIElement)w.FindName("specs"),true);
 }
 static string Value(Dictionary<string,string> v,string key){string s;return v.TryGetValue(key,out s)?s:"";}
 // Below these limits setup would fail partway, so it says so first.
 static string Short(Dictionary<string,string> v){
  double free,unused;
  if(double.TryParse(Value(v,"free"),out free)&&free<12*1073741824.0)return "Setup needs 12 GB of free space on the Windows drive. Free up some space, then try again.";
  if(double.TryParse(Value(v,"unused"),out unused)&&unused<1.5*1073741824)return "This PC has only "+Size(Value(v,"unused"))+" of memory available right now, and the virtual machine needs 1 GB. Close some apps, then try again.";
  return "";
 }
 void Stage(int percent){
  int now=starts.Count(s=>s<=percent)-1;
  stages.Children.Clear();
  for(int i=0;i<parts.Length;i++){
   bool done=i<now||percent>=100;
   var icon=Line(done?"\uE73E":i==now?"\uE76C":"","Icon");icon.FontSize=12;icon.Width=16;icon.Margin=new Thickness(0,0,10,0);icon.SetResourceReference(TextBlock.ForegroundProperty,done?"Ok":"Accent");
   var text=Line(parts[i],"");if(i==now&&!done)text.FontWeight=FontWeights.SemiBold;else text.SetResourceReference(TextBlock.ForegroundProperty,"Text2");
   AutomationProperties.SetName(text,parts[i]+(done?", done":i==now?", in progress":", not started"));
   var row=new StackPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(0,3,0,3)};row.Children.Add(icon);row.Children.Add(text);stages.Children.Add(row);
  }
  See(stages,true);
 }
 void Fail(string s){error.Text=s;See(error,s!="");}
 void Busy(string text,bool known){
  step.Text=text;bar.IsIndeterminate=!known;bar.Value=0;See((UIElement)w.FindName("work"),true);
 }
 void Every(double seconds,Action action){tick=action;timer.Interval=TimeSpan.FromSeconds(seconds);timer.Start();}
 void Run(string arguments,Action<Dictionary<string,string>> good,Action<string> bad){
  Script.Run(adding?"Networks.ps1":"Gateway.ps1",arguments+(adding&&id!=""?" -Id "+id:"")+(gate==""?"":" -Gate "+gate),false,0,delegate(bool success,string output){
   if(closed)return;
   if(!success){bad(output==""?"Setup stopped unexpectedly. Try again.":output);return;}
   var values=new Dictionary<string,string>{{"state",""},{"id",""},{"gate",""},{"url",""},{"tailnet",""},{"address",""},{"subnets",""},{"free",""},{"memory",""},{"unused",""}};
   foreach(string line in output.Split('\n')){int at=line.IndexOf('=');if(at>0)values[line.Substring(0,at)]=line.Substring(at+1).Trim();}
   good(values);
  });
 }

 void Check(){
  Page("Set up DualNet","Checking this PC\u2026","",null,"",null);Busy("",false);
  Run("Check",Checked,delegate(string e){Page("Set up DualNet","","Try again",Check,"",null);Fail(e);See(manual,true);});
 }
 internal void Checked(Dictionary<string,string> v){
  const string title="Set up DualNet";gate=v["gate"];
  switch(v["state"]){
   case "ready":
    Page(title,"DualNet connects this PC to another Tailscale network while your main one stays signed in on Windows. It uses a small Linux virtual machine, which it downloads and creates for you. That usually takes a few minutes. Then you sign in to the other network and choose its subnets.","Set up",Create,"",null);
    Specs(v);string small=Short(v);
    if(small==""){Asks();break;}
    ok.Content="Try again";AutomationProperties.SetName(ok,"Try again");next=Check;Fail(small);break;
   case "created":SignIn();return;
   case "no-hyperv":
    Page(title,"DualNet needs Hyper-V, a part of Windows that is turned off on this PC. Turning it on requires a restart. After that, DualNet creates a small virtual machine.","Turn on Hyper-V",HyperV,"",null);Specs(v);Asks();break;
   case "no-virtualization":
    Page(title,"Virtualization is turned off in this PC's firmware. Turn on Intel VT-x or AMD-V in the BIOS or UEFI settings, then try again.","Try again",Check,"",null);break;
   case "home-edition":
    Page(title,"Automatic setup needs Hyper-V, which comes with Windows Pro. On Windows Home you can prepare a VirtualBox VM and set it up manually.","Try again",Check,"",null);break;
   case "no-ssh":
    Page(title,"DualNet needs the Windows OpenSSH Client. Add it in Settings > System > Optional features, then try again.","Try again",Check,"",null);break;
   default:
    Page(title,"This PC already has a gateway VM from a manual setup. Continue it manually, or remove it in Hyper-V Manager and delete the DualNetGateway folder in Program Files first.","Try again",Check,"",null);break;
  }
  See(manual,true);
 }
 void HyperV(){
  Page("Turning on Hyper-V","This can take a few minutes.","",null,"",null);Busy("Approve the Windows prompt to continue.",false);running=true;Follow(false);
  Run("EnableHyperV",delegate{running=false;Page("Restart Windows","Hyper-V is on. Restart Windows, then open DualNet again to continue.","Close",w.Close,"",null);},
   delegate(string e){running=false;Checked(State("no-hyperv"));Fail(e);});
 }
 Dictionary<string,string> State(string s){return new Dictionary<string,string>{{"state",s},{"gate",gate}};}
 void Create(){
  Page("Creating the gateway","This usually takes a few minutes. You can keep using your PC, but leave this window open.","",null,"",null);Busy("Approve the Windows prompt to continue.",true);running=true;Stage(0);Follow(true);
  Run("Create",delegate{running=false;SignIn();},delegate(string e){running=false;Checked(State("ready"));Fail(e);});
 }
 // Shows what the elevated step reports. The first report means that Windows got its approval.
 void Follow(bool staged){
  DateTime begun=DateTime.UtcNow;
  Every(0.5,delegate{
   try{if(File.GetLastWriteTimeUtc(progress)>=begun)Progress(File.ReadAllText(progress),staged);}catch(IOException){}catch(UnauthorizedAccessException){}
  });
 }
 internal void Progress(string line,bool staged){
  int at=line.IndexOf('|'),percent;
  if(at<=0||!int.TryParse(line.Substring(0,at),out percent))return;
  Clock();bar.Value=percent;
  string text=line.Substring(at+1);if(text!=step.Text)step.Text=text;
  if(staged)Stage(percent);
 }

 void SignIn(){
  Page(signTitle,signIn,"Open sign-in page",Browse,"",null);
  Busy("Preparing the sign-in page\u2026",false);Clock();ok.IsEnabled=false;link="";opened=false;
  Login(false);
 }
 void Login(bool change){
  changed|=change;
  Run(adding?"Login"+(change?" -Again":""):"Login -Name Secondary"+(change?" -Change":""),delegate(Dictionary<string,string> v){
   Link(v["url"]);Watch();if(!opened&&link!="")Browse();
  },Retry);
 }
 void Retry(string e){Page(signTitle,signIn,"Try again",SignIn,"",null);ok.IsEnabled=true;Fail(e);}
 void Link(string url){if(url!="")link=url;ok.IsEnabled=link!="";}
 void Browse(){
  Uri u;
  if(!Uri.TryCreate(link,UriKind.Absolute,out u)||u.Scheme!="https"||u.Host!="login.tailscale.com"){Fail("The gateway returned an unexpected sign-in address.");return;}
  opened=true;
  try{Process.Start(new ProcessStartInfo(u.AbsoluteUri){UseShellExecute=true});}catch(Exception){Fail("Your browser didn't open. Go to "+u.AbsoluteUri);}
 }
 // Looks at the gateway every few seconds until it has what the next page needs.
 void Watch(){
  Every(3,delegate{
   timer.Stop();
   Run("Poll",Polled,delegate(string e){Fail(e);timer.Start();});
  });
 }
 internal void Polled(Dictionary<string,string> v){
  if(adding&&v["state"]=="Running"){
   if(again!=null&&!changed){w.DialogResult=true;return;} // Signed in again. Its subnets haven't changed.
   if(v["subnets"]!=""||++empty>3){Choose(v);return;} // Subnets can arrive a few seconds after the sign-in.
   Page("Signed in","Signed in to "+v["tailnet"]+".","",null,"",null);Busy("Looking for subnets\u2026",false);Watch();return;
  }
  if(v["state"]=="Running"&&v["subnets"]!=""){Choose(v);return;}
  string title=signTitle,text=signIn,wait="Waiting for you to sign in\u2026";
  Action go=Browse,side=null;string button="Open sign-in page",extra="";
  if(v["state"]=="NeedsMachineAuth"){
   title="Approve the gateway";text="This network asks an admin to approve new devices. Approve the gateway on the Machines page of the Tailscale admin console.";wait="Waiting for approval\u2026";
   button="Open admin console";go=Console;
  }else if(v["state"]=="Same"){
   title=adding?"Already connected":"That's your main network";text="The gateway signed in to "+v["tailnet"]+", which "+(adding?"this PC":"Windows")+" already uses. Sign in again with the account for the network you want to add.";wait="";
   button="Use another account";go=Another;
  }else if(v["state"]=="Different"){
   title="That's a different network";text="This isn't the network that "+name+" was set up for. You can sign in again, or remove "+name+" and add the other network. Signing in again clears its allowed subnets and devices.";wait="";
   button="Sign in again";go=Another;
  }else if(v["state"]=="Running"){
   title="Share a subnet";text="Signed in to "+v["tailnet"]+", but that network doesn't offer a subnet to this gateway yet. In the Tailscale admin console, open the device that shares it and approve its subnet route.";wait="Waiting for a subnet\u2026";
   button="Open admin console";go=Console;extra="Use another account";side=Another;
  }else Link(v["url"]);
  bool same=heading.Text==title;string old=same?error.Text:"";
  if(old.StartsWith("The gateway VM"))old="";
  Page(title,text,button,go,extra,side);Fail(old);
  if(wait!="")Busy(wait,false);
  ok.IsEnabled=button!="Open sign-in page"||link!="";
  if(v["state"]!="Same"&&v["state"]!="Different")Watch();
 }
 void Console(){try{Process.Start(new ProcessStartInfo("https://login.tailscale.com/admin/machines"){UseShellExecute=true});}catch(Exception e){Fail(e.Message);}}
 void Another(){
  Page(signTitle,"Sign in with the account for the network you want to add. A private browser window helps if your browser keeps picking the other account.","Open sign-in page",Browse,"",null);
  Busy("Preparing the sign-in page\u2026",false);Clock();ok.IsEnabled=false;link="";opened=false;Login(true);
 }

 void Choose(Dictionary<string,string> v){
  address=v["address"];
  Page("Choose subnets","Signed in to "+v["tailnet"]+". Turn on the subnets you want to reach through it. You can change them and add single devices later.","Finish",Finish,"",null);if(!adding)Asks();
  ok.IsEnabled=true;
  if(!adding&&primary.Text=="")primary.Text=Profile.Discover();
  offered.Clear();subnets.Children.Clear();
  ToggleButton likely=null;
  foreach(string cidr in v["subnets"].Split(',')){
   string path;
   try{Profile.Range(cidr);path=Networks.Route(cidr);}catch{continue;} // Not a private subnet DualNet can use.
   string note=path=="Local path"?"This PC is on this network now":path=="Other path"?"Windows already has another route to it":"";
   // Only the subnet that overlaps is held back.
   string by=used.Where(u=>Crosses(cidr,new[]{u.Key})).Select(u=>u.Value).FirstOrDefault();
   if(by!=null)note="Already used by "+by;
   var box=new ToggleButton();box.SetResourceReference(FrameworkElement.StyleProperty,"Switch");AutomationProperties.SetName(box,cidr);box.Click+=delegate{Chose();};box.IsEnabled=!adding||by==null&&path!="Other path";
   var text=new StackPanel{VerticalAlignment=VerticalAlignment.Center};text.Children.Add(Line(cidr,""));text.Children.Add(Line(note,"Muted"));
   var row=new DockPanel{MinHeight=36,Margin=new Thickness(0,1,0,1)};DockPanel.SetDock(box,Dock.Right);row.Children.Add(box);row.Children.Add(text);
   subnets.Children.Add(row);offered.Add(new KeyValuePair<string,ToggleButton>(cidr,box));
   if(likely==null&&note==""&&!Crosses(cidr,Listed()))likely=box;
  }
  if(!adding&&likely==null&&offered.Count>0)likely=offered[0].Value;
  if(likely!=null)likely.IsChecked=true;else if(!adding)Fail("This network offers no private subnet that DualNet can use.");
  if(adding&&offered.Count==0)intro.Text="Signed in to "+v["tailnet"]+". It doesn't offer a subnet right now, and that's fine. You can allow single devices on the Devices page. Subnets approved later appear on the Subnets page.";
  else if(adding&&offered.All(o=>!o.Value.IsEnabled))intro.Text="Signed in to "+v["tailnet"]+". Your other networks already use the subnets it offers. You can still add it and allow single devices on the Devices page.";
  See((UIElement)w.FindName("offers"),offered.Count>0);
  Chose();
  See((UIElement)w.FindName("choose"),true);
 }
 // An added network may have no subnets. Windows is only asked when there are routes to add.
 void Chose(){
  int count=Chosen().Count;ok.IsEnabled=adding||count>0;
  if(adding){ok.Content="Finish";consent.Text="";if(count>0||changed&&again!=null)Asks();}
 }
 List<string> Chosen(){return offered.Where(o=>o.Value.IsChecked==true).Select(o=>o.Key).ToList();}
 string[] Listed(){return primary.Text.Split(new[]{',',' ',';','\r','\n'},StringSplitOptions.RemoveEmptyEntries);}
 static bool Crosses(string cidr,IEnumerable<string> others){
  try{var r=Profile.Range(cidr);return others.Select(Profile.Range).Any(q=>q[0]<=r[1]&&r[0]<=q[1]);}catch{return false;}
 }
 void Finish(){
  var chosen=Chosen();
  if(adding){FinishAdded(chosen);return;}
  try{
   Fail("");
   if(chosen.Count>33)throw new Exception("Choose up to 33 subnets.");
   for(int i=0;i<chosen.Count;i++){
    string clash=chosen.Take(i).Concat(Listed()).FirstOrDefault(c=>Crosses(chosen[i],new[]{c}));
    if(clash!=null)throw new Exception(chosen[i]+" overlaps "+clash+(chosen.Contains(clash)?". Turn one of them off.":", which you already reach through the Tailscale app. Turn it off to continue."));
   }
   Profile.Set(chosen[0],First(chosen[0]),gate,address,"",string.Join(",",Listed()));
   Profile.Save();
  }catch(Exception e){Fail(e.Message);return;}
  var form=(UIElement)w.FindName("choose");
  form.IsEnabled=ok.IsEnabled=false;running=true;Busy("Approve the Windows prompt to add the routes.",true);Follow(false);
  Run("Choose -Subnet "+chosen[0]+(chosen.Count>1?" -Extra "+string.Join(",",chosen.Skip(1)):"")+(atHome.IsChecked==true?" -AtHome":""),delegate{
   running=false;
   if(Profile.Load()&&Profile.Ready)w.DialogResult=true;else Stop("Setup isn't finished. Try again.");
  },Stop);
 }
 void FinishAdded(List<string> chosen){
  for(int i=0;i<chosen.Count;i++){
   string clash=chosen.Take(i).FirstOrDefault(c=>Crosses(chosen[i],new[]{c}));
   if(clash!=null){Fail(chosen[i]+" overlaps "+clash+". Turn one of them off.");return;}
  }
  if(chosen.Count==0&&!changed){w.DialogResult=true;return;}
  Fail("");((UIElement)w.FindName("choose")).IsEnabled=ok.IsEnabled=false;running=true;Busy("Approve the Windows prompt to add the routes.",false);
  Run("Subnets"+(chosen.Count==0?"":" -List "+string.Join(",",chosen)),delegate{running=false;w.DialogResult=true;},Stop);
 }
 void Stop(string e){
  running=false;timer.Stop();clock.Stop();elapsed.Text="";((UIElement)w.FindName("choose")).IsEnabled=ok.IsEnabled=true;See((UIElement)w.FindName("work"),false);Fail(e);
 }
}
