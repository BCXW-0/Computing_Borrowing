using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Authentication;
using System.Windows.Forms;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;

internal static class Program {
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    public static void Setup(){
        SetProcessDPIAware();
        using(var g=Graphics.FromHwnd(IntPtr.Zero))Look.Scale=g.DpiX/96f;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
    }
    [STAThread] public static int Main(string[] args){
        if(args.Length==1&&args[0]=="--compute")return Compute.Child();
        if(args.Length!=0)return 2;
        Setup();Application.Run(new Desk());
        return 0;
    }
}
internal sealed partial class Desk {
    string invitation,inputPath;
    int page,offset;
    bool quitting,isDemo;
    CancellationTokenSource run;
    readonly System.Windows.Forms.Timer clock=new System.Windows.Forms.Timer{Interval=500};
    readonly Stopwatch wait=new Stopwatch();
#if LAB
    readonly string results=Path.Combine(Tests.dir,"ui-results");
#else
    readonly string results=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"JieSuan.Results");
#endif
    public Desk(){
        SuspendLayout();
        Text="借算 2.2.0";Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Font=Look.F(14);ForeColor=Look.Ink;BackColor=Look.Base;AutoScaleMode=AutoScaleMode.None;
        FormBorderStyle=FormBorderStyle.None;StartPosition=FormStartPosition.CenterScreen;
        var area=Screen.FromPoint(Cursor.Position).WorkingArea;
        MinimumSize=new Size(Math.Min(D(840),area.Width),Math.Min(D(548),area.Height));
        ClientSize=new Size(Math.Min(D(1104),area.Width),Math.Min(D(732),area.Height));

        Shell();HostPage();ProviderPage();RecoveryPage();HelpPage();ControlPage();InitReadouts();InstallMeter();
        ready=true;
        Resize+=(s,e)=>Arrange();Arrange();Switch(0);RefreshButtons();
        Log("已就绪。首次使用可点击「本机试跑」，在这台电脑上完成一次计算。");
        Log("成果保存在「本机成果」。任务结束后，请分别核对成果保存与资源清理状态。");
        ShowInTaskbar=true;
        clock.Tick+=(s,e)=>UpdateInviteTime();
        ResumeLayout(true);
        Shown+=(s,e)=>{
            Arrange();
            try{
                if(Directory.Exists(StageRoot.Location))using(var r=new StageRoot()){
                    if(r.List().Length>0){Log("有待检查的暂存项。请复核，不会自动删除。");Switch(2);}
                }
            }catch{Log("无法检查暂存位置。请核对本机存储权限。");}
        };
        FormClosing+=(s,e)=>{if(run!=null){e.Cancel=true;quitting=true;Cancel();}};
        FormClosed+=(s,e)=>clock.Dispose();
    }
    void Scan(bool next=false){
        offset=next?checked(offset+100):0;more.Enabled=false;
        files.Items.Clear();recover.Enabled=false;
        empty.Text="没有可供复核的暂存文件";
        try{
            FileAttributes attributes;
            try{attributes=File.GetAttributes(StageRoot.Location);}
            catch(DirectoryNotFoundException){remaining.Text="尚未创建暂存目录。";return;}
            catch(FileNotFoundException){remaining.Text="尚未创建暂存目录。";return;}
            if((attributes&FileAttributes.Directory)==0)throw new IOException();
            using(var r=new StageRoot()){
                int unknown=0;string[] all=r.List(offset);more.Enabled=all.Length>100;
                foreach(string leaf in all.Take(100)){
                    try{files.Items.Add(r.Inspect(leaf));}catch{unknown++;}
                }
                remaining.Text=String.Format("第 {0} 页，已核实 {1} 项。未知或占用 {2} 项，全部保留。{3}",1+offset/100,files.Items.Count,unknown,more.Enabled?"还有下一页。":"");
                if(unknown>0)empty.Text="本页没有可复核的文件，已保留未知或占用项";
            }
        }catch{
            files.Items.Clear();more.Enabled=false;empty.Text="无法完成检查，请核对目录及权限";
            remaining.Text="检查失败，未执行删除。";
        }finally{empty.Visible=files.Items.Count==0;files.Visible=files.Items.Count>0;}
    }
    void Recover(){
        if(files.SelectedItem==null||run!=null)return;
        var selected=(StageRoot.Candidate)files.SelectedItem;
        string leaf=selected.Leaf;
        if(MessageBox.Show(this,"只清理这一个已核验的密文文件？\n\n"+leaf+"\n\n临时文件无法用来恢复成果。其他文件不处理。","机主单次授权",
            MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        try{using(var r=new StageRoot()){r.RemoveConfirmed(selected,true);}Log("所选密文文件已移除，路径复查通过。");}
        catch{Log("文件身份、占用或权限发生变化。删除未确认，已停止。");}
        Scan();
    }

    void Switch(int index){
        if(run!=null&&index<4&&index!=taskPage)return;
        if(index==3&&page!=3)lastPage=page>=4?returnPage:page;
        if(index>=4&&page<4)returnPage=run!=null?taskPage:page==1||index==4?1:page;
        for(int i=0;i<nav.Length;i++){
            views[i].Visible=i==index;nav[i].Active=i==index;nav[i].Invalidate();
        }
        if(run==null&&index!=1){
            ResetConsent();
            if(index<4||returnPage!=1)code.Clear();
        }
        title.Text=titles[index];caption.Text=subtitles[index];
        quick.Visible=index==0;helpExit.Visible=index==3;progress.Visible=index<2;
        adjustLink.Visible=index==1;policy.Visible=index==4;toolsBack.Visible=index>=4;
        toolsBack.Text=returnPage==1?"返回提供端":"返回";
        if(index==4&&run!=null&&!sharing)caption.Text="当前是借用端，调整仅用于之后在本机提供的计算。";
        page=index;if(index==2)Scan();
        scroll.AutoScrollPosition=Point.Empty;
        if(page==4||sharing)Adjust(false);
        RefreshReadouts();
    }
    void ResetConsent(){lend.Checked=false;clean.Checked=false;RefreshButtons();}
    void RefreshButtons(){
        bool blank=code.TextLength==0,auth=run==null&&lend.Checked&&clean.Checked;
        bool valid=false;
        paste.Text=blank?"粘贴":"清空";
        if(blank){
            inviteHint.Text=backend.SelectedIndex==0?"本机试跑使用内置样本，不连接其他电脑。":"将使用本机显卡试跑，可能短时影响前台应用。";
            inviteHint.ForeColor=Look.Grey;
        }else{
            try{
                var ip=Session.Destination(code.Text);valid=true;
                inviteHint.Text="发起端  "+ip+"    请核对地址后再授权。";
                inviteHint.ForeColor=Look.Blue;
            }catch{
                inviteHint.Text="邀请不完整或地址无效，请重新粘贴。";inviteHint.ForeColor=Look.Red;
            }
        }
        if(!gpuAllowed&&backend.SelectedIndex!=0){
            auth=false;inviteHint.Text="已禁用 GPU。请选择 CPU 或在「算力控制」中更改。";inviteHint.ForeColor=Look.Amber;
        }
        local.Visible=blank;join.Visible=!blank;
        local.Enabled=auth&&blank;join.Enabled=auth&&valid;
        local.Text=run!=null&&isDemo?"试跑中…":"本机试跑";
        join.Text=run!=null&&page==1?"任务进行中…":"加入并计算";
    }
    void UpdateInviteTime(){
        int seconds=Math.Max(0,180-(int)wait.Elapsed.TotalSeconds);
        host.Text=String.Format("等待加入   {0:00}:{1:00}",seconds/60,seconds%60);
        if(seconds==0)copy.Enabled=false;
    }
    void OnInvite(string value,CancellationToken token){
        Ui(()=>{
            if(run==null||run.Token!=token||token.IsCancellationRequested)return;
            invitation=value;copy.Enabled=value!=null;
            if(value==null){
                clock.Stop();host.Text="已接入";summary.Text="正在验证连接";
            }else{
                wait.Restart();clock.Start();UpdateInviteTime();copy.Focus();
                summary.Text=address.SelectedIndex==0?"仅限本机，请复制邀请到另一个借算窗口":"邀请已创建，请复制并私下发给机主";
            }
        });
    }
    void Busy(bool on){
        for(int n=0;n<nav.Length;n++)nav[n].Enabled=!on||n>=4||n==taskPage;
        instant.Visible=on&&sharing;instant.Enabled=on;
        if(!on)caption.Text=subtitles[page];
        foreach(Control c in new Control[]{lend,clean,host,select,address,code,backend,paste,quick})c.Enabled=!on;
        if(!on){
            clock.Stop();invitation=null;copy.Enabled=false;copy.Text="复制邀请";copy.Glyph="copy";
            host.Text="创建邀请";host.Glyph="send";ResetConsent();code.Clear();
        }else{
            progress.Role=isDemo?"本机试跑":taskPage==0?"借用":"提供";
            progress.Set(Phase.Connecting);
            host.Text="正在准备…";host.Glyph="clock";
        }
        RefreshButtons();stop.Visible=on;stop.Enabled=on;bar.Invalidate();
    }
    void Ui(Action a){if(IsDisposed||Disposing)return;if(InvokeRequired)BeginInvoke(a);else a();}
    void Log(string msg){Ui(()=>history.Add(msg));}
    void Cancel(){
        if(run==null||run.IsCancellationRequested)return;
        if(stopReason==null)stopReason="本轮已停止，未取得完整回执";
        invitation=null;copy.Enabled=false;clock.Stop();
        instant.Enabled=stop.Enabled=false;summary.Text="已请求停止，等待资源回收";
        run.Cancel();bar.Invalidate();
    }
    static byte[] Input(string file){
        if(file==null)return Compute.Sample();
        using(var f=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read)){
            Compute.Require(f.Length==Compute.Input);
            return Compute.Read(f,Compute.Input);
        }
    }
    async void Start(bool provider,bool demo){
        if(run!=null)return;
        string invite=code.Text;
        int device=backend.SelectedIndex;
        if(provider){
            if(device!=0&&!gpuAllowed)return;
            if(!lend.Checked||!clean.Checked||demo!=(invite.Length==0))return;
            if(!demo){
                IPAddress ip;
                try{ip=Session.Destination(invite);}catch{Log("邀请格式或地址无效。");return;}
                if(MessageBox.Show(this,"将连接 "+ip+"，只执行本轮内置计算。\n本轮结束或中止时移除本轮密文，并释放受控资源。\n确认认识这位发起人并允许本次共享？","核对发起端",
                MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            }
        }
        var consent=new Consent(lend.Checked,clean.Checked);
        var bind=IPAddress.Parse(address.Text.Split(' ')[0]);
        string file=inputPath;
        try{ArmRound(provider,demo,device);}
        catch{Log("无法启动资源保护，本轮未开始。");ResetConsent();return;}
        CancellationToken ct=run.Token;
        isDemo=demo;
        Action<Phase> report=step=>Ui(()=>{
            if(run==null||run.Token!=ct)return;
            progress.Advance(step);
            if(!ct.IsCancellationRequested)summary.Text=progress.Saved?
                (provider&&!demo?"发起端已确认保存，正在清理":"成果已保存，等待清理回执"):"配对通过，正在计算";
        });
        summary.ForeColor=Look.Blue;
        Busy(true);summary.Text=demo?"本机试跑中":provider?"执行本轮计算":"正在准备邀请";
        history.Clear();
        if(provider){
            Adjust(false);
            Log("已设置本轮计算进程上限。CPU "+lastCpu+"%，提交内存 "+lastRam+" MiB，最长 "+duration+" 秒。");
        }
        bool success=false;
        string outcome="本轮未完成，请查看下方记录";
        try{
            await Task.Run(delegate{
                if(demo){
                    using(var both=CancellationTokenSource.CreateLinkedTokenSource(ct)){
                        var pair=new TaskCompletionSource<string>();
                        byte[] a=Compute.Sample();
                        var owner=Task.Run(()=>Session.Host(IPAddress.Loopback,a,results,k=>{if(k!=null)pair.TrySetResult(k);},Log,both.Token,report,receipt));
                        try{
                            if(Task.WaitAny(new Task[]{owner,pair.Task},20000)!=1){both.Cancel();owner.GetAwaiter().GetResult();throw new TimeoutException();}
                            Session.Provide(pair.Task.Result,consent,device,Log,both.Token,null,receipt,limits);
                            owner.GetAwaiter().GetResult();
                        }finally{both.Cancel();try{owner.Wait();}catch{}Cipher.Zero(a);}
                    }
                }else if(provider)Session.Provide(invite,consent,device,Log,ct,report,receipt,limits);
                else{
                    byte[] a=Input(file);
                    try{Session.Host(bind,a,results,k=>OnInvite(k,ct),Log,ct,report,receipt);}
                    finally{Cipher.Zero(a);}
                }
            });
            success=true;
            outcome=provider&&!demo?"本轮清理完成，已发送回执":"成果已保存，应用清理已确认";
        }catch(Exception ex){
            outcome=ct.IsCancellationRequested?"本轮已停止，未取得完整回执":"本轮未完成，请查看下方记录";
            Exception root=ex.GetBaseException();
            if(provider)Log("未取得完整清理确认。请在「检查残留」复核本轮文件。");
            if(!provider&&invitation!=null&&wait.Elapsed.TotalSeconds>=179&&!ct.IsCancellationRequested){
                outcome="邀请已过期，请重新创建";Log(outcome);
            }
            else if(ct.IsCancellationRequested)Log("已撤销本轮许可。未获确认的资源状态保留为未知。");
            else if(root is AuthenticationException)Log("身份或 TLS 验证失败。请核实邀请并重新发起。");
            else if(root is InvalidDataException)Log("输入格式、结果或回执没有通过核验。");
            else if(root is UnauthorizedAccessException)Log("本地授权或文件访问权限不足。");
            else if(root is InvalidOperationException)Log("计算后端没有完成。请确认设备是否支持，清理状态待核对。");
            else Log("未获得完整确认。请检查网络、设备和文件权限。错误类型 "+root.GetType().Name);
        }finally{
            Ui(delegate{
                if(success)progress.Set(Phase.Cleared);
                else{
                    progress.Interrupted();
                    if(progress.Saved)outcome=provider&&!demo?"发起端已保存，清理未确认":"成果已保存，清理未确认";
                }
                if(!success&&!progress.Saved&&sharing&&ct.IsCancellationRequested){
                    if(stopReason!=null)outcome=stopReason;
                    else if(!String.IsNullOrEmpty(limits.Reason))outcome="触发资源保护，已停止本轮";
                    else if(sessionTime.Elapsed.TotalSeconds>=lastDuration-.05)outcome="达到共享时限，已停止本轮";
                }
                summary.Text=outcome;summary.ForeColor=success?Look.Mint:Look.Amber;
                EndRound(success);Busy(false);
                if(quitting)Close();
            });
        }
    }
}
