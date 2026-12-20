using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace GeminiTunnelManager {
    public sealed class TeamSettings {
        public bool KeepAwake = true;
        public string ChromeProfile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "mtk-gw-chrome-profile");
        public string GeminiUrl = "https://vertexaisearch.cloud.google.com/home/cid/YOUR_CONFIG_ID";
        public Cluster[] Clusters = new Cluster[] {
            new Cluster{Name="colglx1200",Server="colglx1200",Port=9233,Registry=true,HealthCheck="Managed"},
            new Cluster{Name="colglx2002",Server="colglx2002",Port=25988,Registry=true,HealthCheck="Managed"},
            new Cluster{Name="colglx2003",Server="colglx2003",Port=25988,Registry=true,HealthCheck="Managed"}
        };
    }
    public static class TeamConfig {
        public static TeamSettings Current = new TeamSettings();
        public static readonly string FilePath = Path.Combine(Paths.Root,"seat-servers.json");
        public static string Id {
            get { return System.Security.Principal.WindowsIdentity.GetCurrent().User.Value; }
        }
        public static void Load() {
            if(File.Exists(FilePath)) Current=new JavaScriptSerializer().Deserialize<TeamSettings>(File.ReadAllText(FilePath));
            if(Current==null||Current.Clusters==null||Current.Clusters.Length!=3)throw new InvalidDataException("seat-servers.json must contain the three cluster entries.");
            Current.ChromeProfile=Environment.ExpandEnvironmentVariables(Current.ChromeProfile);
            foreach(Cluster c in Current.Clusters) Validate(c);
            if(Current.Clusters.Select(c=>c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=3)throw new InvalidDataException("Cluster names must be unique.");
            if(!Uri.IsWellFormedUriString(Current.GeminiUrl,UriKind.Absolute)||new Uri(Current.GeminiUrl).Scheme!="https")
                throw new InvalidDataException("The Gemini URL must use HTTPS.");
            if(!File.Exists(FilePath)) {
                string legacy=Path.Combine(Paths.Root,"seat-server.txt");
                if(File.Exists(legacy)) {
                    string saved=File.ReadAllText(legacy).Trim();
                    if(saved.Length>0) { Current.Clusters[1].Server=saved;Validate(Current.Clusters[1]); }
                }
                Save();
            }
            string selectedFile=Path.Combine(Paths.Root,"seat-server.txt");
            if(!File.Exists(selectedFile))File.WriteAllText(selectedFile,Current.Clusters[0].Server+Environment.NewLine);
        }
        public static void Validate(Cluster c) {
            if(c==null||!System.Text.RegularExpressions.Regex.IsMatch(c.Name??"",@"^[A-Za-z0-9_.-]+$")||
                !System.Text.RegularExpressions.Regex.IsMatch(c.Server??"",@"^[A-Za-z0-9_][A-Za-z0-9_.@:\[\]-]*$")||
                c.Port<1||c.Port>65535)throw new InvalidDataException("Invalid cluster name, SSH target, or fallback port.");
        }
        static readonly object settingsGate=new object();
        public static void Save() {
            lock(settingsGate){
            string tmp=FilePath+".tmp";
            File.WriteAllText(tmp,new JavaScriptSerializer().Serialize(Current),new UTF8Encoding(false));
            if(File.Exists(FilePath))File.Replace(tmp,FilePath,null);else File.Move(tmp,FilePath);
            }
        }
        public static string ConfigId() {
            string id=new Uri(Current.GeminiUrl).AbsolutePath.TrimEnd('/').Split('/').Last();
            if(id=="YOUR_CONFIG_ID")throw new InvalidOperationException("Set your approved Gemini Enterprise URL in Settings first.");
            if(!System.Text.RegularExpressions.Regex.IsMatch(id,@"^[A-Za-z0-9_-]+$"))throw new InvalidOperationException("The Gemini URL must end with its configuration ID.");
            return id;
        }
    }
    public sealed class StoredCredential {
        public string Kind="Password";
        public string Secret="";
        public bool Persistent;
    }
    public static class CredentialStore {
        static readonly object gate=new object();
        static readonly HashSet<string> temporary=new HashSet<string>();
        public static string FileFor(Cluster cluster) {
            string id;
            using(SHA256 sha=SHA256.Create())id=BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(cluster.Server))).Replace("-","");
            return Path.Combine(Paths.Root,"UserData","Credentials",id+".dat");
        }
        public static bool Has(Cluster cluster) {return File.Exists(FileFor(cluster));}
        public static void Write(Cluster cluster,string secret,string kind,bool remember) {
            string path=FileFor(cluster);Directory.CreateDirectory(Path.GetDirectoryName(path));
            byte[] plain=Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(new StoredCredential{Secret=secret,Kind=kind,Persistent=remember}));
            try { File.WriteAllBytes(path,ProtectedData.Protect(plain,null,DataProtectionScope.CurrentUser)); }
            finally { Array.Clear(plain,0,plain.Length); }
            lock(gate){if(remember)temporary.Remove(path);else temporary.Add(path);}
        }
        public static StoredCredential Read(string path) {
            byte[] plain=ProtectedData.Unprotect(File.ReadAllBytes(path),null,DataProtectionScope.CurrentUser);
            try{return new JavaScriptSerializer().Deserialize<StoredCredential>(Encoding.UTF8.GetString(plain));}
            finally{Array.Clear(plain,0,plain.Length);}
        }
        public static void Apply(ProcessStartInfo info,Cluster cluster) {
            info.EnvironmentVariables["SSH_ASKPASS"]=Path.Combine(Paths.Root,"GeminiSshAskPass.exe");
            info.EnvironmentVariables["SSH_ASKPASS_REQUIRE"]="force";
            info.EnvironmentVariables["DISPLAY"]="gemini-tunnel-manager";
            string file=FileFor(cluster);
            info.EnvironmentVariables["GEMINI_CREDENTIAL_FILE"]=File.Exists(file)?file:"";
        }
        public static void Cleanup() {
            lock(gate)foreach(string path in temporary)try{File.Delete(path);}catch{}
        }
        public static void PurgeTemporary() {
            string dir=Path.Combine(Paths.Root,"UserData","Credentials");
            if(!Directory.Exists(dir))return;
            foreach(string file in Directory.GetFiles(dir,"*.dat"))try{if(!Read(file).Persistent)File.Delete(file);}catch{}
        }
    }
    public static class Access {
        public static Func<Cluster,string,bool> Prompt;
        public static bool Ensure(Cluster cluster,CancellationToken token) {
            CommandResult test=Commands.Ssh(cluster,"true",token);
            if(test.Code==0)return true;
            if(test.Text.Contains("Permission denied")||test.Text.Contains("sign_and_send_pubkey")) {
                if(Prompt==null||!Prompt(cluster,test.Text))return false;
                test=Commands.Ssh(cluster,"true",token);
                if(test.Code==0)return true;
            }
            throw new IOException(Commands.Explain(test.Text)+"\r\n"+test.Text);
        }
    }
    public sealed class CredentialDialog:Form {
        readonly TextBox user,password;
        readonly ComboBox kind;
        readonly CheckBox remember;
        public string UserName {get{return user.Text.Trim();}}
        public string Secret {get{return password.Text;}}
        public string Kind {get{return kind.SelectedIndex==1?"Passphrase":"Password";}}
        public bool Remember {get{return remember.Checked;}}
        public CredentialDialog(Cluster cluster,string error) {
            Text="SSH sign-in — "+cluster.Name;Font=new Font("Segoe UI",10);Size=new Size(540,380);
            FormBorderStyle=FormBorderStyle.FixedDialog;MaximizeBox=false;MinimizeBox=false;StartPosition=FormStartPosition.CenterParent;
            Label help=new Label{Text="Use the account authorized for this cluster. Existing SSH keys and the Windows SSH agent are tried first.",Location=new Point(20,18),Size=new Size(480,50)};
            Controls.Add(help);
            Controls.Add(new Label{Text="SSH username",Location=new Point(20,82),AutoSize=true});
            user=new TextBox{Location=new Point(185,78),Width=305};
            string target=cluster.Server;user.Text=target.Contains("@")?target.Substring(0,target.IndexOf('@')):Environment.UserName;
            Controls.Add(user);
            Controls.Add(new Label{Text="Credential type",Location=new Point(20,125),AutoSize=true});
            kind=new ComboBox{Location=new Point(185,120),Width=305,DropDownStyle=ComboBoxStyle.DropDownList};
            kind.Items.AddRange(new object[]{"SSH password","SSH key passphrase"});kind.SelectedIndex=0;Controls.Add(kind);
            Controls.Add(new Label{Text="Password / passphrase",Location=new Point(20,166),AutoSize=true});
            password=new TextBox{Location=new Point(185,161),Width=305,UseSystemPasswordChar=true};Controls.Add(password);
            remember=new CheckBox{Text="Remember, encrypted for my Windows account",Location=new Point(20,208),Width=480};Controls.Add(remember);
            Button ok=Ui.Button("Sign in",true);ok.Location=new Point(304,270);ok.DialogResult=DialogResult.OK;
            Button cancel=Ui.Button("Cancel",false);cancel.Location=new Point(400,270);cancel.DialogResult=DialogResult.Cancel;
            ok.Click+=(s,e)=>{if(UserName.Length==0||Secret.Length==0){MessageBox.Show(this,"Enter the username and credential.");DialogResult=DialogResult.None;}};
            Controls.AddRange(new Control[]{ok,cancel});AcceptButton=ok;CancelButton=cancel;
        }
    }
    public sealed class SettingsDialog:Form {
        readonly DataGridView grid;
        readonly TextBox url,profile;
        public SettingsDialog() {
            Text="Connection settings";Size=new Size(800,470);MinimumSize=Size;StartPosition=FormStartPosition.CenterParent;Font=new Font("Segoe UI",10);
            TableLayoutPanel layout=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(18),ColumnCount=1,RowCount=7};
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute,44));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,155));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute,28));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,32));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute,28));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,32));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            layout.Controls.Add(new Label{Text="Use your SSH aliases or username@hostname. SSH ports, proxy hops and keys come from your Windows SSH config.",Dock=DockStyle.Fill});
            grid=new DataGridView{Dock=DockStyle.Fill,AllowUserToAddRows=false,AllowUserToDeleteRows=false,RowHeadersVisible=false,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill};
            grid.Columns.Add("Name","Cluster");grid.Columns[0].ReadOnly=true;grid.Columns.Add("Server","SSH target");grid.Columns.Add("Port","Fallback CDP port");
            foreach(Cluster c in TeamConfig.Current.Clusters)grid.Rows.Add(c.Name,c.Server,c.Port);
            layout.Controls.Add(grid);
            layout.Controls.Add(new Label{Text="Gemini Enterprise URL",Dock=DockStyle.Fill});
            url=new TextBox{Text=TeamConfig.Current.GeminiUrl,Dock=DockStyle.Fill};layout.Controls.Add(url);
            layout.Controls.Add(new Label{Text="Dedicated Chrome profile",Dock=DockStyle.Fill});
            profile=new TextBox{Text=TeamConfig.Current.ChromeProfile,Dock=DockStyle.Fill};layout.Controls.Add(profile);
            FlowLayoutPanel actions=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft};
            Button save=Ui.Button("Save",true),cancel=Ui.Button("Cancel",false);cancel.DialogResult=DialogResult.Cancel;
            save.Click+=(s,e)=>{try{
                List<Cluster> changed=new List<Cluster>();
                foreach(DataGridViewRow row in grid.Rows){Cluster c=new Cluster{Name=Convert.ToString(row.Cells[0].Value),Server=Convert.ToString(row.Cells[1].Value).Trim(),Port=Int32.Parse(Convert.ToString(row.Cells[2].Value)),Registry=true,HealthCheck="Managed"};TeamConfig.Validate(c);changed.Add(c);}
                Uri address=new Uri(url.Text.Trim());if(address.Scheme!="https")throw new InvalidOperationException("Use an HTTPS Gemini URL.");
                if(address.AbsolutePath.Contains("YOUR_CONFIG_ID"))throw new InvalidOperationException("Enter your approved Gemini Enterprise URL.");
                if(!Path.IsPathRooted(profile.Text.Trim()))throw new InvalidOperationException("Use an absolute Chrome profile path.");
                for(int i=0;i<changed.Count;i++){Cluster c=TeamConfig.Current.Clusters[i];c.Server=changed[i].Server;c.Port=changed[i].Port;c.Registry=true;c.HealthCheck="Managed";}
                TeamConfig.Current.GeminiUrl=url.Text.Trim();TeamConfig.Current.ChromeProfile=profile.Text.Trim();TeamConfig.Save();DialogResult=DialogResult.OK;Close();
            }catch(Exception error){MessageBox.Show(this,error.Message,"Check settings");}};
            actions.Controls.AddRange(new Control[]{cancel,save});layout.Controls.Add(actions);Controls.Add(layout);CancelButton=cancel;
        }
    }
    public sealed class ServerInfo {
        public bool Installed,Tunnel,LoginVerified;
        public string Node="",Cli="",Seat="none",State="Not checked",Detail="Install or check the server setup.";
        public static ServerInfo FromJson(string json) {
            Dictionary<string,object> data=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(json);
            ServerInfo s=new ServerInfo{Installed=Convert.ToBoolean(data["installed"]),Tunnel=Convert.ToBoolean(data["tunnel"]),LoginVerified=Convert.ToBoolean(data["login"]),Node=Convert.ToString(data["node"]),Cli=Convert.ToString(data["cli"]),Seat=Convert.ToString(data["seat"])};
            if(!s.Installed||s.Node.Length==0||s.Cli.Length==0){s.State="Setup needed";s.Detail="Install the server scripts, Node and Antigravity CLI.";}
            else if(!s.Tunnel){s.State="Tunnel offline";s.Detail="Start the Gemini tunnel to verify login.";}
            else if(s.Seat!="signed-in"){s.State="Sign-in required";s.Detail="Open Sign in and finish the company Google login.";}
            else{s.State="Ready";s.Detail="agy "+s.Cli+" · Gemini signed in";}
            return s;
        }
    }
    public sealed partial class Tunnel {
        readonly SemaphoreSlim serverGate=new SemaphoreSlim(1,1);
        int serverBusy;
        DateTime lastServerCheck=DateTime.MinValue;
        ServerInfo serverInfo=new ServerInfo();
        public bool ServerBusy{get{return Interlocked.CompareExchange(ref serverBusy,0,0)!=0;}}
        public ServerInfo ServerStatus{get{lock(gate)return serverInfo;}}
        void SetServer(ServerInfo value){lock(gate)serverInfo=value;}
        public void ScheduleServerCheck() {
            lock(gate){if(ServerBusy||DateTime.UtcNow-lastServerCheck<TimeSpan.FromSeconds(90))return;lastServerCheck=DateTime.UtcNow;}
            Task check=CheckServer(false);
            check.ContinueWith(failed=>Log(failed.Exception.GetBaseException().Message),TaskContinuationOptions.OnlyOnFaulted);
        }
        public async Task<ServerInfo> CheckServer(bool login) {
            await serverGate.WaitAsync();Interlocked.Exchange(ref serverBusy,1);
            try{return await Task.Run(()=>CheckServerCore(login));}
            catch(Exception error){ServerInfo info=new ServerInfo{State="Check failed",Detail=Commands.Explain(error.Message)};SetServer(info);Log(error.Message);return info;}
            finally{lock(gate)lastServerCheck=DateTime.UtcNow;Interlocked.Exchange(ref serverBusy,0);serverGate.Release();}
        }
        ServerInfo CheckServerCore(bool login) {
            int port=Read().Port;
            string command="if test -r \"$HOME/antigravity/server_status.py\"; then python3 \"$HOME/antigravity/server_status.py\" "+port+(login?" --verify-login":"")+"; else echo GEMINI_SERVER_NOT_INSTALLED; fi";
            CommandResult result=Commands.Ssh(Config,command,CancellationToken.None,65000);
            ServerInfo info;
            string line=result.Output.Split('\n').FirstOrDefault(x=>x.StartsWith("GEMINI_SERVER_STATUS="));
            if(line!=null)info=ServerInfo.FromJson(line.Substring("GEMINI_SERVER_STATUS=".Length));
            else if(result.Code==0&&result.Output.Contains("GEMINI_SERVER_NOT_INSTALLED"))info=new ServerInfo{State="Setup needed",Detail="Install or update the managed server scripts."};
            else info=new ServerInfo{State="Check failed",Detail=Commands.Explain(result.Text)};
            SetServer(info);Log("Server: "+info.State+" — "+info.Detail);
            return info;
        }
        public async Task<ServerInfo> InstallServer() {
            await serverGate.WaitAsync();Interlocked.Exchange(ref serverBusy,1);
            SetServer(new ServerInfo{State="Installing",Detail="Copying program files and checking user-level prerequisites."});
            try {
                return await Task.Run(()=>{
                    if(!Access.Ensure(Config,CancellationToken.None))throw new OperationCanceledException("SSH sign-in cancelled.");
                    string package=Path.Combine(Paths.Root,"ServerPackage","antigravity-server.tar.gz");
                    string expected=File.ReadAllText(package+".sha256").Trim().Split(' ')[0];
                    byte[] payload=File.ReadAllBytes(package);
                    string actual;using(SHA256 hash=SHA256.Create())actual=BitConverter.ToString(hash.ComputeHash(payload)).Replace("-","");
                    if(!actual.Equals(expected,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Server package checksum mismatch.");
                    int port=Read().Port;
                    string python=@"import base64,hashlib,io,pathlib,subprocess,sys,tarfile,tempfile
data=base64.b64decode(sys.stdin.read())
if hashlib.sha256(data).hexdigest().lower()!='EXPECTED'.lower(): raise RuntimeError('Transfer checksum mismatch')
cache=pathlib.Path.home()/'.cache/gemini-tunnel-manager'
cache.mkdir(parents=True,exist_ok=True)
with tempfile.TemporaryDirectory(prefix='payload-',dir=cache) as folder:
    with tarfile.open(fileobj=io.BytesIO(data),mode='r:gz') as archive:
        for member in archive.getmembers():
            path=pathlib.PurePosixPath(member.name)
            if path.is_absolute() or '..' in path.parts or not(member.isfile() or member.isdir()): raise RuntimeError('Unsafe package member')
        archive.extractall(folder)
    subprocess.run([sys.executable,str(pathlib.Path(folder)/'server_setup.py'),'PORT','CONFIGID'],check=True)
";
                    python=python.Replace("EXPECTED",expected).Replace("'PORT'","'"+port+"'").Replace("CONFIGID",TeamConfig.ConfigId());
                    string encoded=Convert.ToBase64String(Encoding.UTF8.GetBytes(python));
                    string command="python3 -c \"import base64;exec(base64.b64decode('"+encoded+"'))\"";
                    Log("Installing Antigravity in the SSH user's home. Downloads may take several minutes.");
                    CommandResult install=Commands.Ssh(Config,command,CancellationToken.None,1200000,Convert.ToBase64String(payload));
                    Log(install.Text);
                    if(install.Code!=0||!install.Output.Contains("SERVER_INSTALL_OK"))throw new IOException("Server installation failed. "+install.Text);
                    var portMatch=System.Text.RegularExpressions.Regex.Match(install.Output,@"(?m)^SERVER_CDP_PORT=(\d+)\s*$");
                    if(!portMatch.Success)throw new IOException("Server setup did not return its CDP port.");
                    int installedPort=Int32.Parse(portMatch.Groups[1].Value);
                    if(installedPort<1||installedPort>65535)throw new IOException("Server returned an invalid port.");
                    lock(gate){status.Port=installedPort;Config.Port=installedPort;Config.HealthCheck="Managed";}
                    TeamConfig.Save();
                    return CheckServerCore(false);
                });
            }catch(Exception error){SetServer(new ServerInfo{State="Setup failed",Detail=error.Message});Log(error.Message);throw;}
            finally{lock(gate)lastServerCheck=DateTime.UtcNow;Interlocked.Exchange(ref serverBusy,0);serverGate.Release();}
        }
    }
    public static class Awake {
        [DllImport("kernel32.dll")]static extern uint SetThreadExecutionState(uint flags);
        public static bool Active;
        public static void Update(bool requested){
            if(requested==Active)return;
            uint result=SetThreadExecutionState(requested?0x80000001u:0x80000000u);
            if(result!=0)Active=requested;
        }
    }
    public sealed class MainForm:Form {
        readonly Tunnel[] tunnels;
        readonly BrowserService browser;
        readonly NotifyIcon tray;
        readonly System.Windows.Forms.Timer timer;
        readonly EventWaitHandle showRequest=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\GeminiTunnelManager-Show-"+TeamConfig.Id);
        readonly DataGridView grid;
        readonly TextBox activity,diagnostics;
        readonly Label chromeStatus;
        readonly CheckBox keepAwake;
        readonly Button signIn;
        readonly TabControl tabs;
        bool exiting;
        bool[] resumeTargets;
        int oldLogLength=-1,chromeTick;
        public MainForm(Tunnel[] tunnels,BrowserService browser) {
            this.tunnels=tunnels;this.browser=browser;
            Text="Gemini Tunnel Manager";Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font=new Font("Segoe UI",10);BackColor=Color.FromArgb(239,243,247);
            Size=new Size(1260,850);MinimumSize=new Size(1120,760);StartPosition=FormStartPosition.CenterScreen;
            TableLayoutPanel root=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=6,Padding=new Padding(20)};
            root.RowStyles.Add(new RowStyle(SizeType.Absolute,68));root.RowStyles.Add(new RowStyle(SizeType.Absolute,90));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute,245));root.RowStyles.Add(new RowStyle(SizeType.Absolute,30));
            root.RowStyles.Add(new RowStyle(SizeType.Percent,100));root.RowStyles.Add(new RowStyle(SizeType.Absolute,30));
            Panel header=new Panel{Dock=DockStyle.Fill};
            header.Controls.Add(new Label{Text="Gemini tunnels",Font=new Font("Segoe UI",25,FontStyle.Bold),AutoSize=true});
            FlowLayoutPanel topActions=new FlowLayoutPanel{Dock=DockStyle.Right,Width=330,FlowDirection=FlowDirection.RightToLeft};
            Button trayButton=Ui.Button("To tray",false),settings=Ui.Button("Settings",false),credentials=Ui.Button("SSH sign-in",false);credentials.Width=110;
            trayButton.Click+=(s,e)=>Hide();settings.Click+=async(s,e)=>await EditSettings();
            credentials.Click+=async(s,e)=>{
                Tunnel tunnel=Selected;
                if(tunnel.ServerBusy){MessageBox.Show(this,"Wait for the server operation to finish.");return;}
                bool resume=tunnel.Read().Desired;await tunnel.Stop();
                PromptCredential(tunnel.Config,"");if(resume)tunnel.Start();
            };
            topActions.Controls.AddRange(new Control[]{trayButton,settings,credentials});header.Controls.Add(topActions);root.Controls.Add(header);
            Panel browserPanel=new Panel{Dock=DockStyle.Fill,BackColor=Color.White,Margin=new Padding(0,0,0,14)};
            chromeStatus=new Label{Text="Shared Chrome · checking",Location=new Point(14,12),AutoSize=true};
            keepAwake=new CheckBox{Text="Keep PC awake while tunnels run",Checked=TeamConfig.Current.KeepAwake,Location=new Point(14,40),Width=330};
            ToolTip hint=new ToolTip();hint.SetToolTip(keepAwake,"Prevents automatic idle sleep. Forced sleep and lid-close sleep interrupt SSH; the app reconnects after wake.");
            keepAwake.CheckedChanged+=(s,e)=>{TeamConfig.Current.KeepAwake=keepAwake.Checked;TeamConfig.Save();};
            FlowLayoutPanel browserActions=new FlowLayoutPanel{Dock=DockStyle.Right,Width=220,FlowDirection=FlowDirection.RightToLeft,Padding=new Padding(0,13,8,0)};
            Button openLogs=Ui.Button("Open logs",false);signIn=Ui.Button("Sign in",false);
            openLogs.Click+=(s,e)=>Process.Start("explorer.exe",Paths.Quote(Paths.Logs));signIn.Click+=async(s,e)=>await SignIn();
            browserActions.Controls.AddRange(new Control[]{openLogs,signIn});
            browserPanel.Controls.AddRange(new Control[]{chromeStatus,keepAwake,browserActions});root.Controls.Add(browserPanel);
            grid=new DataGridView{Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,AllowUserToResizeRows=false,RowHeadersVisible=false,MultiSelect=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect,BackgroundColor=Color.White,BorderStyle=BorderStyle.None,AutoGenerateColumns=false,ColumnHeadersHeight=38,ColumnHeadersHeightSizeMode=DataGridViewColumnHeadersHeightSizeMode.DisableResizing};
            grid.DefaultCellStyle.SelectionBackColor=Color.FromArgb(228,237,247);grid.DefaultCellStyle.SelectionForeColor=Color.FromArgb(20,40,65);
            grid.DefaultCellStyle.Padding=new Padding(5);grid.RowTemplate.Height=62;grid.DefaultCellStyle.WrapMode=DataGridViewTriState.True;
            grid.Columns.Add(new DataGridViewTextBoxColumn{Name="Cluster",HeaderText="Cluster",Width=112});
            grid.Columns.Add(new DataGridViewTextBoxColumn{Name="Tunnel",HeaderText="Tunnel",Width=95});
            grid.Columns.Add(new DataGridViewTextBoxColumn{Name="Server",HeaderText="Antigravity server / login",AutoSizeMode=DataGridViewAutoSizeColumnMode.Fill,MinimumWidth=190});
            grid.Columns.Add(new DataGridViewTextBoxColumn{Name="Port",HeaderText="Port",Width=65});
            AddButton("Start",58);AddButton("Stop",58);AddButton("Restart",70);AddButton("Setup server",103);AddButton("Check server",103);AddButton("Troubleshoot",110);
            foreach(Tunnel tunnel in tunnels)grid.Rows.Add(tunnel.Config.Name,"Stopped","Not checked",tunnel.Config.Port);
            grid.CellContentClick+=async(s,e)=>await Act(e.RowIndex,e.ColumnIndex);
            grid.SelectionChanged+=(s,e)=>{oldLogLength=-1;UpdateMonitor();if(grid.CurrentCell!=null)File.WriteAllText(Path.Combine(Paths.Root,"seat-server.txt"),Selected.Config.Server+Environment.NewLine);};
            root.Controls.Add(grid);
            root.Controls.Add(new Label{Text="Setup server installs user-level scripts and verifies Gemini login. Start coding sessions yourself with agi.",Dock=DockStyle.Fill,ForeColor=Color.FromArgb(65,80,96)});
            tabs=new TabControl{Dock=DockStyle.Fill};activity=MonitorBox();diagnostics=MonitorBox();
            TabPage logsPage=new TabPage("Activity");logsPage.Controls.Add(activity);TabPage checksPage=new TabPage("Troubleshooting");checksPage.Controls.Add(diagnostics);
            tabs.TabPages.AddRange(new TabPage[]{logsPage,checksPage});root.Controls.Add(tabs);
            root.Controls.Add(new Label{Text="Close or minimize to keep running in the tray. Tray → Quit stops managed tunnels. Actual sleep interrupts the connection.",Dock=DockStyle.Fill,TextAlign=ContentAlignment.BottomLeft,ForeColor=Color.FromArgb(75,90,105)});
            Controls.Add(root);
            ContextMenuStrip menu=new ContextMenuStrip();menu.Items.Add("Open monitor",null,(s,e)=>Restore());
            menu.Items.Add("Start all",null,(s,e)=>{foreach(Tunnel tunnel in tunnels)tunnel.Start();});
            menu.Items.Add("Stop all",null,async(s,e)=>await Task.WhenAll(tunnels.Select(t=>t.Stop())));
            menu.Items.Add(new ToolStripSeparator());menu.Items.Add("Quit",null,async(s,e)=>await Quit());
            tray=new NotifyIcon{Icon=Icon,Text="Gemini Tunnel Manager",Visible=true,ContextMenuStrip=menu};tray.DoubleClick+=(s,e)=>Restore();
            Resize+=(s,e)=>{if(WindowState==FormWindowState.Minimized)Hide();};
            FormClosing+=(s,e)=>{if(!exiting){e.Cancel=true;Hide();}};
            Access.Prompt=(cluster,error)=>{
                if(IsDisposed||!IsHandleCreated)return false;
                return (bool)Invoke((Func<bool>)(()=>PromptCredential(cluster,error)));
            };
            SystemEvents.PowerModeChanged+=PowerChanged;
            timer=new System.Windows.Forms.Timer{Interval=1000};
            timer.Tick+=(s,e)=>{
                if(showRequest.WaitOne(0))Restore();
                int running=0;
                for(int i=0;i<tunnels.Length;i++){
                    Snapshot status=tunnels[i].Read();ServerInfo server=tunnels[i].ServerStatus;
                    grid.Rows[i].Cells["Tunnel"].Value=status.State;
                    grid.Rows[i].Cells["Tunnel"].ToolTipText=status.Detail+(status.Checked==DateTime.MinValue?"":Environment.NewLine+"Checked "+status.Checked.ToLocalTime().ToString("HH:mm:ss")+"; SSH health probe "+status.Latency+" ms");
                    grid.Rows[i].Cells["Port"].Value=status.Port;
                    grid.Rows[i].Cells["Server"].Value=server.State+(server.State=="Ready"?" · "+server.Cli:"");
                    grid.Rows[i].Cells["Server"].ToolTipText=server.Detail;
                    grid.Rows[i].Cells["Tunnel"].Style.ForeColor=status.State=="Running"?Color.FromArgb(15,126,78):status.State=="Blocked"?Color.Firebrick:Color.FromArgb(55,76,98);
                    if(status.State=="Running")running++;
                }
                tray.Text="Gemini tunnels: "+running+" of "+tunnels.Length+" running";
                Awake.Update(keepAwake.Checked&&tunnels.Any(t=>t.Read().Desired||t.ServerBusy));
                keepAwake.Text=Awake.Active?"Keep awake · active":"Keep PC awake while tunnels run";
                UpdateMonitor();
                if(chromeTick++%5==0)Task.Run(()=>BrowserService.Ready()).ContinueWith(result=>{
                    if(!IsDisposed&&IsHandleCreated)BeginInvoke((Action)(()=>chromeStatus.Text=result.Result?"Shared Chrome · ready":"Shared Chrome · stopped"));
                });
            };timer.Start();
        }
        Tunnel Selected{get{int row=grid.CurrentCell==null?0:grid.CurrentCell.RowIndex;return tunnels[Math.Max(0,Math.Min(row,tunnels.Length-1))];}}
        void AddButton(string name,int width){grid.Columns.Add(new DataGridViewButtonColumn{Name=name,HeaderText="",Text=name,UseColumnTextForButtonValue=true,Width=width,FlatStyle=FlatStyle.Flat});}
        static TextBox MonitorBox(){return new TextBox{Multiline=true,ReadOnly=true,WordWrap=true,ScrollBars=ScrollBars.Vertical,Dock=DockStyle.Fill,Font=new Font("Consolas",10),BackColor=Color.FromArgb(22,31,43),ForeColor=Color.FromArgb(218,229,239),BorderStyle=BorderStyle.None};}
        void UpdateMonitor(){if(grid==null||activity==null)return;string text=Selected.LogText();if(text.Length==oldLogLength)return;activity.Text=text;oldLogLength=text.Length;activity.SelectionStart=activity.TextLength;activity.ScrollToCaret();}
        bool PromptCredential(Cluster cluster,string error){
            using(CredentialDialog dialog=new CredentialDialog(cluster,error)){
                if(dialog.ShowDialog(this)!=DialogResult.OK)return false;
                string host=cluster.Server.Contains("@")?cluster.Server.Substring(cluster.Server.IndexOf('@')+1):cluster.Server;
                cluster.Server=dialog.UserName+"@"+host;TeamConfig.Validate(cluster);
                CredentialStore.Write(cluster,dialog.Secret,dialog.Kind,dialog.Remember);TeamConfig.Save();
                return true;
            }
        }
        async Task Act(int row,int column){
            if(row<0||column<0)return;Tunnel tunnel=tunnels[row];string action=grid.Columns[column].Name;
            try{
                if(action=="Start")tunnel.Start();
                else if(action=="Stop")await tunnel.Stop();
                else if(action=="Restart"){await tunnel.Stop();tunnel.Start();}
                else if(action=="Setup server"){
                    if(tunnel.ServerBusy)return;
                    if(MessageBox.Show(this,"Install or update Antigravity under this SSH user's home on "+tunnel.Config.Name+"? Missing Node and CLI prerequisites will be downloaded over HTTPS. Coding sessions are launched separately with agi.","Set up server",MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes)return;
                    await tunnel.Stop();
                    await tunnel.InstallServer();
                    tunnel.Start();
                    Stopwatch connection=Stopwatch.StartNew();
                    while(connection.Elapsed.TotalSeconds<100&&tunnel.Read().State!="Running"&&tunnel.Read().State!="Blocked")await Task.Delay(500);
                    ServerInfo info=await tunnel.CheckServer(true);
                    if(info.State=="Sign-in required"&&MessageBox.Show(this,"The server is installed. Open the company Gemini sign-in now?","Gemini login",MessageBoxButtons.YesNo)==DialogResult.Yes){await SignIn();await tunnel.CheckServer(true);}
                    else if(info.State=="Tunnel offline")MessageBox.Show(this,"Server installation completed. Wait for the tunnel to reach Running, then click Check server to verify login.");
                }else if(action=="Check server"){
                    if(tunnel.ServerBusy)return;
                    await tunnel.CheckServer(true);
                }else if(action=="Troubleshoot"){
                    tabs.SelectedIndex=1;diagnostics.Text="Checking SSH, Chrome, the reverse listener, and the server setup…";
                    string report=await tunnel.Diagnose();ServerInfo server=await tunnel.CheckServer(false);
                    diagnostics.Text=report+Environment.NewLine+"Antigravity: "+server.State+Environment.NewLine+server.Detail;
                }
            }catch(Exception error){MessageBox.Show(this,error.Message,"Cluster operation failed",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        }
        public Task ConfigureConnections(){return EditSettings();}
        async Task EditSettings(){
            if(tunnels.Any(t=>t.ServerBusy)){MessageBox.Show(this,"Wait for server operations to finish before changing connections.");return;}
            bool[] resume=tunnels.Select(t=>t.Read().Desired).ToArray();
            await Task.WhenAll(tunnels.Select(t=>t.Stop()));
            using(SettingsDialog dialog=new SettingsDialog())dialog.ShowDialog(this);
            for(int i=0;i<tunnels.Length;i++)if(resume[i])tunnels[i].Start();
        }
        async Task SignIn(){
            if(TeamConfig.Current.GeminiUrl.Contains("YOUR_CONFIG_ID")){await EditSettings();if(TeamConfig.Current.GeminiUrl.Contains("YOUR_CONFIG_ID"))return;}
            if(MessageBox.Show(this,"Restart the shared Gemini Chrome profile in a visible window for company sign-in?","Gemini sign-in",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;
            bool[] resume=tunnels.Select(t=>t.Read().Desired).ToArray();signIn.Enabled=false;
            try{await Task.WhenAll(tunnels.Select(t=>t.Stop()));await Task.Run(()=>browser.OpenSignIn());MessageBox.Show(this,"Finish the company Google sign-in in Chrome, then return here and click OK.");}
            catch(Exception error){MessageBox.Show(this,error.Message,"Sign-in failed");}
            finally{signIn.Enabled=true;for(int i=0;i<tunnels.Length;i++)if(resume[i])tunnels[i].Start();}
        }
        void PowerChanged(object sender,PowerModeChangedEventArgs e){
            if(IsDisposed||!IsHandleCreated)return;
            if(e.Mode==PowerModes.Suspend){resumeTargets=tunnels.Select(t=>t.Read().Desired).ToArray();return;}
            if(e.Mode==PowerModes.Resume)BeginInvoke((Action)(async()=>{
                bool[] targets=resumeTargets??tunnels.Select(t=>t.Read().Desired).ToArray();
                await Task.WhenAll(tunnels.Select(t=>t.Stop()));await Task.Delay(5000);
                for(int i=0;i<tunnels.Length;i++)if(targets[i])tunnels[i].Start();
            }));
        }
        public void Restore(){Show();WindowState=FormWindowState.Normal;Activate();}
        async Task Quit(){
            if(tunnels.Any(t=>t.Read().Desired||t.ServerBusy)&&MessageBox.Show(this,"Stop managed tunnels and quit? Any active server setup may need to be retried.","Quit",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;
            await Task.WhenAll(tunnels.Select(t=>t.Stop()));Awake.Update(false);CredentialStore.Cleanup();
            SystemEvents.PowerModeChanged-=PowerChanged;timer.Stop();tray.Visible=false;tray.Dispose();showRequest.Dispose();exiting=true;Close();
        }
        public void SavePreview(string file){using(Bitmap image=new Bitmap(Width,Height)){DrawToBitmap(image,new Rectangle(0,0,Width,Height));image.Save(file);}}
    }
}
