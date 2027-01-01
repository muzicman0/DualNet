using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// The Subnets page and Subnets.ps1.
partial class Desktop {
 bool found,looked; // found: the gateway's current list is loaded, so choices can change.
 bool SubnetsDirty{get{return networks.Any(n=>n.Subnets.Any(s=>s.Dirty));}}

 // The added networks' lists come with every status check.
 void SubnetPage(){OnClick("findSubnets",delegate{if(SecondaryReady)RunSubnets("List");else{checkAfter=DateTime.MinValue;Poll();}});}
 // Asks the gateway for its subnets the first time the page opens.
 void FirstLook(){
  if(looked||testing||busy||Dirty||!SecondaryReady||!Profile.Paired)return;
  RunSubnets("List");
 }
 internal void LoadSubnets(string[] offered){
  found=offered!=null;
  string[] approved=new string[0];try{approved=Networks.Approved();}catch(Exception e){found=false;Alert(e.Message,true);}
  networks[0].Subnets.Clear();Gateway.Subnets.Clear();
  foreach(var cidr in Profile.Work)networks[0].Subnets.Add(new SubnetItem{Cidr=cidr});
  Gateway.Subnets.Add(new SubnetItem{Cidr=Profile.Home});
  foreach(var cidr in approved.Union(offered??new string[0]).Where(c=>c!=Profile.Home).OrderBy(c=>c)){
   bool on=approved.Contains(cidr);
   var s=new SubnetItem{Cidr=cidr,Optional=true,Original=on,Selected=on,Missing=offered!=null&&!offered.Contains(cidr)};
   s.PropertyChanged+=delegate{State();};
   Gateway.Subnets.Add(s);
  }
 }
 void RunSubnets(string mode){
  if(busy||testing||!SecondaryReady)return;
  looked=true;busy=true;work=mode=="Apply"?"apply":"subnets";State();
  if(mode!="List")Alert("Continue in the window that opened.");
  Script.Run("Subnets.ps1",mode,mode!="List",0,delegate(bool success,string output){
   if(closing)return;
   busy=false;work="";
   try{
    if(!success){
     LoadSubnets(null);
     if(mode=="List")Alert("Couldn't read the gateway's subnets. A gateway set up with an older version may need this turned on first.",true,"subnets","Turn on",delegate{RunSubnets("Enable");});
     else Alert("The update didn't finish. Check for new subnets to see what's active.",true,"subnets");
    }else if(mode=="Enable"){RunSubnets("List");return;}
    else{
     LoadSubnets(Networks.Offered());Quiet("subnets");
     if(mode=="Apply"&&AddedOnes.Any(n=>n.Subnets.Any(s=>s.Dirty))){ApplyAdded();return;}
     if(mode=="Apply")Alert("Changes applied. Routes can take about 10 seconds to update.");
     else if(Gateway.Subnets.Count==1)Alert("The gateway has no additional subnets.");
    }
   }catch(Exception e){Alert(e.Message,true,"subnets");}
   Poll();
  });
 }
 void ApplySubnets(){
  if(busy||testing||!SubnetsDirty)return;
  var changed=networks.Where(n=>n.Subnets.Any(s=>s.Dirty)).ToList();
  try{
   foreach(var n in changed)CheckSubnets(n);
   if(changed.Any(n=>n.Added)){
    string text=string.Join("\n\n",changed.Select(n=>{
     var on=n.Subnets.Where(s=>!s.Optional||s.Selected).Select(s=>s.Cidr).ToList();
     return n.Name+"\n"+(on.Count==0?"No subnets":string.Join("\n",on));
    }));
    if(!Theme.Ask(window,"Apply subnet changes?","These subnets will be reachable:\n\n"+text+"\n\nTCP, unicast UDP and ping are allowed.","Apply"))return;
    if(!changed.Contains(Gateway)){ApplyAdded();return;}
    File.WriteAllLines(PathTo("subnets.next"),Gateway.Subnets.Where(s=>s.Optional&&s.Selected).Select(s=>s.Cidr),System.Text.Encoding.ASCII);RunSubnets("Apply");return;
   }
   var chosen=Gateway.Subnets.Where(s=>s.Optional&&s.Selected).ToList();
   if(!Theme.Ask(window,"Apply subnet changes?",(chosen.Count==0?"All additional subnets will be removed.":"These additional subnets will be reachable:\n\n"+string.Join("\n",chosen.Select(s=>s.Cidr))+"\n\nTCP, unicast UDP and ping are allowed.")+" The main subnet "+Profile.Home+" stays active.","Apply"))return;
   File.WriteAllLines(PathTo("subnets.next"),chosen.Select(s=>s.Cidr),System.Text.Encoding.ASCII);RunSubnets("Apply");
  }catch(Exception e){Alert(e.Message,true);}
 }
 // The gateway refuses overlaps too, but without saying which switch to turn off.
 void CheckSubnets(NetworkItem n){
  var used=InUse(n).ToList();
  foreach(var s in n.Subnets.Where(x=>!x.Optional||x.Selected)){
   if(s.Missing)throw new Exception("Turn off "+s.Cidr+". "+(n.Added?n.Name:"The gateway")+" no longer offers it.");
   var clash=used.Where(u=>Crosses(u.Key,s.Cidr)).ToList();
   if(clash.Count>0)throw new Exception(s.Cidr+" overlaps "+clash[0].Key+" on "+clash[0].Value+". Turn one of them off and apply that first.");
   string path=s.Optional&&!s.Original?Networks.Route(s.Cidr):"No route";
   if(path!="No route"&&path!="Via DualNet")throw new Exception("This PC already has a route to "+s.Cidr+". Review it first.");
   used.Add(new KeyValuePair<string,string>(s.Cidr,n.Name));
  }
 }
 // One network at a time. A failure leaves the remaining choices unapplied.
 void ApplyAdded(){
  var n=AddedOnes.FirstOrDefault(x=>x.Subnets.Any(s=>s.Dirty));
  if(n==null){busy=false;work="";checkAfter=DateTime.MinValue;Poll();Alert("Changes applied. Routes can take about 10 seconds to update.");return;}
  generation++;checking=false;busy=true;work="apply";State();Alert("Approve the Windows prompt to continue.",false,"subnets");
  string list=string.Join(",",n.Subnets.Where(s=>s.Selected).Select(s=>s.Cidr));
  Script.Run("Networks.ps1","Subnets -Id "+n.Id+(list==""?"":" -List "+list),false,0,delegate(bool success,string output){
   if(closing)return;
   if(success){
    foreach(var s in n.Subnets)s.Original=s.Selected;
    LoadAdded(false);ApplyAdded();return;
   }
   busy=false;work="";checkAfter=DateTime.MinValue;Poll();
   Alert(output==""?"The subnets for "+n.Name+" weren't changed.":output,true,"subnets");
  });
 }
}
