using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// The Subnets page and Subnets.ps1.
partial class Desktop {
 bool found,looked; // found: the gateway's current list is loaded, so choices can change.
 bool SubnetsDirty{get{return networks.Any(n=>n.Subnets.Any(s=>s.Dirty));}}

 void SubnetPage(){OnClick("findSubnets",delegate{RunSubnets("List");});}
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
     if(mode=="Apply")Alert("Changes applied. Routes can take about 10 seconds to update.");
     else if(Gateway.Subnets.Count==1)Alert("The gateway has no additional subnets.");
    }
   }catch(Exception e){Alert(e.Message,true,"subnets");}
   Poll();
  });
 }
 void ApplySubnets(){
  if(busy||!found||!SubnetsDirty)return;
  try{
   var chosen=Gateway.Subnets.Where(s=>s.Optional&&s.Selected).ToList();
   var used=new List<uint[]>{Profile.Range(Profile.Home)};used.AddRange(Profile.Work.Select(Profile.Range));
   foreach(var s in chosen){
    var r=Profile.Range(s.Cidr);
    if(s.Missing)throw new Exception("Turn off "+s.Cidr+". The gateway no longer offers it.");
    if(used.Any(q=>q[0]<=r[1]&&r[0]<=q[1]))throw new Exception(s.Cidr+" overlaps another subnet in use.");
    string path=Networks.Route(s.Cidr);
    if(!s.Original&&path!="No route"&&path!="Via DualNet")throw new Exception("This PC already has a route to "+s.Cidr+". Review it first.");
    used.Add(r);
   }
   if(!Theme.Ask(window,"Apply subnet changes?",(chosen.Count==0?"All additional subnets will be removed.":"These additional subnets will be reachable:\n\n"+string.Join("\n",chosen.Select(s=>s.Cidr))+"\n\nTCP, unicast UDP and ping are allowed.")+" The main subnet "+Profile.Home+" stays active.","Apply"))return;
   File.WriteAllLines(PathTo("subnets.next"),chosen.Select(s=>s.Cidr),System.Text.Encoding.ASCII);RunSubnets("Apply");
  }catch(Exception e){Alert(e.Message,true);}
 }
}
