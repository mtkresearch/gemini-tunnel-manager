using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace GeminiTunnelManager {
    public static class Ui {
        public static readonly Color Canvas=Color.FromArgb(245,247,251), Paper=Color.White;
        public static readonly Color Ink=Color.FromArgb(26,34,53), Muted=Color.FromArgb(86,99,122);
        public static readonly Color Line=Color.FromArgb(220,226,237), Accent=Color.FromArgb(71,66,190);
        public static readonly Color AccentSoft=Color.FromArgb(238,237,252), Green=Color.FromArgb(22,110,77);
        public static readonly Color GreenSoft=Color.FromArgb(232,246,239), Amber=Color.FromArgb(139,82,9);
        public static readonly Color AmberSoft=Color.FromArgb(255,245,222), Red=Color.FromArgb(172,48,61);
        public static readonly Color RedSoft=Color.FromArgb(254,237,239);
        public static Button Button(string text,bool primary) {
            Button b=new Button{Text=text,Width=86,Height=32,FlatStyle=FlatStyle.Flat,
                Margin=new Padding(3),Cursor=Cursors.Hand,UseVisualStyleBackColor=false,
                Font=new Font("Segoe UI",9.5f),AccessibleName=text};
            SetPrimary(b,primary);return b;
        }
        public static void SetPrimary(Button b,bool primary) {
            b.BackColor=primary?Accent:Paper;b.ForeColor=primary?Color.White:Ink;
            b.FlatAppearance.BorderSize=primary?0:1;b.FlatAppearance.BorderColor=Line;
            b.FlatAppearance.MouseOverBackColor=primary?Color.FromArgb(59,54,166):AccentSoft;
            b.FlatAppearance.MouseDownBackColor=primary?Color.FromArgb(49,44,144):Color.FromArgb(225,223,247);
        }
        public static Label Label(string text,float size,Color color,bool bold) {
            return new Label{Text=text,Font=new Font("Segoe UI",size,bold?FontStyle.Bold:FontStyle.Regular),
                ForeColor=color,Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,
                AutoEllipsis=true,Margin=Padding.Empty};
        }
        public static Color StateColor(string state) {
            if(state=="Running"||state=="Ready")return Green;
            if(state=="Blocked"||state=="Check failed")return Red;
            if(state=="Starting"||state=="Retrying"||state=="Reconnecting"||state=="Stopping"||
                state=="Installing"||state=="Checking"||state=="Sign-in required"||state=="Setup needed")return Amber;
            return Muted;
        }
        public static void StyleDialog(Form form) {
            form.BackColor=Paper;form.ForeColor=Ink;form.Font=new Font("Segoe UI",10);
            form.ShowInTaskbar=false;
            StyleChildren(form);
        }
        public static void CompleteLayout(Control parent) {
            TableLayoutPanel table=parent as TableLayoutPanel;
            if(table!=null){
                if(table.RowCount==1&&table.RowStyles.Count==0)table.RowStyles.Add(new RowStyle(SizeType.Percent,100));
                if(table.ColumnCount==1&&table.ColumnStyles.Count==0)table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            }
            foreach(Control child in parent.Controls)CompleteLayout(child);
        }
        static void StyleChildren(Control parent) {
            foreach(Control c in parent.Controls) {
                DataGridView grid=c as DataGridView;
                if(grid!=null) {
                    grid.BackgroundColor=Paper;grid.BorderStyle=BorderStyle.None;
                    grid.EnableHeadersVisualStyles=false;grid.ColumnHeadersDefaultCellStyle.BackColor=Canvas;
                    grid.ColumnHeadersDefaultCellStyle.ForeColor=Muted;grid.ColumnHeadersHeight=34;
                    grid.GridColor=Line;grid.RowTemplate.Height=34;grid.DefaultCellStyle.Padding=new Padding(6);
                    foreach(DataGridViewRow row in grid.Rows)row.Height=34;
                    grid.DefaultCellStyle.BackColor=Paper;grid.DefaultCellStyle.ForeColor=Ink;
                    grid.DefaultCellStyle.SelectionBackColor=AccentSoft;grid.DefaultCellStyle.SelectionForeColor=Ink;
                    grid.ColumnHeadersDefaultCellStyle.SelectionBackColor=Canvas;
                } else if(c is Label)c.ForeColor=Muted;
                StyleChildren(c);
            }
        }
    }
    public class Surface:Panel {
        public Color Edge=Ui.Line;
        public Surface(){DoubleBuffered=true;BackColor=Ui.Paper;Padding=new Padding(16);}
        protected override void OnPaint(PaintEventArgs e){
            base.OnPaint(e);
            using(Pen pen=new Pen(Edge))e.Graphics.DrawRectangle(pen,0,0,Math.Max(0,Width-1),Math.Max(0,Height-1));
        }
    }
    public sealed class StatusBadge:Control {
        public StatusBadge(){DoubleBuffered=true;Size=new Size(100,26);Font=new Font("Segoe UI",9.5f,FontStyle.Bold);AccessibleRole=AccessibleRole.StaticText;}
        protected override void OnTextChanged(EventArgs e){base.OnTextChanged(e);Invalidate();}
        protected override void OnPaint(PaintEventArgs e){
            Color color=Ui.StateColor(Text);
            Color fill=color==Ui.Green?Ui.GreenSoft:color==Ui.Red?Ui.RedSoft:color==Ui.Amber?Ui.AmberSoft:Ui.Canvas;
            e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
            using(SolidBrush brush=new SolidBrush(fill))e.Graphics.FillRectangle(brush,ClientRectangle);
            int dot=Math.Max(5,(int)(5*DeviceDpi/96f));
            using(SolidBrush brush=new SolidBrush(color))e.Graphics.FillEllipse(brush,9*DeviceDpi/96f,(Height-dot)/2f,dot,dot);
            TextRenderer.DrawText(e.Graphics,Text,Font,new Rectangle(19*DeviceDpi/96,0,Width-21*DeviceDpi/96,Height),color,
                TextFormatFlags.VerticalCenter|TextFormatFlags.HorizontalCenter|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix);
        }
    }
    public sealed class ClusterCard:Surface {
        readonly Label name,target,detail,port,latency,uptime,serverState,serverDetail;
        readonly StatusBadge badge;
        readonly ToolTip hint=new ToolTip{AutoPopDelay=20000};
        readonly Dictionary<string,Button> buttons=new Dictionary<string,Button>();
        readonly TableLayoutPanel body;
        bool? distinctTarget;
        public event Action<string> ActionRequested;
        public event Action Selected;
        public ClusterCard(Cluster cluster) {
            Name="card-"+cluster.Name;AccessibleName=cluster.Name+" connection";
            Dock=DockStyle.Fill;Margin=new Padding(0,0,12,0);Padding=new Padding(16);TabStop=true;
            body=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=8,Margin=Padding.Empty};
            foreach(int height in new int[]{30,24,36,52,58,34,34,34})body.RowStyles.Add(new RowStyle(SizeType.Absolute,height));
            Panel heading=new Panel{Dock=DockStyle.Fill,Margin=Padding.Empty};
            name=Ui.Label(cluster.Name,16,Ui.Ink,true);
            badge=new StatusBadge{Text="Stopped",Dock=DockStyle.Right,Width=104};
            heading.Controls.Add(name);heading.Controls.Add(badge);name.BringToFront();
            // Reserve status space while the cluster name remains a native accessible label.
            name.Dock=DockStyle.Fill;heading.Padding=new Padding(0,0,112,0);badge.Dock=DockStyle.None;
            heading.Resize+=(s,e)=>badge.SetBounds(heading.ClientSize.Width-badge.Width,2,badge.Width,26);
            badge.Anchor=AnchorStyles.Top|AnchorStyles.Right;
            target=Ui.Label(cluster.Server,9.5f,Ui.Muted,false);target.Font=new Font("Consolas",9.5f);
            detail=Ui.Label("Ready to start.",10,Ui.Muted,false);detail.TextAlign=ContentAlignment.TopLeft;
            TableLayoutPanel metrics=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=3,RowCount=2,
                BackColor=Ui.Canvas,Padding=new Padding(9,3,9,3),Margin=new Padding(0,0,0,3)};
            for(int i=0;i<3;i++)metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100f/3));
            metrics.RowStyles.Add(new RowStyle(SizeType.Percent,48));metrics.RowStyles.Add(new RowStyle(SizeType.Percent,52));
            metrics.Controls.Add(Ui.Label("CDP port",9.25f,Ui.Muted,false),0,0);
            metrics.Controls.Add(Ui.Label("SSH probe",9.25f,Ui.Muted,false),1,0);
            metrics.Controls.Add(Ui.Label("Connected",9.25f,Ui.Muted,false),2,0);
            port=Ui.Label(cluster.Port.ToString(),11,Ui.Ink,true);latency=Ui.Label("—",11,Ui.Ink,true);uptime=Ui.Label("—",11,Ui.Ink,true);
            metrics.Controls.Add(port,0,1);metrics.Controls.Add(latency,1,1);metrics.Controls.Add(uptime,2,1);
            hint.SetToolTip(latency,"Most recent SSH health probe round trip. This is not application response time.");
            TableLayoutPanel server=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=2,Margin=new Padding(0,5,0,4)};
            server.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,43));server.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,57));
            server.RowStyles.Add(new RowStyle(SizeType.Absolute,23));server.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            server.Controls.Add(Ui.Label("Antigravity",10,Ui.Ink,true),0,0);
            serverState=Ui.Label("Not checked",9.5f,Ui.Muted,true);serverState.TextAlign=ContentAlignment.MiddleRight;
            server.Controls.Add(serverState,1,0);serverDetail=Ui.Label("Check or set up this server.",9.5f,Ui.Muted,false);
            server.Controls.Add(serverDetail,0,1);server.SetColumnSpan(serverDetail,2);
            body.Controls.Add(heading,0,0);body.Controls.Add(target,0,1);body.Controls.Add(detail,0,2);
            body.Controls.Add(metrics,0,3);body.Controls.Add(server,0,4);
            body.Controls.Add(ActionRow(new string[]{"Start","Stop","Restart"}),0,5);
            body.Controls.Add(ActionRow(new string[]{"Setup server","Check server"}),0,6);
            body.Controls.Add(ActionRow(new string[]{"Troubleshoot","SSH sign-in"}),0,7);
            Controls.Add(body);
            foreach(Control c in new Control[]{this,body,heading,name,badge,target,detail,metrics,server,serverState,serverDetail})
                c.Click+=(s,e)=>{if(Selected!=null)Selected();};
            Enter+=(s,e)=>{if(Selected!=null)Selected();};
        }
        Control ActionRow(string[] actions) {
            TableLayoutPanel row=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=actions.Length,RowCount=1,Margin=Padding.Empty};
            for(int i=0;i<actions.Length;i++){
                string action=actions[i];row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100f/actions.Length));
                Button button=Ui.Button(action,action=="Start");button.Dock=DockStyle.Fill;button.Margin=new Padding(i==0?0:3,2,i==actions.Length-1?0:3,2);
                button.Name=action;button.Click+=(s,e)=>{if(Selected!=null)Selected();if(ActionRequested!=null)ActionRequested(action);};
                buttons.Add(action,button);row.Controls.Add(button,i,0);
            }
            return row;
        }
        public void SelectCard(bool selected){Edge=selected?Ui.Accent:Ui.Line;name.ForeColor=selected?Ui.Accent:Ui.Ink;Invalidate();}
        public void RefreshState(Cluster config,Snapshot status,ServerInfo server,bool busy,string operation) {
            badge.Text=status.State;target.Text=config.Server;hint.SetToolTip(target,config.Server);
            bool distinct=!String.Equals(config.Name,config.Server,StringComparison.OrdinalIgnoreCase);
            if(distinctTarget!=distinct){
                distinctTarget=distinct;target.Visible=distinct;
                body.RowStyles[1].Height=distinct?24*DeviceDpi/96f:0;
                body.RowStyles[2].Height=(distinct?36:60)*DeviceDpi/96f;
            }
            detail.Text=status.Detail;
            if(status.RetryAt>DateTime.UtcNow&&status.Desired)detail.Text="Retry in "+Math.Max(1,(int)(status.RetryAt-DateTime.UtcNow).TotalSeconds)+"s. "+status.Detail;
            hint.SetToolTip(detail,status.Detail+(status.Checked==DateTime.MinValue?"":"\r\nChecked "+status.Checked.ToLocalTime().ToString("HH:mm:ss")));
            port.Text=status.Port.ToString();
            latency.Text=status.State=="Running"&&status.Checked!=DateTime.MinValue&&status.Latency>=0?status.Latency+" ms":"—";
            TimeSpan elapsed=status.Connected==DateTime.MinValue?TimeSpan.Zero:DateTime.UtcNow-status.Connected;
            uptime.Text=status.State!="Running"||status.Connected==DateTime.MinValue?"—":elapsed.TotalHours>=1?(int)elapsed.TotalHours+"h "+elapsed.Minutes+"m":elapsed.TotalMinutes>=1?(int)elapsed.TotalMinutes+"m "+elapsed.Seconds+"s":Math.Max(0,elapsed.Seconds)+"s";
            serverState.Text=busy&&server.State!="Installing"?"Checking…":server.State;
            serverState.ForeColor=Ui.StateColor(busy?"Checking":server.State);
            serverDetail.Text=server.Detail;hint.SetToolTip(serverDetail,server.Detail);
            foreach(KeyValuePair<string,Button> item in buttons){
                bool enabled=operation==null;
                if(item.Key=="Start")enabled&=!status.Desired&&status.State!="Stopping";
                if(item.Key=="Stop")enabled&=status.Desired||status.State=="Blocked"||status.State=="Starting";
                if(item.Key=="Setup server"||item.Key=="Check server"||item.Key=="SSH sign-in")enabled&=!busy;
                item.Value.Enabled=enabled;
                Ui.SetPrimary(item.Value,item.Key=="Start"&&!status.Desired);
                if(!enabled){item.Value.BackColor=Ui.Canvas;item.Value.ForeColor=Ui.Muted;item.Value.FlatAppearance.BorderColor=Ui.Canvas;}
                item.Value.Text=operation==item.Key?(item.Key=="Setup server"?"Installing…":item.Key=="Troubleshoot"?"Checking…":"Working…"):item.Key;
            }
        }
        protected override void Dispose(bool disposing){if(disposing)hint.Dispose();base.Dispose(disposing);}
    }
}
