using System;
using System.Net;
using System.Linq;
using System.Net.NetworkInformation;
using System.IO;
using System.Windows.Forms;
using System.Drawing;

internal sealed partial class Desk {
    Choice address,backend;
    TextBox code;
    ConsentCheck lend,clean;
    KeyButton host,join,local,copy,select,scan,recover,more,paste,restore,orderLink,singleDemo,manyDemo;
    Label inputName,inputSize,remaining,scope,consentHint,inviteHint,empty,networkHint;
    ListBox files;
    void HostPage(){
        var p=views[0];CardTitle(p,"settings","任务设置");
        var ttl=RightEdge(L(p,"邀请有效期  3 分钟",300,18,185,32,13,false,Look.Grey));
        ttl.TextAlign=ContentAlignment.MiddleRight;
        L(p,"连接地址",24,65,138,26,14,true);
        address=Stretch(Add(p,new Choice{Font=Look.F(15),Glyph="globe",AccessibleName="连接地址"},24,99,462,46));
        address.Items.Add("127.0.0.1    仅本机");
        try{
            foreach(var x in NetworkInterface.GetAllNetworkInterfaces().Where(z=>z.OperationalStatus==OperationalStatus.Up)
                .SelectMany(z=>z.GetIPProperties().UnicastAddresses).Select(z=>z.Address)
                .Where(a=>Session.IsPrivate(a)&&!IPAddress.IsLoopback(a)).Distinct())
                address.Items.Add(x+"    局域网");
        }catch{}
        scope=Stretch(L(p,"",24,149,462,24,13,false,Look.Grey));
        serverAddress=Stretch(L(p,"",24,99,462,46,15,true,Look.Blue));
        serverAddress.BackColor=Look.Soft;
        address.SelectedIndexChanged+=(s,e)=>UpdateConnection();

        address.SelectedIndex=0;
        L(p,"输入数据",24,181,99,30,14,true);
        orderLink=RightEdge(Btn(p,"查看顺序","log",269,181,100,30,Style.Link,13));
        restore=RightEdge(Btn(p,"恢复内置样本","back",369,181,117,30,Style.Link,13));
        orderLink.Click+=(s,e)=>ShowBatchList(inputFiles,null);
        restore.Click+=(s,e)=>SetInputs(null);
        var row=Stretch(Add(p,new Card{Radius=9,BackColor=Look.Soft,Stroke=Look.Line},24,217,462,71));
        row.Draw=(g,r)=>{
            Look.Box(g,new Rectangle(D(14),D(15),D(40),D(40)),Look.C(0xe5edff),9);
            Look.Icon(g,"data",D(23),D(24),D(22),Look.Blue);
        };
        inputName=Stretch(L(row,"",67,10,264,25,14,true));
        inputSize=Stretch(L(row,"",67,35,264,24,13,false,Look.Grey));
        select=RightEdge(Btn(row,"选择文件","folder",340,17,108,37,Style.Border,13));
        select.Click+=(s,e)=>{
            using(var dlg=new OpenFileDialog{Title="选择 1 至 100 个张量 · 按文件名升序计算",
                Filter="借算张量 (*.jst)|*.jst",Multiselect=true,RestoreDirectory=true}){
                if(dlg.ShowDialog(this)==DialogResult.OK)SetInputs(dlg.FileNames);
            }
        };
        SetInputs(null);
        host=Stretch(Btn(p,"创建邀请","send",24,310,291,46,Style.Main,15));host.Click+=(s,e)=>Start(false,false);
        copy=RightEdge(Btn(p,"复制邀请","copy",327,310,159,46));copy.Enabled=false;
        copy.Click+=(s,e)=>{
            if(String.IsNullOrEmpty(invitation))return;
            try{
                var obj=new DataObject();obj.SetText(invitation,TextDataFormat.UnicodeText);
                obj.SetData("ExcludeClipboardContentFromMonitorProcessing",new MemoryStream(new byte[4]));
                obj.SetData("CanIncludeInClipboardHistory",new MemoryStream(new byte[4]));
                obj.SetData("CanUploadToCloudClipboard",new MemoryStream(new byte[4]));
                Clipboard.SetDataObject(obj,true);
                copy.Text="已复制";copy.Glyph="check";
                Log(relay==null&&address.SelectedIndex==0?"邀请已复制。请在这台电脑上另开借算，选择「提供算力」并粘贴。":"已复制一次性邀请，请私下发给机主。");
            }catch{Log("剪贴板正被占用，请重试。");}
        };
    }
    void ProviderPage(){
        var p=views[1];CardTitle(p,"chip","共享设置");
        networkHint=RightEdge(L(p,"",296,18,190,32,13,false,Look.Grey));
        networkHint.TextAlign=ContentAlignment.MiddleRight;
        L(p,"一次性邀请",24,60,145,24,14,true);
        RightEdge(L(p,"计算设备",273,60,188,24,14,true));
        var box=Stretch(Add(p,new Card{Radius=9,Stroke=Look.C(0xd6dfed)},24,91,235,44));
        code=Stretch(Add(box,new InvitationField{Font=Look.F(15),MaxLength=128,UseSystemPasswordChar=true,
            BorderStyle=BorderStyle.None,AccessibleName="一次性邀请，本机试跑时留空"},12,11,163,22));
        code.GotFocus+=(s,e)=>{box.Invalidate();code.Invalidate();};
        code.LostFocus+=(s,e)=>{box.Invalidate();code.Invalidate();};
        paste=RightEdge(Btn(box,"粘贴",null,179,5,50,34,Style.Link,13));
        paste.Click+=(s,e)=>{
            if(code.TextLength>0){ClearInvitation();return;}
            try{
                ResetConsent();
                var text=Clipboard.GetText(TextDataFormat.UnicodeText).Trim();
                try{InviteCount(text);}catch{
                    inviteHint.Text="请核对邀请和连接方式。";inviteHint.ForeColor=Look.Red;
                    Log("邀请无效或服务器不匹配，请核对连接方式和临时身份。");return;
                }
                code.Text=text;
            }catch{Log("无法读取剪贴板，请手动粘贴邀请。");}
        };
        backend=RightEdge(Add(p,new Choice{Glyph="chip",AccessibleName="计算设备",Font=Look.F(14)},273,91,213,44));
        backend.Items.AddRange(new[]{"CPU","AMD / Intel · D3D11","NVIDIA · D3D11","NVIDIA · CUDA 试验"});backend.SelectedIndex=0;
        inviteHint=Stretch(L(p,"",24,143,462,33,13,false,Look.Grey));
        singleDemo=RightEdge(Btn(p,"单批 · 1 批",null,264,143,108,33,Style.Nav,14));
        manyDemo=RightEdge(Btn(p,"多批 · "+TrialBatches+" 批",null,378,143,108,33,Style.Nav,14));
        singleDemo.Click+=(s,e)=>ChooseDemo(1);
        manyDemo.Click+=(s,e)=>ChooseDemo(TrialBatches);
        Rule(p,184,462);
        lend=Stretch(Add(p,new ConsentCheck{Font=Look.F(14)},23,191,464,36));
        clean=Stretch(Add(p,new ConsentCheck{Font=Look.F(14)},23,229,464,36));
        consentHint=Stretch(L(p,"完成或中止均会清理。对方没有文件删除权限。",24,269,462,24,13,false,Look.Grey));
        join=Stretch(Btn(p,"加入并计算","play",24,310,462,46,Style.Main,15));
        local=Stretch(Btn(p,"本机试跑","play",24,310,462,46,Style.Main,15));
        lend.CheckedChanged+=(s,e)=>RefreshButtons();clean.CheckedChanged+=(s,e)=>RefreshButtons();
        backend.SelectedIndexChanged+=(s,e)=>ResetConsent();
        code.TextChanged+=(s,e)=>ResetConsent();
        join.Click+=(s,e)=>Start(true,false);local.Click+=(s,e)=>Start(true,true);
    }
    void RecoveryPage(){
        var p=views[2];p.Width=D(850);CardTitle(p,"shield","暂存文件复核");
        scan=RightEdge(Btn(p,"重新检查","search",696,17,129,37));
        scan.Click+=(s,e)=>Scan();
        L(p,"仅扫描 JieSuan.Stage.v21 的第一层。身份不明、已替换或占用中的文件都会保留。",24,59,737,29,14,false,Look.Grey);
        var surface=Stretch(Add(p,new Card{Radius=10,BackColor=Look.Soft},24,101,802,184));
        files=Stretch(Add(surface,new ListBox{BorderStyle=BorderStyle.None,BackColor=Look.Soft,ForeColor=Look.Body,
            IntegralHeight=false,Font=Look.F(15,false,true),AccessibleName="已核验的暂存文件"},16,12,770,157));
        empty=Stretch(L(surface,"",16,14,770,154,15,false,Look.Grey));empty.TextAlign=ContentAlignment.MiddleCenter;
        remaining=Stretch(L(p,"尚未检查",24,300,479,54,13,false,Look.Grey));
        more=RightEdge(Btn(p,"下一页",null,531,307,105,44));more.Enabled=false;more.Click+=(s,e)=>Scan(true);
        recover=RightEdge(Btn(p,"复核所选文件","shield",648,307,178,44,Style.Main));recover.Enabled=false;
        files.SelectedIndexChanged+=(s,e)=>recover.Enabled=run==null&&files.SelectedIndex>=0;
        recover.Click+=(s,e)=>Recover();
    }
    void HelpPage(){
        var p=views[3];p.Width=D(850);CardTitle(p,"help","快速上手");
        string[] labels={"本机试跑","借用算力","提供算力","核对与清理"};
        string[] hints={
            "在「提供算力」留空邀请，选 CPU 和单批或多批，分别勾选两项授权，再点「本机试跑」。",
            "直连支持 1 至 100 批。自建服务器支持 2 至 100 批，须先在两端设置同一服务器。",
            "核对地址和批数后授权。「算力控制」可随时调整限速，顶部可一键让行或停止。",
            "「清理回执」显示保存进度与清理证据。成果在发起端的「本机成果」，存疑时请检查残留。"
        };
        for(int i=0;i<labels.Length;i++){
            L(p,labels[i],24,62+53*i,95,42,14,true,Look.Blue);
            Stretch(L(p,hints[i],129,62+53*i,696,42,14,false,Look.Body));
        }
        Rule(p,280,802);
        Stretch(L(p,"程序仅核验受控资源。系统分页、休眠和驱动可能产生额外副本，请先用内置样本。",24,293,800,28,14,false,Look.Grey));
        Stretch(L(p,"F1  使用帮助        Ctrl + Tab  切换页面        Esc  停止本轮或返回",24,328,800,28,13,false,Look.Grey));
    }
}
