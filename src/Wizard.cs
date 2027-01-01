using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;

static class Wizard {
 // Returns true when a usable profile was saved.
 internal static bool Show(Window owner){
  string warning=Profile.TryImport();
  bool locked=Profile.Installed;
  if(!locked){bool manual;if(Start.Show(owner,out manual))return true;if(!manual)return false;}
  var w=Theme.Window("Wizard");
  if(owner!=null&&owner.IsVisible){w.Owner=owner;w.WindowStartupLocation=WindowStartupLocation.CenterOwner;}
  Func<string,TextBox> box=n=>(TextBox)w.FindName(n);
  TextBox subnet=box("subnet"),router=box("router"),gateway=box("gateway"),primary=box("primary");
  var error=(TextBlock)w.FindName("error");var provider=(ComboBox)w.FindName("provider");
  Button ok=(Button)w.FindName("ok"),resume=(Button)w.FindName("resume"),guide=(Button)w.FindName("guide");
  ((TextBlock)w.FindName("heading")).Text=locked?"Review your networks":"Set up your networks";
  ((TextBlock)w.FindName("intro")).Text=locked?"DualNet found an existing gateway. Saving here doesn't restart or change it."
   :"Your main Tailscale account stays signed in on Windows. A small Debian VM connects to the other one. The user guide covers the VM steps.";
  Action<string> fail=delegate(string s){error.Text=s;error.Visibility=s==""?Visibility.Collapsed:Visibility.Visible;};
  fail(warning);
  subnet.Text=Profile.Home;router.Text=Profile.Probe;gateway.Text=Profile.Gateway;
  primary.Text=Profile.Work.Length==0?Profile.Discover():string.Join(", ",Profile.Work);
  foreach(var b in new[]{subnet,router,gateway})b.IsReadOnly=locked&&Profile.Home!="";
  // A one-click gateway lets this PC ping the whole subnet. A manual one only allows its router.
  if(Profile.OneClick){
   router.IsReadOnly=false;((TextBlock)w.FindName("routerLabel")).Text="Address to test";
   System.Windows.Automation.AutomationProperties.SetName(router,"Address to test on the secondary subnet");
  }
  ((UIElement)w.FindName("providerRow")).Visibility=locked?Visibility.Collapsed:Visibility.Visible;
  resume.Visibility=locked?Visibility.Visible:Visibility.Collapsed;
  ok.Content=locked?"Save":"Start setup";
  bool running=false;
  guide.Click+=delegate{try{Profile.Guide();}catch(Exception e){fail(e.Message);}};
  w.Closing+=delegate(object o,System.ComponentModel.CancelEventArgs e){if(running)e.Cancel=true;};
  RoutedEventHandler save=delegate(object sender,RoutedEventArgs args){
   try{
    fail("");
    Profile.Set(subnet.Text.Trim(),router.Text.Trim(),gateway.Text.Trim(),Profile.Self,Profile.Exempt,primary.Text.Replace('\r',' ').Replace('\n',' '));
    Profile.Save();
    if(sender!=resume&&locked&&Profile.Ready){w.DialogResult=true;return;}
    string action=!locked&&provider.SelectedIndex==1?"Existing":"Start";
    running=true;((UIElement)w.FindName("root")).IsEnabled=false;
    Script.Run("Assistant.ps1",action,true,0,delegate(bool good,string output){
     running=false;((UIElement)w.FindName("root")).IsEnabled=true;
     if(!good||!Profile.Load()||!Profile.Paired)fail("Setup isn't finished. Start it again to continue where you left off.");
     else w.DialogResult=true;
    });
   }catch(Exception e){fail(e.Message);}
  };
  ok.Click+=save;resume.Click+=save;
  Theme.Open++;try{return w.ShowDialog()==true;}finally{Theme.Open--;}
 }
}
