using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace GeminiTunnelManager {
    public sealed class UpdatePreferences {
        public bool Automatic=true;
        public long LastCheckTicks;
        public string AppNotified="";
        public Dictionary<string,string> CliNotified=new Dictionary<string,string>();
    }
    public sealed class CliUpdateInfo {
        public string installed="",latest="",state="Not checked",error="";
        public bool available;
    }
    public sealed partial class Tunnel {
        internal async Task<CliUpdateInfo> CliOperation(string version){
            bool locked=version!=null;
            if(locked&&!await serverGate.WaitAsync(0))return new CliUpdateInfo{state="Busy",error="Wait for the server operation to finish, then check again."};
            if(version!=null)Interlocked.Exchange(ref serverBusy,1);
            try{
                return await Task.Run(()=>{
                    if(version!=null){AppUpdates.StableVersion(version);if(!Access.Ensure(Config,CancellationToken.None))throw new OperationCanceledException("SSH sign-in was cancelled.");}
                    string script=File.ReadAllText(Path.Combine(Paths.Root,"ServerPackage","cli_updates.py"));
                    string command="python3 - "+(version==null?"--check":"--update "+version);
                    CommandResult result=Commands.Ssh(Config,command,CancellationToken.None,version==null?120000:1200000,script);
                    string line=result.Output.Split('\n').FirstOrDefault(s=>s.StartsWith("GEMINI_CLI_UPDATE="));
                    if(line==null)throw new IOException(Commands.Explain(result.Text));
                    CliUpdateInfo info=AppUpdates.Json<CliUpdateInfo>(line.Substring("GEMINI_CLI_UPDATE=".Length));
                    if(result.Code!=0||info==null)throw new IOException(info==null?"CLI update returned no status.":info.error);
                    if(!String.IsNullOrEmpty(info.installed))AppUpdates.StableVersion(info.installed);
                    if(!String.IsNullOrEmpty(info.latest))AppUpdates.StableVersion(info.latest);
                    if(info.available&&(String.IsNullOrEmpty(info.installed)||String.IsNullOrEmpty(info.latest)||AppUpdates.StableVersion(info.latest)<=AppUpdates.StableVersion(info.installed)))throw new InvalidDataException("Invalid CLI update version comparison.");
                    if(version!=null)Log("Antigravity CLI: "+info.state+" · "+info.installed);
                    return info;
                });
            }catch(Exception error){return new CliUpdateInfo{state=version==null?"Check failed":"Update failed",error=error.Message};}
            finally{if(locked){Interlocked.Exchange(ref serverBusy,0);serverGate.Release();}}
        }
    }
    public sealed class UpdateCoordinator {
        readonly Tunnel[] tunnels;
        readonly bool preview;
        readonly string preferencesPath=Path.Combine(Paths.Root,"UserData","update-preferences.json");
        public UpdatePreferences Preferences;
        public readonly CliUpdateInfo[] Cli;
        public readonly bool[] CliInstalling;
        public AppRelease Release;
        public string AppStatus="Not checked",Detail="Checks run at startup and every six hours.",Progress="";
        public bool Checking,Preparing;
        public DateTime NextCheck=DateTime.UtcNow.AddSeconds(15);
        public event Action Changed;
        public event Action<string> Notify;
        public UpdateCoordinator(Tunnel[] tunnels,bool preview){
            this.tunnels=tunnels;this.preview=preview;Cli=tunnels.Select(t=>new CliUpdateInfo()).ToArray();CliInstalling=new bool[tunnels.Length];
            Preferences=new UpdatePreferences();
            if(!preview&&File.Exists(preferencesPath))try{Preferences=AppUpdates.Json<UpdatePreferences>(File.ReadAllText(preferencesPath))??new UpdatePreferences();}catch{}
            if(Preferences.CliNotified==null)Preferences.CliNotified=new Dictionary<string,string>();
        }
        public bool Busy {get{return Checking||Preparing||CliInstalling.Any(x=>x);}}
        void Change(){if(Changed!=null)Changed();}
        public void Save(){if(preview)return;Directory.CreateDirectory(Path.GetDirectoryName(preferencesPath));string temp=preferencesPath+".tmp";File.WriteAllText(temp,AppUpdates.Serialize(Preferences),new UTF8Encoding(false));if(File.Exists(preferencesPath))File.Replace(temp,preferencesPath,null);else File.Move(temp,preferencesPath);}
        public void SetAutomatic(bool value){Preferences.Automatic=value;Save();Change();}
        public async Task Check(bool manual){
            if(preview||Busy)return;
            Checking=true;Release=null;Detail="Checking GitHub and Antigravity versions…";AppStatus="Checking…";Change();
            bool failed=false;
            try{
                try{Release=await Task.Run(()=>AppUpdates.Latest(Application.ProductVersion));AppStatus=Release.Available?"v"+Release.Version+" available":"Up to date";}
                catch(Exception error){AppStatus="Check failed";Detail=error.Message;failed=true;}
                Change();
                Task<CliUpdateInfo>[] tasks=tunnels.Select((t,i)=>{
                    Cli[i]=new CliUpdateInfo{state="Checking…"};return t.CliOperation(null);
                }).ToArray();
                Change();CliUpdateInfo[] results=await Task.WhenAll(tasks);
                for(int i=0;i<Cli.Length;i++){Cli[i]=results[i];if(Cli[i].state=="Check failed"||Cli[i].state=="Busy")failed=true;}
                if(!failed)Detail="Checked "+DateTime.Now.ToString("HH:mm")+" · settings and credentials are preserved during updates.";
                else if(AppStatus!="Check failed")Detail="Some cluster checks did not finish. See the details below and retry when connected.";
                string[] notices=CollectNotices();
                Preferences.LastCheckTicks=DateTime.UtcNow.Ticks;
                try{Save();}catch(Exception error){Detail+=" Preferences could not be saved: "+error.Message;}
                if(notices.Length>0&&Notify!=null)Notify(String.Join("; ",notices));
            }finally{Checking=false;NextCheck=DateTime.UtcNow.Add(failed?TimeSpan.FromMinutes(30):TimeSpan.FromHours(6));Change();}
        }
        internal string[] CollectNotices(){
                List<string> notices=new List<string>();
                if(Release!=null&&Release.Available&&AppStatus!="Check failed"&&Preferences.AppNotified!=Release.Version){notices.Add("App v"+Release.Version);Preferences.AppNotified=Release.Version;}
                for(int i=0;i<Cli.Length;i++)if(Cli[i].available){
                    string notified;string key=tunnels[i].Config.Name;
                    if(!Preferences.CliNotified.TryGetValue(key,out notified)||notified!=Cli[i].latest){notices.Add(key+" CLI "+Cli[i].latest);Preferences.CliNotified[key]=Cli[i].latest;}
                }
            return notices.ToArray();
        }
        public async Task InstallCli(int index){
            if(preview||Busy||index<0||index>=Cli.Length||!Cli[index].available)return;
            string expected=Cli[index].latest;CliInstalling[index]=true;Cli[index].state="Updating…";Change();
            try{Cli[index]=await tunnels[index].CliOperation(expected);if(Cli[index].state=="Up to date")await tunnels[index].CheckServer(false);}
            finally{CliInstalling[index]=false;Change();}
        }
        public async Task<string> PrepareApp(){
            if(preview||Busy||Release==null||!Release.Available)throw new InvalidOperationException("Check for an available app update first.");
            Preparing=true;Progress="Downloading the verified app release…";Change();
            try{
                AppRelease release=Release;
                string folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"GeminiTunnelManagerUpdates",Guid.NewGuid().ToString("N"));
                IProgress<string> progress=new System.Progress<string>(text=>{Progress=text;Change();});
                return await Task.Run(()=>AppUpdates.Download(release,folder,text=>progress.Report(text)));
            }finally{Preparing=false;Progress="";Change();}
        }
        public Process StartHelper(string stage,string[] resume){
            string helper=Path.Combine(Paths.Root,"GeminiUpdater.exe");
            if(!File.Exists(helper))throw new FileNotFoundException("The updater helper is missing. Install the full Windows release first.");
            string directory=Path.GetDirectoryName(stage),runner=Path.Combine(directory,"GeminiUpdater.runner.exe");
            File.Copy(helper,runner,false);
            using(Process parent=Process.GetCurrentProcess()){
                string pinned=AppUpdates.Json<ReleaseManifest>(File.ReadAllText(Path.Combine(stage,"release-manifest.json"))).version;
                UpdateJob job=new UpdateJob{Target=Paths.Root.TrimEnd(Path.DirectorySeparatorChar),Stage=stage,Version=pinned,
                    ParentPid=parent.Id,ParentStartUtc=parent.StartTime.ToUniversalTime().ToString("o"),ParentExecutable=Application.ExecutablePath,Resume=resume};
                string path=Path.Combine(directory,"update-job.json");File.WriteAllText(path,AppUpdates.Serialize(job),new UTF8Encoding(false));
                return Process.Start(new ProcessStartInfo(runner,Paths.Quote(path)){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=directory});
            }
        }
    }
}
