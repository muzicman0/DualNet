using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using System.IO;
using System.Text.RegularExpressions;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
[assembly: AssemblyTitle("DualNet")]
[assembly: AssemblyVersion("0.6.0.0")]
[assembly: AssemblyProduct("DualNet")]
class Profile {
 internal static string Home="",Network="",Gateway="172.29.239.2",Probe="",Self="",Exempt="";
 internal static int Bits;
 internal static string[] Work={},Targets={};
 static string Root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DualNet");
 static string file=Path.Combine(Root,"desktop.ini");
 static string PF=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
 static string script=Path.Combine(PF,@"DualNetHome\RouteManager.ps1");
 static bool paired {get{return File.Exists(Path.Combine(Root,@"Key\paired"));}}
 internal static bool Ready{get{return paired&&File.Exists(script);}}
 static uint Num(string s){
  IPAddress ip;if(!IPAddress.TryParse(s,out ip)||ip.ToString()!=s||ip.GetAddressBytes().Length!=4)throw new Exception("Use dotted IPv4 addresses.");
  var a=ip.GetAddressBytes();Array.Reverse(a);return BitConverter.ToUInt32(a,0);
 }
 internal static string Str(uint n){var a=BitConverter.GetBytes(n);Array.Reverse(a);return new IPAddress(a).ToString();}
 internal static uint[] Range(string s){
  var p=s.Split('/');int b;
  if(p.Length!=2||!int.TryParse(p[1],out b)||b<8||b>30||p[1]!=b.ToString())throw new Exception("Enter a private IPv4 subnet with a prefix from /8 to /30.");
  uint n=Num(p[0]),end=n+((1u<<(32-b))-1);
  if(end<n||(n&(end-n))!=0||!((n>>24)==10||((n>>20)==0xac1&&b>=12)||((n>>16)==0xc0a8&&b>=16)))throw new Exception("Use a private network address with host bits set to zero.");
  return new[]{n,end};
 }
 internal static void Set(string home,string router,string transit,string self,string special,string primary){
  var range=Range(home);uint p=Num(router),g=Num(transit);
  if(p<=range[0]||p>=range[1])throw new Exception("Router must be a host on the secondary subnet.");
  if((g&3)!=2)throw new Exception("The transit VM must have the second usable address of a /30.");
  var t=Range(Str(g-2)+"/30");
  if(range[0]<=t[1]&&range[1]>=t[0])throw new Exception("Choose a separate transit network.");
  foreach(var ip in new[]{self,special})if(ip!=""&&(Num(ip)>>22)!=401)throw new Exception("Invalid Tailscale IPv4 address.");
  var w=primary.Split(new[]{',',' ',';'},StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
  var list=new List<string>();
  foreach(var prefix in w){
   var r=Range(prefix);if((r[0]<=range[1]&&r[1]>=range[0])||(r[0]<=t[1]&&r[1]>=t[0]))throw new Exception("The primary and secondary networks must not overlap.");
   list.Add(Str(r[0]+1));
  }
  Work=w;Targets=list.ToArray();Home=home;Probe=router;Gateway=transit;Self=self;Exempt=special;
  Network=home.Split('/')[0];Bits=int.Parse(home.Split('/')[1]);
 }
 internal static bool Load(){
  try{var a=File.ReadAllLines(file);Set(a[0],a[1],a[2],a[3],a[4],a[5]);return true;}catch{return false;}
 }
 static void Import(){
  if(!File.Exists(script))return;
  var s=File.ReadAllText(script);
  string cidr=Regex.Match(s,@"DestinationPrefix -eq '([\d./]+)'").Groups[1].Value;
  string gw=Regex.Match(s,@"\$gw='([\d.]+)'").Groups[1].Value;
  string router=Regex.Match(s,@"NextHop -eq '([\d.]+)'").Groups[1].Value;
  string dev=Path.Combine(PF,@"DualNetDevSSH\PeerManager.ps1");
  string legacy=File.Exists(dev)?Regex.Match(File.ReadAllText(dev),@"New-NetRoute -DestinationPrefix '([\d.]+)/32'").Groups[1].Value:"";
  if(router=="0.0.0.0")router=Regex.Matches(s,@"NextHop -eq '([\d.]+)'").Cast<Match>().Last().Groups[1].Value;
  string peers=Path.Combine(PF,@"DualNetDevices\DeviceRoutes.ps1");
  string self="";
  if(File.Exists(peers)) self=Regex.Match(File.ReadAllText(peers),@"-notin '[^']+','([\d.]+)'").Groups[1].Value;
  Set(cidr,router,gw,self,legacy,"");
 }
 static string Discover(){
  var result=new List<string>();
  try{
   var p=Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"route.exe"),"print -4"){UseShellExecute=false,RedirectStandardOutput=true,CreateNoWindow=true});
   foreach(string line in p.StandardOutput.ReadToEnd().Split('\n')){
    var m=Regex.Match(line,@"^\s*([\d.]+)\s+([\d.]+)\s+100\.100\.100\.100\s+");
    if(!m.Success)continue;
    try{var s=m.Groups[1].Value+"/"+Convert.ToString((long)Num(m.Groups[2].Value),2).Count(x=>x=='1');Range(s);result.Add(s);}catch{}
   }
   p.Dispose();
  }catch{}
  return string.Join(", ",result.Distinct());
 }
 internal static void Guide(){Process.Start(new ProcessStartInfo("notepad.exe","\""+Path.Combine(Application.StartupPath,"Guide.txt")+"\""){UseShellExecute=true});}
 internal static bool Wizard(bool first){
  string warning="";
  if(Home=="")try{Import();}catch(Exception e){warning="Import failed. "+e.Message;}
  bool locked=File.Exists(script)||paired;
  using(var f=new Form{Text="DualNet   /   Network setup",Font=new Font("Segoe UI",10),StartPosition=FormStartPosition.CenterScreen,BackColor=Color.White,ForeColor=Color.FromArgb(22,43,65),ClientSize=new Size(650,558),MaximizeBox=false,FormBorderStyle=FormBorderStyle.FixedDialog}){
   Action<string,int,int> label=(s,y,h)=>f.Controls.Add(new Label{Text=s,Bounds=new Rectangle(26,y,596,h)});
   f.Controls.Add(new Label{Text=locked?"Use this gateway":"Set up two networks",Font=new Font("Segoe UI Semibold",19),Bounds=new Rectangle(22,18,600,44)});
   label(warning!=""?warning:locked?"Check the detected settings. Saving here leaves existing gateway services running.":"Keep your primary account in Windows Tailscale. A local Debian guest will connect to your secondary account.",69,50);
   var fields=new List<TextBox>();
   var names=new[]{"Secondary subnet (CIDR)","Router on this subnet","Private gateway VM address","Primary subnets (optional)"};
   var vals=new[]{Home,Probe,Gateway,Work.Length==0?Discover():string.Join(", ",Work)};
   for(int i=0;i<4;i++){
    int y=125+i*44;
    f.Controls.Add(new Label{Text=names[i],Bounds=new Rectangle(26,y,222,27)});
    var b=new TextBox{AccessibleName=names[i],Multiline=i==3,WordWrap=true,ScrollBars=i==3?ScrollBars.Vertical:ScrollBars.None,Text=vals[i],Bounds=new Rectangle(257,y-3,364,i==3?83:30),ReadOnly=i<3&&locked&&Home!="",BackColor=Color.White,ForeColor=f.ForeColor};
    fields.Add(b);f.Controls.Add(b);b.BringToFront();
   }
   label("Separate primary subnets with commas. Use non-overlapping private IPv4 ranges.",348,48);
   var provider=new ComboBox{Bounds=new Rectangle(257,389,364,30),AccessibleName="Gateway setup",DropDownStyle=ComboBoxStyle.DropDownList,Visible=!locked};
   provider.Items.AddRange(new object[]{"Create a Hyper-V VM (Windows 11 Pro)","Use an existing VirtualBox Debian VM"});
   provider.SelectedIndex=0;
   f.Controls.Add(provider);
   if(!locked)label("Gateway setup",392,27);
   label(locked?"To add more secondary subnets or name your tailnets, choose Save and open, then Networks in the dashboard.":"Open Guide for the VM setup steps and private network requirements.",429,49);
   var guide=new Button{Text="Guide",Bounds=new Rectangle(25,488,96,40)};
   guide.Click+=delegate{Guide();};f.Controls.Add(guide);
   var ok=new Button{Text=locked?"Save and open":"Start setup",Bounds=new Rectangle(435,488,186,40),BackColor=Color.Teal,ForeColor=Color.White,FlatStyle=FlatStyle.Flat};
   var resume=new Button{Text="Setup assistant",Bounds=new Rectangle(150,488,172,40),Visible=locked};
   f.Controls.Add(ok);f.Controls.Add(resume);
   EventHandler save=delegate(object sender,EventArgs args){
    try{
     Set(fields[0].Text.Trim(),fields[1].Text.Trim(),fields[2].Text.Trim(),Self,Exempt,fields[3].Text.Replace('\r',' ').Replace('\n',' '));
     Directory.CreateDirectory(Root);
     File.WriteAllLines(file,new[]{Home,Probe,Gateway,Self,Exempt,string.Join(",",Work)},System.Text.Encoding.ASCII);
     if(sender==resume||!locked||!Ready){
      using(var p=Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),"-NoProfile -ExecutionPolicy RemoteSigned -File \""+Path.Combine(Application.StartupPath,"Assistant.ps1")+"\" "+(!locked&&provider.SelectedIndex==1?"Existing":"Start")){UseShellExecute=true})){
       f.Enabled=false;while(!p.WaitForExit(100))Application.DoEvents();f.Enabled=true;
       if(p.ExitCode!=0||!Load()||!paired){MessageBox.Show("Setup is incomplete. Reopen the assistant to continue.");return;}
      }
     }
     f.DialogResult=DialogResult.OK;
    }catch(Exception ex){f.Enabled=true;MessageBox.Show(f,ex.Message,"Network setup");}
   };
   ok.Click+=save;resume.Click+=save;
   return f.ShowDialog()==DialogResult.OK;
  }
 }
}


