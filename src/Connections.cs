using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

partial class Desktop {
 readonly string[] linkState={"Checking","Checking"};
 readonly Button[] switches=new Button[2];
 readonly ToolStripMenuItem[] actions=new ToolStripMenuItem[2];
 readonly ToolStripMenuItem warn=new ToolStripMenuItem("Confirm before disconnecting"){CheckOnClick=true};
 DateTime checkAfter=DateTime.MinValue;
 DateTime maintenanceAfter=DateTime.UtcNow.AddMinutes(1);
 bool maintenanceAttention;
 readonly ToolStripMenuItem maintenanceItem=new ToolStripMenuItem("Maintenance status...");
 bool checking;
 int generation;
 int queued=-1;
 readonly int[] losses=new int[2];
 readonly bool[] seen=new bool[2];
 readonly ToolStripMenuItem recover=new ToolStripMenuItem("Retry an unavailable gateway once"){CheckOnClick=true};
 bool retryGateway;
 void Observe(int side,string value){
  if(value=="Connected"){
   if(losses[side]>=2)tray.ShowBalloonTip(3500,"DualNet",LabelFor(side)+" is back online.",ToolTipIcon.Info);
   losses[side]=0;seen[side]=true;
   if(side==1){retryGateway=false;if(linkState[side]!="Connected")next=DateTime.Now;}
  }else if(value=="Disconnected"||value.StartsWith("Paused")){
   losses[side]=0;seen[side]=false;
   if(side==1)retryGateway=false;
  }else if(seen[side]){
   if(++losses[side]==2)tray.ShowBalloonTip(4500,"DualNet",LabelFor(side)+" — "+value,ToolTipIcon.Warning);
   if(side==1&&losses[side]==3&&value=="Unavailable"&&recover.Checked)retryGateway=true;
  }
  linkState[side]=value;
 }
 void Both(bool up){
  if(busy||dirty||testing)return;
  if(!up&&warn.Checked&&MessageBox.Show(this,"Disconnect both tailnets? Active tunnels may close. The gateway VM will stay running.","DualNet",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
  bool first=up?linkState[1]!="Connected":CanDisconnect(linkState[1]);
  bool second=up?linkState[0]!="Connected":CanDisconnect(linkState[0]);
  if(first){
   queued=second?0:-1;
   Execute(up?"SecondaryUp":"SecondaryDown",1);
  }else if(second)Execute(up?"PrimaryUp":"PrimaryDown",0);
 }
 string LabelFor(int i){return i==0?Networks.Primary:Networks.Secondary;}
 internal static bool CanDisconnect(string state){
  return state=="Connected"||state=="Offline"||state=="Reconnecting";
 }
 bool SecondaryReady{get{return testing||linkState[1]=="Connected";}}
 void UpdateControls(){
  for(int i=0;i<2;i++){
   if(switches[i]==null)continue;
   var name=LabelFor(i);
   var state=linkState[i];
   string text=CanDisconnect(state)?"Disconnect":"Connect";
   if(state.EndsWith("Sign in")||state=="Paused (Sign in)")text="Sign in";
   if(state=="Checking")text="Checking";
   switches[i].Text=text;
   switches[i].AccessibleName=text+" "+name;
   switches[i].Enabled=actions[i].Enabled=!busy&&!dirty&&state!="Checking"&&state!="Wrong gateway";
   actions[i].Text=text+" "+name.Replace("&","&&")+"   ("+state+")";
  }
 }
 void Connections(){
  if(testing)linkState[0]=linkState[1]="Connected";
  for(int i=0;i<2;i++){
   int side=i;
   EventHandler toggle=delegate{
    if(linkState[side]=="Sign in"||linkState[side]=="Paused (Sign in)"){
     MessageBox.Show(this,side==0?"Sign in through the Windows Tailscale tray icon.":"Sign in to the secondary tailnet from the Debian console using sudo tailscale up. Then reconnect in DualNet.","Tailscale sign-in");
     return;
    }
    Change(side,!CanDisconnect(linkState[side]));
   };
   switches[i]=Btn("Checking",109,toggle);
   actions[i]=new ToolStripMenuItem("Checking",null,toggle);
   menu.Items.Add(actions[i]);
  }
  var pref=Path.Combine(root,"skip-confirmation");
  warn.Checked=!File.Exists(pref);
  warn.Click+=delegate{
   try{if(warn.Checked)File.Delete(pref);else File.WriteAllText(pref,"1");}
   catch(Exception e){warn.Checked=true;Alert(e.Message,true);}
  };
  var allUp=menu.Items.Add("Connect both",null,delegate{Both(true);});
  var allDown=menu.Items.Add("Disconnect both",null,delegate{Both(false);});
  menu.Opening+=delegate{
   bool ready=!busy&&!dirty&&Array.IndexOf(linkState,"Checking")<0;
   allUp.Enabled=ready&&(linkState[0]!="Connected"||linkState[1]!="Connected");
   allDown.Enabled=ready&&(CanDisconnect(linkState[0])||CanDisconnect(linkState[1]));
  };
  menu.Items.Add(warn);
  var retryFile=Path.Combine(root,"retry-gateway");
  recover.Checked=File.Exists(retryFile);
  recover.ToolTipText="After three failed checks, try starting the gateway VM. Windows may request administrator approval.";
  recover.Click+=delegate{
   try{if(recover.Checked)File.WriteAllText(retryFile,"1");else File.Delete(retryFile);}
   catch(Exception e){recover.Checked=false;Alert(e.Message,true);}
  };
  menu.Items.Add(recover);
  maintenanceItem.Click+=delegate{if(!testing&&!busy&&!checking)Execute("MaintenanceDetails",-1);};
  menu.Opening+=delegate{maintenanceItem.Enabled=!busy&&!checking;};
  menu.Items.Add(maintenanceItem);
  menu.Items.Add("Update gateway helper...",null,delegate{
   if(!busy&&!dirty)Execute("Upgrade",-1);
  });
  menu.Items.Add(new ToolStripSeparator());
 }
 void Change(int side,bool up){
  if(busy||dirty||testing)return;
  if(!up&&warn.Checked&&MessageBox.Show(this,"Disconnect "+LabelFor(side)+"? Active SSH tunnels and other sessions using this tailnet may close."+
   (side==1?" The VM stays running. Direct LAN access is unaffected.":""),"DualNet",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
  Execute((side==0?"Primary":"Secondary")+(up?"Up":"Down"),side);
 }
 void CheckLinks(){
  if(testing||checking||busy||closing)return;
  var now=DateTime.UtcNow;
  if(now>=maintenanceAfter)Execute("Maintenance",-1);
  else if(now>=checkAfter)Execute("Status",-1);
 }
 void Execute(string mode,int side){
  bool status=mode=="Status",upgrade=mode=="Upgrade";
  bool maintenance=mode=="Maintenance"||mode=="MaintenanceDetails";
  if(status||maintenance)checking=true;
  else{
   generation++;busy=true;grid.Enabled=false;
   if(side>=0)linkState[side]=mode=="Recover"?"Recovering":mode.EndsWith("Up")?"Connecting":"Disconnecting";
   Alert(upgrade?"Follow the gateway update window.":"Updating "+LabelFor(side)+"...");
   State();Invalidate();
  }
  int token=generation;
  string script=Path.Combine(Application.StartupPath,upgrade?"Assistant.ps1":"Connections.ps1");
  var info=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),
   "-NoProfile "+(upgrade?"":"-NonInteractive ")+"-ExecutionPolicy RemoteSigned -File \""+script+"\" "+(maintenance?"Maintenance":mode)){
   UseShellExecute=upgrade,CreateNoWindow=!upgrade,RedirectStandardOutput=!upgrade
  };
  System.Threading.ThreadPool.QueueUserWorkItem(delegate{
   string output="";bool success=false;
   try{
    using(var p=Process.Start(info)){
     if(!upgrade){
      var reading=p.StandardOutput.ReadToEndAsync();
      if((status||maintenance)&&!p.WaitForExit(35000)){p.Kill();throw new TimeoutException("Status timed out");}
      output=reading.Result.Trim();
     }
     p.WaitForExit();success=p.ExitCode==0;
    }
   }catch(Exception e){output=e.Message;}
   if(IsDisposed||closing)return;
   try{BeginInvoke(new Action(delegate{
    if(status||maintenance)checking=false;
    if(token!=generation||closing)return;
    if(maintenance){
     maintenanceAfter=DateTime.UtcNow.AddMinutes(15);
     int newline=output.IndexOf('\n');
     string flag=newline>=0?output.Substring(0,newline).Trim():"";
     if(success&&(flag=="normal"||flag=="attention")){
      maintenanceAttention=flag=="attention";
      maintenanceItem.Text=maintenanceAttention?"Maintenance needs attention...":"Maintenance status...";
      output=output.Substring(newline+1);
     }else output="Maintenance status is unavailable. Check the Windows Tailscale client and the gateway connection.";
     Poll();
     if(mode=="MaintenanceDetails")MessageBox.Show(this,output,"DualNet maintenance");
     return;
    }else if(status){
     var parts=output.Split('|');
     if(!success||parts.Length!=2)parts=new[]{"Unavailable","Unavailable"};
     for(int i=0;i<2;i++){
      Observe(i,parts[i]);
     }
     checkAfter=DateTime.UtcNow.AddSeconds(15);
     if(retryGateway&&recover.Checked&&linkState[1]=="Unavailable"&&!dirty&&!busy&&Application.OpenForms.Count<=1){
      retryGateway=false;
      Execute("Recover",1);
     }
    }else{
     busy=false;grid.Enabled=true;
     if(side>=0){
      linkState[side]=success?output:"Checking";
      if(success&&output=="Disconnected"){seen[side]=false;losses[side]=0;}
      if(side==1&&success&&output=="Connected")next=DateTime.Now;
      if(side==1&&mode=="SecondaryDown")retryGateway=false;
     }
     if(queued>=0){
      queued=-1;
      if(success){Execute(mode.EndsWith("Up")?"PrimaryUp":"PrimaryDown",0);return;}
     }
     if(upgrade)output=success?"Gateway helper updated.":"Gateway update incomplete.";
     if(upgrade&&success)maintenanceAfter=DateTime.MinValue;
     if(output=="")output="Check the Tailscale client and gateway helper.";
     Alert(output,!success);
     checkAfter=DateTime.MinValue;
     if(!success&&mode!="Recover")MessageBox.Show(this,output,"DualNet",MessageBoxButtons.OK,MessageBoxIcon.Warning);
    }
    Poll();
   }));}catch(InvalidOperationException){}
  });
 }
}
