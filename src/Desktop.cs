using System;
using System.Drawing;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.IO;
using System.Windows.Forms;

internal sealed partial class Desk:Form {
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h,int msg,IntPtr w,IntPtr l);
    const int Rail=194,Pad=30;
    readonly string[] titles={"借用算力","提供算力","检查残留","使用帮助","算力控制","资源监控","清理回执"};
    readonly string[] subtitles={
        "每个 .jst 文件独立计算一批。邀请仅限本轮使用。",
        "输入邀请加入任务，或留空试跑。每轮都需你亲自授权。",
        "只检查借算的暂存目录。逐项核验，未经你确认不会删除。",
        "一次只运行一个任务。请通过可信渠道核对双方身份。",
        "限额即时生效。缩短时限会扣除本轮已用时间。",
        "本机借算客户端与计算进程合计。约每秒采样，空缺表示没有有效读数。",
        "逐项核对当前或上一轮任务。回执仅保留在内存中，开始新任务后替换。"
    };
    KeyButton[] nav=new KeyButton[7];
    Card[] views=new Card[7];
    Canvas bar,rail,body;
    Panel scroll;
    Label title,caption,summary;
    KeyButton stop,quick,expand,helpExit;
    Canvas grip;
    ProgressCard progress;
    Card activity;
    Journal history;
    int lastPage,returnPage,taskPage;
    KeyButton resultsLink;
    bool ready;
    static int D(int n){return Look.D(n);}
    static void Place(Control c,int x,int y,int w,int h){c.SetBounds(D(x),D(y),D(w),D(h));}
    T Add<T>(Control parent,T c,int x,int y,int w,int h) where T:Control {
        Place(c,x,y,w,h);parent.Controls.Add(c);return c;
    }
    static T Stretch<T>(T c) where T:Control{
        c.Anchor=AnchorStyles.Top|AnchorStyles.Left|AnchorStyles.Right;return c;
    }
    static T RightEdge<T>(T c) where T:Control{
        c.Anchor=AnchorStyles.Top|AnchorStyles.Right;return c;
    }
    Label L(Control p,string s,int x,int y,int w,int h,int size=14,bool bold=false,Color? tint=null){
        return Add(p,new Label{Text=s,Font=Look.F(size,bold),ForeColor=tint??Look.Ink,TextAlign=ContentAlignment.MiddleLeft,
            UseMnemonic=false,AutoEllipsis=true,BackColor=p.BackColor},x,y,w,h);
    }
    KeyButton Btn(Control p,string s,string icon,int x,int y,int w,int h,Style style=Style.Border,int size=14){
        var b=new KeyButton{Text=s,Font=Look.F(size,style==Style.Main),Kind=style,Glyph=icon};
        return Add(p,b,x,y,w,h);
    }
    void Rule(Control p,int y,int w,int x=24){
        Stretch(Add(p,new Panel{BackColor=Look.Line,TabStop=false},x,y,w,1));
    }
    void CardTitle(Card p,string icon,string text){
        p.Draw=(g,r)=>Look.Icon(g,icon,D(24),D(24),D(21),Look.Blue);
        L(p,text,53,17,175,34,17,true);
    }
    void Logo(Graphics g,Rectangle r){
        Look.Mark(g,D(26),D(27),D(37));
        Look.Text(g,"借算",Look.F(24,true),Look.Ink,new Rectangle(D(75),D(21),D(96),D(48)));
        using(var line=new Pen(Look.Line)){
            g.DrawLine(line,r.Width-1,0,r.Width-1,r.Height);
            if(r.Height>=D(625))g.DrawLine(line,D(22),D(209),D(171),D(209));
            g.DrawLine(line,D(22),r.Height-D(66),D(171),r.Height-D(66));
        }
        if(r.Height>=D(625))Look.Text(g,"工作台",Look.F(13),Look.Grey,new Rectangle(D(29),D(80),D(140),D(27)));
        if(r.Height>=D(625))Look.Text(g,"本机管理",Look.F(13),Look.Grey,new Rectangle(D(29),D(223),D(140),D(27)));
        Look.Text(g,"v2.4.0   技术预览版",Look.F(13),Look.Grey,new Rectangle(D(29),r.Height-D(52),D(153),D(35)));
    }
    void BarPaint(Graphics g,Rectangle r){
        int end=r.Width-D(148),center=D(21);
        using(var p=new Pen(Look.C(0xd8e0ee)))g.DrawLine(p,end,center-D(8),end,center+D(8));
        string status=run==null?"未共享":run.IsCancellationRequested?"正在停止":taskPage==0?"借用中":isDemo?"本机试跑":"共享中";
        var fg=run==null?Look.Grey:run.IsCancellationRequested?Look.Amber:Look.Mint;
        int width=Look.Width(status,Look.F(13));
        Look.Text(g,status,Look.F(13),fg,new Rectangle(end-D(21)-width,0,width+D(3),D(42)));
        g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using(var b=new SolidBrush(run==null?Look.C(0x97a5bb):fg))g.FillEllipse(b,end-D(36)-width,center-D(4),D(8),D(8));
        if(bar.AccessibleName!="共享状态，"+status)bar.AccessibleName="共享状态，"+status;
    }
    void ToggleSize(){
        if(WindowState==FormWindowState.Maximized)WindowState=FormWindowState.Normal;
        else{
            var screen=Screen.FromControl(this);
            var rc=screen.WorkingArea;
            rc.Offset(-screen.Bounds.X,-screen.Bounds.Y);
            MaximizedBounds=rc;WindowState=FormWindowState.Maximized;
        }
    }
    void EnableDrag(Control region){
        region.MouseDoubleClick+=(s,e)=>{if(e.Button==MouseButtons.Left)ToggleSize();};
        region.MouseDown+=(s,e)=>{
            if(e.Button!=MouseButtons.Left||e.Clicks!=1)return;
            ReleaseCapture();SendMessage(Handle,0xA1,(IntPtr)2,IntPtr.Zero);
        };
    }
    void Shell(){
        grip=Add(this,new Canvas{BackColor=Look.Base,Cursor=Cursors.SizeNWSE},0,0,16,16);
        grip.Draw=(g,r)=>{
            using(var b=new SolidBrush(Look.C(0xb2bfd4)))
                for(int i=0;i<3;i++)for(int j=i;j<3;j++)g.FillEllipse(b,D(3+j*4),D(11-i*4),D(2),D(2));
        };
        grip.MouseDown+=(s,e)=>{
            if(e.Button!=MouseButtons.Left)return;
            ReleaseCapture();SendMessage(Handle,0xA1,(IntPtr)17,IntPtr.Zero);
        };
        rail=Add(this,new Canvas{BackColor=Look.White,Draw=Logo},0,0,Rail,732);
        EnableDrag(rail);
        string[] symbols={"borrow","chip","shield","help","settings","pulse","log"};int[] pos={109,155,396,611,258,304,350};
        for(int i=0;i<nav.Length;i++){
            int n=i;
            nav[i]=Btn(rail,titles[i],symbols[i],15,pos[i],164,46,Style.Nav,15);
            nav[i].Click+=(s,e)=>Switch(n);
        }
        resultsLink=Btn(rail,"本机成果","folder",15,442,164,46,Style.Nav,15);
        resultsLink.External=true;resultsLink.AccessibleDescription="打开本机成果文件夹";
        resultsLink.Click+=(s,e)=>OpenResults();
        int[] tabs={0,1,4,5,6,2,3};
        for(int i=0;i<tabs.Length;i++)nav[tabs[i]].TabIndex=i;
        resultsLink.TabIndex=6;nav[3].TabIndex=7;
        bar=Add(this,new Canvas{BackColor=Look.Base,Draw=BarPaint},Rail,0,910,43);EnableDrag(bar);
        var min=RightEdge(Btn(bar,"","min",772,0,46,40,Style.Chrome));
        expand=RightEdge(Btn(bar,"","max",818,0,46,40,Style.Chrome));
        var close=RightEdge(Btn(bar,"","close",864,0,46,40,Style.Chrome));
        min.AccessibleName="最小化";close.AccessibleName="关闭";
        min.Click+=(s,e)=>WindowState=FormWindowState.Minimized;
        expand.Click+=(s,e)=>ToggleSize();close.Click+=(s,e)=>Close();
        min.TabStop=expand.TabStop=close.TabStop=false;
        stop=RightEdge(Btn(bar,"停止本轮","stop",505,4,126,34,Style.Danger));
        stop.Visible=false;stop.Click+=(s,e)=>Cancel();
        scroll=Add(this,new Panel{AutoScroll=true,BackColor=Look.Base},Rail,43,910,689);
        body=Add(scroll,new Canvas{BackColor=Look.Base},0,0,910,689);
        title=L(body,"",Pad,4,300,42,27,true);
        caption=Stretch(L(body,"",Pad+1,49,672,26,14,false,Look.Grey));
        serverButton=RightEdge(Btn(body,"自建服务器","globe",576,23,162,39,Style.Border,14));
        serverButton.Click+=(s,e)=>EditServer();
        quick=RightEdge(Btn(body,"本机试跑","play",758,23,122,39,Style.Border,14));
        quick.AccessibleDescription="转到提供算力页，授权后在本机试跑";
        quick.Click+=(s,e)=>{Switch(1);backend.SelectedIndex=0;ChooseDemo(1);lend.Focus();};
        helpExit=RightEdge(Btn(body,"返回","back",772,23,108,39));
        helpExit.Click+=(s,e)=>Switch(lastPage);
        for(int i=0;i<views.Length;i++)views[i]=Add(body,new Card(),Pad,92,510,380);
        progress=Add(body,new ProgressCard(),560,92,320,380);
        progress.Set(Phase.Ready);
        activity=Add(body,new Card(),Pad,492,850,167);
        CardTitle(activity,"log","运行记录");
        Add(activity,new Panel{BackColor=Look.Line},137,26,1,17);
        summary=Stretch(L(activity,"就绪",151,18,660,32,14,false,Look.Grey));
        Rule(activity,61,802);
        history=Add(activity,new Journal{Font=Look.F(14)},24,70,802,87);
        history.Anchor=AnchorStyles.Top|AnchorStyles.Bottom|AnchorStyles.Left|AnchorStyles.Right;
    }
    void OpenResults(){
        try{Directory.CreateDirectory(results);Process.Start("explorer.exe","\""+results+"\"");}
        catch{Log("未能打开结果目录，请检查本机访问权限。");}
    }
    void Arrange(){
        if(!ready||WindowState==FormWindowState.Minimized)return;
        int w=ClientSize.Width-D(Rail),h=ClientSize.Height-D(43);
        grip.Location=new Point(ClientSize.Width-grip.Width,ClientSize.Height-grip.Height);
        grip.Visible=WindowState==FormWindowState.Normal;
        rail.Height=ClientSize.Height;
        bool small=rail.Height<D(625);
        int[] order={0,1,4,5,6,2};
        int row=Math.Min(D(44),(rail.Height-D(148))/8);
        for(int i=0;i<order.Length;i++){
            var b=nav[order[i]];
            b.Top=small?D(75)+i*row:D((i<2?109:166)+i*46);
            b.Height=small?row:D(44);
        }
        resultsLink.Top=small?D(75)+6*row:D(442);
        nav[3].Top=small?D(75)+7*row:rail.Height-D(125);
        nav[3].Height=resultsLink.Height=small?row:D(44);
        bar.Width=w;scroll.SetBounds(D(Rail),D(43),w,h);
        expand.Glyph=WindowState==FormWindowState.Maximized?"restore":"max";
        expand.AccessibleName=WindowState==FormWindowState.Maximized?"还原":"最大化";expand.Invalidate();
        int minW=D(812),minH=D(646);
        int useH=h-(w<minW?SystemInformation.HorizontalScrollBarHeight:0);
        int useW=w-(useH<minH?SystemInformation.VerticalScrollBarWidth:0);
        int width=Math.Max(minW,Math.Min(useW,D(1120)));
        body.Size=new Size(width,Math.Max(minH,h-(useW<minW?SystemInformation.HorizontalScrollBarHeight:0)));
        if(useW>=minW)body.Left=Math.Max(0,(useW-width)/2);
        int right=Math.Max(D(286),Math.Min(D(370),(int)Math.Round(width*.35165)));
        int left=width-D(2*Pad+20)-right;
        for(int i=0;i<views.Length;i++)views[i].Width=i<2||i==4?left:width-2*D(Pad);
        progress.Left=policy.Left=width-D(Pad)-right;progress.Width=policy.Width=right;
        activity.Width=width-2*D(Pad);activity.Height=body.Height-D(516);
        rail.Invalidate();bar.Invalidate();
    }
    protected override bool ProcessCmdKey(ref Message msg,Keys key){
        if(key==Keys.Escape&&run!=null){Cancel();return true;}
        if(key==Keys.F1&&run==null){Switch(3);return true;}
        if(key==Keys.Escape&&page>=4){Switch(returnPage);return true;}
        if(key==Keys.Escape&&page==3){Switch(lastPage);return true;}
        if(key==(Keys.Control|Keys.Tab)){
            if(run==null)Switch((page+1)%7);
            else Switch(page<4?4:page==6?taskPage:page+1);
            return true;
        }
        return base.ProcessCmdKey(ref msg,key);
    }
    protected override void WndProc(ref Message m){
        base.WndProc(ref m);
        if(m.Msg==0x84&&WindowState==FormWindowState.Normal&&m.Result==(IntPtr)1){
            var p=PointToClient(Cursor.Position);
            int x=p.X<D(5)?-1:p.X>=Width-D(5)?1:0,y=p.Y<D(5)?-1:p.Y>=Height-D(5)?1:0;
            if(x!=0||y!=0)m.Result=(IntPtr)(y<0?13+x:y>0?16+x:x<0?10:11);
        }
    }
}
