using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;

static class Script {
 static string Folder{get{return Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);}}
 // Runs a bundled script off the UI thread and reports back on it. Scripts that prompt need a visible console.
 internal static void Run(string file,string arguments,bool visible,int timeout,Action<bool,string> done){
  var ui=Application.Current.Dispatcher;
  var info=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),
   "-NoProfile "+(visible?"":"-NonInteractive ")+"-ExecutionPolicy RemoteSigned -File \""+Path.Combine(Folder,file)+"\" "+arguments){
   UseShellExecute=visible,CreateNoWindow=!visible,RedirectStandardOutput=!visible
  };
  ThreadPool.QueueUserWorkItem(delegate{
   string output="";bool success=false;
   try{
    using(var p=Process.Start(info)){
     if(!visible){
      var reading=p.StandardOutput.ReadToEndAsync();
      if(timeout>0&&!p.WaitForExit(timeout)){p.Kill();throw new TimeoutException("Timed out");}
      output=reading.Result.Trim();
     }
     p.WaitForExit();success=p.ExitCode==0;
    }
   }catch(Exception e){output=e.Message;}
   ui.BeginInvoke(new Action(delegate{done(success,output);}));
  });
 }
}
