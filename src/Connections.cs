using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Controls;
using Forms=System.Windows.Forms;

// Connecting, disconnecting and watching the networks.
// Connections.ps1 currently knows one primary and one secondary network. Its arguments and its
// "primary|secondary" status line are the only places here that still assume two.
partial class Desktop {
 DateTime checkAfter=DateTime.MinValue,maintenanceAfter=DateTime.UtcNow.AddMinutes(1);
 bool maintenanceAttention,wantDetails,checking,retryGateway;
 int generation;
 readonly Queue<NetworkItem> queued=new Queue<NetworkItem>();
 NetworkItem Gateway{get{return networks[1];}}
 bool SecondaryReady{get{return Gateway.State=="Connected";}}
 internal static bool CanDisconnect(string state){return state=="Connected"||state=="Offline"||state=="Reconnecting";}

 void Observe(NetworkItem n,string value){
  if(value=="Connected"){
   if(n.Losses>=2&&place.Home==null)tray.ShowBalloonTip(3500,"DualNet",n.Name+" is back online.",Forms.ToolTipIcon.Info);
   n.Losses=0;n.Seen=true;
   if(!n.IsPrimary){retryGateway=false;if(n.State!="Connected")next=DateTime.Now;}
  }else if(value=="Disconnected"||value.StartsWith("Paused")){
   n.Losses=0;n.Seen=false;
   if(!n.IsPrimary)retryGateway=false;
  }else if(n.Seen){
   if(++n.Losses==2&&place.Home==null)tray.ShowBalloonTip(4500,"DualNet",n.Name+" lost its connection ("+value+").",Forms.ToolTipIcon.Warning);
   if(!n.IsPrimary&&n.Losses==3&&value=="Unavailable"&&On("optRecover"))retryGateway=true;
  }
  n.State=value;
 }
 void Toggle(NetworkItem n){
  if(busy||Dirty||testing||Theme.Open>0)return;
  if(n.NeedsSignIn){
   Theme.Tell(window,"Sign in to "+n.Name,n.IsPrimary?"Sign in from the Tailscale icon in the notification area.":"In the gateway's Debian console, run:\n\nsudo tailscale up\n\nThen turn "+n.Name+" on again.");
   return;
  }
  bool up=!CanDisconnect(n.State);
  if(!up&&On("optConfirm")&&!Theme.Ask(window,"Disconnect "+n.Name+"?","Anything using this network may be interrupted."+(n.IsPrimary?"":" The gateway VM keeps running."),"Disconnect"))return;
  Execute(n.Verb+(up?"Up":"Down"),n);
 }
 void All(bool up){
  if(busy||Dirty||testing||Theme.Open>0)return;
  if(!up&&On("optConfirm")&&!Theme.Ask(window,"Disconnect all networks?","Anything using them may be interrupted. The gateway VM keeps running.","Disconnect all"))return;
  queued.Clear();
  // The Windows client goes last. A failed step stops the rest.
  foreach(var n in networks.Reverse())if(up?n.State!="Connected":CanDisconnect(n.State))queued.Enqueue(n);
  if(queued.Count>0){var n=queued.Dequeue();Execute(n.Verb+(up?"Up":"Down"),n);}
 }
 void CheckLinks(){
  if(testing||checking||busy||closing)return;
  var now=DateTime.UtcNow;
  if(wantDetails||now>=maintenanceAfter)Execute("Maintenance",null);
  else if(now>=checkAfter)Execute("Status",null);
 }
 void Execute(string mode,NetworkItem n){
  bool status=mode=="Status",upgrade=mode=="Upgrade",maintenance=mode=="Maintenance";
  if(status||maintenance)checking=true;
  else{
   generation++;busy=true;work="link";
   if(n!=null){n.State=mode=="Recover"?"Recovering":mode.EndsWith("Up")?"Connecting":"Disconnecting";n.TestResult="";}
   if(upgrade)Alert("Continue in the gateway update window.");
   Poll();
  }
  int token=generation;
  Script.Run(upgrade?"Assistant.ps1":"Connections.ps1",mode,upgrade,status||maintenance?35000:0,delegate(bool success,string output){
   if(status||maintenance)checking=false;
   if(token!=generation||closing)return; // Something newer has replaced this check.
   if(maintenance)Maintained(success,output);
   else if(status){
    var parts=output.Split('|');bool valid=success&&parts.Length==2;
    for(int i=0;i<2;i++)Observe(networks[i],valid?parts[i]:"Unavailable");
    checkAfter=DateTime.UtcNow.AddSeconds(15);
    if(retryGateway&&On("optRecover")&&Gateway.State=="Unavailable"&&!Dirty&&!busy&&Theme.Open==0){retryGateway=false;Execute("Recover",Gateway);return;}
   }else{
    busy=false;work="";
    if(n!=null){
     n.State=success&&output!=""?output:"Checking";
     if(success&&output=="Disconnected"){n.Seen=false;n.Losses=0;}
     if(!n.IsPrimary&&success&&output=="Connected")next=DateTime.Now;
     if(mode=="SecondaryDown")retryGateway=false;
    }
    if(success&&queued.Count>0){var other=queued.Dequeue();Execute(other.Verb+(mode.EndsWith("Up")?"Up":"Down"),other);return;}
    queued.Clear();checkAfter=DateTime.MinValue;
    if(upgrade){
     if(success)maintenanceAfter=DateTime.MinValue;
     Alert(success?"Gateway helper updated.":"The gateway helper wasn't updated.",!success);
    }else if(!success)Alert(output==""?"Check the Tailscale client and the gateway.":output,true,"link");
    else Quiet("link");
   }
   Poll();
  });
 }
 void Maintained(bool success,string output){
  maintenanceAfter=DateTime.UtcNow.AddMinutes(15);
  int newline=output.IndexOf('\n');string flag=newline>=0?output.Substring(0,newline).Trim():"";
  bool valid=success&&(flag=="normal"||flag=="attention");
  if(valid){maintenanceAttention=flag=="attention";output=output.Substring(newline+1);}
  else output="Check the Windows Tailscale client and the gateway connection, then try again.";
  Get<TextBlock>("maintenanceText").Text=!valid?"Status unavailable":maintenanceAttention?"Needs attention":"No action needed";
  bool show=wantDetails;wantDetails=false;Summarize();State();
  if(show&&Theme.Open==0)Theme.Tell(window,valid?"Updates and maintenance":"Status unavailable",output);
 }
}
