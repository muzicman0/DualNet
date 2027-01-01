using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

// Offers new versions of DualNet. Updater.cs does the checking, and Setup does the installing.
partial class Desktop {
 static readonly Version version=Assembly.GetExecutingAssembly().GetName().Version;
 DateTime updateAfter=DateTime.UtcNow.AddSeconds(30);
 Updater.Release update;
 bool updateChecking,updateLater,installing,downloading;
 string updateSaid="Not checked yet";
 string Downloads{get{return PathTo("Update");}}

 void UpdateSettings(){
  Get<TextBlock>("sideVersion").Text="Version "+version.ToString(3);
  bool feed=testing||ReleaseInfo.Feed!=""; // A build without an update address never checks.
  Show(Get<UIElement>("updateSection"),feed);
  Option("optAppUpdates","app-auto-update",true);
  OnClick("updateCheck",delegate{if(!testing)CheckUpdate();});
  OnClick("updateInstall",delegate{Install(false);});
  OnClick("updateLater",delegate{updateLater=true;ShowUpdate();});
  OnClick("updateLink",delegate{updateLater=false;Go("Overview");Get<ScrollViewer>("pageOverview").ScrollToTop();ShowUpdate();});
  tray.BalloonTipClicked+=delegate{if(!closing)Open();};
  ShowUpdate();
 }
 void ShowUpdate(){
  Show(Get<UIElement>("updatePrompt"),update!=null&&(!updateLater||installing));Show(Get<UIElement>("updateLink"),update!=null);
  if(update!=null){
   string name=update.Version.ToString(3);
   Get<TextBlock>("updateTitle").Text="DualNet "+name+" is available";
   Get<TextBlock>("updateNotes").Text=update.Notes;Get<Button>("updateLink").Content="Update to "+name;
  }
  var install=Get<Button>("updateInstall");install.IsEnabled=!installing&&!busy&&!Dirty;
  install.Content=downloading?"Downloading...":installing?"Installing...":"Install and restart";
  Get<Button>("updateLater").IsEnabled=!installing;
  var check=Get<Button>("updateCheck");check.IsEnabled=!updateChecking&&!installing;check.Content=updateChecking?"Checking...":"Check now";
  Get<TextBlock>("updateText").Text=updateSaid;
 }
 void CheckUpdate(){
  if(updateChecking||installing||closing||ReleaseInfo.Feed=="")return;
  updateChecking=true;ShowUpdate();string folder=Downloads;
  ThreadPool.QueueUserWorkItem(delegate{
   Updater.Release found=null;string problem=null;
   try{Updater.Clean(folder);found=Updater.Check(ReleaseInfo.Feed,ReleaseInfo.Key,version);}catch(Exception e){problem=e.Message;}
   window.Dispatcher.BeginInvoke(new Action(delegate{updateChecking=false;if(!closing)Offered(found,problem);}));
  });
 }
 internal void Offered(Updater.Release found,string problem){
  string at=DateTime.Now.ToString("h:mm tt");
  if(problem!=null){
   // An update that was already found stays on offer.
   updateAfter=DateTime.UtcNow.AddMinutes(10);updateSaid="Couldn't check at "+at+". "+problem;
  }else{
   updateAfter=DateTime.UtcNow.AddHours(2);
   bool news=found!=null&&(update==null||update.Version!=found.Version);
   update=found;updateSaid=found==null?"Up to date  \u00b7  checked "+at:"DualNet "+found.Version.ToString(3)+" is available";
   if(news){
    updateLater=false;
    if(!testing&&!On("optAppUpdates")&&!(window.IsVisible&&window.WindowState!=WindowState.Minimized))tray.ShowBalloonTip(5000,"DualNet",updateSaid+".",System.Windows.Forms.ToolTipIcon.Info);
   }
  }
  ShowUpdate();
 }
 // Called every few seconds.
 void WatchUpdates(){
  if(DateTime.UtcNow>=updateAfter)CheckUpdate();
  if(update==null||installing||!On("optAppUpdates")||busy||pinging||Dirty||Theme.Open>0||!SomeoneHere())return;
  // Each version is tried once, so that declining the Windows prompt isn't followed by another.
  string tried=PathTo("app-update-tried"),name=update.Version.ToString(3);
  try{
   if(File.Exists(tried)&&File.ReadAllText(tried).Trim()==name)return;
   File.WriteAllText(tried,name);
  }catch(Exception){return;}
  Install(true);
 }
 void Install(bool alone){
  if(testing||installing||update==null||busy||Dirty||Theme.Open>0)return;
  installing=downloading=true;updateLater=false;Quiet("update");ShowUpdate();
  var release=update;string folder=Downloads;
  ThreadPool.QueueUserWorkItem(delegate{
   string problem=null;
   try{
    using(var file=Updater.Download(release,folder)){
     // Setup asks for approval, closes this app, and opens it again. Reaching the end here means that it didn't.
     using(var p=Process.Start(new ProcessStartInfo(file.Name,"/update"){UseShellExecute=false,WorkingDirectory=folder})){
      window.Dispatcher.BeginInvoke(new Action(delegate{downloading=false;ShowUpdate();}));
      p.WaitForExit();
     }
    }
    problem=alone?"The update wasn't installed. You can install it from the Overview page.":"The update wasn't installed.";
   }catch(Exception e){problem="The update wasn't installed. "+e.Message;}
   window.Dispatcher.BeginInvoke(new Action(delegate{
    installing=downloading=false;if(closing)return;
    Alert(problem,true,"update");ShowUpdate();
   }));
  });
 }
 [StructLayout(LayoutKind.Sequential)] struct LastInput{internal uint Size,Time;}
 [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput info);
 // Windows asks for approval, so there is no point in starting while nobody is at the PC.
 static bool SomeoneHere(){
  var info=new LastInput{Size=8};
  return GetLastInputInfo(ref info)&&unchecked((uint)Environment.TickCount-info.Time)<60000;
 }
}
