using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace GeminiTunnelManager {
    public sealed partial class MainForm:Form {
        readonly Tunnel[] tunnels;
        readonly BrowserService browser;
        readonly bool preview;
        readonly ClusterCard[] cards;
        readonly string[] operations,reports;
        readonly TextBox activity,diagnostics;
        readonly Label chromeStatus,awakeStatus,summary,emptyLog;
        readonly CheckBox keepAwake;
        readonly Button signIn,activityTab,diagnosticsTab;
        readonly ComboBox logCluster;
        readonly ToolTip hints=new ToolTip{AutoPopDelay=20000};
        readonly NotifyIcon tray;
        readonly System.Windows.Forms.Timer timer;
        readonly EventWaitHandle showRequest;
        bool exiting,disposed,chromeProbeBusy;
        bool[] resumeTargets;
        int selected,chromeTick,logMode;
        string oldLog;
        internal Action<int,string> PreviewAction=null;
        public MainForm(Tunnel[] tunnels,BrowserService browser):this(tunnels,browser,false){}
        internal MainForm(Tunnel[] tunnels,BrowserService browser,bool preview) {
            this.tunnels=tunnels;this.browser=browser;this.preview=preview;updates=new UpdateCoordinator(tunnels,preview);
            cards=new ClusterCard[tunnels.Length];operations=new string[tunnels.Length];reports=new string[tunnels.Length];
            Text="Gemini Tunnel Manager";Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font=new Font("Segoe UI",10);ForeColor=Ui.Ink;BackColor=Ui.Canvas;
            AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
            ClientSize=new Size(1320,840);MinimumSize=new Size(1060,790);StartPosition=FormStartPosition.CenterScreen;
            Rectangle work=Screen.FromPoint(Cursor.Position).WorkingArea;
            Size=new Size(Math.Min(Width,work.Width-24),Math.Min(Height,work.Height-24));
            TableLayoutPanel root=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=6,
                Padding=new Padding(24,16,24,10),Margin=Padding.Empty,AutoScroll=true};
            foreach(float height in new float[]{70,76,44,344})root.RowStyles.Add(new RowStyle(SizeType.Absolute,height));
            root.RowStyles.Add(new RowStyle(SizeType.Percent,100));root.RowStyles.Add(new RowStyle(SizeType.Absolute,30));

            TableLayoutPanel header=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,Margin=Padding.Empty};
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,330));
            TableLayoutPanel brand=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=2,Margin=Padding.Empty};
            brand.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,46));brand.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            brand.RowStyles.Add(new RowStyle(SizeType.Absolute,35));brand.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            PictureBox mark=new PictureBox{Image=Icon.ToBitmap(),SizeMode=PictureBoxSizeMode.CenterImage,Dock=DockStyle.Fill,Margin=new Padding(0,0,10,14)};
            brand.Controls.Add(mark,0,0);brand.SetRowSpan(mark,2);
            brand.Controls.Add(Ui.Label("Gemini Tunnel Manager",23,Ui.Ink,true),1,0);
            brand.Controls.Add(Ui.Label("Connections, server setup and live diagnostics",10,Ui.Muted,false),1,1);
            header.Controls.Add(brand,0,0);
            FlowLayoutPanel topActions=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,
                WrapContents=false,Padding=new Padding(0,10,0,0),Margin=Padding.Empty};
            Button trayButton=Ui.Button("To tray",false),settings=Ui.Button("Settings",false);
            updateButton=Ui.Button("Updates",false);updateButton.Width=100;updateButton.Height=36;updateButton.Name="Updates";updateButton.Click+=(s,e)=>OpenUpdates();trayButton.Width=92;settings.Width=106;trayButton.Height=settings.Height=36;
            trayButton.Name="To tray";settings.Name="Settings";
            trayButton.Click+=(s,e)=>Hide();settings.Click+=async(s,e)=>await EditSettings();
            topActions.Controls.AddRange(new Control[]{trayButton,settings,updateButton});header.Controls.Add(topActions,1,0);root.Controls.Add(header,0,0);

            Surface browserPanel=new Surface{Dock=DockStyle.Fill,Margin=Padding.Empty,Padding=new Padding(16,10,16,10)};
            TableLayoutPanel browserLayout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=3,RowCount=1,Margin=Padding.Empty};
            browserLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            browserLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,265));browserLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,155));
            TableLayoutPanel browserInfo=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Margin=Padding.Empty};
            browserInfo.RowStyles.Add(new RowStyle(SizeType.Percent,53));browserInfo.RowStyles.Add(new RowStyle(SizeType.Percent,47));
            chromeStatus=Ui.Label("Gemini browser · checking",10.5f,Ui.Ink,true);chromeStatus.Name="Chrome status";
            browserInfo.Controls.Add(chromeStatus,0,0);browserInfo.Controls.Add(Ui.Label("Shared Chrome profile for all three clusters",9.5f,Ui.Muted,false),0,1);
            TableLayoutPanel power=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Margin=Padding.Empty};
            power.RowStyles.Add(new RowStyle(SizeType.Percent,53));power.RowStyles.Add(new RowStyle(SizeType.Percent,47));
            keepAwake=new CheckBox{Text="Prevent idle sleep",Name="Keep awake",Checked=TeamConfig.Current.KeepAwake,Dock=DockStyle.Fill,Margin=Padding.Empty,AutoSize=true};
            awakeStatus=Ui.Label("Activates while tunnels run",9.5f,Ui.Muted,false);awakeStatus.Padding=new Padding(19,0,0,0);
            hints.SetToolTip(keepAwake,"Prevents automatic idle sleep. Explicit sleep, lid-close sleep and shutdown interrupt SSH. The app reconnects after wake.");
            keepAwake.CheckedChanged+=(s,e)=>{if(!preview){TeamConfig.Current.KeepAwake=keepAwake.Checked;TeamConfig.Save();}};
            power.Controls.Add(keepAwake,0,0);power.Controls.Add(awakeStatus,0,1);
            signIn=Ui.Button("Gemini sign-in",false);signIn.Name="Gemini sign-in";signIn.Dock=DockStyle.Fill;signIn.Margin=new Padding(8,8,0,8);
            signIn.Click+=async(s,e)=>await SignIn();
            browserLayout.Controls.Add(browserInfo,0,0);browserLayout.Controls.Add(power,1,0);browserLayout.Controls.Add(signIn,2,0);
            browserPanel.Controls.Add(browserLayout);root.Controls.Add(browserPanel,0,1);

            TableLayoutPanel section=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,Margin=Padding.Empty};
            section.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));section.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,220));
            section.Controls.Add(Ui.Label("Cluster connections",13,Ui.Ink,true),0,0);
            summary=Ui.Label("0 of 3 running",10,Ui.Muted,false);summary.TextAlign=ContentAlignment.MiddleRight;summary.Name="Connection summary";
            section.Controls.Add(summary,1,0);root.Controls.Add(section,0,2);
            TableLayoutPanel connections=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=tunnels.Length,RowCount=1,Margin=Padding.Empty};
            for(int i=0;i<tunnels.Length;i++){
                int index=i;connections.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100f/tunnels.Length));
                ClusterCard card=new ClusterCard(tunnels[i].Config);if(i==tunnels.Length-1)card.Margin=Padding.Empty;
                card.Selected+=()=>SelectCluster(index);card.ActionRequested+=async action=>await Act(index,action);
                cards[i]=card;connections.Controls.Add(card,i,0);
            }
            root.Controls.Add(connections,0,3);

            Surface console=new Surface{Dock=DockStyle.Fill,Padding=new Padding(1),Margin=new Padding(0,14,0,0),MinimumSize=new Size(0,135)};
            TableLayoutPanel consoleLayout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Margin=Padding.Empty};
            consoleLayout.RowStyles.Add(new RowStyle(SizeType.Absolute,48));consoleLayout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            TableLayoutPanel consoleHeader=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=3,RowCount=1,Padding=new Padding(10,6,10,6),Margin=Padding.Empty};
            consoleHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            consoleHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,190));consoleHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,108));
            FlowLayoutPanel logTabs=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=false,Margin=Padding.Empty};
            activityTab=Ui.Button("Activity",true);activityTab.Width=94;activityTab.Name="Activity";
            diagnosticsTab=Ui.Button("Troubleshooting",false);diagnosticsTab.Width=142;diagnosticsTab.Name="Troubleshooting";
            activityTab.Click+=(s,e)=>ShowLog(0);diagnosticsTab.Click+=(s,e)=>ShowLog(1);logTabs.Controls.AddRange(new Control[]{activityTab,diagnosticsTab});
            logCluster=new ComboBox{Dock=DockStyle.Fill,DropDownStyle=ComboBoxStyle.DropDownList,Margin=new Padding(0,4,8,0),Name="Activity cluster",AccessibleName="Cluster shown in the activity viewer"};
            foreach(Tunnel tunnel in tunnels)logCluster.Items.Add(tunnel.Config.Name);
            logCluster.SelectedIndexChanged+=(s,e)=>SelectCluster(logCluster.SelectedIndex);
            Button openLogs=Ui.Button("Open logs",false);openLogs.Name="Open logs";openLogs.Dock=DockStyle.Fill;
            openLogs.Click+=(s,e)=>{if(!preview)Process.Start("explorer.exe",Paths.Quote(Paths.Logs));};
            consoleHeader.Controls.Add(logTabs,0,0);consoleHeader.Controls.Add(logCluster,1,0);consoleHeader.Controls.Add(openLogs,2,0);
            Panel logBody=new Panel{Dock=DockStyle.Fill,BackColor=Ui.Canvas,Padding=new Padding(14,10,14,10),Margin=Padding.Empty};
            activity=MonitorBox("Activity output");diagnostics=MonitorBox("Troubleshooting output");diagnostics.Visible=false;
            emptyLog=Ui.Label("No activity yet. Start a tunnel to see connection events here.",10,Ui.Muted,false);
            emptyLog.TextAlign=ContentAlignment.MiddleCenter;emptyLog.BackColor=Ui.Canvas;
            logBody.Controls.AddRange(new Control[]{activity,diagnostics,emptyLog});emptyLog.BringToFront();
            consoleLayout.Controls.Add(consoleHeader,0,0);consoleLayout.Controls.Add(logBody,0,1);console.Controls.Add(consoleLayout);root.Controls.Add(console,0,4);
            Label footer=Ui.Label("Runs in the system tray when closed or minimized. Explicit sleep interrupts connections; tunnels reconnect after wake.",9.5f,Ui.Muted,false);
            footer.TextAlign=ContentAlignment.BottomLeft;root.Controls.Add(footer,0,5);Controls.Add(root);
            Ui.CompleteLayout(root);
            int initial=0;
            if(!preview){
                string legacy=Path.Combine(Paths.Root,"seat-server.txt");
                if(File.Exists(legacy)){
                    string saved=File.ReadAllText(legacy).Trim();
                    int match=Array.FindIndex(tunnels,t=>String.Equals(t.Config.Server,saved,StringComparison.OrdinalIgnoreCase));
                    if(match>=0)initial=match;
                }
            }
            SelectCluster(initial);
            if(!preview){
                showRequest=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\GeminiTunnelManager-Show-"+TeamConfig.Id);
                ContextMenuStrip menu=new ContextMenuStrip();menu.Items.Add("Open monitor",null,(s,e)=>Restore());
                menu.Items.Add("Start all",null,(s,e)=>{foreach(Tunnel tunnel in tunnels)tunnel.Start();});
                menu.Items.Add("Stop all",null,async(s,e)=>await Task.WhenAll(tunnels.Select(t=>t.Stop())));
                menu.Items.Add(new ToolStripSeparator());menu.Items.Add("Updates",null,(s,e)=>OpenUpdates());menu.Items.Add("Quit",null,async(s,e)=>await Quit());
                tray=new NotifyIcon{Icon=Icon,Text="Gemini Tunnel Manager",Visible=true,ContextMenuStrip=menu};tray.DoubleClick+=(s,e)=>Restore();tray.BalloonTipClicked+=(s,e)=>OpenUpdates();
                Resize+=(s,e)=>{if(WindowState==FormWindowState.Minimized)Hide();};
                FormClosing+=(s,e)=>{if(!exiting){e.Cancel=true;Hide();}};
                Access.Prompt=(cluster,error)=>!IsDisposed&&IsHandleCreated&&(bool)Invoke((Func<bool>)(()=>PromptCredential(cluster,error)));
                SystemEvents.PowerModeChanged+=PowerChanged;
                timer=new System.Windows.Forms.Timer{Interval=1000};timer.Tick+=(s,e)=>TickMonitor();timer.Start();
            }
            updates.Changed+=UpdatesChanged;updates.Notify+=NotifyUpdates;UpdatesChanged();RefreshMonitor();
        }
        static TextBox MonitorBox(string name){return new TextBox{Multiline=true,ReadOnly=true,WordWrap=true,ScrollBars=ScrollBars.Vertical,
            Dock=DockStyle.Fill,Font=new Font("Consolas",10),BackColor=Ui.Canvas,ForeColor=Ui.Ink,BorderStyle=BorderStyle.None,Name=name,AccessibleName=name};}
        Tunnel Selected{get{return tunnels[selected];}}
        void SelectCluster(int index){
            if(index<0||index>=tunnels.Length)return;selected=index;
            for(int i=0;i<cards.Length;i++)if(cards[i]!=null)cards[i].SelectCard(i==selected);
            if(logCluster.SelectedIndex!=index)logCluster.SelectedIndex=index;
            oldLog=null;UpdateMonitor();
            if(!preview)File.WriteAllText(Path.Combine(Paths.Root,"seat-server.txt"),Selected.Config.Server+Environment.NewLine);
        }
        void ShowLog(int mode){
            logMode=mode;activity.Visible=mode==0;diagnostics.Visible=mode==1;
            Ui.SetPrimary(activityTab,mode==0);Ui.SetPrimary(diagnosticsTab,mode==1);UpdateMonitor();
        }
        void UpdateMonitor(){
            if(activity==null)return;
            string text=Selected.LogText();
            if(text!=oldLog){bool following=!activity.Focused||activity.SelectionStart==activity.TextLength;activity.Text=text;oldLog=text;
                if(following){activity.SelectionStart=activity.TextLength;activity.ScrollToCaret();}}
            string report=reports[selected]??"";if(diagnostics.Text!=report)diagnostics.Text=report;
            emptyLog.Text=logMode==0?"No activity yet. Start a tunnel to see connection events here.":"Select Troubleshoot on this cluster to check SSH, Chrome and the server setup.";
            emptyLog.Visible=(logMode==0?text.Length:report.Length)==0;if(emptyLog.Visible)emptyLog.BringToFront();
        }
        void RefreshMonitor(){
            int running=0;
            for(int i=0;i<tunnels.Length;i++){
                Snapshot status=tunnels[i].Read();cards[i].RefreshState(tunnels[i].Config,status,tunnels[i].ServerStatus,tunnels[i].ServerBusy,operations[i]??(appUpdating?"App update":null));
                if(status.State=="Running")running++;
            }
            summary.Text=running+" of "+tunnels.Length+" running";summary.ForeColor=running==tunnels.Length?Ui.Green:Ui.Muted;
            if(tray!=null)tray.Text="Gemini tunnels: "+running+" of "+tunnels.Length+" running";
            if(!preview)Awake.Update(keepAwake.Checked&&tunnels.Any(t=>t.Read().Desired||t.ServerBusy));
            awakeStatus.Text=Awake.Active?"Active · idle sleep prevented":"Activates while tunnels run";awakeStatus.ForeColor=Awake.Active?Ui.Green:Ui.Muted;
            UpdateMonitor();
        }
        void TickMonitor(){
            if(showRequest.WaitOne(0))Restore();RefreshMonitor();BeginAutomaticUpdateCheck();
            if(chromeTick++%5==0&&!chromeProbeBusy){
                chromeProbeBusy=true;
                Task.Run(()=>BrowserService.Ready()).ContinueWith(result=>{
                    if(!IsDisposed&&IsHandleCreated)try{BeginInvoke((Action)(()=>{
                        chromeProbeBusy=false;bool ready=result.Status==TaskStatus.RanToCompletion&&result.Result;
                        chromeStatus.Text=ready?"Gemini browser · ready":"Gemini browser · stopped";
                        chromeStatus.ForeColor=ready?Ui.Green:Ui.Muted;
                    }));}catch(InvalidOperationException){}
                });
            }
        }
        bool PromptCredential(Cluster cluster,string error){
            using(CredentialDialog dialog=new CredentialDialog(cluster,error)){
                if(dialog.ShowDialog(this)!=DialogResult.OK)return false;
                string host=cluster.Server.Contains("@")?cluster.Server.Substring(cluster.Server.IndexOf('@')+1):cluster.Server;
                cluster.Server=dialog.UserName+"@"+host;TeamConfig.Validate(cluster);
                CredentialStore.Write(cluster,dialog.Secret,dialog.Kind,dialog.Remember);TeamConfig.Save();return true;
            }
        }
        async Task Act(int row,string action){
            if(row<0||row>=tunnels.Length)return;SelectCluster(row);
            if(preview){if(PreviewAction!=null)PreviewAction(row,action);return;}
            if(operations[row]!=null)return;
            Tunnel tunnel=tunnels[row];operations[row]=action;RefreshMonitor();
            try{
                if(action=="Start")tunnel.Start();
                else if(action=="Stop")await tunnel.Stop();
                else if(action=="Restart"){await tunnel.Stop();tunnel.Start();}
                else if(action=="SSH sign-in"){
                    if(tunnel.ServerBusy){MessageBox.Show(this,"Wait for the server operation to finish.");return;}
                    bool resume=tunnel.Read().Desired;await tunnel.Stop();PromptCredential(tunnel.Config,"");if(resume)tunnel.Start();
                }else if(action=="Setup server"){
                    if(tunnel.ServerBusy)return;
                    if(MessageBox.Show(this,"Install or update Antigravity under this SSH user's home on "+tunnel.Config.Name+"? Missing Node and CLI prerequisites will be downloaded over HTTPS. Coding sessions are launched separately with agi.","Set up server",MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes)return;
                    await tunnel.Stop();await tunnel.InstallServer();tunnel.Start();
                    Stopwatch connection=Stopwatch.StartNew();
                    while(connection.Elapsed.TotalSeconds<100&&tunnel.Read().State!="Running"&&tunnel.Read().State!="Blocked")await Task.Delay(500);
                    ServerInfo info=await tunnel.CheckServer(true);
                    if(info.State=="Sign-in required"&&MessageBox.Show(this,"The server is installed. Open the company Gemini sign-in now?","Gemini login",MessageBoxButtons.YesNo)==DialogResult.Yes){await SignIn();await tunnel.CheckServer(true);}
                    else if(info.State=="Tunnel offline")MessageBox.Show(this,"Server installation completed. Wait for the tunnel to reach Running, then click Check server to verify login.");
                }else if(action=="Check server"){
                    if(!tunnel.ServerBusy)await tunnel.CheckServer(true);
                }else if(action=="Troubleshoot"){
                    reports[row]="Checking SSH, Chrome, the reverse listener, and the server setup…";ShowLog(1);
                    string report=await tunnel.Diagnose();ServerInfo server=await tunnel.CheckServer(false);
                    reports[row]=report+Environment.NewLine+"Antigravity: "+server.State+Environment.NewLine+server.Detail;
                }
            }catch(Exception error){MessageBox.Show(this,error.Message,"Cluster operation failed",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
            finally{operations[row]=null;if(!IsDisposed)RefreshMonitor();}
        }
        public Task ConfigureConnections(){return EditSettings();}
        async Task EditSettings(){
            if(preview)return;
            if(appUpdating||updates.Busy||operations.Any(x=>x!=null)||tunnels.Any(t=>t.ServerBusy)){MessageBox.Show(this,"Wait for server operations to finish before changing connections.");return;}
            bool[] resume=tunnels.Select(t=>t.Read().Desired).ToArray();await Task.WhenAll(tunnels.Select(t=>t.Stop()));
            using(SettingsDialog dialog=new SettingsDialog())dialog.ShowDialog(this);
            for(int i=0;i<tunnels.Length;i++)if(resume[i])tunnels[i].Start();RefreshMonitor();
        }
        async Task SignIn(){
            if(preview)return;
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
            await Task.WhenAll(tunnels.Select(t=>t.Stop()));Awake.Update(false);CredentialStore.Cleanup();exiting=true;Close();
        }
        public void SavePreview(string file){using(Bitmap image=new Bitmap(Width,Height)){DrawToBitmap(image,new Rectangle(0,0,Width,Height));image.Save(file);}}
        protected override void Dispose(bool disposing){
            if(disposing&&!disposed){
                disposed=true;if(timer!=null){timer.Stop();timer.Dispose();}
                if(tray!=null){tray.Visible=false;tray.ContextMenuStrip.Dispose();tray.Dispose();}
                if(showRequest!=null)showRequest.Dispose();
                if(!preview){SystemEvents.PowerModeChanged-=PowerChanged;Access.Prompt=null;Awake.Update(false);}
                updates.Changed-=UpdatesChanged;updates.Notify-=NotifyUpdates;hints.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
