using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using Microsoft.Win32;

class Sheet:DataGridView {public Sheet(){DoubleBuffered=true;}}
partial class Desktop:Form {
 static readonly Color ink=Color.FromArgb(21,38,62), slate=Color.FromArgb(84,103,125), ice=Color.FromArgb(242,246,250), hair=Color.FromArgb(219,228,236), sea=Color.FromArgb(0,109,95), blue=Color.FromArgb(49,91,188), gold=Color.FromArgb(159,79,13);
 readonly Sheet grid=new Sheet();
 readonly NotifyIcon tray=new NotifyIcon();
 readonly Timer clock=new Timer();
 readonly ToolTip tip=new ToolTip();
 readonly TextBox search=new TextBox();
 readonly Label notice=new Label(), count=new Label(), stamp=new Label();
 readonly ContextMenuStrip menu=new ContextMenuStrip();
 readonly string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DualNet");
 readonly string policy=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"DualNetDevices","approved.tsv");
 const string run=@"Software\Microsoft\Windows\CurrentVersion\Run";
 static string[] nets {get{return Profile.Work;}}
 string inventory{get{return Path.Combine(root,"inventory.tsv");}}
 bool paired{get{return File.Exists(Path.Combine(root,@"Key\paired"));}}
 bool busy,dirty,loading,fresh,closing,testing,homeOK;
 string pathTitle="Checking gateway";bool directHome;
 string lease="Checking route",lastPing="";
 int workOK=0,homeCount,homeActive;
 bool policyError;
 const int extra=35;
 readonly FlowLayoutPanel leftRoutes=new FlowLayoutPanel(),rightRoutes=new FlowLayoutPanel();
 void ShowRoutes(FlowLayoutPanel panel,List<string> items){
  string key=string.Join("\n",items);
  if((string)panel.Tag==key)return;
  panel.SuspendLayout();
  while(panel.Controls.Count>0){var old=panel.Controls[0];tip.SetToolTip(old,null);old.Dispose();}
  foreach(string item in items){
   string[] pair=item.Split('|');
   bool active=pair[1]=="Windows Tailscale"||pair[1]=="Via DualNet"||pair[1]=="Direct LAN";
   var label=new Label{Text=(active?"●  ":"⚠  ")+pair[0],Font=small,ForeColor=active?sea:gold,
    Size=new Size(Math.Max(130,TextRenderer.MeasureText("⚠  "+pair[0],small).Width+6),22),
    TextAlign=ContentAlignment.MiddleLeft,Margin=Padding.Empty,AccessibleDescription=pair[1]};
   tip.SetToolTip(label,pair[0]+"   "+pair[1]);panel.Controls.Add(label);
  }
  panel.Tag=key;panel.ResumeLayout(true);
 }
 DateTime next=DateTime.MinValue,updated;
 Button networks,refresh,save,ssh,discard,ping,settings;
 Icon yes,no,maintenanceIcon;
 Font bold=new Font("Segoe UI Semibold",10),small=new Font("Segoe UI",9),head=new Font("Segoe UI Semibold",15),title=new Font("Segoe UI Semibold",17);
 static string ip(DataGridViewRow r){return Convert.ToString(r.Cells[2].Value);}
 static bool Legacy(string s){return s==Profile.Exempt;}
 static bool Eligible(string s){
   IPAddress a;if(!IPAddress.TryParse(s,out a)||a.ToString()!=s)return false;
   var b=a.GetAddressBytes();
   return b.Length==4 && b[0]==100 && b[1]>=64 && b[1]<128 && s!=Profile.Self && !Regex.IsMatch(s,@"^100\.(100\.(0|100)|115\.(92|93))\.");
 }
 static string Route(string s){
   try{var r=Paths.Best(s);
    if(r.bits==0)return "No route";
    if(r.bits==32 && r.hop.ToString()==Profile.Gateway && r.metric==(Legacy(s)?74:75))return Legacy(s)?"Dev SSH":"Routed";
    return "Conflict";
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
 static GraphicsPath Round(Rectangle r,int rad){
  var p=new GraphicsPath();int d=rad*2;
  p.AddArc(r.X,r.Y,d,d,180,90);p.AddArc(r.Right-d,r.Y,d,d,270,90);
  p.AddArc(r.Right-d,r.Bottom-d,d,d,0,90);p.AddArc(r.X,r.Bottom-d,d,d,90,90);p.CloseFigure();return p;
 }
 static void Box(Graphics g,Rectangle r,Color c,Color border,int radius){
  using(var p=Round(r,radius))using(var b=new SolidBrush(c))using(var pen=new Pen(border)){g.FillPath(b,p);g.DrawPath(pen,p);}
 }
 static void Caption(Graphics g,string text,Font f,Color c,int x,int y,int w,int h){
  TextRenderer.DrawText(g,text,f,new Rectangle(x,y,w,h),c,TextFormatFlags.Left|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix);
 }
 static void Logo(Graphics g,int x,int y,int size,Color color){
  var state=g.Save();g.TranslateTransform(x,y);g.ScaleTransform(size/40f,size/40f);
  Box(g,new Rectangle(1,1,38,38),color,color,10);
  using(var p=new Pen(Color.White,3)){
   g.DrawLine(p,14,24,26,16);g.DrawEllipse(p,8,20,9,9);g.DrawEllipse(p,23,10,9,9);
  }g.Restore(state);
 }
 [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
 static Icon Badge(Color c){
  using(var bmp=new Bitmap(40,40)){using(var g=Graphics.FromImage(bmp)){g.SmoothingMode=SmoothingMode.AntiAlias;Logo(g,0,0,40,c);}
   IntPtr h=bmp.GetHicon();try{return (Icon)Icon.FromHandle(h).Clone();}finally{DestroyIcon(h);}
  }
 }
 void Card(Graphics g,int left,int width,bool home){
  bool ok=home?(!policyError&&homeActive==homeCount&&homeOK):(nets.Length>0&&workOK==nets.Length);
  Color accent=home?sea:blue;
  Box(g,new Rectangle(left,83,width,122+extra),Color.White,hair,13);
  int x=left+19;
  Box(g,new Rectangle(x,101,33,33),home?Color.FromArgb(224,246,239):Color.FromArgb(231,238,255),Color.Transparent,8);
  using(var pen=new Pen(accent,1.8f)){
    pen.LineJoin=LineJoin.Round;
    if(home)g.DrawPolygon(pen,new[]{new Point(x+7,116),new Point(x+16,108),new Point(x+25,116),new Point(x+25,125),new Point(x+19,125),new Point(x+19,119),new Point(x+14,119),new Point(x+14,125),new Point(x+8,125),new Point(x+8,116)});
    else {g.DrawRectangle(pen,x+7,112,19,13);g.DrawRectangle(pen,x+13,108,7,4);g.DrawLine(pen,x+7,118,x+26,118);}
  }
  Caption(g,home?Networks.Secondary:Networks.Primary,head,ink,x+43,100,width-310,34);
  int px=left+width-240;
  string state=linkState[home?1:0];ok=ok&&state=="Connected";
  Box(g,new Rectangle(px,104,106,26),ok?Color.FromArgb(223,245,236):Color.FromArgb(255,239,218),Color.Transparent,13);
  using(var brush=new SolidBrush(ok?sea:gold))g.FillEllipse(brush,px+11,114,7,7);
  string badge=home?(policyError?"Check list":homeActive+"/"+homeCount+" routes"):workOK+"/"+nets.Length+" routes";
  if(state!="Connected")badge=state.StartsWith("Paused")?"Paused":state=="Disconnected"?"Off":"Check";
  Caption(g,badge,small,ok?sea:gold,px+22,104,83,26);
  Caption(g,state!="Connected"?state+(home?"   •   Debian gateway":"   •   Windows Tailscale"):home?pathTitle+"    •    "+lease:"Windows Tailscale",small,ink,x,138,width-36,24);
 }
 protected override void OnPaint(PaintEventArgs e){
  base.OnPaint(e);var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;
  int w=ClientSize.Width,h=ClientSize.Height,half=(w-64)/2;
  g.FillRectangle(Brushes.White,0,0,w,63);g.DrawLine(Pens.Gainsboro,0,63,w,63);
  Logo(g,24,12,38,sea);Caption(g,"DualNet",title,ink,71,9,130,42);
  Caption(g,"Network overview",Font,slate,196,13,210,36);
  Card(g,24,half,false);Card(g,40+half,half,true);
  Box(g,new Rectangle(24,223+extra,w-48,h-290-extra),Color.White,hair,12);
  Caption(g,Networks.Secondary+" devices",head,ink,42,237+extra,178,36);
  Box(g,new Rectangle(w-416,237+extra,232,36),Color.White,hair,7);
  using(var p=new Pen(slate,1.6f)){g.DrawEllipse(p,w-403,248+extra,11,11);g.DrawLine(p,w-394,258+extra,w-389,263+extra);}
 }
 Button Btn(string text,int width,EventHandler action,bool main=false){
  var b=new Button{Text=text,Size=new Size(width,36),ForeColor=main?Color.White:ink,BackColor=main?sea:Color.White,Font=bold,FlatStyle=FlatStyle.Flat,UseVisualStyleBackColor=false,Cursor=Cursors.Hand};
  b.FlatAppearance.BorderColor=main?sea:hair;b.FlatAppearance.MouseOverBackColor=main?Color.FromArgb(0,89,78):ice;
  b.Click+=action;Controls.Add(b);return b;
 }
 void Place(){
  if(settings==null)return;
  int w=ClientSize.Width,h=ClientSize.Height;
  networks.Location=new Point(w-420,13);ping.Location=new Point(w-288,13);settings.Location=new Point(w-134,13);
  int half=(w-64)/2;
  switches[0].Location=new Point(24+half-126,99);
  switches[1].Location=new Point(40+2*half-126,99);
  leftRoutes.Bounds=new Rectangle(43,162,half-38,66);
  rightRoutes.Bounds=new Rectangle(59+half,162,half-38,66);
  search.Bounds=new Rectangle(w-380,245+extra,188,23);refresh.Location=new Point(w-170,237+extra);
  count.Bounds=new Rectangle(220,239+extra,w-650,33);
  grid.Bounds=new Rectangle(26,288+extra,w-52,36+((h-405-extra-36)/39)*39);
  stamp.Bounds=new Rectangle(42,h-109,w-84,32);
  notice.Bounds=new Rectangle(24,h-57,w-470,48);
  ssh.Location=new Point(w-423,h-50);discard.Location=new Point(w-284,h-50);save.Location=new Point(w-169,h-50);
  Invalidate();
 }
 void Alert(string s,bool bad=false){notice.Text=s;notice.ForeColor=bad?gold:slate;tip.SetToolTip(notice,s);}
 void State(){
  UpdateControls();
  refresh.Enabled=!busy&&!dirty&&SecondaryReady;save.Enabled=dirty&&!busy&&fresh&&SecondaryReady;discard.Enabled=dirty&&!busy;
  ssh.Enabled=SecondaryReady&&grid.CurrentRow!=null && !busy && grid.CurrentRow.Tag!=null && (new[]{"Dev SSH","Routed"}).Contains(Convert.ToString(grid.CurrentRow.Cells[7].Value));
  save.BackColor=save.Enabled?sea:ice;save.FlatAppearance.BorderColor=save.Enabled?sea:hair;
 }
 void Filter(){
  string q=search.Text.Trim();grid.CurrentCell=null;
  int online=0,shown=0,total=0;
  foreach(DataGridViewRow r in grid.Rows){
   total++; if((string)r.Cells[4].Value=="Online")online++;
   r.Visible=(q=="" || r.Cells[1].ToolTipText.IndexOf(q,StringComparison.OrdinalIgnoreCase)>=0 || new[]{1,2,3,4,7}.Any(i=>Convert.ToString(r.Cells[i].Value).IndexOf(q,StringComparison.OrdinalIgnoreCase)>=0));
   if(r.Visible)shown++;
  }
  count.Text=q==""?online+" online  /  "+total+" listed":shown+" of "+total+" devices";
  State();
 }
 internal void Populate(string file,string approved){
  var names=new Dictionary<string,string[]>();
  var metadata=Path.Combine(Path.GetDirectoryName(file),"aliases.tsv");
  if(File.Exists(metadata))foreach(var line in File.ReadAllLines(metadata)){
   var a=line.Split('\t');if(a.Length==4)names[a[0]+"\t"+a[1]]=a;
  }
  var saved=new Dictionary<string,string>();
  if(File.Exists(approved))foreach(string line in File.ReadAllLines(approved)){
    var a=line.Split('\t');if(a.Length==3||a.Length==4)saved[a[0]+"\t"+a[1]]=a[2]+"\t"+(a.Length==4?a[3]:"-");
  }
  string cache=Path.Combine(root,"ports.tsv");
  if(approved==policy&&File.Exists(cache)&&File.GetLastWriteTimeUtc(cache)>=File.GetLastWriteTimeUtc(approved))
    foreach(string line in File.ReadAllLines(cache)){var a=line.Split('\t');if((a.Length==3||a.Length==4)&&saved.ContainsKey(a[0]+"\t"+a[1]))saved[a[0]+"\t"+a[1]]=a[2]+"\t"+(a.Length==4?a[3]:"-");}
  var data=File.ReadAllLines(file).Select(l=>l.Split('\t')).Where(a=>a.Length==5&&Eligible(a[1])&&Regex.IsMatch(a[0],@"^[a-zA-Z0-9_-]{1,80}$")).OrderByDescending(a=>a[4]=="True").ThenBy(a=>a[2]).ToList();
  if(data.Count==0)throw new Exception("No valid peers in the inventory.");
  string selected=grid.CurrentRow==null?null:grid.CurrentRow.Tag as string;int scroll=grid.FirstDisplayedScrollingRowIndex;
  loading=true;
  try{
   grid.Rows.Clear();
   foreach(var a in data){
    string id=a[0]+"\t"+a[1],ports;bool known=saved.TryGetValue(id,out ports),dev=Legacy(a[1]);
    string[] spec=(known?ports:"22\t-").Split('\t');
    int i=grid.Rows.Add(known||dev,a[2],a[1],a[3],a[4]=="True"?"Online":"Offline",spec[0]=="-"?"":spec[0],spec[1]=="-"?"":spec[1],Route(a[1]));
    var row=grid.Rows[i];row.Tag=id;row.ReadOnly=dev;
    string[] meta;
    if(names.TryGetValue(id,out meta)){
     var cell=row.Cells[1];string alias=meta[2].Split('.')[0];
     bool external=meta[3]=="True";
     cell.Tag=external;
     cell.ToolTipText=(external?"Shared device\n":"")+"Tailscale: "+meta[2]+"\nHost: "+a[2];
     bool differs=alias!=""&&!String.Equals(alias,a[2],StringComparison.OrdinalIgnoreCase);
     if(differs||external){
      cell.Value=(alias!=""?alias:a[2])+"\n"+(external?"Shared":"Host")+(differs?" · "+a[2]:"");
      cell.Style.WrapMode=DataGridViewTriState.True;
      row.Height=52;
     }
    }
    if(dev)row.Cells[0].ToolTipText="Managed by the original Dev SSH service";
    saved.Remove(id);
   }
   foreach(var item in saved){
    int i=grid.Rows.Add(false,"Missing or changed ID",item.Key.Split('\t')[1],"-","Review",item.Value.Split('\t')[0],item.Value.Split('\t')[1],"Excluded");
    grid.Rows[i].ReadOnly=true;
   }
   updated=File.GetLastWriteTime(file);dirty=false;Filter();
   foreach(DataGridViewRow r in grid.Rows)if(r.Visible&&selected!=null&&selected==(string)r.Tag)grid.CurrentCell=r.Cells[1];
   if(scroll>0&&scroll<grid.Rows.Count&&grid.Rows[scroll].Visible)grid.FirstDisplayedScrollingRowIndex=scroll;
   stamp.Text="Inventory  "+updated.ToString("MMM d, h:mm tt")+"     •     "+(saved.Count>0?saved.Count+" missing or changed. Review before applying.":"Separate ports with commas. Blank disables that protocol.");
  }finally{loading=false;}
 }


 void Poll(){
  homeOK=false;directHome=false;pathTitle="Home path unavailable";workOK=0;var routes=new List<string>();
   try{var r=Paths.Best(Profile.Probe);homeOK=Paths.Managed(r);
   lease=homeOK?"Lease  "+(r.seconds/60)+"m "+(r.seconds%60)+"s     •     "+(lastPing==""?"Debian gateway":lastPing):r.network+"/"+r.bits+" via "+r.hop;
   pathTitle=homeOK?"Via "+Profile.Gateway:"Waiting for a home route";
   if(!homeOK&&r.bits>0){
    string msg=Paths.Log();DateTime when;var marker="Verified OPNsense direct on interface "+r.index;
    directHome=r.bits==Profile.Bits&&r.hop.ip==0&&msg.EndsWith(marker)&&DateTime.TryParse(msg.Split(' ')[0],out when)&&Math.Abs((DateTime.Now-when).TotalSeconds)<45;
    homeOK=directHome;
    pathTitle=directHome?"Local network":r.bits==Profile.Bits&&r.hop.ip==0?"Local LAN (unverified)":"Other network route detected";
    lease=directHome?"Direct LAN   •   Certificate matched":"DualNet standing by";
   }
  }catch{lease="Route unavailable";}
  for(int i=0;i<nets.Length;i++){
   bool active=false;
   try{var r=Paths.Best(Paths.work[i]);active=r.hop.ToString()=="100.100.100.100"&&r.network+"/"+r.bits==nets[i];}catch{}
   if(linkState[0]!="Connected")active=false;
   if(active)workOK++;
   routes.Add(nets[i]+"|"+(active?"Windows Tailscale":"Expected route unavailable"));
  }
  if(routes.Count==0)routes.Add("No subnets|No configured routes");
  ShowRoutes(leftRoutes,routes);
  routes.Clear();
  routes.Add(Profile.Home+"|"+(directHome?"Direct LAN":homeOK?"Via DualNet":pathTitle));
  homeActive=homeOK?1:0;policyError=false;
  try{
   foreach(string cidr in Networks.Approved()){
    string status=Networks.Route(cidr);
    if(status=="Via DualNet")homeActive++;
    routes.Add(cidr+"|"+status);
   }
  }catch{policyError=true;routes.Add("List unavailable|Cannot read approved subnets");}
  if(!SecondaryReady&&!directHome){
   homeActive=0;
   for(int i=0;i<routes.Count;i++)routes[i]=routes[i].Split('|')[0]+"|"+linkState[1];
  }
  homeCount=routes.Count;
  ShowRoutes(rightRoutes,routes);
  bool allHome=!policyError&&homeActive==homeCount;
  tray.Icon=maintenanceAttention?maintenanceIcon:SecondaryReady&&linkState[0]=="Connected"&&allHome&&(nets.Length>0&&workOK==nets.Length)?yes:no;
  string summary=(maintenanceAttention?"Maintenance • ":"")+Networks.Primary+" "+linkState[0]+" | "+Networks.Secondary+" "+linkState[1];
  tray.Text=summary.Substring(0,Math.Min(63,summary.Length));
  if(IsHandleCreated)CheckLinks();
  foreach(DataGridViewRow r in grid.Rows)if(r.Tag!=null){var current=Route(ip(r));if(current!=(string)r.Cells[7].Value)r.Cells[7].Value=current;}
  State();Invalidate(new Rectangle(0,65,ClientSize.Width,154+extra));
 }
 void Probe(){
  try{
   if(!Paths.Managed(Paths.Best(Profile.Probe))){Alert("Ping skipped. The router is not routed via DualNet.",true);return;}
   ping.Enabled=false;ping.Text="Checking...";
   var p=new Ping();
   p.PingCompleted+=delegate(object obj,PingCompletedEventArgs e){
    lastPing=e.Error==null&&!e.Cancelled&&e.Reply!=null&&e.Reply.Status==IPStatus.Success?"Last ping  "+e.Reply.RoundtripTime+" ms":"Ping unavailable";
    p.Dispose();if(!IsDisposed){ping.Enabled=true;ping.Text="Ping router";Poll();}
   };
   p.SendAsync(Profile.Probe,3000,null);
  }catch(Exception e){ping.Enabled=true;ping.Text="Ping router";Alert(e.Message,true);}
 }
 void Run(string mode){
  if(busy||testing||!SecondaryReady||mode=="Refresh"&&dirty)return;
  bool silent=paired;
  try{
   string script=Path.Combine(Application.StartupPath,"Devices.ps1");
   if(!File.Exists(script))throw new Exception("Devices.ps1 must be beside DualNet.");
   var p=new Process();
   p.StartInfo=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),"-NoProfile "+(silent?"-NonInteractive ":"")+"-ExecutionPolicy RemoteSigned -File \""+script+"\" "+mode){UseShellExecute=!silent,CreateNoWindow=silent};
   p.EnableRaisingEvents=true;
   p.Exited+=delegate{if(IsDisposed)return;BeginInvoke(new Action(delegate{
    busy=false;grid.Enabled=true;refresh.Text="Refresh";next=DateTime.Now.AddMinutes(2);
    try{
     if(p.ExitCode!=0){fresh=false;Alert(mode=="Apply"?"Apply incomplete. Check both systems. Discard edits and refresh.":"Refresh failed. Check SSH pairing. Showing last known inventory.",true);return;}
     Populate(inventory,policy);fresh=true;
     Alert(mode=="Apply"?"Saved. Route changes may take 10 seconds.":"Inventory refreshed. Select a routed device to open SSH.");
    }catch(Exception e){fresh=false;Alert(e.Message,true);}finally{p.Dispose();State();}
   }));};
   busy=true;grid.Enabled=false;State();refresh.Text=mode=="Apply"?"Saving...":"Refreshing...";
   Alert(mode=="Apply"?"Saving gateway and Windows settings...":"Reading devices from the gateway...");p.Start();
  }catch(Exception e){busy=false;grid.Enabled=true;State();refresh.Text="Refresh";Alert(e.Message,true);}
 }
 internal string[] Plan(){
  grid.EndEdit();var rows=new List<string>();
  foreach(DataGridViewRow r in grid.Rows){
   if(r.ReadOnly||!(bool)r.Cells[0].Value)continue;
   string path=Route(ip(r));if(path=="Conflict"||path=="Unknown")throw new Exception("Review existing route for "+ip(r)+" before enabling.");
   string tcp=Convert.ToString(r.Cells[5].Value).Trim(),udp=Convert.ToString(r.Cells[6].Value).Trim();
   if(tcp==""&&udp=="")throw new Exception("Enter at least one TCP or UDP port for "+ip(r));
   rows.Add(r.Tag+"\t"+(tcp==""?"-":Ports(tcp))+"\t"+(udp==""?"-":Ports(udp)));
  }
  return rows.ToArray();
 }
 void Apply(){
  if(!fresh||busy||!dirty)return;
  if(!paired){Alert("Pair the gateway before saving.",true);return;}
  try{
   var list=Plan();string summary=string.Join("\n",list.Select(line=>line.Split('\t')[1]+"   TCP "+line.Split('\t')[2]+"   UDP "+line.Split('\t')[3]));
   if(MessageBox.Show(this,"Replace the managed device list with the following entries, including filtered rows?\n\n"+(summary==""?"No additional peers":summary)+"\n\nUnchecked and missing peers lose access. The home LAN stays unchanged.","Confirm device changes",MessageBoxButtons.OKCancel,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.OK)return;
   File.WriteAllLines(Path.Combine(root,"pending.tsv"),list,System.Text.Encoding.ASCII);Run("Apply");
  }catch(Exception e){MessageBox.Show(this,e.Message,"Review settings");}
 }
 void Launch(){
  var r=grid.CurrentRow;if(r==null||r.Tag==null)return;
  string s=ip(r);
  string user;ushort n;
  using(var d=new Form{Text="Open SSH",Font=Font,ClientSize=new Size(424,205),FormBorderStyle=FormBorderStyle.FixedDialog,StartPosition=FormStartPosition.CenterParent,MaximizeBox=false,MinimizeBox=false,ShowInTaskbar=false,BackColor=ice}){
   var u=new TextBox{Bounds=new Rectangle(20,88,260,28),MaxLength=64};
   var port=new NumericUpDown{Bounds=new Rectangle(300,88,101,28),Minimum=1,Maximum=65535,Value=22};
   var connect=new Button{Text="Connect",Bounds=new Rectangle(294,147,108,36),DialogResult=DialogResult.OK,BackColor=sea,ForeColor=Color.White,FlatStyle=FlatStyle.Flat};
   var cancel=new Button{Text="Cancel",Bounds=new Rectangle(183,147,100,36),DialogResult=DialogResult.Cancel};
   d.Controls.AddRange(new Control[]{u,port,connect,cancel,new Label{Text=r.Cells[1].Value+"   /   "+s,UseMnemonic=false,AutoEllipsis=true,Bounds=new Rectangle(18,16,388,31),Font=bold},new Label{Text="Username",Bounds=new Rectangle(18,59,160,24)},new Label{Text="Port",Bounds=new Rectangle(297,59,93,24)}});
   d.AcceptButton=connect;d.CancelButton=cancel;
   connect.Enabled=false;
   u.TextChanged+=delegate{connect.Enabled=Regex.IsMatch(u.Text,@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}$");};
   if(d.ShowDialog(this)!=DialogResult.OK)return;
   user=u.Text;n=(ushort)port.Value;
  }
  if(!new[]{"Routed","Dev SSH"}.Contains(Route(s))){Alert("SSH cancelled. The selected path has changed.",true);return;}
  try{Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,@"OpenSSH\ssh.exe"),"-p "+n+" "+user+"@"+s){UseShellExecute=true});}catch(Exception e){Alert(e.Message,true);}
 }
 void Open(){Show();WindowState=FormWindowState.Normal;Activate();Poll();}
 [System.Runtime.InteropServices.DllImport("user32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
 static extern int RegisterWindowMessage(string name);
 static readonly int setupExit=RegisterWindowMessage("DualNet.Desktop.ExitForSetup.v1");
 protected override void WndProc(ref Message m){
  if(setupExit!=0 && m.Msg==setupExit){
   if(closing){m.Result=(IntPtr)1;return;}
   if(dirty||grid.IsCurrentCellDirty){m.Result=(IntPtr)2;return;}
   if(busy||!ping.Enabled||Application.OpenForms.Count>1||!Enabled||!IsHandleCreated){
    m.Result=(IntPtr)3;return;
   }
   clock.Stop();
   closing=true;
   BeginInvoke(new Action(ExitApp));
   m.Result=(IntPtr)1;return;
  }
  base.WndProc(ref m);
 }
 void ExitApp(){
  if(busy){Alert("Please wait for the current operation to finish.");return;}
  if(dirty&&MessageBox.Show(this,"Discard unsaved device edits and exit?","DualNet",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;
  closing=true;tray.Visible=false;Close();Application.ExitThread();
 }
 void Menus(){
  menu.Items.Add("Open DualNet",null,delegate{Open();});
  Connections();
  menu.Items.Add("Network setup",null,delegate{if(!busy&&!dirty)Profile.Wizard(false);else Alert("Save or discard edits and wait for refresh.");});
  menu.Items.Add("User guide",null,delegate{Profile.Guide();});
  menu.Items.Add("Route details",null,delegate{MessageBox.Show(this,Paths.Report(),"Windows routes and last manager update");});
  menu.Items.Add("Copy diagnostics",null,delegate{try{Clipboard.SetText(Paths.Report());Alert("Route diagnostics copied, including private IPs.");}catch{Alert("Clipboard unavailable.",true);}});
  menu.Items.Add(new ToolStripSeparator());
  var startup=new ToolStripMenuItem("Start DualNet at sign-in");
  try{using(var key=Registry.CurrentUser.OpenSubKey(run)){
   var old=key==null?null:key.GetValue("DualNetMonitor") as string;
   startup.Checked=old!=null&&old.IndexOf(Application.ExecutablePath,StringComparison.OrdinalIgnoreCase)>=0;
   if(old!=null&&!startup.Checked)startup.Text="Use this app at sign-in";
  }}catch{startup.Enabled=false;}
  startup.Click+=delegate{
   try{using(var key=Registry.CurrentUser.CreateSubKey(run)){
    if(startup.Checked)key.DeleteValue("DualNetMonitor",false);
    else key.SetValue("DualNetMonitor","\""+Application.ExecutablePath+"\" /tray");
    startup.Checked=!startup.Checked;startup.Text="Start DualNet at sign-in";
   }}catch{Alert("Unable to change sign-in setting.",true);}
  };
  menu.Items.Add(startup);
  var auto=new ToolStripMenuItem("Refresh every 2 minutes"){Checked=paired,Enabled=paired,CheckOnClick=true};
  auto.CheckedChanged+=delegate{next=DateTime.Now;};
  menu.Items.Add(auto);
  menu.Items.Add("Hide to tray",null,delegate{Hide();});
  menu.Items.Add("Exit app (keep routing)",null,delegate{ExitApp();});
  tray.ContextMenuStrip=menu;tray.MouseClick+=delegate(object o,MouseEventArgs e){if(e.Button==MouseButtons.Left)Open();};
  clock.Interval=5000;clock.Tick+=delegate{
   Poll();if(Visible&&WindowState!=FormWindowState.Minimized&&paired&&auto.Checked&&!busy&&!dirty&&!grid.IsCurrentCellInEditMode&&DateTime.Now>=next)Run("Refresh");
  };
 }
 void BuildGrid(){
  grid.BackgroundColor=Color.White;grid.BorderStyle=BorderStyle.None;grid.AllowUserToAddRows=false;grid.AllowUserToDeleteRows=false;
  grid.AllowUserToResizeRows=false;grid.RowHeadersVisible=false;grid.MultiSelect=false;grid.SelectionMode=DataGridViewSelectionMode.FullRowSelect;
  grid.EnableHeadersVisualStyles=false;grid.ColumnHeadersBorderStyle=DataGridViewHeaderBorderStyle.None;grid.CellBorderStyle=DataGridViewCellBorderStyle.SingleHorizontal;
  grid.ColumnHeadersDefaultCellStyle=new DataGridViewCellStyle{BackColor=ice,SelectionBackColor=ice,ForeColor=slate,Font=bold,Padding=new Padding(6,0,0,0)};
  grid.DefaultCellStyle.Padding=new Padding(6,0,0,0);grid.DefaultCellStyle.SelectionBackColor=Color.FromArgb(224,243,240);grid.DefaultCellStyle.SelectionForeColor=ink;
  grid.RowTemplate.Height=39;grid.ColumnHeadersHeight=36;grid.GridColor=hair;
  grid.Columns.Add(new DataGridViewCheckBoxColumn{HeaderText="Use",Width=55});
  foreach(string s in new[]{"Device","Address","OS","Peer","TCP ports","UDP ports","Route"})grid.Columns.Add(s,s);
  int[] widths={51,175,143,80,83,129,129,101};
  for(int i=1;i<8;i++){grid.Columns[i].Width=widths[i];grid.Columns[i].ReadOnly=i!=5&&i!=6;}
  grid.Columns[1].AutoSizeMode=DataGridViewAutoSizeColumnMode.Fill;grid.Columns[1].MinimumWidth=134;
  grid.Columns[5].DefaultCellStyle.BackColor=Color.FromArgb(248,251,253);
  grid.Columns[6].DefaultCellStyle.BackColor=Color.FromArgb(243,250,248);grid.Columns[1].DefaultCellStyle.Font=bold;
  grid.CellFormatting+=delegate(object o,DataGridViewCellFormattingEventArgs e){
   if(e.ColumnIndex!=4&&e.ColumnIndex!=7)return;
   string v=Convert.ToString(e.Value);
   var c=v=="Online"||v=="Routed"||v=="Dev SSH"?sea:v=="Conflict"||v=="Excluded"||v=="Review"?gold:slate;
   e.CellStyle.ForeColor=c;e.CellStyle.SelectionForeColor=c;
  };
  grid.CurrentCellDirtyStateChanged+=delegate{if(grid.IsCurrentCellDirty&&grid.CurrentCell.ColumnIndex==0)grid.CommitEdit(DataGridViewDataErrorContexts.Commit);};
  grid.CellValueChanged+=delegate(object o,DataGridViewCellEventArgs e){
   if(!loading&&e.RowIndex>=0&&(e.ColumnIndex==0||(e.ColumnIndex==5||e.ColumnIndex==6))){dirty=true;State();Alert("Unsaved edits. Automatic refresh is paused.");}
  };
  grid.CellBeginEdit+=delegate(object o,DataGridViewCellCancelEventArgs e){if(!fresh||busy){e.Cancel=true;Alert("Refresh devices before editing.",true);}};
  grid.CurrentCellDirtyStateChanged+=delegate{if(!loading&&grid.IsCurrentCellDirty&&(grid.CurrentCell.ColumnIndex==5||grid.CurrentCell.ColumnIndex==6)){dirty=true;State();Alert("Unsaved edits. Automatic refresh is paused.");}};
  grid.SelectionChanged+=delegate{if(!loading)State();};
  grid.CellDoubleClick+=delegate(object o,DataGridViewCellEventArgs e){if(e.RowIndex>=0&&e.ColumnIndex==1&&ssh.Enabled)Launch();};
  grid.CellClick+=delegate(object o,DataGridViewCellEventArgs e){if(e.RowIndex>=0&&(e.ColumnIndex==5||e.ColumnIndex==6))grid.BeginEdit(true);};
  Controls.Add(grid);
 }
 public Desktop(bool test=false){
  Networks.LoadNames();testing=test;DoubleBuffered=true;Text="DualNet   /   Preview 0.7.0";BackColor=ice;ForeColor=ink;Font=new Font("Segoe UI",10);StartPosition=FormStartPosition.CenterScreen;
  MinimumSize=new Size(960,605);var area=Screen.PrimaryScreen.WorkingArea;
  ClientSize=new Size(Math.Min(area.Width-55,1110),Math.Min(area.Height-85,805));
  yes=Badge(sea);no=Badge(gold);maintenanceIcon=Badge(Color.FromArgb(114,67,179));Icon=yes;
  foreach(var l in new[]{stamp,count,notice}){l.AutoEllipsis=true;l.TextAlign=ContentAlignment.MiddleLeft;l.Font=small;l.ForeColor=slate;l.BackColor=l==notice?ice:Color.White;Controls.Add(l);}
  search.BorderStyle=BorderStyle.None;search.AccessibleName="Search devices";search.TextChanged+=delegate{Filter();};
  search.KeyDown+=delegate(object o,KeyEventArgs e){if(e.KeyCode==Keys.Escape){search.Clear();e.SuppressKeyPress=true;}};
  Controls.Add(search);tip.SetToolTip(search,"Filter by Tailscale name, host name, IP, OS or status");
  ping=Btn("Ping router",144,delegate{Probe();});
  refresh=Btn("Refresh",128,delegate{Run("Refresh");});
  ssh=Btn("Open SSH",127,delegate{Launch();});
  discard=Btn("Discard",103,delegate{try{Populate(inventory,policy);Alert("Edits discarded.");next=DateTime.Now;}catch(Exception ex){Alert(ex.Message,true);}});
  save=Btn("Apply changes",145,delegate{Apply();},true);
  networks=Btn("Networks",122,delegate{if(!SecondaryReady){Alert("Connect the gateway first.");return;}if(busy||dirty){Alert("Wait for refresh or save edits first.");return;}clock.Stop();try{using(var win=new Networks())win.ShowDialog(this);}finally{clock.Start();Poll();Invalidate();}}); settings=Btn("Menu  ▾",110,delegate{menu.Show(settings,new Point(0,settings.Height));});
  foreach(var panel in new[]{leftRoutes,rightRoutes}){
   panel.AutoScroll=true;panel.BackColor=Color.White;Controls.Add(panel);
  }
  BuildGrid();Menus();Place();Resize+=delegate{Place();};Poll();
  stamp.Text="Refresh devices to load the gateway inventory.";
  Alert("No changes are made until you choose Apply changes.");
  if(!testing){
   try{if(File.Exists(inventory))Populate(inventory,policy);}catch(Exception ex){Alert(ex.Message,true);}
   if(!paired)Alert("Refresh manually to sign in to the gateway.");
   tray.Visible=true;clock.Start();HandleCreated+=delegate{CheckLinks();};
   Shown+=delegate{if(paired&&DateTime.Now>=next)Run("Refresh");};
  }
  FormClosing+=delegate(object o,FormClosingEventArgs e){if(!closing&&e.CloseReason==CloseReason.UserClosing){e.Cancel=true;Hide();}};
 }
 protected override void Dispose(bool disposing){
  if(disposing){clock.Dispose();tray.Dispose();tip.Dispose();menu.Dispose();yes.Dispose();no.Dispose();maintenanceIcon.Dispose();}
  base.Dispose(disposing);
 }
 [STAThread] static void Main(string[] args){
  bool first;
  using(var guard=new System.Threading.Mutex(true,@"Local\DualNetDesktopV2",out first)){
   if(!first){MessageBox.Show("DualNet is running. Open it from the notification area.");return;}
   Application.EnableVisualStyles();
   if(!Profile.Load() || !Profile.Ready || args.Contains("/setup")){if(!Profile.Wizard(true))return;}
   using(var f=new Desktop()){var handle=f.Handle;if(!args.Contains("/tray"))f.Show();Application.Run();}
  }
 }
}



