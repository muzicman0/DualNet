using System;
using System.IO;
using System.Linq;
using System.Diagnostics;

using System.Reflection;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Windows.Forms;
using Microsoft.Win32;
[assembly:AssemblyTitle("DualNet Setup")]
[assembly:AssemblyProduct("DualNet")]
[assembly:AssemblyVersion("0.7.0.0")]
class Setup:Form {
 const string key=@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\DualNet.Desktop";
 const string version="0.7.0";
 const int ReopenDesktop=10, ReopenTray=11;
 static string pf=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
 static string folder=Path.Combine(pf,"DualNet");
 static string link=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),"DualNet.lnk");
 static string app=Path.Combine(folder,"DualNet.exe");
 static string setup=Path.Combine(folder,"Setup.exe");
 static string[] names=Assembly.GetExecutingAssembly().GetManifestResourceNames().Where(n=>n.StartsWith("dn.")).Select(n=>n.Substring(3)).ToArray();
 static string[] files=names.Concat(new[]{"Setup.exe"}).ToArray();
 static bool admin{get{return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);}}
 [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool MoveFileEx(string src,string dest,int flags);
 static void Safe(string path){
   if((Directory.Exists(path)||File.Exists(path))&&(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new Exception("Refusing a redirected path: "+path);
 }
 static string Hash(Stream s){using(var h=SHA256.Create())return BitConverter.ToString(h.ComputeHash(s));}
 static void Extract(string target){
   if(names.Length<8)throw new Exception("Package incomplete.");
   Directory.CreateDirectory(target);
   foreach(string n in names){
    if(n!=Path.GetFileName(n))throw new Exception("Unexpected file name");
    string p=Path.Combine(target,n);
    using(var s=Assembly.GetExecutingAssembly().GetManifestResourceStream("dn."+n)){
     using(var f=new FileStream(p,FileMode.CreateNew,FileAccess.Write)){s.CopyTo(f);}
     s.Position=0;
     using(var check=File.OpenRead(p)){if(Hash(s)!=Hash(check))throw new IOException("Copy verification failed");}
    }
   }
   File.Copy(Application.ExecutablePath,Path.Combine(target,"Setup.exe"));
 }
 static bool Installed(){using(var k=Registry.LocalMachine.OpenSubKey(key))return k!=null&&String.Equals(k.GetValue("InstallLocation") as string,folder,StringComparison.OrdinalIgnoreCase);}
 static void Register(){
   dynamic w=Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
   dynamic sc=w.CreateShortcut(link);sc.TargetPath=app;sc.WorkingDirectory=folder;sc.IconLocation=app+",0";sc.Save();
   using(var k=Registry.LocalMachine.CreateSubKey(key)){
    k.SetValue("DisplayName","DualNet Desktop");k.SetValue("DisplayVersion",version);
    k.SetValue("InstallLocation",folder);k.SetValue("DisplayIcon",app);
    k.SetValue("UninstallString","\""+setup+"\" /remove");k.SetValue("NoModify",1);k.SetValue("NoRepair",1);
   }
 }
 delegate bool WindowCallback(IntPtr window,IntPtr data);
 [DllImport("user32.dll")] static extern bool EnumWindows(WindowCallback callback,IntPtr data);
 [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window,out uint pid);
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int RegisterWindowMessage(string name);
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr window,int msg,IntPtr w,IntPtr l,uint flags,uint timeout,out IntPtr result);
 internal static string RequestExit(Process process){
   if(process.HasExited)return null;
   int msg=RegisterWindowMessage("DualNet.Desktop.ExitForSetup.v1");
   int reply=0;
   var timer=Stopwatch.StartNew();
   // A hidden tray form has no Process.MainWindowHandle.
   if(msg!=0)EnumWindows(delegate(IntPtr window,IntPtr unused){
    uint pid;GetWindowThreadProcessId(window,out pid);
    if(pid==process.Id){
     IntPtr result;
     if(SendMessageTimeout(window,msg,IntPtr.Zero,IntPtr.Zero,2,1000,out result)!=IntPtr.Zero)
      reply=(int)result;
    }
    return reply==0&&timer.ElapsedMilliseconds<3000;
   },IntPtr.Zero);
   if(reply==2)return "Open DualNet and apply or discard your unsaved device edits.";
   if(reply==3)return "Finish the current DualNet operation and close any open dialogs.";
   if(process.WaitForExit(reply==1?5000:100))return null;
   return "DualNet is still running. In its tray menu choose Exit app (keep routing). Older versions require this once.";
 }
 static string CloseDesktop(ref int relaunch){
   int session=Process.GetCurrentProcess().SessionId;
   foreach(var process in Process.GetProcessesByName("DualNet"))using(process){
    try{
     if(process.HasExited||!process.MainModule.FileName.Equals(app,StringComparison.OrdinalIgnoreCase))continue;
     if(process.SessionId!=session)return "Close DualNet in the other Windows session first.";
     if(relaunch==0)relaunch=process.MainWindowHandle==IntPtr.Zero?ReopenTray:ReopenDesktop;
     var reason=RequestExit(process);
     if(reason!=null)return reason;
    }catch{if(!process.HasExited)return "Windows could not check the running DualNet app. Exit it from the tray menu.";}
   }
   return null;
 }
 // Uninstalling from the installed copy leaves that copy, renamed, until Windows restarts.
 internal static bool Leftover(string path){
   return !File.Exists(path)&&Directory.EnumerateFileSystemEntries(path).All(f=>System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(f),"^Removing-[0-9a-f]{32}\\.exe$"));
 }
 static int Commit(bool remove){
   if(!admin)throw new Exception("Windows administrator approval is required.");
   Safe(folder);Safe(link);
   bool prior=Installed();
   int relaunch=0;
   if(!prior&&(Directory.Exists(folder)&&(remove||!Leftover(folder))||File.Exists(link)||remove))throw new Exception("DualNet is not registered or another application owns the destination. No change made.");
   if(prior){
    foreach(var n in files)Safe(Path.Combine(folder,n));
    while(true){
     string reason=CloseDesktop(ref relaunch);
     if(reason==null)break;
     if(MessageBox.Show(reason+"\n\nRouting stays active. Choose Retry when ready.","DualNet Setup",MessageBoxButtons.RetryCancel,MessageBoxIcon.Information)!=DialogResult.Retry)
       throw new OperationCanceledException();
    }
   }
   if(remove){
    foreach(var n in names.Concat(new[]{"CreateGateway.ps1"})){File.Delete(Path.Combine(folder,n));}
    File.Delete(link);
    Registry.LocalMachine.DeleteSubKey(key);
    if(File.Exists(setup)){
      string old=Path.Combine(folder,"Removing-"+Guid.NewGuid().ToString("N")+".exe");
      File.Move(setup,old);
      try{File.Delete(old);}catch(IOException){MoveFileEx(old,null,4);}catch(UnauthorizedAccessException){MoveFileEx(old,null,4);}
    }
    if(!Directory.EnumerateFileSystemEntries(folder).Any())Directory.Delete(folder);else MoveFileEx(folder,null,4);
    return 0;
   }
   string stage=Path.Combine(pf,"DualNet.Stage."+Guid.NewGuid().ToString("N"));
   string oldDir=stage+".old";
   var moved=new System.Collections.Generic.List<string>();
   var saved=new System.Collections.Generic.List<string>();
   try{
    Extract(stage);Directory.CreateDirectory(oldDir);
     if(!prior)Directory.CreateDirectory(folder);
    foreach(string name in files){
     var path=Path.Combine(folder,name);
     if(File.Exists(path)){File.Move(path,Path.Combine(oldDir,name));saved.Add(name);}
     File.Move(Path.Combine(stage,name),path);moved.Add(name);
    }
    Register();
   }catch{
    foreach(string name in moved)File.Delete(Path.Combine(folder,name));
    foreach(string name in saved)File.Move(Path.Combine(oldDir,name),Path.Combine(folder,name));
    if(!prior){
      if(File.Exists(link))File.Delete(link);
      Registry.LocalMachine.DeleteSubKey(key,false);
      if(Directory.Exists(folder)&&!Directory.EnumerateFileSystemEntries(folder).Any())Directory.Delete(folder);
    }
    throw;
   }finally{
    foreach(var d in new[]{stage,oldDir})if(Directory.Exists(d)){
      foreach(var n in files)try{File.Delete(Path.Combine(d,n));}catch(IOException){}catch(UnauthorizedAccessException){}
      if(!Directory.EnumerateFileSystemEntries(d).Any())Directory.Delete(d);
    }
   }
   return relaunch;
 }
 bool uninstall,complete;
 static void OpenDesktop(bool tray){
   using(Process.Start(new ProcessStartInfo(app, tray?"/tray":""){UseShellExecute=true,WorkingDirectory=folder})){}
 }
 Button go,cancel;
 Label heading,body,details;
 Color navy=Color.FromArgb(20,42,64),accent=Color.FromArgb(0,106,93);
 Label L(string text,int y,int ht,float pt,bool bold){
   var label=new Label{Text=text,Bounds=new Rectangle(32,y,508,ht),Font=new Font(bold?"Segoe UI Semibold":"Segoe UI",pt),ForeColor=navy};
   Controls.Add(label);return label;
 }
 internal Setup(bool remove){
   uninstall=remove;
   ClientSize=new Size(578,416);Text="DualNet Setup";Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);Font=new Font("Segoe UI",10);
   BackColor=Color.White;StartPosition=FormStartPosition.CenterScreen;FormBorderStyle=FormBorderStyle.FixedDialog;MaximizeBox=false;
   L("DUALNET     /     WINDOWS 11     •     x64     /     "+version+" PREVIEW",28,25,9,true).ForeColor=accent;
   bool existing=Installed();
   heading=L(remove?"Remove DualNet Desktop":existing?"Update or repair DualNet":"Install DualNet Desktop",66,50,20,true);
   body=L(remove?"Remove the app and Start menu shortcut. The gateway VM, background routing, SSH keys and network settings will remain.":"Keep two networks within reach. Install the dashboard, tray monitor and gateway setup for all users of this PC.",128,83,11,false);
   details=L(remove?"To turn off routing too, follow the guide before uninstalling.":existing?"Setup closes DualNet after administrator approval and reopens it after the update if it was running. Save or discard any unsaved edits when prompted.":"The app installs in "+folder+".\n\nWindows will request administrator approval. Creating a VM and signing in to Tailscale are separate steps.",221,106,10,false);
   details.ForeColor=Color.FromArgb(72,94,116);
   cancel=new Button{Text="Cancel",Bounds=new Rectangle(247,345,110,43),FlatStyle=FlatStyle.Flat};
   cancel.Click+=delegate{Close();};Controls.Add(cancel);CancelButton=cancel;
   go=new Button{Text=remove?"Remove":existing?"Update / repair":"Install",Bounds=new Rectangle(371,345,174,43),BackColor=accent,ForeColor=Color.White,FlatStyle=FlatStyle.Flat};
   go.Click+=Perform;Controls.Add(go);
 }
 void Perform(object sender,EventArgs args){
  try{
   if(complete){if(!uninstall)OpenDesktop(false);Close();return;}
   go.Enabled=cancel.Enabled=false;UseWaitCursor=true;
   int result;
   using(var p=Process.Start(new ProcessStartInfo(Application.ExecutablePath,uninstall?"/commit-remove":"/commit-install"){UseShellExecute=true,Verb="runas"})){
     p.WaitForExit();
     result=p.ExitCode;
   }
   bool reopen=!uninstall&&(result==ReopenDesktop||result==ReopenTray);
   if(result!=0&&!reopen)return;
   complete=true;
   heading.Text=uninstall?"Desktop removed":"DualNet is installed";
   body.Text=uninstall?"Your gateway and network configuration are unchanged.":"Open DualNet to review an existing configuration or connect another Tailscale network. You can also find it in Start.";
   details.Text=uninstall?"Some files may be removed at the next restart.":"New gateways need Hyper-V or a prepared VirtualBox VM, plus Windows OpenSSH. Keep your primary account connected in Windows.";
   if(uninstall){
     using(var k=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run",true)){
       if(k!=null&&(k.GetValue("DualNetMonitor") as string)=="\""+app+"\" /tray")k.DeleteValue("DualNetMonitor",false);
     }
   }
   go.Text=uninstall?"Finish":"Open DualNet";cancel.Text="Close";cancel.Visible=!uninstall;
   if(reopen){
     OpenDesktop(result==ReopenTray);
     Close();
   }
  }catch(Exception ex){MessageBox.Show(this,ex.Message,"DualNet Setup");}
  finally{go.Enabled=cancel.Enabled=true;UseWaitCursor=false;}
 }
 [STAThread]static int Main(string[] args){
  Application.EnableVisualStyles();
  try{
   if(args.Length==1&&args[0]=="/verify"){
     string d=Path.Combine(Path.GetTempPath(),"DualNetTest-"+Guid.NewGuid().ToString("N"));
     try{Extract(d);AssemblyName.GetAssemblyName(Path.Combine(d,"DualNet.exe"));}
     finally{if(Directory.Exists(d)){foreach(string n in files)File.Delete(Path.Combine(d,n));Directory.Delete(d);}}
     return 0;
   }
   if(args.Length==1&&(args[0]=="/commit-install"||args[0]=="/commit-remove"))return Commit(args[0]=="/commit-remove");
   Application.Run(new Setup(args.Contains("/remove")));return 0;
  }catch(OperationCanceledException){return 1;}
  catch(Exception ex){if(!args.Contains("/verify"))MessageBox.Show(ex.Message,"DualNet Setup");return 1;}
 }
}


