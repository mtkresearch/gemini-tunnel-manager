using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace GeminiTunnelManager {
    public sealed class Cluster {
        public string Name;
        public string Server;
        public int Port;
        public bool Registry;
        public string HealthCheck;
    }
    public sealed class Snapshot {
        public string State, Detail, LastError;
        public int Port, Latency;
        public bool Desired;
        public DateTime Checked, Connected, RetryAt;
    }
    public sealed class CommandResult {
        public int Code;
        public string Output, Error;
        public string Text { get { return (Output + "\r\n" + Error).Trim(); } }
    }
    public static class Paths {
        public static readonly string Root = AppDomain.CurrentDomain.BaseDirectory;
        public static readonly string PowerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
        public static readonly string Ssh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\OpenSSH\ssh.exe");
        public static readonly string Logs = Path.Combine(Root, "Logs");
        public static string Profile { get { return TeamConfig.Current.ChromeProfile; } }
        public static string Quote(string value) {
            if (value.IndexOfAny(new char[] {'\r', '\n'}) >= 0) throw new ArgumentException("Invalid process argument.");
            StringBuilder quoted = new StringBuilder("\"");
            int slashes = 0;
            foreach (char character in value) {
                if (character == '\\') { slashes++; continue; }
                if (character == '"') {
                    quoted.Append('\\', slashes * 2 + 1);
                    quoted.Append('"');
                } else {
                    quoted.Append('\\', slashes);
                    quoted.Append(character);
                }
                slashes = 0;
            }
            quoted.Append('\\', slashes * 2);
            quoted.Append('"');
            return quoted.ToString();
        }
        public static string Args(IEnumerable<string> args) { return String.Join(" ", args.Select(Quote)); }
    }
    public static class Commands {
        public static CommandResult Run(string exe, string[] args, int timeout, CancellationToken token, string input = null, Cluster cluster = null) {
            using(Process p=new Process()) {
                p.StartInfo=new ProcessStartInfo(exe,Paths.Args(args)) {
                    UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,
                    RedirectStandardInput=true,WorkingDirectory=Paths.Root
                };
                if(cluster!=null)CredentialStore.Apply(p.StartInfo,cluster);
                IntPtr job=NativeJob.Create();bool started=false;
                try {
                    p.Start();started=true;NativeJob.Attach(job,p.Handle);
                    Task<string> output=p.StandardOutput.ReadToEndAsync(),error=p.StandardError.ReadToEndAsync();
                    Task writer=null;
                    if(input!=null)writer=Task.Run(()=>{try{p.StandardInput.Write(input);p.StandardInput.Close();}catch(IOException){}}); else p.StandardInput.Close();
                    Stopwatch watch=Stopwatch.StartNew();
                    while(!p.WaitForExit(100)) {
                        token.ThrowIfCancellationRequested();
                        if(watch.ElapsedMilliseconds>timeout)throw new TimeoutException("The SSH operation timed out.");
                    }
                    token.ThrowIfCancellationRequested();
                    NativeJob.CloseHandle(job);job=IntPtr.Zero;
                    if(!Task.WaitAll(new Task[]{output,error},3000))throw new TimeoutException("SSH output did not close.");
                    if(writer!=null)writer.Wait(1000);
                    return new CommandResult{Code=p.ExitCode,Output=output.Result,Error=error.Result};
                } finally {
                    if(started)try{if(!p.HasExited){p.Kill();p.WaitForExit(2000);}}catch{}
                    if(job!=IntPtr.Zero)NativeJob.CloseHandle(job);
                }
            }
        }
        public static CommandResult Ssh(Cluster cluster,string command,CancellationToken token,int timeout=30000,string input=null) {
            return Run(Paths.Ssh,new string[]{
                "-T","-o",CredentialStore.Has(cluster)?"BatchMode=no":"BatchMode=yes",
                "-o","StrictHostKeyChecking=yes","-o","NumberOfPasswordPrompts=1",
                "-o","ConnectTimeout=8","-o","ServerAliveInterval=5","-o","ServerAliveCountMax=1",
                cluster.Server,command
            },timeout,token,input,cluster);
        }

        public static CommandResult Health(Cluster cluster, int port, CancellationToken token) {
            string cmd = "python3 -c \"import urllib.request; r=urllib.request.urlopen('http://127.0.0.1:" +
                port + "/json/version',timeout=4); print('GEMINI_TUNNEL_OK' if r.status==200 else 'GEMINI_TUNNEL_FAILED')\"";
            return Ssh(cluster, cmd, token);
        }
        public static string Explain(string error) {
            string text = error.ToLowerInvariant();
            if (text.Contains("already running")) return "A separate launcher owns this tunnel. Close its window, then click Start.";
            if (text.Contains("remote port forwarding failed") || text.Contains("occupied"))
                return "The cluster port is occupied, or forwarding is denied. Use Troubleshoot to inspect the listener.";
            if (text.Contains("host key") || text.Contains("identification has changed"))
                return "SSH host verification needs attention. Verify the cluster host key before accepting it in an interactive SSH session.";
            if (text.Contains("permission denied") || text.Contains("sign_and_send_pubkey"))
                return "SSH authentication failed. Test SSH in a terminal and load any passphrase-protected key into the approved SSH agent.";
            if (text.Contains("could not resolve") || text.Contains("unknown host"))
                return "The SSH alias or hostname could not be resolved. Check the SSH configuration.";
            if (text.Contains("refused")) return "The cluster refused the connection. Check VPN connectivity and whether SSH is running on the cluster.";
            if (text.Contains("no route") || text.Contains("timed out") || text.Contains("closed by remote"))
                return "The cluster is unreachable or closed the connection. Check GlobalProtect and cluster availability.";
            return "Review the log and run Troubleshoot for the failing connection.";
        }
    }
    public sealed class BrowserService {
        public static string GeminiUrl { get { return TeamConfig.Current.GeminiUrl; } }
        readonly object gate = new object();
        public static string Get(string suffix) {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:9222/" + suffix);
            req.Proxy = null; req.Timeout = 2000; req.ReadWriteTimeout = 2000;
            using (WebResponse response = req.GetResponse())
            using (StreamReader reader = new StreamReader(response.GetResponseStream())) return reader.ReadToEnd();
        }
        public static bool Ready() { try { return Get("json/version").Contains("\"Browser\""); } catch { return false; } }
        public static string ChromePath() {
            string[] candidates = {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe")
            };
            string path = candidates.FirstOrDefault(File.Exists);
            if (path == null) throw new FileNotFoundException("Google Chrome is not installed.");
            return path;
        }
        public void Ensure(CancellationToken token) {
            lock (gate) {
                token.ThrowIfCancellationRequested();
                if (Ready()) return;
                Launch(false);
                for (int i = 0; i < 30; i++) {
                    if (token.WaitHandle.WaitOne(500)) token.ThrowIfCancellationRequested();
                    if (Ready()) return;
                }
                throw new InvalidOperationException("Chrome did not open its debug endpoint. Close any stuck dedicated Gemini Chrome instance, then use Sign in.");
            }
        }
        void Launch(bool visible) {
            List<string> args = new List<string> {
                "--remote-debugging-port=9222", "--remote-debugging-address=127.0.0.1",
                "--user-data-dir=" + Paths.Profile, "--no-first-run", "--no-default-browser-check",
                "--disable-background-timer-throttling", "--disable-renderer-backgrounding",
                "--disable-backgrounding-occluded-windows", "--window-size=1280,900"
            };
            if (!visible) args.Add("--headless=new");
            args.Add(GeminiUrl);
            Process.Start(new ProcessStartInfo(ChromePath(), Paths.Args(args)) { UseShellExecute = false, CreateNoWindow = true }).Dispose();
        }
        public void OpenSignIn() {
            lock (gate) {
                using (ManagementObjectSearcher query = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='chrome.exe'")) {
                    foreach (ManagementObject process in query.Get()) {
                        string command = Convert.ToString(process["CommandLine"]);
                        if (command.IndexOf("--remote-debugging-port=9222", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            command.IndexOf(Paths.Profile, StringComparison.OrdinalIgnoreCase) >= 0) {
                            try { using (Process p = Process.GetProcessById(Convert.ToInt32(process["ProcessId"]))) { p.Kill(); p.WaitForExit(3000); } }
                            catch (ArgumentException) { }
                        }
                    }
                }
                if (Ready()) throw new InvalidOperationException("Port 9222 is still in use. Close the dedicated Gemini Chrome window and try Sign in again.");
                Launch(true);
            }
        }
    }
    public sealed partial class Tunnel : IDisposable {
        public readonly Cluster Config;
        readonly BrowserService browser;
        readonly object gate = new object(), logGate = new object();
        readonly Queue<string> lines = new Queue<string>();
        Snapshot status;
        CancellationTokenSource cancel;
        Task worker;
        Process child;
        IntPtr job = IntPtr.Zero;
        public Tunnel(Cluster config, BrowserService browser) {
            Config = config; this.browser = browser;
            status = new Snapshot { State = "Stopped", Detail = "Ready to start.", Port = config.Port, Latency = -1 };
            Directory.CreateDirectory(Paths.Logs);
        }
        public Snapshot Read() {
            lock (gate) return new Snapshot {
                State=status.State, Detail=status.Detail, LastError=status.LastError, Port=status.Port,
                Desired=status.Desired, Checked=status.Checked, Connected=status.Connected,
                RetryAt=status.RetryAt, Latency=status.Latency
            };
        }
        void State(string state, string detail) {
            lock (gate) { status.State = state; status.Detail = detail; }
            Log(state + "  " + detail);
        }
        public void Log(string line) {
            if (String.IsNullOrWhiteSpace(line)) return;
            string entry = DateTime.Now.ToString("HH:mm:ss") + "  " + line;
            lock (logGate) {
                lines.Enqueue(entry); while (lines.Count > 1500) lines.Dequeue();
                try { File.AppendAllText(Path.Combine(Paths.Logs, Config.Name + ".log"), DateTime.Now.ToString("yyyy-MM-dd ") + entry + Environment.NewLine); } catch { }
            }
        }
        public string LogText() { lock (logGate) return String.Join(Environment.NewLine, lines); }
        public void Start() {
            if(TeamConfig.Current.GeminiUrl.Contains("YOUR_CONFIG_ID")){State("Blocked","Set your approved Gemini Enterprise URL in Settings first.");return;}
            lock (gate) {
                if (worker != null && !worker.IsCompleted) return;
                cancel = new CancellationTokenSource();
                status.Desired = true; status.State = "Starting"; status.Detail = "Checking Chrome and SSH.";
                status.LastError = ""; status.Connected = DateTime.MinValue;
                CancellationToken token = cancel.Token;
                worker = Task.Run(() => Loop(token));
            }
        }
        public async Task Stop() {
            Task running;
            lock (gate) {
                status.Desired=false;
                if (cancel != null) cancel.Cancel();
                running=worker;
                if (running != null && !running.IsCompleted) { status.State="Stopping"; status.Detail="Closing the supervised SSH connection."; }
            }
            KillChild();
            if (running != null) await running;
            State("Stopped", "Tunnel stopped.");
            lock (gate) { status.Connected=DateTime.MinValue; status.RetryAt=DateTime.MinValue; }
        }
        void KillChild() {
            lock (gate) {
                if (child != null) { try { if (!child.HasExited) child.Kill(); } catch { } }
            }
        }
        public void Dispose() {
            lock (gate) {
                if (cancel != null) cancel.Cancel();
                if (job != IntPtr.Zero) { NativeJob.CloseHandle(job); job=IntPtr.Zero; }
            }
        }
        void Loop(CancellationToken token) {
            int delay=5; int forwardConflicts=0;
            try {
                while (!token.IsCancellationRequested) {
                    try {
                        State("Starting", "Checking SSH access.");
                        if(!Access.Ensure(Config,token)){State("Blocked","SSH sign-in cancelled. Use SSH sign-in to retry.");return;}
                        State("Starting", "Checking the dedicated Chrome browser.");
                        browser.Ensure(token);
                        if (Config.Registry) {
                            State("Starting", "Checking SSH and the cluster port registry.");
                            CommandResult registry = Commands.Ssh(Config, "if test -r /proj/MR_dataset/opencode-mtk/ports.py; then python3 /proj/MR_dataset/opencode-mtk/ports.py; elif test -r \"$HOME/antigravity/ports.py\"; then python3 \"$HOME/antigravity/ports.py\"; else echo GEMINI_PORT_REGISTRY_ABSENT; fi", token);
                            var match = System.Text.RegularExpressions.Regex.Match(registry.Output, @"(?m)^CDP=(\d+)\s*$");
                            if (registry.Code==0 && registry.Output.Contains("GEMINI_PORT_REGISTRY_ABSENT") && Config.Name=="colglx1200") {
                                lock(gate)status.Port=Config.Port;
                                Log("Shared registry unavailable; using the installed colglx1200 fallback port 9233.");
                            } else {
                            if (registry.Code != 0 || !match.Success) {
                                string error = registry.Text;
                                lock (gate) status.LastError=error;
                                if (registry.Code == 0) throw new InvalidOperationException("The cluster port registry returned no CDP port.");
                                if (error.Contains("Permission denied") || error.Contains("Host key verification")) {
                                    State("Blocked", Commands.Explain(error)); return;
                                }
                                throw new IOException(Commands.Explain(error));
                            }
                            int port=Int32.Parse(match.Groups[1].Value);
                            if (port < 1 || port > 65535) throw new InvalidOperationException("The registry returned an invalid port.");
                            lock (gate) status.Port=port;
                            }
                        }
                        token.ThrowIfCancellationRequested();
                        Snapshot current=Read();
                        string helper=Path.Combine(Paths.Root, "Seat_Ssh.ps1");
                        if (!File.Exists(helper)) throw new FileNotFoundException("Seat_Ssh.ps1 is missing from the app folder.");
                        string[] args = {
                            "-NoProfile", "-ExecutionPolicy", "RemoteSigned", "-File", helper,
                            "-Server", Config.Server, "-RemotePort", current.Port.ToString(),
                            "-HealthCheck", Config.HealthCheck
                        };
                        State("Starting", "Opening the reverse SSH listener.");
                        int confirmed=0;
                        using (Process process = new Process()) {
                            process.StartInfo = new ProcessStartInfo(Paths.PowerShell, Paths.Args(args)) {
                                UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true,
                                RedirectStandardError=true, WorkingDirectory=Paths.Root
                            };
                            process.OutputDataReceived += (sender,e) => {
                                if (e.Data == null) return;
                                Log(e.Data);
                                if (e.Data.Contains("SSH confirmed reverse listener")) Interlocked.Exchange(ref confirmed,1);
                                if (e.Data.StartsWith("[FAIL]")) { lock (gate) status.LastError=e.Data; }
                            };
                            process.ErrorDataReceived += (sender,e) => { if (e.Data != null) Log(e.Data); };
                            lock (gate) {
                                token.ThrowIfCancellationRequested();
                                job=NativeJob.Create();
                                try {
                                    CredentialStore.Apply(process.StartInfo,Config);
                                    process.Start();
                                    NativeJob.Attach(job,process.Handle);
                                    child=process;
                                } catch {
                                    try { if (!process.HasExited) process.Kill(); } catch { }
                                    NativeJob.CloseHandle(job); job=IntPtr.Zero; throw;
                                }
                            }
                            process.BeginOutputReadLine(); process.BeginErrorReadLine();
                            DateTime nextCheck=DateTime.MinValue;
                            Stopwatch startup=Stopwatch.StartNew();
                            int failures=0;
                            while (!process.HasExited) {
                                token.ThrowIfCancellationRequested();
                                if (Interlocked.CompareExchange(ref confirmed,0,0) == 1 && DateTime.UtcNow >= nextCheck) {
                                    Stopwatch health=Stopwatch.StartNew();
                                    CommandResult check=Commands.Health(Config,current.Port,token);
                                    bool good=check.Code==0 && check.Output.Contains("GEMINI_TUNNEL_OK");
                                    lock (gate) { status.Checked=DateTime.UtcNow; status.Latency=(int)health.ElapsedMilliseconds; }
                                    if (good) {
                                        if (Read().State != "Running") State("Running", "Reverse listener and cluster-to-Chrome check passed.");
                                        lock (gate) { if (status.Connected==DateTime.MinValue) status.Connected=DateTime.UtcNow; status.LastError=""; status.RetryAt=DateTime.MinValue; }
                                        failures=0; delay=5; forwardConflicts=0;
                                        ScheduleServerCheck();
                                    } else {
                                        lock (gate) status.LastError=check.Text;
                                        State("Degraded", "The listener opened, but the cluster-to-Chrome check failed.");
                                        if (++failures >= 2) throw new IOException("Two consecutive tunnel health checks failed.");
                                    }
                                    nextCheck=DateTime.UtcNow.AddSeconds(25);
                                }
                                if (Interlocked.CompareExchange(ref confirmed,0,0)==0 && startup.Elapsed.TotalSeconds>40)
                                    throw new TimeoutException("SSH did not confirm the reverse listener within 40 seconds. Check the SSH log.");
                                token.WaitHandle.WaitOne(300);
                            }
                            process.WaitForExit();
                            token.ThrowIfCancellationRequested();
                            string error=Read().LastError;
                            if(process.ExitCode==73 && Config.HealthCheck=="Managed" && error.Contains("Port") && forwardConflicts++<3)
                                throw new IOException("Waiting briefly for the previous managed SSH listener to close.");
                            if (process.ExitCode==73 || process.ExitCode==77 || process.ExitCode==70) {
                                State("Blocked", String.IsNullOrEmpty(error) ? "SSH needs attention. Open Troubleshoot or the session log." : Commands.Explain(error));
                                return;
                            }
                            throw new IOException("The tunnel or its Chrome health check ended.");
                        }
                    } catch (OperationCanceledException) { break; }
                    catch (Exception error) {
                        Log(error.Message);
                        lock (gate) { status.LastError=error.Message; status.Connected=DateTime.MinValue; }
                    } finally {
                        lock (gate) {
                            if (job!=IntPtr.Zero) { NativeJob.CloseHandle(job); job=IntPtr.Zero; }
                            child=null;
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    lock (gate) status.RetryAt=DateTime.UtcNow.AddSeconds(delay);
                    State("Retrying", "Connection interrupted. Retrying in " + delay + " seconds.");
                    if (token.WaitHandle.WaitOne(delay*1000)) break;
                    delay=Math.Min(30,delay*2);
                }
            } catch (OperationCanceledException) { }
            catch (Exception error) { State("Blocked",error.Message); }
            finally { lock (gate) { status.Desired=false; if (status.State!="Blocked") { status.State="Stopped"; status.Detail="Tunnel stopped."; } } }
        }
        public Task<string> Diagnose() {
            return Task.Run(() => {
                StringBuilder report=new StringBuilder();
                Action<string> add=line=>{ report.AppendLine(line); Log(line); };
                add("Diagnostics for " + Config.Name + " — " + DateTime.Now.ToString("g"));
                add("");
                add("Chrome on laptop: " + (BrowserService.Ready() ? "responding on loopback port 9222" : "not responding"));
                try {
                    CommandResult config=Commands.Run(Paths.Ssh,new string[]{"-G",Config.Server},5000,CancellationToken.None);
                    foreach (string line in config.Output.Split('\n'))
                        if (System.Text.RegularExpressions.Regex.IsMatch(line,@"^(hostname|port|user|proxyjump|proxycommand) ")) add(line.Trim());
                    CommandResult ssh=Commands.Ssh(Config,"true",CancellationToken.None);
                    if (ssh.Code!=0) { add("SSH login failed."); add(Commands.Explain(ssh.Text)); add(ssh.Text); return report.ToString(); }
                    add("SSH login: passed");
                    if (Config.Registry) {
                        CommandResult ports=Commands.Ssh(Config,"python3 /proj/MR_dataset/opencode-mtk/ports.py",CancellationToken.None);
                        add("Port registry:"); add(ports.Text);
                    }
                    Snapshot current=Read();
                    CommandResult health=Commands.Health(Config,current.Port,CancellationToken.None);
                    bool ok=health.Code==0 && health.Output.Contains("GEMINI_TUNNEL_OK");
                    add("Cluster-to-Chrome tunnel: " + (ok ? "passed" : "failed"));
                    if (!ok) {
                        add(health.Text);
                        CommandResult listener=Commands.Ssh(Config,"ss -ltn 'sport = :" + current.Port + "'",CancellationToken.None);
                        add("Cluster listener:"); add(listener.Text);
                        add("If this port is occupied by an older launcher, close that launcher. The app only stops tunnels it owns.");
                    }
                    string root=Config.Name=="colglx1200" ? "\"$HOME/opencode-mtk-linux\"" : "/proj/MR_dataset/opencode-mtk";
                    CommandResult seat=Commands.Ssh(Config,"if test -x " + root + "/run_opencode2.sh; then cd " + root +
                        " && MTK_SEAT_CDP_PORT=" + current.Port + " ./run_opencode2.sh --status; else echo 'Gemini sign-in status tool unavailable on this host.'; fi",CancellationToken.None);
                    add("Gemini seat status:"); add(seat.Text);
                    if (seat.Text.Contains("NOT signed in")) add("Use Sign in to reopen the dedicated Chrome profile, then finish the company Google sign-in.");
                } catch (Exception error) { add(error.Message); }
                return report.ToString();
            });
        }
    }
    public static class NativeJob {
        [StructLayout(LayoutKind.Sequential)] struct Basic {
            public long ProcessTime,JobTime; public uint Flags; public UIntPtr Minimum,Maximum;
            public uint Count; public UIntPtr Affinity; public uint Priority,Scheduling;
        }
        [StructLayout(LayoutKind.Sequential)] struct Io { public ulong Read,Write,Other,ReadBytes,WriteBytes,OtherBytes; }
        [StructLayout(LayoutKind.Sequential)] struct Extended {
            public Basic Basic; public Io Io; public UIntPtr ProcessMemory,JobMemory,PeakProcessMemory,PeakJobMemory;
        }
        [DllImport("kernel32.dll",SetLastError=true)] static extern IntPtr CreateJobObject(IntPtr attributes,string name);
        [DllImport("kernel32.dll",SetLastError=true)] static extern bool SetInformationJobObject(IntPtr job,int kind,ref Extended data,uint length);
        [DllImport("kernel32.dll",SetLastError=true)] static extern bool AssignProcessToJobObject(IntPtr job,IntPtr process);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
        public static IntPtr Create() {
            IntPtr job=CreateJobObject(IntPtr.Zero,null);
            if(job==IntPtr.Zero)throw new System.ComponentModel.Win32Exception();
            Extended limits=new Extended(); limits.Basic.Flags=0x2000;
            if(!SetInformationJobObject(job,9,ref limits,(uint)Marshal.SizeOf(limits))) {
                int error=Marshal.GetLastWin32Error();CloseHandle(job);throw new System.ComponentModel.Win32Exception(error);
            }
            return job;
        }
        public static void Attach(IntPtr job,IntPtr process) {
            if(!AssignProcessToJobObject(job,process))throw new System.ComponentModel.Win32Exception();
        }
    }
    public static class Program {
        [STAThread] public static int Main(string[] args) {
            Directory.CreateDirectory(Paths.Logs);
            string[] resumeTargets=null;try{TeamConfig.Load();int resumeAt=Array.IndexOf(args,"--resume-targets");if(resumeAt>=0){if(resumeAt+1>=args.Length)throw new InvalidDataException("Missing resume targets.");resumeTargets=AppUpdates.DecodeResume(args[resumeAt+1],TeamConfig.Current.Clusters.Select(c=>c.Name).ToArray());}}catch(Exception error){MessageBox.Show(error.Message,"Check connection settings");return 1;}
            if(args.Contains("--provision-servers"))return ProvisionServers();
            if(args.Length>0&&args[0]=="--test-engine")return EngineTest();
            bool owned;
            using(Mutex single=new Mutex(true,@"Local\GeminiTunnelManager-"+TeamConfig.Id,out owned)) {
                if(!owned) {
                    Process[] others=Process.GetProcessesByName("Gemini Tunnel Manager");
                    foreach(Process p in others)if(p.Id!=Process.GetCurrentProcess().Id&&p.MainWindowHandle!=IntPtr.Zero) {
                        ShowWindow(p.MainWindowHandle,9);SetForegroundWindow(p.MainWindowHandle);return 0;
                    }
                    try { using(EventWaitHandle signal=EventWaitHandle.OpenExisting(@"Local\GeminiTunnelManager-Show-"+TeamConfig.Id))signal.Set(); } catch(WaitHandleCannotBeOpenedException) { MessageBox.Show("Gemini Tunnel Manager is starting. Open it from the system tray."); } return 0;
                }
                Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
                CredentialStore.PurgeTemporary();
                BrowserService browser=new BrowserService();
                Tunnel[] tunnels=MakeTunnels(browser);
                try {
                    using(MainForm form=new MainForm(tunnels,browser)) {
                        form.Shown+=async(s,e)=>{
                            if(TeamConfig.Current.GeminiUrl.Contains("YOUR_CONFIG_ID"))await form.ConfigureConnections();
                            if((args.Contains("--start-both")||args.Contains("--start-all"))&&!TeamConfig.Current.GeminiUrl.Contains("YOUR_CONFIG_ID"))
                                foreach(Tunnel t in tunnels)t.Start();else if(resumeTargets!=null&&!TeamConfig.Current.GeminiUrl.Contains("YOUR_CONFIG_ID"))foreach(Tunnel t in tunnels.Where(t=>resumeTargets.Contains(t.Config.Name)))t.Start();
                        };
                        if(args.Contains("--preview"))form.Shown+=async(s,e)=>{await Task.Delay(2000);form.SavePreview(Path.Combine(Path.GetTempPath(),"gemini-tunnel-manager.png"));};
                        Application.Run(form);
                    }
                }catch(Exception error){MessageBox.Show(error.ToString(),"Gemini Tunnel Manager");return 1;}
                finally{foreach(Tunnel t in tunnels)t.Dispose();}
            }
            return 0;
        }
        static Tunnel[] MakeTunnels(BrowserService browser) {
            return TeamConfig.Current.Clusters.Select(config=>new Tunnel(config,browser)).ToArray();
        }
        static int ProvisionServers() {
            StringBuilder report=new StringBuilder();int code=0;
            BrowserService browser=new BrowserService();Tunnel[] tunnels=MakeTunnels(browser);
            Awake.Update(true);
            try {
                foreach(Tunnel tunnel in tunnels) {
                    try {
                        report.AppendLine(tunnel.Config.Name+" setup started");
                        File.WriteAllText(Path.Combine(Paths.Logs,"server-provision.log"),report.ToString());
                        tunnel.InstallServer().GetAwaiter().GetResult();
                        tunnel.Start();Stopwatch wait=Stopwatch.StartNew();
                        while(wait.Elapsed.TotalSeconds<100&&tunnel.Read().State!="Running"&&tunnel.Read().State!="Blocked")Thread.Sleep(500);
                        ServerInfo state=tunnel.CheckServer(true).GetAwaiter().GetResult();
                        report.AppendLine(tunnel.Config.Name+": "+state.State+"; login verified="+state.LoginVerified+"; "+state.Detail);
                        if(state.State!="Ready"||!state.LoginVerified)code=1;
                    }catch(Exception error){report.AppendLine(tunnel.Config.Name+": "+error);code=1;}
                    File.WriteAllText(Path.Combine(Paths.Logs,"server-provision.log"),report.ToString());
                }
            }finally{foreach(Tunnel tunnel in tunnels){tunnel.Stop().GetAwaiter().GetResult();tunnel.Dispose();}Awake.Update(false);}
            return code;
        }
        static int EngineTest() {
            StringBuilder report=new StringBuilder();int code=0;
            BrowserService browser=new BrowserService();Tunnel[] tunnels=MakeTunnels(browser);
            try {
                foreach(Tunnel tunnel in tunnels) {
                    tunnel.Start();Stopwatch wait=Stopwatch.StartNew();
                    while(wait.Elapsed.TotalSeconds<65) {
                        Snapshot s=tunnel.Read();
                        if(s.State=="Running"||s.State=="Blocked")break;
                        Thread.Sleep(500);
                    }
                    Snapshot state=tunnel.Read();
                    report.AppendLine(tunnel.Config.Name+" start: "+state.State+" — "+state.Detail);
                    if(state.State!="Running")code=1;
                    if(state.State=="Running") {
                        tunnel.Stop().GetAwaiter().GetResult();
                        report.AppendLine(tunnel.Config.Name+" stop: "+tunnel.Read().State);
                        CommandResult closed=Commands.Ssh(tunnel.Config,"ss -ltn 'sport = :"+state.Port+"'",CancellationToken.None);
                        bool free=!closed.Output.Contains("127.0.0.1:"+state.Port);
                        report.AppendLine(tunnel.Config.Name+" listener released: "+free);
                        if(!free)code=1;
                    }
                    report.AppendLine(tunnel.LogText());
                }
            }catch(Exception error){report.AppendLine(error.ToString());code=1;}
            finally{foreach(Tunnel t in tunnels){t.Stop().GetAwaiter().GetResult();t.Dispose();}}
            File.WriteAllText(Path.Combine(Paths.Logs,"engine-test.log"),report.ToString());
            return code;
        }
        [DllImport("user32.dll")]static extern bool ShowWindow(IntPtr window,int command);
        [DllImport("user32.dll")]static extern bool SetForegroundWindow(IntPtr window);
    }
}
