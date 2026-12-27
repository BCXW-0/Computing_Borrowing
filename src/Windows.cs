using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Authentication;
using System.Windows.Forms;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;

internal static class Program {
    [STAThread] public static int Main(string[] args){
        if(args.Length==1&&args[0]=="--compute")return Compute.Child();
        if(args.Length!=0)return 2;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new Desk());
        return 0;
    }
}
internal sealed class Desk:Form {
    readonly Color Ink=Color.FromArgb(21,47,62),Teal=Color.FromArgb(0,103,97),Grey=Color.FromArgb(76,99,112),
        Pale=Color.FromArgb(239,245,246),Line=Color.FromArgb(209,224,225);
    Button[] nav=new Button[3];
    Panel[] views=new Panel[3];
    ComboBox address,backend;
    TextBox code,history;
    CheckBox lend,clean;
    Button host,join,local,copy,stop,select,scan,recover;
    Label badge,inputName,summary,remaining;
    ListBox files;
    string invitation,inputPath;
    int page,offset;
    Button more;
    bool quitting;
    CancellationTokenSource run;
    #if LAB
    readonly string results=Path.Combine(Tests.dir,"ui-results");
#else
    readonly string results=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"JieSuan.Results");
#endif
    static Font F(float size,bool bold=false){return new Font("Microsoft YaHei UI",size,bold?FontStyle.Bold:FontStyle.Regular);}
    T Add<T>(Control parent,T c,int x,int y,int w,int h) where T:Control{
        c.SetBounds(x,y,w,h);parent.Controls.Add(c);return c;
    }
    Label L(Control p,string s,int x,int y,int w,int h,float font=10,bool bold=false,Color? tint=null){
        return Add(p,new Label{Text=s,Font=F(font,bold),ForeColor=tint??Ink,TextAlign=ContentAlignment.MiddleLeft,UseMnemonic=false},x,y,w,h);
    }
    Button Btn(Control p,string s,int x,int y,int w,int h,bool primary=false){
        var b=Add(p,new Button{Text=s,Font=F(10,true),Cursor=Cursors.Hand,FlatStyle=FlatStyle.Flat,
            BackColor=primary?Teal:Color.White,ForeColor=primary?Color.White:Ink,UseVisualStyleBackColor=false},x,y,w,h);
        b.FlatAppearance.BorderSize=primary?0:1;b.FlatAppearance.BorderColor=Line;return b;
    }
    ComboBox Combo(Control p,int x,int y,int w){
        return Add(p,new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Font=F(10)},x,y,w,32);
    }
    public Desk(){
        Text="借算   /   Windows 技术预览 2.1";
        Font=F(10);AutoScaleMode=AutoScaleMode.Dpi;AutoScaleDimensions=new SizeF(96,96);
        ClientSize=new Size(852,664);StartPosition=FormStartPosition.CenterScreen;BackColor=Pale;
        FormBorderStyle=FormBorderStyle.FixedSingle;MaximizeBox=false;
        var head=Add(this,new Panel{BackColor=Ink},0,0,852,78);
        L(head,"借算",27,14,88,47,21,true,Color.White);
        L(head,"WINDOWS     /     2.1  试用版",119,23,262,32,10,true,Color.FromArgb(155,220,210));
        badge=L(head,"当前未共享",531,21,287,35,11,true,Color.White);badge.TextAlign=ContentAlignment.MiddleRight;
        string[] sections={"借用算力","提供算力","检查残留"};
        for(int i=0;i<3;i++){
            int j=i;nav[i]=Btn(this,sections[i],24+132*i,95,128,38);nav[i].Click+=(s,e)=>Switch(j);
            views[i]=Add(this,new Panel{BackColor=Color.White},24,143,804,283);
        }
        var outBtn=Btn(this,"打开本机结果",673,95,155,38);
        outBtn.Click+=(s,e)=>{try{Directory.CreateDirectory(results);Process.Start("explorer.exe","\""+results+"\"");}catch{Log("未能打开结果目录。");}};
        HostPage();ProviderPage();RecoveryPage();
        var eventBox=Add(this,new Panel{BackColor=Color.White},24,440,804,196);
        summary=L(eventBox,"准备就绪",21,9,612,34,11,true);
        stop=Btn(eventBox,"停止本轮",665,10,118,34);stop.Enabled=false;stop.ForeColor=Color.FromArgb(167,66,44);
        stop.Click+=(s,e)=>Cancel();
        history=Add(eventBox,new TextBox{ReadOnly=true,Multiline=true,BorderStyle=BorderStyle.None,ScrollBars=ScrollBars.Vertical,
            BackColor=Color.White,ForeColor=Grey,Font=F(10)},22,56,758,128);
        Switch(0);Log("可以先在「提供算力」页勾选两项授权，做一次本机试跑。");
        Log("只运行内置的矩阵计算。每次只接一个任务，结束后需重新授权。");
        RefreshButtons();
        Shown+=(s,e)=>{
            try{
                if(Directory.Exists(StageRoot.Location))using(var r=new StageRoot()){
                    if(r.List().Length>0){Log("有待检查的暂存项。请复核，不会自动删除。");Switch(2);}
                }
            }catch{Log("无法检查暂存位置。请核对本机存储权限。");}
        };
        FormClosing+=(s,e)=>{if(run!=null){e.Cancel=true;quitting=true;Cancel();}};
    }
    void HostPage(){
        var p=views[0];
        L(p,"发起一次计算",22,10,400,39,15,true);
        L(p,"输入只发给持有本次邀请的提供端。请用可信渠道传递邀请，并保持窗口打开。",23,50,765,29,10,false,Grey);
        L(p,"监听地址",24,86,203,26,9,true,Grey);
        address=Combo(p,24,116,291);address.Items.Add("127.0.0.1  （仅本机）");
        try{foreach(var x in NetworkInterface.GetAllNetworkInterfaces().Where(z=>z.OperationalStatus==OperationalStatus.Up)
            .SelectMany(z=>z.GetIPProperties().UnicastAddresses).Select(z=>z.Address).Where(a=>Session.IsPrivate(a)&&!IPAddress.IsLoopback(a)).Distinct())
                address.Items.Add(x.ToString());}catch{}
        address.SelectedIndex=0;
        L(p,"输入数据",353,86,203,26,9,true,Grey);
        select=Btn(p,"选择 .jst",353,114,122,33);
        inputName=L(p,"内置样本   /   18 KiB",489,110,281,40);
        select.Click+=(s,e)=>{
            if(inputPath!=null){inputPath=null;select.Text="选择 .jst";inputName.Text="内置样本   /   18 KiB";return;}
            using(var dlg=new OpenFileDialog{Filter="借算张量 (*.jst)|*.jst",Multiselect=false,RestoreDirectory=true}){
                if(dlg.ShowDialog(this)!=DialogResult.OK)return;
                inputPath=dlg.FileName;inputName.Text="已选本地张量   /   提交前校验";select.Text="恢复样本";
            }
        };
        L(p,"两台电脑联调时，选择本机能被对方访问的局域网地址。程序不会替你修改防火墙。",24,156,760,36,9,false,Grey);
        host=Btn(p,"发出一次邀请",24,205,195,49,true);host.Click+=(s,e)=>Start(false,false);
        copy=Btn(p,"复制邀请",234,205,143,49);copy.Enabled=false;
        copy.Click+=(s,e)=>{
            if(String.IsNullOrEmpty(invitation))return;
            try{
                var obj=new DataObject();obj.SetText(invitation,TextDataFormat.UnicodeText);
                obj.SetData("ExcludeClipboardContentFromMonitorProcessing",new MemoryStream(new byte[4]));
                obj.SetData("CanIncludeInClipboardHistory",new MemoryStream(new byte[4]));
                obj.SetData("CanUploadToCloudClipboard",new MemoryStream(new byte[4]));
                Clipboard.SetDataObject(obj,true);
                Log("已复制一次性邀请。请只发给约定的机主，不要公开分享。");
            }catch{Log("剪贴板正被占用，请重试。");}
        };
        L(p,"每份成果单独保存，不覆盖旧实验。",402,199,375,55,10,false,Teal);
    }
    void ProviderPage(){
        var p=views[1];L(p,"只授权这一次",22,10,350,38,15,true);
        L(p,"在左边粘贴可信发起人的邀请，右边选择计算设备。本机试跑时请留空。",24,50,741,28,10,false,Grey);
        code=Add(p,new TextBox{MaxLength=102,UseSystemPasswordChar=true,Font=F(11)},24,83,382,33);
        backend=Combo(p,430,83,347);backend.Items.AddRange(Session.Backends);backend.SelectedIndex=0;
        lend=Add(p,new CheckBox{Text="允许本轮使用所选设备计算 128 × 32 和 32 × 16 的矩阵乘法及 ReLU。"},24,117,768,34);
        clean=Add(p,new CheckBox{Text="允许借算在完成或中止时，只移除本轮新建的密文文件，清零并释放本轮受管资源。"},24,150,770,34);
        lend.CheckedChanged+=(s,e)=>RefreshButtons();clean.CheckedChanged+=(s,e)=>RefreshButtons();
        backend.SelectedIndexChanged+=(s,e)=>{lend.Checked=false;clean.Checked=false;};
        code.TextChanged+=(s,e)=>{lend.Checked=false;clean.Checked=false;RefreshButtons();};
        join=Btn(p,"加入并计算",24,199,185,47,true);local=Btn(p,"本机试跑",222,199,146,47);
        join.Click+=(s,e)=>Start(true,false);local.Click+=(s,e)=>Start(true,true);
        L(p,"不授予对方删除权限。只处理借算自己新建的文件。\n停止后仍会收尾。GPU 任务可能短时影响前台。",391,186,403,73,9,false,Grey);
    }
    void RecoveryPage(){
        var p=views[2];L(p,"上次未清理的文件",22,10,400,38,15,true);
        L(p,"只查看专属目录的第一层。已核验的文件也要你逐个同意，未知项保持原样。",24,50,755,26,10,false,Grey);
        files=Add(p,new ListBox{IntegralHeight=false,Font=F(10)},24,88,514,133);
        scan=Btn(p,"从头检查",561,89,102,40);
        more=Btn(p,"下一页",670,89,102,40); more.Enabled=false;more.Click+=(s,e)=>Scan(true);scan.Click+=(s,e)=>Scan();
        recover=Btn(p,"复核所选文件",561,141,211,42,true);recover.Enabled=false;
        files.SelectedIndexChanged+=(s,e)=>recover.Enabled=run==null&&files.SelectedIndex>=0;
        recover.Click+=(s,e)=>Recover();
        remaining=L(p,"没有执行自动删除。",25,224,750,44,9,false,Grey);
    }
    void Scan(bool next=false){
        offset=next?checked(offset+100):0;more.Enabled=false;
        files.Items.Clear();recover.Enabled=false;
        try{
            if(!Directory.Exists(StageRoot.Location)){remaining.Text="应用目录尚未创建或不可访问。";return;}
            using(var r=new StageRoot()){
                int unknown=0;string[] all=r.List(offset);more.Enabled=all.Length>100;
                foreach(string leaf in all.Take(100)){
                    try{files.Items.Add(r.Inspect(leaf));}catch{unknown++;}
                }
                remaining.Text=String.Format("第 {0} 页，已核实 {1} 项。未知或占用 {2} 项，全部保留。{3}",1+offset/100,files.Items.Count,unknown,more.Enabled?"还有下一页。":"");
            }
        }catch{remaining.Text="检查没有完成。请核对位置和权限，未执行删除。";}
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
        if(run!=null)return;
        for(int i=0;i<3;i++){
            views[i].Visible=i==index;nav[i].BackColor=i==index?Teal:Color.White;
            nav[i].ForeColor=i==index?Color.White:Ink;nav[i].FlatAppearance.BorderSize=i==index?0:1;
        }
        if(index!=1){lend.Checked=false;clean.Checked=false;code.Clear();}
        page=index;if(index==2)Scan();
    }
    void RefreshButtons(){
        if(local==null||join==null)return;
        bool auth=run==null&&lend.Checked&&clean.Checked;
        local.Enabled=auth&&code.Text.Length==0;join.Enabled=auth&&code.Text.Length==101;
        join.BackColor=join.Enabled?Teal:Pale; local.BackColor=local.Enabled?Teal:Pale;
        local.ForeColor=local.Enabled?Color.White:Grey;

    }
    void Busy(bool on){
        foreach(var b in nav)b.Enabled=!on;
        foreach(Control c in new Control[]{lend,clean,host,select,address,code,backend})c.Enabled=!on;
        if(!on){invitation=null;copy.Enabled=false;lend.Checked=false;clean.Checked=false;code.Clear();}
        RefreshButtons();stop.Enabled=on;
        badge.Text=on?(page==0?"发起端  /  本次邀请有效":"提供端  /  本轮已授权"):"当前未共享";
    }
    void Ui(Action a){if(IsDisposed||Disposing)return;if(InvokeRequired)BeginInvoke(a);else a();}
    void Log(string msg){Ui(()=>{history.AppendText(DateTime.Now.ToString("HH:mm:ss")+"    "+msg+Environment.NewLine);});}
    void Cancel(){
        if(run==null)return;
        invitation=null;copy.Enabled=false;
        stop.Enabled=false;summary.Text="已请求停止，等待资源回收";
        run.Cancel();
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
            if(!lend.Checked||!clean.Checked)return;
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
        run=new CancellationTokenSource();run.CancelAfter(TimeSpan.FromMinutes(4));
        CancellationToken ct=run.Token;
        Busy(true);summary.Text=demo?"本机试跑中":provider?"执行本轮计算":"正在准备邀请";
        history.Clear();
        string outcome="本轮未完成，请查看下方记录";
        try{
            await Task.Run(delegate{
                if(demo){
                    using(var both=CancellationTokenSource.CreateLinkedTokenSource(ct)){
                        var pair=new TaskCompletionSource<string>();
                        byte[] a=Compute.Sample();
                        var owner=Task.Run(()=>Session.Host(IPAddress.Loopback,a,results,k=>{if(k!=null)pair.TrySetResult(k);},Log,both.Token));
                        try{
                            if(Task.WaitAny(new Task[]{owner,pair.Task},20000)!=1){both.Cancel();owner.GetAwaiter().GetResult();throw new TimeoutException();}
                            Session.Provide(pair.Task.Result,consent,device,Log,both.Token);
                            owner.GetAwaiter().GetResult();
                        }finally{both.Cancel();try{owner.Wait();}catch{}Cipher.Zero(a);}
                    }
                }else if(provider)Session.Provide(invite,consent,device,Log,ct);
                else{
                    byte[] a=Input(file);
                    try{Session.Host(bind,a,results,k=>Ui(()=>{if(run!=null&&!ct.IsCancellationRequested){invitation=k;copy.Enabled=k!=null;summary.Text=k==null?"已接入，正在验证本轮连接":"等待机主加入，点击复制邀请";}}),Log,ct);}
                    finally{Cipher.Zero(a);}
                }
            });
            outcome=provider&&!demo?"本轮清理完成，已发送回执":"成果已保存，应用清理已确认";
        }catch(Exception ex){
            outcome=ct.IsCancellationRequested?"本轮已停止，未取得完整回执":"本轮未完成，请查看下方记录";
            Exception root=ex.GetBaseException();
            if(provider)Log("未取得完整清理确认。请在「检查残留」复核本轮文件。");
            if(ct.IsCancellationRequested)Log("已撤销本轮许可。未获确认的资源状态保留为未知。");
            else if(root is AuthenticationException)Log("身份或 TLS 验证失败。请核实邀请并重新发起。");
            else if(root is InvalidDataException)Log("输入格式、结果或回执没有通过核验。");
            else if(root is UnauthorizedAccessException)Log("本地授权或文件访问权限不足。");
            else if(root is InvalidOperationException)Log("计算后端没有完成。请确认设备是否支持，清理状态待核对。");
            else Log("未获得完整确认。请检查网络、设备和文件权限。错误类型 "+root.GetType().Name);
        }finally{
            Ui(delegate{
                summary.Text=outcome;
                run.Dispose();run=null;Busy(false);
                if(quitting)Close();
            });
        }
    }
