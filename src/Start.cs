using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

// One-click setup: creates the gateway VM, signs it in and picks the subnet to reach. Gateway.ps1 does the work.
class Start {
 static readonly string progress=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),@"DualNetGateway\progress.txt");
 readonly Window w=Theme.Window("Start");
 readonly DispatcherTimer timer=new DispatcherTimer();
 readonly TextBlock heading,intro,step,error;readonly Button ok,other,manual;
 readonly ProgressBar bar;readonly ComboBox subnet;readonly TextBox router,primary;
 const string signIn="Your browser opens the Tailscale sign-in page. Use the account for your second network, not the one Windows uses. A private browser window helps if you're already signed in.";
 Action next,second,tick;
 string gate="",address="",link="";
 bool running,opened,closed;
 internal bool Manual;

 internal static bool Show(Window owner,out bool manual){
  var s=new Start();
  if(owner!=null&&owner.IsVisible){s.w.Owner=owner;s.w.WindowStartupLocation=WindowStartupLocation.CenterOwner;}
  s.Check();
  Theme.Open++;
  try{bool done=s.w.ShowDialog()==true;manual=s.Manual;return done;}finally{Theme.Open--;}
 }
 internal Start(){
  Func<string,object> f=w.FindName;
  heading=(TextBlock)f("heading");intro=(TextBlock)f("intro");step=(TextBlock)f("step");error=(TextBlock)f("error");
  ok=(Button)f("ok");other=(Button)f("other");manual=(Button)f("manual");bar=(ProgressBar)f("bar");
  subnet=(ComboBox)f("subnet");router=(TextBox)f("router");primary=(TextBox)f("primary");
  ok.Click+=delegate{if(next!=null)next();};other.Click+=delegate{if(second!=null)second();};
  manual.Click+=delegate{Manual=true;w.Close();};
  subnet.SelectionChanged+=delegate{if(subnet.SelectedItem!=null)router.Text=First((string)subnet.SelectedItem);};
  timer.Tick+=delegate{if(tick!=null)tick();};
  // The Windows step can't be cancelled halfway, so the window stays until it ends.
  w.Closing+=delegate(object o,System.ComponentModel.CancelEventArgs e){if(running)e.Cancel=true;};
  w.Closed+=delegate{closed=true;timer.Stop();};
 }
 static string First(string cidr){try{return Profile.Str(Profile.Range(cidr)[0]+1);}catch{return "";}}
 static void See(UIElement e,bool on){e.Visibility=on?Visibility.Visible:Visibility.Collapsed;}
 // Every page is the same window with different text. Empty button text hides the button.
 void Page(string title,string text,string button,Action go,string side,Action sideGo){
  timer.Stop();tick=null;
  heading.Text=title;intro.Text=text;ok.Content=button;next=go;other.Content=side;second=sideGo;
  See(ok,button!="");See(other,side!="");See(manual,false);
  See((UIElement)w.FindName("work"),false);See((UIElement)w.FindName("choose"),false);Fail("");
 }
 void Fail(string s){error.Text=s;See(error,s!="");}
 void Busy(string text,bool known){
  step.Text=text;bar.IsIndeterminate=!known;bar.Value=0;See((UIElement)w.FindName("work"),true);
 }
 void Every(double seconds,Action action){tick=action;timer.Interval=TimeSpan.FromSeconds(seconds);timer.Start();}
 void Run(string arguments,Action<Dictionary<string,string>> good,Action<string> bad){
  Script.Run("Gateway.ps1",arguments+(gate==""?"":" -Gate "+gate),false,0,delegate(bool success,string output){
   if(closed)return;
   if(!success){bad(output==""?"Setup stopped unexpectedly. Try again.":output);return;}
   var values=new Dictionary<string,string>{{"state",""},{"gate",""},{"url",""},{"tailnet",""},{"address",""},{"subnets",""}};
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
    Page(title,"DualNet connects to your second Tailscale network through a small Linux virtual machine. It downloads and creates that for you, which usually takes a few minutes. Then you sign in to the second network.\n\nYour main network stays signed in on Windows. Windows asks for your approval once to create the gateway and once to add the routes.","Set up",Create,"",null);break;
   case "created":SignIn();return;
   case "no-hyperv":
    Page(title,"DualNet needs Hyper-V, a part of Windows that is turned off on this PC. Turning it on requires a restart.","Turn on Hyper-V",HyperV,"",null);break;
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
  Page("Turning on Hyper-V","This can take a few minutes.","",null,"",null);Busy("Approve the Windows prompt to continue.",false);running=true;
  Run("EnableHyperV",delegate{running=false;Page("Restart Windows","Hyper-V is on. Restart Windows, then open DualNet again to continue.","Close",w.Close,"",null);},
   delegate(string e){running=false;Checked(State("no-hyperv"));Fail(e);});
 }
 Dictionary<string,string> State(string s){return new Dictionary<string,string>{{"state",s},{"gate",gate}};}
 void Create(){
  Page("Creating the gateway","You can keep using your PC. Leave this window open.","",null,"",null);Busy("Approve the Windows prompt to continue.",true);running=true;
  DateTime begun=DateTime.UtcNow;
  Every(0.5,delegate{
   try{if(File.GetLastWriteTimeUtc(progress)>=begun)Progress(File.ReadAllText(progress));}catch(IOException){}catch(UnauthorizedAccessException){}
  });
  Run("Create",delegate{running=false;SignIn();},delegate(string e){running=false;Checked(State("ready"));Fail(e);});
 }
 internal void Progress(string line){
  int at=line.IndexOf('|'),percent;
  if(at>0&&int.TryParse(line.Substring(0,at),out percent)){bar.Value=percent;step.Text=line.Substring(at+1);}
 }

 void SignIn(){
  Page("Sign in to your second network",signIn,"Open sign-in page",Browse,"",null);
  Busy("Preparing the sign-in page\u2026",false);ok.IsEnabled=false;link="";opened=false;
  Login(false);
 }
 void Login(bool change){
  Run("Login -Name Secondary"+(change?" -Change":""),delegate(Dictionary<string,string> v){
   Link(v["url"]);Watch();if(!opened&&link!="")Browse();
  },Retry);
 }
 void Retry(string e){Page("Sign in to your second network",signIn,"Try again",SignIn,"",null);ok.IsEnabled=true;Fail(e);}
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
  if(v["state"]=="Running"&&v["subnets"]!=""){Choose(v);return;}
  string title="Sign in to your second network",text=signIn,wait="Waiting for you to sign in\u2026";
  Action go=Browse,side=null;string button="Open sign-in page",extra="";
  if(v["state"]=="NeedsMachineAuth"){
   title="Approve the gateway";text="This network asks an admin to approve new devices. Approve the gateway on the Machines page of the Tailscale admin console.";wait="Waiting for approval\u2026";
   button="Open admin console";go=Console;
  }else if(v["state"]=="Same"){
   title="That's your main network";text="The gateway signed in to "+v["tailnet"]+", which Windows already uses. Sign in again with the account for your second network.";wait="";
   button="Use another account";go=Another;
  }else if(v["state"]=="Running"){
   title="Share a subnet";text="Signed in to "+v["tailnet"]+", but that network doesn't offer a subnet to this gateway yet. In the Tailscale admin console, open the device that shares it and approve its subnet route.";wait="Waiting for a subnet\u2026";
   button="Open admin console";go=Console;extra="Use another account";side=Another;
  }else Link(v["url"]);
  bool same=heading.Text==title;string old=same?error.Text:"";
  if(old.StartsWith("The gateway VM"))old="";
  Page(title,text,button,go,extra,side);Fail(old);
  if(wait!="")Busy(wait,false);
  ok.IsEnabled=button!="Open sign-in page"||link!="";
  if(v["state"]!="Same")Watch();
 }
 void Console(){try{Process.Start(new ProcessStartInfo("https://login.tailscale.com/admin/machines"){UseShellExecute=true});}catch(Exception e){Fail(e.Message);}}
 void Another(){
  Page("Sign in to your second network","Sign in with the account for your second network. A private browser window helps if your browser keeps picking the other account.","Open sign-in page",Browse,"",null);
  Busy("Preparing the sign-in page\u2026",false);ok.IsEnabled=false;link="";opened=false;Login(true);
 }

 void Choose(Dictionary<string,string> v){
  address=v["address"];
  Page("Choose a subnet","Signed in to "+v["tailnet"]+". Pick the subnet you want to reach through it. You can add more subnets and single devices later.","Finish",Finish,"",null);
  ok.IsEnabled=true;
  subnet.ItemsSource=v["subnets"].Split(',');subnet.SelectedIndex=0;
  if(primary.Text=="")primary.Text=Profile.Discover();
  See((UIElement)w.FindName("choose"),true);
 }
 void Finish(){
  string cidr=(string)subnet.SelectedItem;
  try{
   Fail("");
   Profile.Set(cidr,router.Text.Trim(),gate,address,"",primary.Text.Replace('\r',' ').Replace('\n',' '));
   Profile.Save();
  }catch(Exception e){Fail(e.Message);return;}
  var form=(UIElement)w.FindName("choose");
  form.IsEnabled=ok.IsEnabled=false;running=true;Busy("Approve the Windows prompt to add the routes.",false);
  Run("Choose -Subnet "+cidr,delegate{
   running=false;
   if(Profile.Load()&&Profile.Ready)w.DialogResult=true;else Stop("Setup isn't finished. Try again.");
  },Stop);
 }
 void Stop(string e){
  running=false;((UIElement)w.FindName("choose")).IsEnabled=ok.IsEnabled=true;See((UIElement)w.FindName("work"),false);Fail(e);
 }
}
