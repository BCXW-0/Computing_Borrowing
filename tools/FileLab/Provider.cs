using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class FileGpu {
    [StructLayout(LayoutKind.Sequential)] struct Rates {public uint gpu,memory;}
    [StructLayout(LayoutKind.Sequential)] struct Vram {public ulong total,free,used;}
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlInit_v2();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlShutdown();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetHandleByIndex_v2(uint index,out IntPtr gpu);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetUtilizationRates(IntPtr gpu,out Rates rates);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetMemoryInfo(IntPtr gpu,out Vram mem);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetName(IntPtr gpu,StringBuilder name,uint size);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetComputeRunningProcesses_v3(IntPtr gpu,ref uint count,IntPtr data);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetPowerUsage(IntPtr gpu,out uint milliWatts);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetTemperature(IntPtr gpu,uint sensor,out uint degrees);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetCount_v2(out uint count);
    internal static uint Activity,Power,Degrees;
    internal static ulong Free;
    internal static string SharedBlock(uint kernel,int status,ulong free,ulong total,uint mw,uint temp){
        const ulong GiB=1073741824;
        if(kernel>100||total==0||free>total||(status!=0&&status!=7)||mw==0||mw==uint.MaxValue||temp==0)
            return "设备读数不完整";
        if(free<12*GiB)return "空闲显存不足 12 GiB";
        if(temp>=75||mw>=180000)return "温度或功耗超出本轮余量条件";
        if(kernel>=95&&(temp>=73||mw>=170000||free==12*GiB))return "持续高负载余量不足";
        return "";
    }
    internal static string Info="NVIDIA 状态未知，仅 CPU";
    internal static string Reason="设备状态未知";
    static string sample="NVML 未知";
    internal static string BlockedBy(uint kernel,uint processCount,int status,ulong free,ulong total){
        if(kernel>100||total==0||free>total||total>ulong.MaxValue/8)return "驱动读数异常";
        var why=new List<string>();
        if(status==7||status==0&&processCount!=0)why.Add("存在计算上下文");
        else if(status!=0)why.Add("计算进程状态未知");
        if(kernel>5)why.Add("内核活动时间超过 5%");
        if(free<=total*8/10||free<=4096UL*1048576)why.Add("空闲显存须超过 80% 且超过 4 GiB");
        return string.Join("、",why);
    }
#if LOCAL_FILE_CHECK
    internal static Func<bool> TestReading;
#endif
    internal static bool Idle(bool shared=false){
#if LOCAL_FILE_CHECK
        if(TestReading!=null)return TestReading();
#endif
        Info="NVIDIA 状态未知，仅 CPU";
        Reason="设备状态未知";
        sample="NVML 未知";
        try{
            if(nvmlInit_v2()!=0)return false;
            try{
                IntPtr card;Rates rates;Vram mem;var name=new StringBuilder(96);uint cards;
                if(nvmlDeviceGetCount_v2(out cards)!=0||cards!=1||
                    !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CUDA_VISIBLE_DEVICES")))return false;
                if(nvmlDeviceGetHandleByIndex_v2(0,out card)!=0||nvmlDeviceGetName(card,name,96)!=0||
                    nvmlDeviceGetMemoryInfo(card,out mem)!=0||nvmlDeviceGetUtilizationRates(card,out rates)!=0)return false;
                uint count=0;
                int result=nvmlDeviceGetComputeRunningProcesses_v3(card,ref count,IntPtr.Zero);
                // NVML's zero-capacity query is sufficient for presence. Never fetch PIDs.
                uint mw=0,temp=0;
                try{
                    if(nvmlDeviceGetPowerUsage(card,out mw)!=0)mw=0;
                    if(nvmlDeviceGetTemperature(card,0,out temp)!=0)temp=0;
                }catch(EntryPointNotFoundException){}
                Activity=rates.gpu;Power=mw;Degrees=temp;Free=mem.free;
                Reason=shared?SharedBlock(rates.gpu,result,mem.free,mem.total,mw,temp):
                    BlockedBy(rates.gpu,count,result,mem.free,mem.total);
#if LOCAL_FILE_CHECK
                // Isolated, explicitly requested local 8 GiB test fixture. Never part of Provider.exe.
                if(shared&&name.ToString()=="NVIDIA GeForce RTX 4060 Laptop GPU"&&rates.gpu<=5&&
                    mem.free>6UL*1073741824&&temp>0&&temp<65&&mw>0&&mw<40000&&(result==0||result==7))
                    Reason="";
#endif
                string contexts=result==7?"有":result==0?(count==0?"无":"有"):"未知";
                sample="内核活动 "+rates.gpu+"%   "+(mw==0||mw==uint.MaxValue?"未知":(mw/1000.0).ToString("F1")+" W")+
                    "   "+(temp==0?"未知":temp+" °C")+"   空闲 "+mem.free/1048576+
                    "/"+mem.total/1048576+" MiB   计算上下文 "+contexts;
                Info=name+"  ·  "+sample;
                return Reason.Length==0;
            }finally{nvmlShutdown();}
        }catch{return false;}
    }
    internal static void Observe(CancellationToken token,Action<string> log){
        using(var meter=new ResourceMeter()){
            meter.Read(0);
            int clear=0;
            for(int i=1;i<=6;i++){
                if(token.WaitHandle.WaitOne(1000))token.ThrowIfCancellationRequested();
                var windows=meter.Read(0).WindowsEngine;
                if(Idle())clear++;
                log(DateTime.Now.ToString("HH:mm:ss")+"  Win 最忙引擎 "+
                    (windows.HasValue?windows.Value.ToString("F1")+"%":"未知")+"   "+sample);
            }
            log("符合空闲条件 "+clear+"/6。"+(Reason.Length==0?"启动前仍会复查。":"最近一次等待原因："+Reason+"。"));
        }
    }
    internal static void RequireReady(bool shared,CancellationToken token,Action<string> log){
        token.ThrowIfCancellationRequested();
        bool ok=Idle(shared);
        token.ThrowIfCancellationRequested();
        log(Info+(ok?"":"，"+Reason));
        if(!ok)throw new InvalidOperationException("GPU busy");
    }
    internal static void CheckReady(bool shared,CancellationToken token,Action<string> log){
        for(int i=0;i<3;i++){
            token.ThrowIfCancellationRequested();
            RequireReady(shared,token,log);
            if(i<2&&token.WaitHandle.WaitOne(1000))token.ThrowIfCancellationRequested();
        }
    }
}

internal sealed class FileProvider:Form {
    readonly CheckBox lend=new CheckBox(),clean=new CheckBox(),share=new CheckBox();
    readonly ComboBox mode=new ComboBox();
    readonly Button start=new Button(),stop=new Button();
    readonly Label status=new Label(),detail=new Label();
    byte[] request;
    CancellationTokenSource active;
    T Add<T>(T control,string text,int x,int y,int w,int h) where T:Control{
        control.SetBounds(x,y,w,h);control.Text=text;Controls.Add(control);return control;
    }
    internal FileProvider(){
        Text="借算 2.4   /   提供算力";
        ClientSize=new Size(796,512);StartPosition=FormStartPosition.CenterScreen;
        Font=new Font("Microsoft YaHei UI",12);BackColor=Color.White;AutoScaleMode=AutoScaleMode.None;
        FormBorderStyle=FormBorderStyle.FixedSingle;MaximizeBox=false;
        Add(new Label(),"提供算力",30,21,280,46).Font=new Font(Font.FontFamily,19,FontStyle.Bold);
        Add(status,"正在检查",325,30,440,36).TextAlign=ContentAlignment.TopRight;
        status.ForeColor=Color.FromArgb(21,90,115);
        mode.DropDownStyle=ComboBoxStyle.DropDownList;
        Add(mode,"",32,88,363,42);
        mode.Items.AddRange(new[]{"CPU 小批计算","CUDA 小批计算","CUDA 图像计算","设备检查（只读）"});
        Add(share,"余量借用，允许与已有任务并行",412,82,374,45);
        Add(detail,"",32,147,736,70);
        Add(lend,"允许本轮操作，并向借用端加密回传结果和诊断日志",32,236,742,42);
        Add(clean,"允许清理本轮受控缓冲和临时密文，保留回传包",32,284,742,42);
        Add(start,"开始本轮",32,360,222,55);
        Add(stop,"停止本轮",274,360,222,55);
        Add(new Label(),"本机仅显示状态。并行计算可能影响已有任务，可随时停止。",32,449,744,44).ForeColor=Color.DimGray;
        stop.Enabled=false;start.Enabled=false;
        mode.SelectedIndexChanged+=(s,e)=>{share.Checked=false;RefreshChoice();};
        share.CheckedChanged+=(s,e)=>RefreshChoice();
        mode.SelectedIndex=0;
        start.Click+=(s,e)=>Run();
        stop.Click+=(s,e)=>{if(active!=null)active.Cancel();};
        FormClosing+=(s,e)=>{if(active!=null){e.Cancel=true;active.Cancel();}};
        Shown+=(s,e)=>{
            try{
                string path=Assembly.GetExecutingAssembly().Location;
                var packet=FileLab.Read(Path.ChangeExtension(path,".jsq"),80000);
                Session.ValidateRequest(packet);
                Compute.Require(Path.GetFileNameWithoutExtension(path)==Session.Stem(packet));
                request=packet;start.Enabled=true;status.Text="等待授权";
            }catch{status.Text="任务不可用";}
        };
    }
    void RefreshChoice(){
        lend.Checked=clean.Checked=false;
        bool gpu=mode.SelectedIndex==1||mode.SelectedIndex==2;
        share.Enabled=gpu;
        detail.Text=mode.SelectedIndex==3?"只读采样，不启动计算。":
            "工作进程 CPU 上限 5%   ·   提交内存上限 1 GiB   ·   本轮最长 120 秒"+
            (!gpu?"":share.Checked?"\n启动条件：空闲显存 ≥ 12 GiB，温度 < 75°C，功耗 < 180 W。":"\n仅在设备空闲时执行。");
    }
    async void Run(){
        if(active!=null||request==null)return;
        if(!lend.Checked||!clean.Checked){status.Text="请确认两项授权";return;}
        int option=mode.SelectedIndex;
        bool shared=share.Checked&&(option==1||option==2);
        var consent=new Consent(lend.Checked,clean.Checked);
        lend.Checked=clean.Checked=false;
        mode.Enabled=share.Enabled=start.Enabled=lend.Enabled=clean.Enabled=false;stop.Enabled=true;
        active=new CancellationTokenSource(120000);
        var token=active.Token;
        status.Text="正在执行";
        try{
            var outcome=await Task.Run(()=>Execute(request,option,shared,consent,token));
            status.Text=outcome;
        }catch{status.Text="本轮未确认";}
        finally{
            active.Dispose();active=null;share.Checked=false;
            stop.Enabled=false;mode.Enabled=start.Enabled=lend.Enabled=clean.Enabled=true;
            RefreshChoice();
        }
    }
    internal static string Execute(byte[] packet,int option,bool shared,Consent consent,CancellationToken token){
        using(var window=new TrialWindow(packet,CancellationToken.None))
        using(var linked=CancellationTokenSource.CreateLinkedTokenSource(token,window.Token)){
            return ExecuteBound(packet,option,shared,consent,linked.Token,window);
        }
    }
    static string ExecuteBound(byte[] packet,int option,bool shared,Consent consent,CancellationToken token,TrialWindow window){
        Compute.Require(option>=0&&option<=3&&(!shared||option==1||option==2));
        // Matrix batches consume the same permit in StageRoot.BatchPermit.
        if(option<2)consent.RequirePending();else consent.Take();
        var report=new StringBuilder();
        Action<string> log=line=>report.AppendLine(line);
        log("JS24 task="+new[]{"cpu","cuda","render","probe"}[option]+" shared="+shared);
        var outcome="本轮未完成";
        byte[] data=null;
        try{
            token.ThrowIfCancellationRequested();
            window.Check();
            if(option==3){FileGpu.Observe(token,log);token.ThrowIfCancellationRequested();window.Check();}
            else{
                string path=Path.Combine(FileLab.Root,Session.Stem(packet)+new[]{".cpu.jsb",".cuda.jsb",".render.jri"}[option]);
                if(File.Exists(path)||File.Exists(path+".partial"))throw new IOException();
                if(option!=0){
                    FileGpu.CheckReady(shared,token,log);
                    token.ThrowIfCancellationRequested();window.Check();
                    log(CudaGpu.Driver());
                }
                token.ThrowIfCancellationRequested();window.Check();
                data=option==2?CudaGpu.FieldRequest(packet,shared,token,log):
                    Session.ProcessRequest(packet,option==0?0:3,consent,token,log,shared);
                token.ThrowIfCancellationRequested();
                window.Check();
                FileLab.Publish(path,data,()=>{token.ThrowIfCancellationRequested();window.Check();});
                log("resultBytes="+data.Length+" SHA256="+Session.Digest(data));
            }
            outcome="本轮完成";
        }catch(OperationCanceledException){outcome="本轮已停止";}
        catch(CudaGpu.WorkerError ex){log(ex.Message);}
        catch(Exception ex){log("Stopped "+ex.GetType().Name);}
        finally{Cipher.Zero(data);}
        log(outcome);
        PrivateReturn.PublishLog(packet,report.ToString());
        return outcome;
    }
}
