using System;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Threading;
using Microsoft.Win32;
using System.Diagnostics;

class Paths {
 [StructLayout(LayoutKind.Explicit, Size=28)]
 internal struct Address {
  [FieldOffset(0)] public ushort family;
  [FieldOffset(4)] public uint ip;
  public override string ToString(){ return new IPAddress(BitConverter.GetBytes(ip)).ToString(); }
 }
 [StructLayout(LayoutKind.Explicit, Size=104)]
 internal struct Row {
  [FieldOffset(8)] public uint index;
  [FieldOffset(12)] public Address network;
  [FieldOffset(40)] public byte bits;
  [FieldOffset(44)] public Address hop;
  [FieldOffset(76)] public uint seconds;
  [FieldOffset(84)] public uint metric;
  [FieldOffset(96)] public uint age;
  public override string ToString(){return network+"/"+bits+" via "+hop+"   lease "+seconds+"s   age "+age+"s   metric "+metric;}
 }
 [DllImport("iphlpapi.dll")]
 static extern uint GetBestRoute2(IntPtr luid,uint index,IntPtr source,ref Address target,uint options,out Row route,out Address src);
 internal static Row Best(string ip){
  var d=new Address{family=2,ip=BitConverter.ToUInt32(IPAddress.Parse(ip).GetAddressBytes(),0)};
  Row row; Address src;
  uint error=GetBestRoute2(IntPtr.Zero,0,IntPtr.Zero,ref d,0,out row,out src);
  if(error!=0) throw new Exception("Route unavailable ("+error+")");
  return row;
 }
 internal static string[] work{get{return Profile.Targets;}}
 internal static bool Managed(Row r){return r.hop.ToString()==Profile.Gateway && r.bits==Profile.Bits && r.network.ToString()==Profile.Network && r.metric==73;}
 internal static string Log(){
  string p=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"DualNetHome","status.txt");
  try{return File.ReadAllText(p).Trim();}catch{return "No manager status available";}
 }
 internal static string Report(){
  string result=DateTime.Now.ToString("s")+Environment.NewLine+Log();
  foreach(string ip in System.Linq.Enumerable.Concat(new[]{Profile.Probe,Profile.Gateway},work)){
    try{result+="\r\n"+ip+"  "+Best(ip);}catch(Exception e){result+="\r\n"+e.Message;}
  }
  return result;
 }
}
