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
    string invitation;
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
        Text="借算 2.4.0 预览版";Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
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
        FormClosed+=(s,e)=>{clock.Dispose();ReleaseIdentity();};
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
            if(index<4||returnPage!=1)ClearInvitation();
        }
        title.Text=titles[index];UpdateCaption(index);
        quick.Visible=index==0;helpExit.Visible=index==3;progress.Visible=index<2;
        adjustLink.Visible=index==1;policy.Visible=index==4;toolsBack.Visible=index>=4;
        toolsBack.Text=returnPage==1?"返回提供端":"返回";
        if(index==4&&run!=null&&!sharing)caption.Text="当前是借用端，调整仅用于之后在本机提供的计算。";
        page=index;if(index==2)Scan();
        scroll.AutoScrollPosition=Point.Empty;
        if(page==4||sharing)Adjust(false);
        RefreshReadouts();
    }
    void ClearInvitation(){code.Clear();code.ClearUndo();}
    void ResetConsent(){lend.Checked=false;clean.Checked=false;RefreshButtons();}
    void RefreshButtons(){
        bool blank=code.TextLength==0,auth=run==null&&lend.Checked&&clean.Checked;
        int count=blank?demoCount:0;
        paste.Text=blank?"粘贴":"清空";
        singleDemo.Visible=manyDemo.Visible=blank;
        singleDemo.Active=demoCount==1;manyDemo.Active=demoCount>1;
        singleDemo.AccessibleDescription=singleDemo.Active?"已选中":"未选中";
        manyDemo.AccessibleDescription=manyDemo.Active?"已选中":"未选中";
        singleDemo.Invalidate();manyDemo.Invalidate();
        inviteHint.Width=(blank?singleDemo.Left-D(6):backend.Right)-inviteHint.Left;
        if(blank){
            inviteHint.Text=backend.SelectedIndex==0?"内置样本，仅在本机计算":"显卡试跑可能影响前台应用";
            inviteHint.ForeColor=backend.SelectedIndex==0?Look.Grey:Look.Amber;
        }else{
            try{
                count=InviteCount(code.Text);
                inviteHint.Text=relay==null?"发起端  "+Session.Destination(code.Text)+"   ·   "+count+" 批   ·   请核对后授权":
                    "自建服务器   ·   "+count+" 批   ·   邀请指纹匹配，请核对后授权";
                inviteHint.ForeColor=Look.Blue;
            }catch{
                inviteHint.Text=relay!=null&&!IdentityReady()?"临时身份已过期，请重新打开自建服务器设置。":"邀请无效，请核对连接方式、指纹和批数。";inviteHint.ForeColor=Look.Red;
            }
        }
        lend.Text=count==0?"等待核对邀请和批数":"允许执行 "+count+" 批矩阵乘法与 ReLU，权重仅本轮缓存";
        clean.Text=count==0?"等待核对本轮清理范围":"允许移除本轮新建的最多 "+count+" 份密文，清零并释放资源";
        lend.Enabled=clean.Enabled=run==null&&count>0;
        if(!gpuAllowed&&backend.SelectedIndex!=0){
            auth=false;inviteHint.Text="已禁用 GPU，请选择 CPU。";inviteHint.ForeColor=Look.Amber;
        }
        local.Visible=blank;join.Visible=!blank;
        local.Enabled=auth&&blank;join.Enabled=auth&&!blank&&count>0;
        local.Text=run!=null&&isDemo?"试跑中…":demoCount==1?"本机试跑":"本机试跑 · "+demoCount+" 批";
        join.Text=run!=null&&sharing?"任务进行中…":"加入并计算";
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
                summary.Text=relay==null&&address.SelectedIndex==0?"仅限本机，请复制邀请到另一个借算窗口":"邀请已创建，请复制并私下发给机主";
            }
        });
    }
    void Busy(bool on){
        for(int n=0;n<nav.Length;n++)nav[n].Enabled=!on||n>=4||n==taskPage;
        instant.Visible=on&&sharing;instant.Enabled=on;
        if(!on)UpdateCaption(page);
        serverButton.Enabled=!on;
        foreach(Control c in new Control[]{host,select,restore,orderLink,address,code,backend,paste,quick,singleDemo,manyDemo})c.Enabled=!on;
        if(!on){
            clock.Stop();invitation=null;copy.Enabled=false;copy.Text="复制邀请";copy.Glyph="copy";
            host.Text="创建邀请";host.Glyph="send";demoCount=1;ResetConsent();ClearInvitation();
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
    string Confirmation(string endpoint,int count){
        return endpoint+"     ·     "+backend.Text+"     ·     "+count+" 批\n\n"+
            "只计算内置矩阵乘法与 ReLU，权重仅在本轮缓存。\n"+
            "完成或中止时，逐一移除本轮新建的最多 "+count+" 份密文，\n清零并释放受控资源。对方无权删除文件。\n\n"+
            "最长 "+duration+" 秒"+(count>1?"，多批传输上限 "+networkLimit+" KiB/s":"")+"。\n"+
            "确认认识这位发起人并允许本轮共享？";
    }
    async void Start(bool provider,bool demo){
        if(run!=null||page!=(provider?1:0))return;
        string invite=code.Text;
        string[] inputs=provider?null:inputFiles;
        int count=demo?demoCount:inputs==null?1:inputs.Length;
        int device=backend.SelectedIndex;
        var server=demo?null:relay;
        var identity=localIdentity;
        if(server!=null){
            if(!IdentityReady()){Log("本机身份已过期，请重新打开自建服务器设置并登记新指纹。");ResetConsent();return;}
            if(!provider){
                if(inputs==null)count=RelaySamples;
                if(count<2){Log("自建服务器需要 2 至 100 批。请多选文件或恢复内置样本。");return;}
            }
        }
        if(provider){
            if(device!=0&&!gpuAllowed)return;
            if(!lend.Checked||!clean.Checked||demo!=(invite.Length==0))return;
            if(!demo){
                string endpoint;
                try{
                    count=InviteCount(invite);
                    endpoint=server==null?"发起端  "+Session.Destination(invite):"自建服务器  "+server.Endpoint;
                }
                catch{ResetConsent();Log("邀请格式、地址或批数无效。");return;}
                if(MessageBox.Show(this,Confirmation(endpoint,count),"核对本轮授权",
                    MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes||
                    code.Text!=invite||backend.SelectedIndex!=device||!lend.Checked||!clean.Checked||relay!=server){
                    ResetConsent();return;
                }
            }
        }
        var consent=new Consent(lend.Checked,clean.Checked);
        var bind=server==null?IPAddress.Parse(address.Text.Split(' ')[0]):null;
        try{ArmRound(provider,demo,device,count);}
        catch{Log("无法启动资源保护，本轮未开始。");ResetConsent();return;}
        roundInputs=inputs;
        CancellationToken ct=run.Token;
        var round=receipt;
        var budget=limits;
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
            if(count>1)Log("已授权 "+count+" 批。权重仅在本轮缓存，结束或中止时逐一清理本轮密文。");
        }
        bool success=false;
        string outcome="本轮未完成，请查看下方记录";
        try{
            roundResults=await Task.Run(delegate{
                if(demo){
                    using(var both=CancellationTokenSource.CreateLinkedTokenSource(ct)){
                        var pair=new TaskCompletionSource<string>();
                        var owner=Task.Run(()=>HostInputs(IPAddress.Loopback,count,null,k=>{if(k!=null)pair.TrySetResult(k);},both.Token,report,round));
                        try{
                            if(Task.WaitAny(new Task[]{owner,pair.Task},20000)!=1){both.Cancel();owner.GetAwaiter().GetResult();throw new TimeoutException();}
                            Compute.Require(IPAddress.IsLoopback(Session.Destination(pair.Task.Result))&&Session.BatchCount(pair.Task.Result)==count);
                            Session.Provide(pair.Task.Result,consent,device,Log,both.Token,null,round,budget);
                            return owner.GetAwaiter().GetResult();
                        }finally{both.Cancel();try{owner.Wait();}catch{}}
                    }
                }
                if(server!=null){
                    if(!provider)return Session.HostRelay(server,identity,count,i=>inputs==null?TrialInput(i):Input(inputs[i]),
                        results,k=>OnInvite(k,ct),Log,ct,report,round);
                    Session.ProvideRelay(server,identity,invite,consent,device,Log,ct,report,round,budget);
                    return null;
                }
                if(!provider)return HostInputs(bind,count,inputs,k=>OnInvite(k,ct),ct,report,round);
                Session.Provide(invite,consent,device,Log,ct,report,round,budget);
                return null;
            });
            success=true;
            outcome=provider&&!demo?"本轮清理完成，已发送回执":"成果已保存，应用清理已确认";
        }catch(Exception ex){
            if(!provider||demo)roundResults=round.SavedPaths;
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
                if(count>1&&!success)outcome="确认保存 "+round.Committed+"/"+count+" 批 · "+outcome;
                summary.Text=outcome;summary.ForeColor=success?Look.Mint:Look.Amber;
                EndRound(success);Busy(false);
                if(quitting)Close();
            });
        }
    }
}
