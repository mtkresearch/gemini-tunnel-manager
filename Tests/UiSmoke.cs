// Compile with the application sources and /main:GeminiTunnelManager.UiSmoke.
// Preview forms do not start SSH, inspect Chrome, save settings, or create tray icons.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace GeminiTunnelManager {
    static class UiSmoke {
        [DllImport("user32.dll")]static extern bool PrintWindow(IntPtr window,IntPtr device,uint flags);
        static int assertions;
        static void Check(bool value,string message){if(!value)throw new Exception(message);assertions++;}
        static IEnumerable<Control> Descendants(Control parent){
            foreach(Control child in parent.Controls){yield return child;foreach(Control nested in Descendants(child))yield return nested;}
        }
        static T Find<T>(Control root,string name) where T:Control{return Descendants(root).OfType<T>().Single(c=>c.Name==name);}
        static void Set(object value,string name,object data){value.GetType().GetField(name,BindingFlags.NonPublic|BindingFlags.Instance).SetValue(value,data);}
        static void Invoke(object value,string name){value.GetType().GetMethod(name,BindingFlags.NonPublic|BindingFlags.Instance).Invoke(value,null);}
        static void Layout(MainForm form){form.PerformLayout();Application.DoEvents();}
        static void CheckLayout(Form form){
            foreach(Button button in Descendants(form).OfType<Button>().Where(b=>b.Visible)){
                Check(button.Width>=60&&button.Height>=25,"Small action target: "+button.Name);
                Size label=TextRenderer.MeasureText(button.Text,button.Font,Size.Empty,TextFormatFlags.NoPadding);
                Check(label.Width<=button.ClientSize.Width-8,"Clipped button text: "+button.Name+" "+button.Width);
                Rectangle clip=button.RectangleToScreen(button.ClientRectangle);
                for(Control parent=button.Parent;parent!=null;parent=parent.Parent){
                    Rectangle bounds=parent.RectangleToScreen(parent.ClientRectangle);
                    Check(bounds.Contains(clip),"Action outside parent: "+button.Name+" "+clip+" in "+parent.GetType().Name+" "+bounds);
                }
            }
        }
        static void Shot(Form form,string path){
            Application.DoEvents();
            using(Bitmap image=new Bitmap(form.Width,form.Height)){
                using(Graphics graphics=Graphics.FromImage(image)){
                    IntPtr device=graphics.GetHdc();
                    try{if(!PrintWindow(form.Handle,device,2))throw new Exception("Native window capture failed");}
                    finally{graphics.ReleaseHdc(device);}
                }
                image.Save(path);
            }
        }
        [STAThread] static int Main(string[] args){
            string output=args.Length>0?Path.GetFullPath(args[0]):Path.Combine(Paths.Root,"ui-shots");
            Directory.CreateDirectory(output);
            try{
                Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
                TeamConfig.Current=new TeamSettings();
                TeamConfig.Current.ChromeProfile=@"C:\Users\YourName\AppData\Local\mtk-gw-chrome-profile";
                BrowserService browser=new BrowserService();
                Tunnel[] tunnels=TeamConfig.Current.Clusters.Select(c=>new Tunnel(c,browser)).ToArray();
                using(MainForm form=new MainForm(tunnels,browser,true)){
                    form.Show();Layout(form);Shot(form,Path.Combine(output,"monitor-stopped.png"));CheckLayout(form);
                    int actions=0;int expectedRow=-1;string expectedAction=null;
                    form.PreviewAction=(row,action)=>{Check(row==expectedRow&&action==expectedAction,"Wrong cluster/action dispatch");actions++;};
                    string[] commands={"Start","Stop","Restart","Setup server","Check server","Troubleshoot","SSH sign-in"};
                    for(int row=0;row<3;row++){
                        ClusterCard card=Find<ClusterCard>(form,"card-"+tunnels[row].Config.Name);
                        foreach(string action in commands){
                            expectedRow=row;expectedAction=action;Button button=Find<Button>(card,action);
                            button.Enabled=true;button.PerformClick();Application.DoEvents();
                        }
                    }
                    Check(actions==21,"Not all cluster actions are wired");
                    ComboBox selector=Find<ComboBox>(form,"Activity cluster");
                    selector.SelectedIndex=1;Check(selector.SelectedItem.ToString()=="colglx2002","Cluster selection failed");
                    Set(form,"reports",new string[]{"cluster1200 diagnostic fixture","cluster2002 diagnostic fixture",""});
                    Find<Button>(form,"Troubleshooting").PerformClick();Application.DoEvents();
                    Check(Find<TextBox>(form,"Troubleshooting output").Text=="cluster2002 diagnostic fixture","Diagnostics belong to wrong cluster");
                    selector.SelectedIndex=0;Check(Find<TextBox>(form,"Troubleshooting output").Text=="cluster1200 diagnostic fixture","Diagnostic selection did not refresh");
                    Find<Button>(form,"Activity").PerformClick();
                    Set(tunnels[0],"status",new Snapshot{State="Running",Detail="SSH reverse listener verified.",Desired=true,Port=9233,Latency=38,
                        Checked=DateTime.UtcNow,Connected=DateTime.UtcNow.AddMinutes(-18)});
                    Set(tunnels[0],"serverInfo",new ServerInfo{State="Ready",Detail="agy 1.6.1 · Gemini signed in",Installed=true,Tunnel=true,LoginVerified=true,Cli="1.6.1"});
                    Set(tunnels[1],"status",new Snapshot{State="Blocked",Detail="SSH access was refused. Verify the host and credentials.",Port=25988,Latency=-1});
                    Set(tunnels[1],"serverInfo",new ServerInfo{State="Check failed",Detail="SSH connection refused. Select Troubleshoot."});
                    Set(tunnels[2],"status",new Snapshot{State="Retrying",Detail="Waiting for the network connection.",Desired=true,Port=25988,
                        Latency=-1,RetryAt=DateTime.UtcNow.AddSeconds(12)});
                    tunnels[0].Log("Preview fixture: reverse listener verified; Gemini signed in.");
                    Invoke(form,"RefreshMonitor");Layout(form);
                    ClusterCard first=Find<ClusterCard>(form,"card-colglx1200");
                    Check(!Find<Button>(first,"Start").Enabled,"Running tunnel can start twice");
                    Check(Find<Button>(first,"Stop").Enabled,"Running tunnel cannot stop");
                    Check(Find<Label>(form,"Connection summary").Text=="1 of 3 running","Running count is inaccurate");
                    CheckLayout(form);Shot(form,Path.Combine(output,"monitor-mixed.png"));
                    string[] operations=new string[]{null,"Setup server",null};Set(form,"operations",operations);Invoke(form,"RefreshMonitor");
                    ClusterCard second=Find<ClusterCard>(form,"card-colglx2002");
                    Check(!Find<Button>(second,"Setup server").Enabled,"Setup can be submitted twice");
                    Check(Find<Button>(second,"Setup server").Text=="Installing…","No setup progress feedback");
                    Check(Find<Button>(first,"Stop").Enabled,"One cluster blocks another cluster's controls");
                    operations[1]=null;Invoke(form,"RefreshMonitor");
                    form.Size=form.MinimumSize;Layout(form);CheckLayout(form);Shot(form,Path.Combine(output,"monitor-compact.png"));
                    form.Size=new Size(1340,900);Layout(form);
                    // README captures use only preview state and generic profile paths.
                    for(int i=0;i<tunnels.Length;i++){
                        Set(tunnels[i],"status",new Snapshot{State="Running",Detail="Reverse listener and cluster-to-Chrome check passed.",Desired=true,
                            Port=tunnels[i].Config.Port,Latency=38+i*7,Checked=DateTime.UtcNow,Connected=DateTime.UtcNow.AddMinutes(-18+i*4)});
                        Set(tunnels[i],"serverInfo",new ServerInfo{State="Ready",Detail="agy 1.6.1 · Gemini signed in",Installed=true,Tunnel=true,LoginVerified=true,Cli="1.6.1"});
                    }
                    Find<Label>(form,"Chrome status").Text="Gemini browser · ready";
                    Find<Label>(form,"Chrome status").ForeColor=Ui.Green;
                    Invoke(form,"RefreshMonitor");Layout(form);
                    Check(Find<Label>(form,"Connection summary").Text=="3 of 3 running","All-running preview count is inaccurate");
                    Shot(form,Path.Combine(output,"readme-monitor.png"));
                    Set(tunnels[1],"status",new Snapshot{State="Blocked",Detail="SSH access was refused. Verify the host and credentials.",Port=25988,Latency=-1});
                    Set(tunnels[1],"serverInfo",new ServerInfo{State="Check failed",Detail="SSH connection refused. Select Troubleshoot."});
                    Set(form,"reports",new string[]{"","PREVIEW DATA - no live checks were made.\r\n\r\nChrome: ready\r\nSSH: connection refused\r\nReverse listener: unavailable\r\nAntigravity: check failed\r\n\r\nVerify the SSH target and cluster availability, then select Restart.",""});
                    selector.SelectedIndex=1;Find<Button>(form,"Troubleshooting").PerformClick();Invoke(form,"RefreshMonitor");Layout(form);
                    Shot(form,Path.Combine(output,"readme-troubleshooting.png"));
                    // Larger text exercises the same native font-based scaling path used for accessibility.
                    form.Scale(new SizeF(1.25f,1.25f));Layout(form);CheckLayout(form);Shot(form,Path.Combine(output,"monitor-scaled.png"));
                    form.Hide();
                    UpdateCoordinator updates=(UpdateCoordinator)typeof(MainForm).GetField("updates",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(form);
                    updates.Release=new AppRelease{Version="1.3.0",Available=true,Page="https://github.com/mtkresearch/gemini-tunnel-manager/releases/tag/v1.3.0"};
                    updates.AppStatus="v1.3.0 available";
                    updates.Cli[0]=new CliUpdateInfo{installed="1.6.1",latest="1.7.0",available=true,state="Update available"};
                    updates.Cli[1]=new CliUpdateInfo{installed="1.6.1",latest="1.6.1",state="Up to date"};
                    updates.Cli[2]=new CliUpdateInfo{state="Check failed",error="Cluster is unavailable. Retry when connected."};
                    Invoke(form,"UpdatesChanged");Check(Find<Button>(form,"Updates").Text=="Updates · 2","Update indicator count is inaccurate");
                    Check(updates.CollectNotices().Length==2,"App/CLI notification not reported");
                    Check(updates.CollectNotices().Length==0,"Duplicate notification for the same versions");
                    UpdatePreferences restored=AppUpdates.Json<UpdatePreferences>(AppUpdates.Serialize(updates.Preferences));
                    Check(restored.AppNotified=="1.3.0"&&restored.CliNotified["colglx1200"]=="1.7.0","Notification state cannot be persisted");
                    using(UpdatesDialog dialog=new UpdatesDialog(updates,tunnels.Select(t=>t.Config.Name).ToArray(),()=>System.Threading.Tasks.Task.CompletedTask)){
                        dialog.Show();Application.DoEvents();CheckLayout(dialog);Shot(dialog,Path.Combine(output,"updates.png"));
                        Check(Find<Button>(dialog,"Install app update").Enabled,"Available app update cannot be installed");
                        updates.Checking=true;Invoke(dialog,"RefreshStatus");
                        Check(!Find<Button>(dialog,"Install app update").Enabled,"Install allowed while checking updates");
                        Check(!Find<Button>(dialog,"Check updates now").Enabled,"Duplicate update checks allowed");
                        updates.Checking=false;Invoke(dialog,"RefreshStatus");
                        Find<CheckBox>(dialog,"Automatic update checks").Checked=false;
                        Check(!updates.Preferences.Automatic,"Automatic update opt-out ignored");dialog.Hide();
                    }
                }
                using(SettingsDialog settings=new SettingsDialog()){
                    settings.Show();Application.DoEvents();Shot(settings,Path.Combine(output,"settings.png"));settings.Hide();
                }
                using(CredentialDialog credentials=new CredentialDialog(new Cluster{Name="colglx1200",Server="engineer@colglx1200",Port=9233},"")){
                    credentials.Show();Application.DoEvents();Shot(credentials,Path.Combine(output,"credentials.png"));credentials.Hide();
                }
                foreach(Tunnel tunnel in tunnels)tunnel.Dispose();
                File.WriteAllText(Path.Combine(output,"results.txt"),"PASS: "+assertions+" assertions. All 21 cluster actions, per-cluster diagnostics, state controls, busy isolation and desktop/compact/scaled layouts.");
                return 0;
            }catch(Exception error){File.WriteAllText(Path.Combine(output,"results.txt"),"FAIL: "+error);return 1;}
        }
    }
}
