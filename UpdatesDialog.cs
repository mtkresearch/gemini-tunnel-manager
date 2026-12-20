using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace GeminiTunnelManager {
    public sealed class UpdatesDialog:Form {
        readonly UpdateCoordinator updates;
        readonly Func<Task> installApp;
        readonly string[] clusters;
        readonly DataGridView grid;
        readonly Label appStatus;
        readonly TextBox details;
        readonly Button install,check,notes,close;
        readonly CheckBox automatic;
        bool mutating,allowRestart;
        public UpdatesDialog(UpdateCoordinator updates,string[] clusters,Func<Task> installApp){
            this.updates=updates;this.clusters=clusters;this.installApp=installApp;
            Text="Updates · Gemini Tunnel Manager";Size=new Size(900,620);MinimumSize=new Size(850,570);
            StartPosition=FormStartPosition.CenterParent;AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
            TableLayoutPanel root=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(20),ColumnCount=1,RowCount=7};
            foreach(int height in new int[]{44,38,84,32,178})root.RowStyles.Add(new RowStyle(SizeType.Absolute,height));
            root.RowStyles.Add(new RowStyle(SizeType.Percent,100));root.RowStyles.Add(new RowStyle(SizeType.Absolute,46));
            root.Controls.Add(Ui.Label("Updates",21,Ui.Ink,true),0,0);
            automatic=new CheckBox{Text="Automatically check at startup and every 6 hours",Checked=updates.Preferences.Automatic,Dock=DockStyle.Fill,Name="Automatic update checks"};
            automatic.CheckedChanged+=(s,e)=>{try{updates.SetAutomatic(automatic.Checked);}catch(Exception error){MessageBox.Show(this,error.Message,"Update preferences");}};
            root.Controls.Add(automatic,0,1);
            Surface app=new Surface{Dock=DockStyle.Fill,Padding=new Padding(14),Margin=Padding.Empty};
            TableLayoutPanel appLayout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,Margin=Padding.Empty};
            appLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));appLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,256));
            TableLayoutPanel appInfo=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Margin=Padding.Empty};
            appInfo.RowStyles.Add(new RowStyle(SizeType.Percent,50));appInfo.RowStyles.Add(new RowStyle(SizeType.Percent,50));
            appInfo.Controls.Add(Ui.Label("Gemini Tunnel Manager · v"+Application.ProductVersion,10.5f,Ui.Ink,true),0,0);
            appStatus=Ui.Label(updates.AppStatus,10,Ui.Muted,false);appStatus.Name="App update status";appInfo.Controls.Add(appStatus,0,1);
            TableLayoutPanel appActions=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,Margin=Padding.Empty};
            appActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,48));appActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,52));
            notes=Ui.Button("Release notes",false);notes.Dock=DockStyle.Fill;notes.Margin=new Padding(3,10,3,10);
            notes.Click+=(s,e)=>{if(updates.Release!=null)Process.Start(new ProcessStartInfo(updates.Release.Page){UseShellExecute=true});};
            install=Ui.Button("Install update",true);install.Name="Install app update";install.Dock=DockStyle.Fill;install.Margin=new Padding(3,10,0,10);
            install.Click+=async(s,e)=>{
                if(mutating)return;mutating=true;RefreshStatus();
                try{await installApp();}catch(Exception error){MessageBox.Show(this,error.Message,"App update",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
                finally{mutating=false;if(!IsDisposed)RefreshStatus();}
            };
            appActions.Controls.Add(notes,0,0);appActions.Controls.Add(install,1,0);appLayout.Controls.Add(appInfo,0,0);appLayout.Controls.Add(appActions,1,0);app.Controls.Add(appLayout);root.Controls.Add(app,0,2);
            root.Controls.Add(Ui.Label("Antigravity CLI · per cluster",11,Ui.Ink,true),0,3);
            grid=new DataGridView{Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,
                AllowUserToResizeRows=false,RowHeadersVisible=false,MultiSelect=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect,Name="CLI update versions"};
            grid.Columns.Add(new DataGridViewTextBoxColumn{Name="Cluster",HeaderText="Cluster",Width=130});
            grid.Columns.Add(new DataGridViewTextBoxColumn{Name="Installed",HeaderText="Installed",Width=105});
            grid.Columns.Add(new DataGridViewTextBoxColumn{Name="Latest",HeaderText="Latest",Width=105});
            grid.Columns.Add(new DataGridViewTextBoxColumn{Name="Status",HeaderText="Status",AutoSizeMode=DataGridViewAutoSizeColumnMode.Fill,MinimumWidth=160});
            grid.Columns.Add(new DataGridViewButtonColumn{Name="Update",HeaderText="",Width=112,FlatStyle=FlatStyle.Flat});
            grid.CellPainting+=(s,e)=>{
                if(e.RowIndex<0||e.ColumnIndex!=4||!(grid.Rows[e.RowIndex].Cells[4] is DataGridViewButtonCell))return;
                e.PaintBackground(e.CellBounds,true);
                Rectangle box=Rectangle.Inflate(e.CellBounds,-7,-6);
                using(SolidBrush fill=new SolidBrush(Ui.Paper))e.Graphics.FillRectangle(fill,box);
                using(Pen border=new Pen(Ui.Line))e.Graphics.DrawRectangle(border,box);
                TextRenderer.DrawText(e.Graphics,"Update CLI",grid.Font,box,Ui.Accent,TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter);
                if(grid.Focused&&grid.CurrentCell!=null&&grid.CurrentCell.RowIndex==e.RowIndex&&grid.CurrentCell.ColumnIndex==4)ControlPaint.DrawFocusRectangle(e.Graphics,Rectangle.Inflate(box,-3,-3));
                e.Handled=true;
            };
            foreach(string cluster in clusters)grid.Rows.Add(cluster,"—","—","Not checked","—");
            grid.CellContentClick+=async(s,e)=>{
                if(e.RowIndex<0||e.ColumnIndex!=4||updates.Busy||mutating||!updates.Cli[e.RowIndex].available)return;
                CliUpdateInfo info=updates.Cli[e.RowIndex];
                if(MessageBox.Show(this,"Update Antigravity CLI on "+clusters[e.RowIndex]+" from "+info.installed+" to "+info.latest+"?\r\n\r\nExisting sessions keep their current binary. New sessions use the update. Login settings and project files are preserved.","Update Antigravity CLI",MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes)return;
                mutating=true;RefreshStatus();try{await updates.InstallCli(e.RowIndex);}finally{mutating=false;if(!IsDisposed)RefreshStatus();}
            };
            grid.SelectionChanged+=(s,e)=>RefreshDetails();root.Controls.Add(grid,0,4);
            details=new TextBox{Multiline=true,ReadOnly=true,BorderStyle=BorderStyle.None,Dock=DockStyle.Fill,BackColor=Ui.Paper,
                ForeColor=Ui.Muted,Font=new Font("Segoe UI",9.5f),ScrollBars=ScrollBars.Vertical,Margin=new Padding(0,10,0,0),Name="Update details"};root.Controls.Add(details,0,5);
            FlowLayoutPanel actions=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,WrapContents=false,Margin=Padding.Empty,Padding=new Padding(0,7,0,0)};
            close=Ui.Button("Close",false);close.DialogResult=DialogResult.Cancel;close.Width=94;
            check=Ui.Button("Check now",false);check.Name="Check updates now";check.Width=116;check.Click+=async(s,e)=>await updates.Check(true);
            actions.Controls.AddRange(new Control[]{close,check});root.Controls.Add(actions,0,6);Controls.Add(root);CancelButton=close;
            Ui.StyleDialog(this);Ui.CompleteLayout(root);foreach(DataGridViewRow row in grid.Rows)row.Height=42;
            updates.Changed+=RefreshStatus;
            FormClosing+=(s,e)=>{if(!allowRestart&&(mutating||updates.Preparing)){e.Cancel=true;MessageBox.Show(this,"Wait for the current update to finish.","Update in progress");}};
            RefreshStatus();
        }
        internal void AllowRestart(){allowRestart=true;}
        void RefreshDetails(){
            if(details==null)return;string text=updates.Progress.Length>0?updates.Progress:updates.Detail;
            bool selectedError=false;
            if(grid.CurrentCell!=null){string error=updates.Cli[grid.CurrentCell.RowIndex].error;if(!String.IsNullOrEmpty(error)){text+="\r\n\r\n"+clusters[grid.CurrentCell.RowIndex]+": "+error;selectedError=true;}}
            if(!selectedError)for(int i=0;i<clusters.Length;i++)if(!String.IsNullOrEmpty(updates.Cli[i].error))text+="\r\n"+clusters[i]+": "+updates.Cli[i].error;
            details.Text=text;
        }
        void RefreshStatus(){
            if(IsDisposed)return;appStatus.Text=updates.AppStatus;
            appStatus.ForeColor=updates.AppStatus=="Check failed"?Ui.Red:updates.Release!=null&&updates.Release.Available?Ui.Amber:Ui.Muted;
            install.Enabled=!updates.Busy&&!mutating&&updates.Release!=null&&updates.Release.Available;
            notes.Enabled=updates.Release!=null&&!mutating;check.Enabled=!updates.Busy&&!mutating;close.Enabled=!mutating&&!updates.Preparing;
            automatic.Enabled=!mutating;
            for(int i=0;i<clusters.Length;i++){
                CliUpdateInfo info=updates.Cli[i];DataGridViewRow row=grid.Rows[i];row.Cells[1].Value=String.IsNullOrEmpty(info.installed)?"—":info.installed;
                row.Cells[2].Value=String.IsNullOrEmpty(info.latest)?"—":info.latest;row.Cells[3].Value=info.state;row.Cells[3].ToolTipText=info.error;
                row.Cells[3].Style.ForeColor=info.available?Ui.Amber:info.state=="Up to date"?Ui.Green:info.state.Contains("failed")?Ui.Red:Ui.Muted;
                row.Cells[3].Style.SelectionForeColor=row.Cells[3].Style.ForeColor;
                bool actionable=!updates.Busy&&!mutating&&info.available;
                if(actionable&&!(row.Cells[4] is DataGridViewButtonCell))row.Cells[4]=new DataGridViewButtonCell{FlatStyle=FlatStyle.Flat};
                if(!actionable&&!(row.Cells[4] is DataGridViewTextBoxCell))row.Cells[4]=new DataGridViewTextBoxCell();
                row.Cells[4].Value=updates.CliInstalling[i]?"Updating…":info.available?"Update CLI":"—";
                row.Cells[4].Style.Alignment=DataGridViewContentAlignment.MiddleCenter;
                row.Cells[4].Style.ForeColor=actionable?Ui.Accent:Ui.Muted;
            }
            RefreshDetails();
        }
        protected override void Dispose(bool disposing){if(disposing)updates.Changed-=RefreshStatus;base.Dispose(disposing);}
    }
}
