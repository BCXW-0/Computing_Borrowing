using System;
using System.Drawing;
using System.Windows.Forms;

// Adjustable by mouse, arrow keys and Home / End. Never sends a setting over the network.
internal sealed class CpuSlider:Canvas {
    int percent=10;
    public event Action Changed;
    public int Percent{
        get{return percent;}
        set{
            int n=Math.Max(1,Math.Min(50,value));
            if(percent==n)return;
            percent=n;AccessibleDescription=n+"%";Invalidate();if(Changed!=null)Changed();
        }
    }
    public CpuSlider(){
        BackColor=Look.White;Cursor=Cursors.Hand;TabStop=true;
        SetStyle(ControlStyles.Selectable,true);
        AccessibleRole=AccessibleRole.Slider;AccessibleName="计算进程 CPU 上限，方向键调整";AccessibleDescription="10%";
    }
    void PointAt(int x){Percent=1+(int)Math.Round((x-Look.D(12))*49.0/Math.Max(1,Width-Look.D(24)));}
    protected override void OnMouseDown(MouseEventArgs e){
        base.OnMouseDown(e);if(e.Button==MouseButtons.Left){Focus();Capture=true;PointAt(e.X);}
    }
    protected override void OnMouseMove(MouseEventArgs e){if(Capture&&e.Button==MouseButtons.Left)PointAt(e.X);}
    protected override void OnMouseUp(MouseEventArgs e){Capture=false;base.OnMouseUp(e);}
    protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
    protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);Invalidate();}
    protected override bool ProcessCmdKey(ref Message m,Keys k){
        if(k==Keys.Left||k==Keys.Down)Percent--;
        else if(k==Keys.Right||k==Keys.Up)Percent++;
        else if(k==Keys.Home)Percent=1;
        else if(k==Keys.End)Percent=50;
        else return base.ProcessCmdKey(ref m,k);
        return true;
    }
    protected override void OnPaint(PaintEventArgs e){
        var g=e.Graphics;
        int gap=Look.D(12),w=Width-gap*2,x=(int)Math.Round(w*(Percent-1)/49.0);
        int y=Look.D(15),half=Look.D(3),r=Look.D(9);
        Look.Box(g,new Rectangle(gap,y-half,w,half*2),Look.Line,4);
        if(x>1)Look.Box(g,new Rectangle(gap,y-half,x,2*half),Look.Blue,4);
        using(var b=new SolidBrush(Look.Blue))g.FillEllipse(b,x+gap-r,y-r,r*2,r*2);
        using(var b=new SolidBrush(Look.White))g.FillEllipse(b,x+gap-r/2,y-r/2,r,r);
        var rc=new Rectangle(0,Look.D(26),Width,Look.D(22));
        Look.Text(g,"1%",Look.F(12),Look.Grey,rc);
        Look.Text(g,"50%",Look.F(12),Look.Grey,rc,false,true);
        if(Focused&&ShowFocusCues)ControlPaint.DrawFocusRectangle(g,ClientRectangle);
    }
}