#if LAB
    internal void Preview(int i,string path){
        Switch(i);Application.DoEvents();
        using(var img=new Bitmap(Width,Height)){DrawToBitmap(img,new Rectangle(0,0,Width,Height));img.Save(path);}
    }
    internal void ExerciseChanges(){
        Switch(1);lend.Checked=true;clean.Checked=true;
        if(!local.Enabled)throw new Exception("demo disabled");
        backend.SelectedIndex=1;
        if(lend.Checked||clean.Checked||AuthorizedButtons)throw new Exception("backend consent leak");
        lend.Checked=true;clean.Checked=true;code.Text="invalid";
        if(lend.Checked||clean.Checked||AuthorizedButtons)throw new Exception("input consent leak");
        code.Clear();backend.SelectedIndex=0;
    }
    internal void StopDemo(){Cancel();}
    internal bool AuthorizedButtons{get{return local.Enabled||join.Enabled;}}
    internal void Demo(int n){

        Switch(1);backend.SelectedIndex=n;lend.Checked=true;
        if(AuthorizedButtons)throw new Exception("cleanup must be opt-in");
        clean.Checked=true;
        if(!local.CanSelect)throw new Exception("Both consents should enable demo.");
        local.PerformClick();if(run==null)throw new Exception("did not start");
    }
    internal bool Finished{get{return run==null;}}
    internal string DebugStatus {get{return summary.Text+" "+history.Text;}}
    internal bool Complete{get{return summary.Text=="成果已保存，应用清理已确认";}}
#endif
}
