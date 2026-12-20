using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace GeminiTunnelManager {
    static class GeminiUpdater {
        static void Launch(UpdateJob job){
            string resume=Convert.ToBase64String(Encoding.UTF8.GetBytes(AppUpdates.Serialize(job.Resume??new string[0])));
            Process.Start(new ProcessStartInfo(Path.Combine(job.Target,"Gemini Tunnel Manager.exe"),"--resume-targets "+resume){UseShellExecute=false,WorkingDirectory=job.Target}).Dispose();
        }
        [STAThread] static int Main(string[] args){
            string log=null;UpdateJob job=null;bool parentExited=false;
            try{
                if(args.Length!=1)throw new InvalidDataException("An update job is required.");
                string jobFile=Path.GetFullPath(args[0]),directory=Path.GetDirectoryName(jobFile);
                log=Path.Combine(directory,"update.log");
                if(new FileInfo(jobFile).Length>16384)throw new InvalidDataException("Update job is too large.");
                job=AppUpdates.Json<UpdateJob>(File.ReadAllText(jobFile));
                if(job==null||job.Resume==null||job.Resume.Length>3||job.Resume.Any(n=>!Regex.IsMatch(n??"",@"^[A-Za-z0-9_.-]+$")))throw new InvalidDataException("Invalid tunnel resume list.");
                job.Target=Path.GetFullPath(job.Target);job.Stage=Path.GetFullPath(job.Stage);
                string executable=Path.Combine(job.Target,"Gemini Tunnel Manager.exe");
                if(!job.Stage.Equals(Path.Combine(directory,"payload"),StringComparison.OrdinalIgnoreCase)||
                    !Path.GetFullPath(job.ParentExecutable).Equals(executable,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Update paths do not match the running installation.");
                AppUpdates.VerifyStage(job.Stage,job.Version);
                if(AppUpdates.StableVersion(job.Version)<=AppUpdates.StableVersion(FileVersionInfo.GetVersionInfo(executable).ProductVersion))throw new InvalidDataException("App updates must install a newer stable version.");
                Process parent=null;
                try{parent=Process.GetProcessById(job.ParentPid);}catch(ArgumentException){}
                if(parent!=null)using(parent){
                    if(parent.StartTime.ToUniversalTime().ToString("o")!=job.ParentStartUtc||!parent.MainModule.FileName.Equals(executable,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("The parent process no longer matches the update job.");
                    if(!parent.WaitForExit(90000))throw new IOException("The app did not close. No update was installed.");
                }
                parentExited=true;File.AppendAllText(log,"Installing "+job.Version+Environment.NewLine);
                AppUpdates.Apply(job.Stage,job.Target,job.Version,Path.Combine(directory,"backup"));
                File.AppendAllText(log,"Update installed. User settings and credentials were preserved."+Environment.NewLine);
                Launch(job);return 0;
            }catch(Exception error){
                if(log!=null)try{File.AppendAllText(log,error+Environment.NewLine);}catch{}
                if(parentExited&&job!=null)try{Launch(job);}catch(Exception restart){error=new AggregateException(error,restart);}
                MessageBox.Show("The update could not finish. Existing program files were restored where possible.\r\n\r\n"+error.Message+
                    (log==null?"":"\r\n\r\nUpdate log: "+log),"Gemini Tunnel Manager update",MessageBoxButtons.OK,MessageBoxIcon.Warning);
                return 1;
            }
        }
    }
}
