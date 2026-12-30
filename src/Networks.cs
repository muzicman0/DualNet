using System;
using System.Linq;
using System.Drawing;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using System.Collections.Generic;

class Networks:Form {
 static readonly string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DualNet");
 static string names=Path.Combine(root,"names.txt");
 static string policy=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),@"DualNetSubnets\approved.txt");
 internal static string Primary="Work",Secondary="Home";
 internal static void LoadNames(){
  try{var a=File.ReadAllLines(names);if(a.Length==2&&a.All(s=>s.Length>0&&s.Length<=20)){Primary=a[0];Secondary=a[1];}}catch{}
 }
 TextBox first,second;ListView list;Label info;Button apply,upgrade,scan;bool loaded,busy;
 HashSet<string> allowed=new HashSet<string>();
 HashSet<string> existing=new HashSet<string>();
 Color ink=Color.FromArgb(22,43,65),sea=Color.Teal;
 Label L(int x,int y,string s,int width,int h=26){
  var l=new Label{Text=s,UseMnemonic=false,Bounds=new Rectangle(x,y,width,h),ForeColor=ink};Controls.Add(l);return l;
 }
 Button B(int x,int y,string s,int w,EventHandler click){
  var b=new Button{Text=s,Bounds=new Rectangle(x,y,w,36),BackColor=Color.White,ForeColor=sea,FlatStyle=FlatStyle.Flat};b.Click+=click;Controls.Add(b);return b;
 }
 TextBox NameBox(int x,string s){var t=new TextBox{Text=s,MaxLength=20,Bounds=new Rectangle(x,100,228,32)};Controls.Add(t);return t;}
 void Save(){
  if(first.Text.Trim()==""||second.Text.Trim()==""||first.Text.Trim().Equals(second.Text.Trim(),StringComparison.OrdinalIgnoreCase)){MessageBox.Show("Choose two different display names.");return;}
  Directory.CreateDirectory(root);
  File.WriteAllLines(names,new[]{first.Text.Trim(),second.Text.Trim()});
  LoadNames();info.Text="Names saved on this PC. Your Tailscale accounts are unchanged.";
 }
 internal static string[] Approved(){
  try{return File.ReadAllLines(policy).Select(x=>x.Trim()).Where(x=>x.Length>0 && x!=Profile.Home).Distinct().ToArray();}
  catch(FileNotFoundException){return new string[0];}
  catch(DirectoryNotFoundException){return new string[0];}
 }
 internal static string Route(string cidr){
  try{
   uint host=Profile.Range(cidr)[0]+1;
   var r=Paths.Best(Profile.Str(host));
   if(r.bits==0)return "No route";
   if(r.network+"/"+r.bits==cidr&&r.metric==76&&r.hop.ToString()==Profile.Gateway)return "Via DualNet";
   return r.hop.ip==0?"Local path":"Other path";
  }catch{return "Unknown";}
 }
 internal void Fill(string[] live,string[] selected){
  allowed=new HashSet<string>(live);existing=new HashSet<string>(selected);
  list.Items.Clear();
  foreach(var s in allowed.Union(existing).OrderBy(s=>s)){
   var row=new ListViewItem(new[]{s,allowed.Contains(s)?"Advertised":"Missing",Route(s)});
   row.Checked=existing.Contains(s);list.Items.Add(row);
  }
 }
 void Read(bool current){
   Fill(current?File.ReadAllLines(Path.Combine(root,"networks.txt")):new string[0],File.Exists(policy)?File.ReadAllLines(policy):new string[0]);
   loaded=current;apply.Enabled=current;
   info.Text=current?(list.Items.Count==0?"No additional private subnets are active on the gateway.":"Select additional subnets, then apply. Deselect missing entries before saving."):"Discover routes to see the secondary gateway's active private subnets.";
 }
 void Run(string mode){
  if(busy)return;
  try{
   if(mode=="Apply"){
    var wanted=list.CheckedItems.Cast<ListViewItem>().Select(i=>i.Text).ToArray();
    var paths=new List<uint[]>{Profile.Range(Profile.Home)};
    paths.AddRange(Profile.Work.Select(Profile.Range));
    foreach(string s in wanted){
     var r=Profile.Range(s);
     if(!allowed.Contains(s))throw new Exception("Deselect missing route "+s);
     if(paths.Any(q=>q[0]<=r[1]&&r[0]<=q[1]))throw new Exception("Conflicting network: "+s);
     var path=Route(s);if(!existing.Contains(s)&&path!="No route"&&path!="Via DualNet")throw new Exception("Existing route detected for "+s+". Review it first.");
     paths.Add(r);
    }
    if(MessageBox.Show(this,"Replace additional subnets on the gateway and this PC?\n\n"+(wanted.Length==0?"Remove all additional subnets":string.Join("\n",wanted))+"\n\nTCP, unicast UDP and ping will be allowed. The original subnet stays active.","Confirm routes",MessageBoxButtons.OKCancel,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.OK)return;
    File.WriteAllLines(Path.Combine(root,"subnets.next"),wanted,System.Text.Encoding.ASCII);
   }
   busy=true;Enabled=false;info.Text=mode=="List"?"Checking the gateway...":"Waiting for approval...";
   var proc=new Process{StartInfo=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),"-NoProfile -ExecutionPolicy RemoteSigned -File \""+Path.Combine(Application.StartupPath,"Subnets.ps1")+"\" "+mode){UseShellExecute=mode!="List",CreateNoWindow=mode=="List"}};
   proc.EnableRaisingEvents=true;
   proc.Exited+=delegate{BeginInvoke(new Action(delegate{
    busy=false;Enabled=true;Activate();
    try{
      if(proc.ExitCode!=0){loaded=false;apply.Enabled=false;info.Text=mode=="List"?"Could not discover subnets. For an older paired gateway, choose Enable support. Otherwise check SSH.":"Incomplete update. Check both systems, then discover again.";return;}
      if(mode=="Enable"){Run("List");return;}
      Read(true);if(mode=="Apply")info.Text="Settings saved. Allow 10 seconds for route changes.";
    }catch(Exception e){info.Text=e.Message;}finally{proc.Dispose();}
   }));};
   proc.Start();
  }catch(Exception ex){busy=false;Enabled=true;MessageBox.Show(this,ex.Message,"Network settings");}
 }
 public Networks(){
  Text="DualNet   /   Networks";Font=new Font("Segoe UI",10);BackColor=Color.White;ForeColor=ink;
  ClientSize=new Size(704,574);FormBorderStyle=FormBorderStyle.FixedDialog;MaximizeBox=false;StartPosition=FormStartPosition.CenterParent;
  L(23,18,"Tailnet display names",625,43).Font=new Font("Segoe UI Semibold",16);
  L(25,68,"Primary  /  Windows",240);L(274,68,"Secondary  /  Gateway",240);
  first=NameBox(27,Primary);second=NameBox(276,Secondary);
  B(522,94,"Save names",154,delegate{try{Save();}catch(Exception e){info.Text=e.Message;}});
  L(23,156,"Additional secondary subnets",640,41).Font=new Font("Segoe UI Semibold",15);
  L(25,200,"The main subnet "+Profile.Home+" stays managed separately. New routes start disabled.",656,40);
  list=new ListView{Bounds=new Rectangle(27,242,649,192),CheckBoxes=true,View=View.Details,FullRowSelect=true,HeaderStyle=ColumnHeaderStyle.Nonclickable};
  list.Columns.Add("Subnet",254);list.Columns.Add("Gateway",166);list.Columns.Add("Windows path",200);Controls.Add(list);
  info=L(25,446,"",650,51);
  upgrade=B(27,511,"Enable support",159,delegate{Run("Enable");});
  scan=B(197,511,"Discover",128,delegate{Run("List");});
  apply=B(514,511,"Apply subnets",162,delegate{Run("Apply");});apply.ForeColor=Color.White;apply.BackColor=sea;
  Read(false);
  var clock=new Timer{Interval=6000};clock.Tick+=delegate{if(!busy&&loaded)foreach(ListViewItem i in list.Items)i.SubItems[2].Text=Route(i.Text);};
  Shown+=delegate{clock.Start();};FormClosed+=delegate{clock.Dispose();};FormClosing+=delegate(object o,FormClosingEventArgs e){if(busy)e.Cancel=true;};
 }
}
