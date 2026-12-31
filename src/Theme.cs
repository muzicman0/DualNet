using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using Microsoft.Win32;

// Follows the Windows light or dark setting and accent color.
static class Theme {
 internal static bool Dark;
 internal static int Open; // Dialogs currently on screen.
 [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window,int attribute,ref int value,int size);
 internal static object Load(string name){
  using(var s=Assembly.GetExecutingAssembly().GetManifestResourceStream("ui."+name+".xaml"))return XamlReader.Load(s);
 }
 internal static void Start(){
  Application.Current.Resources.MergedDictionaries.Add((ResourceDictionary)Load("Theme"));
  Apply(null);
  SystemEvents.UserPreferenceChanged+=delegate(object o,UserPreferenceChangedEventArgs e){
   if(e.Category==UserPreferenceCategory.General||e.Category==UserPreferenceCategory.Color)
    Application.Current.Dispatcher.BeginInvoke(new Action(delegate{Apply(null);}));
  };
 }
 static object Read(string key,string value){
  try{using(var k=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\"+key))return k==null?null:k.GetValue(value);}catch{return null;}
 }
 static void Put(string name,string color){Put(name,(Color)ColorConverter.ConvertFromString(color));}
 static void Put(string name,Color color){var b=new SolidColorBrush(color);b.Freeze();Application.Current.Resources[name]=b;}
 internal static void Apply(bool? force){
  var light=Read(@"Themes\Personalize","AppsUseLightTheme");
  Dark=force.HasValue?force.Value:light is int&&(int)light==0;
  string[] names={"Bg","Card","Pop","Line","Text","Text2","Hover","Press","Field","Stroke","Ok","Warn","Bad","OnAccent"};
  string[] colors=Dark
   ?new[]{"#202020","#2B2B2B","#323232","#3D3D3D","#FFFFFF","#C5C5C5","#0FFFFFFF","#1AFFFFFF","#383838","#8F8F8F","#6CCB5F","#F2B33D","#FF99A4","#000000"}
   :new[]{"#F3F3F3","#FFFFFF","#FFFFFF","#E2E2E2","#1B1B1B","#5F5F5F","#0A000000","#14000000","#FDFDFD","#868686","#0F7B0F","#B86E00","#C42B1C","#FFFFFF"};
  for(int i=0;i<names.Length;i++)Put(names[i],colors[i]);
  // Windows stores accent shades as RGBA, lightest first. Use the same shades as system controls.
  var accent=Dark?Color.FromRgb(96,205,255):Color.FromRgb(0,95,184);
  var palette=Read(@"Explorer\Accent","AccentPalette") as byte[];
  if(palette!=null&&palette.Length>=32){int at=(Dark?1:4)*4;accent=Color.FromRgb(palette[at],palette[at+1],palette[at+2]);}
  Put("Accent",accent);
  // Pick readable text for unusually light or dark accents.
  double bright=(accent.R*0.299+accent.G*0.587+accent.B*0.114);
  Put("OnAccent",bright>140?Colors.Black:Colors.White);
  foreach(Window w in Application.Current.Windows)Caption(w);
 }
 static void Caption(Window w){
  var handle=new WindowInteropHelper(w).Handle;if(handle==IntPtr.Zero)return;
  int on=Dark?1:0;try{DwmSetWindowAttribute(handle,20,ref on,4);}catch(DllNotFoundException){}
 }
 internal static Window Window(string name){
  var w=(Window)Load(name);
  w.SourceInitialized+=delegate{Caption(w);};
  return w;
 }
 internal static Window Dialog(Window owner,string title,string text,string ok,string cancel){
  var d=Window("Dialog");
  ((TextBlock)d.FindName("heading")).Text=d.Title=title;((TextBlock)d.FindName("text")).Text=text;
  var yes=(Button)d.FindName("ok");var no=(Button)d.FindName("cancel");
  yes.Content=ok;yes.Click+=delegate{d.DialogResult=true;};
  if(cancel==null){no.Visibility=Visibility.Collapsed;yes.IsDefault=true;}else no.Content=cancel;
  // Escape also closes information dialogs, whose cancel button is hidden.
  d.PreviewKeyDown+=delegate(object o,KeyEventArgs e){if(e.Key==Key.Escape){e.Handled=true;d.Close();}};
  d.Loaded+=delegate{(cancel==null?yes:no).Focus();};
  if(owner!=null&&owner.IsVisible)d.Owner=owner;else{d.WindowStartupLocation=WindowStartupLocation.CenterScreen;d.Topmost=true;}
  return d;
 }
 internal static bool Ask(Window owner,string title,string text,string ok,string cancel="Cancel"){return Run(Dialog(owner,title,text,ok,cancel));}
 internal static void Tell(Window owner,string title,string text){Run(Dialog(owner,title,text,"Close",null));}
 static bool Run(Window d){Open++;try{return d.ShowDialog()==true;}finally{Open--;}}
}