internal sealed partial class Desk {
    CpuSlider cpu;
    NumericUpDown network;
    int networkLimit=512;
    Choice ramChooser,gpuChooser,timeChooser,vramChooser;
    ConsentCheck autoYield;
    KeyButton giveWay,instant,toolsBack,adjustLink,detailsLink;
    Label cpuText,reasonText,policyText,remainingTime,gpuText,rateRange;
    Card policy;
    readonly int[] memoryValues={256,512,1024,2048,4096},periods={10,20,30,60,120,240},
        gaps={120,40,8,0},videoValues={128,256,512,1024,2048};
    Choice Pick(Card p,string name,string[] options,int selected,int x,int y,int w){
        var label=L(p,name,x,y,w,24,14,true);
        var pick=Add(p,new Choice{Font=Look.F(14),AccessibleName=name},x,y+30,w,43);
        if(x>25){RightEdge(label);RightEdge(pick);}else Stretch(pick);
        pick.Items.AddRange(options);pick.SelectedIndex=selected;
        pick.SelectedIndexChanged+=(s,e)=>SettingsChanged();
        return pick;
    }
    void ControlPage(){
        var p=views[4];
        CardTitle(p,"settings","算力与网络限额");
        L(p,"CPU 上限",24,62,80,24,14,true);
        cpuText=Stretch(L(p,"10%",104,58,144,32,18,true,Look.Blue));cpuText.TextAlign=ContentAlignment.MiddleRight;
        cpu=Stretch(Add(p,new CpuSlider(),24,89,224,50));cpu.Changed+=SettingsChanged;
        RightEdge(L(p,"多批网络限速",264,62,100,24,14,true));
        rateRange=RightEdge(L(p,"64 – 4096",365,62,121,24,13,false,Look.Grey));
        rateRange.TextAlign=ContentAlignment.MiddleRight;
        var rateBox=RightEdge(Add(p,new Card{Radius=9,Stroke=Look.C(0xd6dfed)},264,92,222,43));
        network=Add(rateBox,new NumericUpDown{Minimum=64,Maximum=4096,Increment=64,Value=networkLimit,
            Font=Look.F(16,true),BorderStyle=BorderStyle.None,ForeColor=Look.Blue,
            AccessibleName="多批网络限速，64 至 4096 KiB/s"},14,10,134,24);
        L(rateBox,"KiB/s",163,8,53,27,14,false,Look.Body);
        network.ValueChanged+=(s,e)=>{networkLimit=(int)network.Value;SettingsChanged();};
        network.Enter+=(s,e)=>network.Select(0,network.Text.Length);
        network.GotFocus+=(s,e)=>rateBox.Invalidate();
        network.LostFocus+=(s,e)=>rateBox.Invalidate();
        ramChooser=Pick(p,"提交内存上限",new[]{"256 MiB","512 MiB","1 GiB","2 GiB","4 GiB"},2,24,148,224);
        timeChooser=Pick(p,"本轮最长时间",new[]{"10 秒","20 秒","30 秒","1 分钟","2 分钟","4 分钟"},3,264,148,222);
        gpuChooser=Pick(p,"GPU 计算间隔",new[]{"轻量   ·   120 ms","均衡   ·   40 ms","紧凑   ·   8 ms","禁用 GPU"},1,24,239,224);
        vramChooser=Pick(p,"专用显存警戒线",new[]{"128 MiB","256 MiB","512 MiB","1 GiB","2 GiB"},2,264,239,222);
        gpuText=Stretch(L(p,"",24,319,462,52,13,false,Look.Grey));
        policy=Add(body,new Card(),560,92,320,380);
        CardTitle(policy,"shield","前台优先");
        autoYield=Stretch(Add(policy,new ConsentCheck{Font=Look.F(15,true),Text="自动让行",Checked=true},23,60,272,35));
        autoYield.CheckedChanged+=(s,e)=>SettingsChanged();
        Stretch(L(policy,"切到其他应用、系统繁忙或用电池时，CPU 至多 3%，GPU 间隔至少 120 ms，多批收发合计限至 64 KiB/s。",24,96,272,64,13,false,Look.Grey));
        Rule(policy,169,272);
        reasonText=Stretch(L(policy,"",24,176,272,29,14,true,Look.Blue));
        policyText=Stretch(L(policy,"",24,205,272,27,14,false,Look.Body));
        remainingTime=Stretch(L(policy,"",24,232,272,27,13,false,Look.Grey));
        giveWay=Stretch(Btn(policy,"一键让行","pulse",24,272,272,43,Style.Main,15));
        Stretch(L(policy,"一键让行时，CPU 至多 1%，GPU 间隔 200 ms，多批收发限至 64 KiB/s。",24,320,272,48,13,false,Look.Grey));
        giveWay.Click+=(s,e)=>ToggleYield();
        instant=RightEdge(Btn(bar,"一键让行","pulse",366,4,128,34,Style.Main));
        instant.Visible=false;instant.Click+=(s,e)=>ToggleYield();
        adjustLink=RightEdge(Btn(body,"算力控制","settings",750,23,130,39));
        adjustLink.Click+=(s,e)=>Switch(4);
        toolsBack=RightEdge(Btn(body,"返回任务","back",750,23,130,39));toolsBack.Click+=(s,e)=>Switch(returnPage);
        detailsLink=RightEdge(Btn(activity,"回执详情","shield",710,14,116,35,Style.Link,13));
        detailsLink.Click+=(s,e)=>Switch(6);detailsLink.Enabled=false;
        summary.Width-=D(128);
        SettingsChanged();
    }
    void ToggleYield(){
        forced=!forced;
        SettingsChanged();
        if(sharing)Log(forced?"已切换到让行模式。":"已恢复此前设置，仍遵守自动让行策略。");
    }
    void RefreshNetworkLimit(){
        bool active=sharing&&roundCount>1;
        int current=active?receipt.Flow.RateKiB:networkLimit;
        rateRange.Text=active?"生效 "+current+" KiB/s":"64 – 4096";
        rateRange.ForeColor=active&&current<networkLimit?Look.Amber:Look.Grey;
        networkHint.Text=(active?"本轮限速 ":"多批上限 ")+current+" KiB/s";
    }
    void SettingsChanged(){
        if(cpu==null||autoYield==null)return;
        cpuText.Text=cpu.Percent+"%";
        gpuText.Text=gpuChooser.SelectedIndex==3?"已禁用 GPU。正在使用显卡的共享会停止。":
            "仅调节批次间隔。采样发现显存超线才会停止，可能漏过短时峰值。";
        instant.Text=giveWay.Text=forced?"恢复设置":"一键让行";
        if(run==null&&gpuChooser.SelectedIndex==3&&backend.SelectedIndex!=0)backend.SelectedIndex=0;
        RefreshButtons();
        Adjust(true);
    }
}
