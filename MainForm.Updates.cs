using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace GeminiTunnelManager {
    public sealed partial class MainForm {
        readonly UpdateCoordinator updates;
        readonly Button updateButton;
        UpdatesDialog updatesDialog;
        bool appUpdating;
        void UpdatesChanged(){
            if(IsDisposed)return;
            int count=(updates.Release!=null&&updates.Release.Available?1:0)+updates.Cli.Count(c=>c.available);
            updateButton.Text=count>0?"Updates · "+count:"Updates";Ui.SetPrimary(updateButton,count>0);
            hints.SetToolTip(updateButton,count>0?count+" update(s) available":"Check app and Antigravity CLI versions");
        }
        void NotifyUpdates(string message){
            if(tray!=null&&!IsDisposed)tray.ShowBalloonTip(7000,"Updates available",message+". Open Updates to review and install.",ToolTipIcon.Info);
        }
        async void BeginAutomaticUpdateCheck(){
            if(appUpdating||updates.Busy||!updates.Preferences.Automatic||DateTime.UtcNow<updates.NextCheck)return;
            try{await updates.Check(false);}catch(Exception error){updates.Detail=error.Message;updates.NextCheck=DateTime.UtcNow.AddMinutes(30);}
        }
        void OpenUpdates(){
            if(updatesDialog!=null&&!updatesDialog.IsDisposed){updatesDialog.Activate();return;}
            Restore();
            using(UpdatesDialog dialog=new UpdatesDialog(updates,tunnels.Select(t=>t.Config.Name).ToArray(),InstallAppUpdate)){
                updatesDialog=dialog;dialog.ShowDialog(this);updatesDialog=null;
            }
        }
        async Task InstallAppUpdate(){
            if(appUpdating||updates.Busy||tunnels.Any(t=>t.ServerBusy)||operations.Any(x=>x!=null))throw new InvalidOperationException("Wait for the current check or server operation to finish, then retry.");
            if(!Path.GetFileName(Application.ExecutablePath).Equals("Gemini Tunnel Manager.exe",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Install the full Windows release to use in-app updates.");
            appUpdating=true;foreach(Tunnel tunnel in tunnels)tunnel.PauseServerChecks=true;
            try{
                string stage=await updates.PrepareApp();
                DateTime until=DateTime.UtcNow.AddSeconds(70);
                while(tunnels.Any(t=>t.ServerBusy)&&DateTime.UtcNow<until)await Task.Delay(500);
                if(tunnels.Any(t=>t.ServerBusy))throw new InvalidOperationException("A server check is still finishing. Retry when it completes.");
                string version=AppUpdates.Json<ReleaseManifest>(File.ReadAllText(Path.Combine(stage,"release-manifest.json"))).version;
                if(MessageBox.Show(updatesDialog,"Install v"+version+" and restart now?\r\n\r\nThe download and package checks passed. Your settings, saved credentials and Chrome profile are preserved. Tunnels that are running will reconnect after restart.","Install app update",MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes)return;
                string[] resume=tunnels.Where(t=>t.Read().Desired).Select(t=>t.Config.Name).ToArray();
                using(Process helper=updates.StartHelper(stage,resume)){
                    await Task.Delay(300);if(helper.HasExited)throw new IOException("The updater did not start. Check the update log in "+Path.GetDirectoryName(stage));
                }
                await Task.WhenAll(tunnels.Select(t=>t.Stop()));Awake.Update(false);CredentialStore.Cleanup();
                exiting=true;updatesDialog.AllowRestart();updatesDialog.Close();Close();
            }finally{if(!exiting){appUpdating=false;foreach(Tunnel tunnel in tunnels)tunnel.PauseServerChecks=false;RefreshMonitor();}}
        }
    }
}
