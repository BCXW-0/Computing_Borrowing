using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

internal sealed class LabForm:Form {
    readonly ComboBox device=new ComboBox(),mode=new ComboBox(),length=new ComboBox();
    readonly CheckBox lend=new CheckBox(),clean=new CheckBox();
    readonly Button start=new Button(),stop=new Button();
    readonly TextBox history=new TextBox();
    readonly Label header=new Label(),status=new Label();
    CancellationTokenSource cancel;
    [StructLayout(LayoutKind.Sequential)] struct Rates {public uint gpu,mem;}
    [StructLayout(LayoutKind.Sequential)] struct Memory {public ulong total,free,used;}
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlInit_v2();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlShutdown();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetHandleByIndex_v2(uint index,out IntPtr ptr);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetName(IntPtr ptr,StringBuilder name,uint length);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetUtilizationRates(IntPtr ptr,out Rates rates);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetMemoryInfo(IntPtr ptr,out Memory memory);
    static bool Ready(out string msg){
        msg="NVIDIA 负载未知，限 CPU";
        try{
            if(nvmlInit_v2()!=0)return false;
            try{
                IntPtr ptr;var name=new StringBuilder(96);Rates rate;Memory memory;
                if(nvmlDeviceGetHandleByIndex_v2(0,out ptr)!=0||nvmlDeviceGetName(ptr,name,96)!=0||
                    nvmlDeviceGetUtilizationRates(ptr,out rate)!=0||nvmlDeviceGetMemoryInfo(ptr,out memory)!=0)return false;
                msg=name+"   "+rate.gpu+"%   空闲 "+memory.free/1048576+" MiB";
                return rate.gpu<50&&memory.free>2048UL*1048576;
            }finally{nvmlShutdown();}
        }catch{return false;}
    }
    static string Adapters(){
        try{
            var lan=NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up)
                .SelectMany(n=>n.GetIPProperties().UnicastAddresses)
                .Where(a=>Session.IsPrivate(a.Address)&&!IPAddress.IsLoopback(a.Address))
                .Select(a=>String.Join(".",a.Address.GetAddressBytes().Take(3))+".x").Distinct().Take(4);
            return string.Join("   ",lan);
        }catch{return "未知";}
    }
    void Add(Control c,int x,int y,int w,int h,string text){
        c.SetBounds(x,y,w,h);c.Text=text;Controls.Add(c);
    }
    void Choice(ComboBox box,int x,int w,params string[] values){
        box.DropDownStyle=ComboBoxStyle.DropDownList;
        Add(box,x,106,w,42,"");box.Items.AddRange(values);box.SelectedIndex=0;
        box.SelectedIndexChanged+=(s,e)=>{lend.Checked=false;clean.Checked=false;};
    }
    internal LabForm(){
        Text="借算 2.3.0   /   双机隔离测试    LAB";
        Font=new Font("Microsoft YaHei UI",14);StartPosition=FormStartPosition.CenterScreen;
        ClientSize=new Size(890,590);FormBorderStyle=FormBorderStyle.FixedSingle;MaximizeBox=false;
        BackColor=Color.White;
        Add(header,22,12,850,41,"检查 NVIDIA ...");
        Add(new Label(),22,55,850,38,"本机私网段    "+Adapters());
        Choice(mode,22,325,"双机 TLS · 同步剪贴板","本机回环 · 结果留在 LAB");
        Choice(device,360,220,"CPU","CUDA","D3D NVIDIA");
        Choice(length,600,130,"4 批","8 批","2 批","12 批");
        Add(lend,22,159,850,40,"同意本轮所选计算及传输（仅合成样本，双机会覆盖剪贴板）");
        Add(clean,22,204,850,40,"同意清理本轮密文及受控资源（仅本次新建的 lab 目录）");
        Add(start,22,256,230,54,"开始本轮");
        Add(stop,270,256,170,54,"停止");
        Add(new Label(),463,270,420,40,"CPU 5%   /   1024 MiB   /   256 KiB/s");
        stop.Enabled=false;
        Add(status,22,330,858,48,"待授权     同步测试只交换公开参数与密文");
        status.Font=new Font("Consolas",21,FontStyle.Bold);status.ForeColor=Color.DarkBlue;
        history.Multiline=true;history.ReadOnly=true;history.ScrollBars=ScrollBars.Vertical;
        Add(history,22,385,845,183,"");
        start.Click+=(s,e)=>Run();
        stop.Click+=(s,e)=>{if(cancel!=null)cancel.Cancel();};
        FormClosing+=(s,e)=>{if(cancel!=null){e.Cancel=true;cancel.Cancel();}};
        Shown+=(s,e)=>{string gpu;Ready(out gpu);header.Text=gpu+"   /   "+new DriveInfo(Path.GetPathRoot(Tests.dir)).DriveFormat;};
    }
    void Run(){
        if(cancel!=null)return;
        if(!lend.Checked||!clean.Checked){status.Text="需要本轮两项授权";return;}
        int backend=new[]{0,3,2}[device.SelectedIndex];
        int count=new[]{4,8,2,12}[length.SelectedIndex];
        bool demo=mode.SelectedIndex==1;
        string gpu;bool ok=Ready(out gpu);header.Text=gpu;
        if(backend!=0&&!ok){status.Text="GPU 忙或未知，已跳过";return;}
        var permit=new Consent(lend.Checked,clean.Checked);
        lend.Checked=clean.Checked=false;
        start.Enabled=mode.Enabled=device.Enabled=length.Enabled=lend.Enabled=clean.Enabled=false;
        stop.Enabled=true;
        status.Text=demo?"LOOP":"等待本机临时公钥";
        cancel=new CancellationTokenSource(220000);
        var box=new Mailbox{Stop=cancel.Token};
        box.Status=progress=>BeginInvoke(new Action(()=>status.Text=box.Tag+"    "+progress));
        var thread=new Thread(()=>{
            string outcome;
            try{
                TwinLab.Log(gpu);
                outcome=TwinLab.Provide(box,backend,count,demo,permit,cancel);
            }catch(Exception ex){outcome="FAIL   "+TwinLab.Failure(ex);}
            BeginInvoke(new Action(()=>{
                cancel.Dispose();cancel=null;
                stop.Enabled=false;
                start.Enabled=mode.Enabled=device.Enabled=length.Enabled=lend.Enabled=clean.Enabled=true;
                status.Text=outcome.StartsWith("PASS")?"PASS   "+(demo?"LOOP":"TLS 1.3    /    TWO MACHINES"):"FAIL   "+status.Text;
                history.AppendText(outcome+"\r\n");
            }));
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();
    }
}
