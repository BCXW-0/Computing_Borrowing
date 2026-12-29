using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

// One round, one private, unnamed Job. Only Start can introduce a process.
internal sealed class WorkLimits : IDisposable {
    const ulong MiB=1024*1024;
    const uint SingleProcess=8,ProcessMemory=0x100,KillOnClose=0x2000;
    const uint HardCap=1|4; // ENABLE | HARD_CAP
    const int ExtendedInfo=9,CpuInfo=15;
    const uint Idle=0x40;

    [StructLayout(LayoutKind.Sequential)]
    struct Extended {
        public long processTime,jobTime;
        public uint flags;
        public UIntPtr minWorkingSet,maxWorkingSet;
        public uint active;
        public UIntPtr affinity;
        public uint priority,scheduling;
        public ulong reads,writes,other,readBytes,writtenBytes,otherBytes;
        public UIntPtr processLimit,jobLimit,peakProcess,peakJob;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Cpu { public uint flags,rate; }
    [StructLayout(LayoutKind.Sequential)]
    struct Counters {
        public uint size,faults;
        public UIntPtr peakSet,set,pagedPeak,paged,nonPagedPeak,nonPaged,pageFile,peakPageFile,privateBytes;
    }
    [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
    static extern SafeFileHandle CreateJobObject(IntPtr attributes,string name);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetInformationJobObject(SafeFileHandle job,int type,ref Extended data,int size);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetInformationJobObject(SafeFileHandle job,int type,ref Cpu data,int size);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool QueryInformationJobObject(SafeFileHandle job,int type,out Extended data,int size,IntPtr returned);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool QueryInformationJobObject(SafeFileHandle job,int type,out Cpu data,int size,IntPtr returned);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job,IntPtr process);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetPriorityClass(IntPtr process,uint priority);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern uint GetPriorityClass(IntPtr process);
    [DllImport("psapi.dll",SetLastError=true)]
    static extern bool GetProcessMemoryInfo(IntPtr process,out Counters data,int size);

    readonly object gate=new object();
    readonly CancellationTokenSource safety=new CancellationTokenSource();
    readonly CancellationToken token;
    readonly Queue<string> events=new Queue<string>();
    SafeFileHandle job;
    Process worker;
    int cpu,memory,vram,backend,peak;
    bool gpu,disposed,terminating,signaling,signaled;
    string reason="";

#if FILELAB
    internal Action CheckDispatch;
    internal Action StopTiles;
#endif
    internal Action<ProcessStartInfo> ConfigureWorker { get; set; }
    internal CancellationToken SafetyStop { get { return token; } }
    internal string Reason { get { lock(gate)return reason; } }
    int verifiedCpu,verifiedMemory;
    internal bool Confirmed(int rate,int mib){
        lock(gate)return reason.Length==0&&Live()&&rate==verifiedCpu&&mib==verifiedMemory;
    }
    internal int WorkerId { get { lock(gate)return Live()?worker.Id:0; } }
    internal string Audit { get { lock(gate)return string.Join(Environment.NewLine,events); } }
    // Single-process Job peak commit, rounded up to MiB. Retained after exit.
    internal int PeakMiB {
        get {
            int value;
            lock(gate){
                try{if(job!=null&&!job.IsClosed)ReadExtended();}
                catch(Exception e){Fail("峰值提交核查失败。"+Error(e));}
                value=peak;
            }
            Signal();
            return value;
        }
    }

    internal WorkLimits(int cpuPercent,int memoryMiB,bool allowGpu,int vramMiB){
        token=safety.Token;
        Validate(cpuPercent,memoryMiB,vramMiB);
        cpu=cpuPercent;memory=memoryMiB;gpu=allowGpu;vram=vramMiB;
        Record("待启动，"+Requested());
    }
    static void Validate(int cpuPercent,int memoryMiB,int vramMiB){
        if(cpuPercent<1||cpuPercent>50)throw new ArgumentOutOfRangeException("cpuPercent","CPU 限额必须为 1 到 50%。");
        if(memoryMiB<256||memoryMiB>4096)throw new ArgumentOutOfRangeException("memoryMiB","进程提交上限必须为 256 到 4096 MiB。");
        if(vramMiB<0)throw new ArgumentOutOfRangeException("vramMiB","显式 GPU 缓冲预算不能为负数。");
    }
    void Record(string message){
        if(events.Count==64)events.Dequeue();
        events.Enqueue(DateTime.UtcNow.ToString("O")+" "+(worker==null?"":"PID="+worker.Id+" ")+message);
    }
    string Requested(){
        return "CPU "+cpu+"%，进程提交 "+memory+" MiB";
    }
    bool Live(){return worker!=null&&!worker.HasExited;}
    string Refusal(int device){
        if(device==0)return null;
        if(!gpu)return "本轮已禁用 GPU。";
        // CUDA allocates one combined buffer. D3D also creates an equal staging buffer.
        // This excludes the driver, context, shader and allocator overhead.
        int bytes=(Compute.Input+Compute.Output)*(device==3?1:2);
        return (ulong)vram*MiB<(ulong)bytes
            ?"GPU 显式任务缓冲需要 "+bytes+" 字节，超出 "+vram+" MiB 预算。":null;
    }
    static void Check(bool ok,string stage){
        if(!ok)throw new Win32Exception(Marshal.GetLastWin32Error(),stage);
    }
    static string Error(Exception e){
        var native=e as Win32Exception;
        return e.Message+(native==null?"":" (Win32 "+native.NativeErrorCode+")");
    }
    Extended ReadExtended(){
        Extended info;
        Check(QueryInformationJobObject(job,ExtendedInfo,out info,Marshal.SizeOf(typeof(Extended)),IntPtr.Zero),"进程提交上限回读失败");
        peak=Math.Max(peak,(int)((info.peakProcess.ToUInt64()+MiB-1)/MiB));
        return info;
    }
    void SetCaps(){
        var info=new Extended{flags=SingleProcess|KillOnClose|ProcessMemory,active=1,processLimit=new UIntPtr((ulong)memory*MiB)};
        var rate=new Cpu{flags=HardCap,rate=(uint)cpu*100};
        Check(SetInformationJobObject(job,ExtendedInfo,ref info,Marshal.SizeOf(info)),"设置进程提交上限失败");
        Check(SetInformationJobObject(job,CpuInfo,ref rate,Marshal.SizeOf(rate)),"设置 CPU 硬限制失败");
    }
    void VerifyCaps(bool starting){
        Extended info=ReadExtended();
        Cpu rate;
        Check(QueryInformationJobObject(job,CpuInfo,out rate,Marshal.SizeOf(typeof(Cpu)),IntPtr.Zero),"CPU 硬限制回读失败");
        uint required=SingleProcess|KillOnClose|ProcessMemory;
        if((info.flags&required)!=required||info.active!=1||info.processLimit.ToUInt64()!=(ulong)memory*MiB||
            rate.flags!=HardCap||rate.rate!=cpu*100)
            throw new InvalidOperationException("Job 回读不符，实际 CPU 速率 "+rate.rate+"/10000，提交上限 "+info.processLimit+" 字节。");
        // Only process queries can lose a race to exit. Job failures are always fatal.
        Counters data;
        uint priority;
        try{
            Check(GetProcessMemoryInfo(worker.Handle,out data,Marshal.SizeOf(typeof(Counters))),"读取当前私有提交失败");
            priority=GetPriorityClass(worker.Handle);
            Check(priority!=0,"检查进程优先级失败");
        }catch(Win32Exception e){
            if(starting||Live())throw;
            Record("进程已退出，未确认本次更新。"+Error(e));
            return;
        }
        if(data.privateBytes.ToUInt64()>info.processLimit.ToUInt64())
            throw new InvalidOperationException("已有私有提交 "+data.privateBytes+" 字节，超过新上限。");
        if(priority!=Idle)throw new InvalidOperationException("未能确认进程处于低优先级。");
        verifiedCpu=cpu;verifiedMemory=memory;
        Record((starting?"派发前":"运行中")+"已回读 CPU 硬限制 "+rate.rate/100+"%，进程提交上限 "+info.processLimit.ToUInt64()/MiB+" MiB，低优先级。");
    }

    internal void Update(int cpuPercent,int memoryMiB,bool allowGpu,int vramMiB){
        lock(gate){
            if(disposed||reason.Length!=0)return;
            try{
                Validate(cpuPercent,memoryMiB,vramMiB);
                cpu=cpuPercent;memory=memoryMiB;gpu=allowGpu;vram=vramMiB;
                if(!Live()){Record("待启动，"+Requested());return;}
                string refusal=Refusal(backend);
                if(refusal!=null)Fail(refusal);
                else{
                    SetCaps();
                    VerifyCaps(false);
                }
            }catch(ArgumentOutOfRangeException e){Fail(e.Message);}
            catch(Exception e){Fail("运行中调整失败，"+Requested()+"。"+Error(e));}
        }
        Signal();
    }

    // Start, assign, verify and publish the worker under the same lock as Update.
    // The child is blocked on stdin until Compute.Run sends the backend byte.
    internal void Start(Process child,int device,CancellationToken stop){
        lock(gate){
            if(disposed)throw new ObjectDisposedException("WorkLimits");
            if(reason.Length!=0)throw new OperationCanceledException(reason,token);
            if(worker!=null)throw new InvalidOperationException("本轮已有计算进程。");
            stop.ThrowIfCancellationRequested();
            backend=device;
            string refusal=Refusal(backend);
            if(refusal!=null)Fail(refusal);
            else try{
                job=CreateJobObject(IntPtr.Zero,null);
                Check(!job.IsInvalid,"创建 Job 失败");
                SetCaps();
#if FILELAB
                if(CheckDispatch!=null)CheckDispatch();
#endif
                stop.ThrowIfCancellationRequested();
                if(!child.Start())throw new InvalidOperationException("启动计算进程失败。");
                worker=child;
                Check(AssignProcessToJobObject(job,child.Handle),"绑定计算进程到 Job 失败");
                Check(SetPriorityClass(child.Handle,Idle),"设置低优先级失败");
                VerifyCaps(true);
                return;
            }catch(Exception e){
                Fail("派发前限额未确认，"+Requested()+"。"+Error(e));
                Release();
            }
        }
        Signal();
        throw new OperationCanceledException(Reason,token);
    }

    // All process operations use the handle retained by the owning Process, never a PID lookup.
    void Kill(){
        if(terminating||!Live())return;
        try{worker.Kill();terminating=true;}
        catch(Win32Exception e){
            if(!Live())return;
            Record("终止进程失败，关闭 Job。"+Error(e));
            job.Dispose();
        }
    }
    void Fail(string message){
        if(reason.Length==0){reason=message;Record("安全停止。"+message);}
        Kill();
    }
    internal void Stop(string message){
        lock(gate){
            if(disposed)return;
            Fail(message);
        }
        Signal();
    }
    // Cancellation invokes arbitrary callbacks. Never do that while holding gate.
    void Signal(){
        lock(gate){
            if(reason.Length==0||signaling||signaled)return;
            signaling=true;
        }
        try{safety.Cancel();}
        catch(AggregateException){lock(gate)Record("停止通知的回调出现异常。");}
        finally{
            lock(gate){
                signaling=false;signaled=true;
                if(disposed)safety.Dispose();
            }
        }
    }
    internal void Interrupt(Process child){
#if FILELAB
        if(StopTiles!=null){
            StopTiles();
            // Let a cooperative GPU child run its zero/readback finally before the hard stop.
            if(child.WaitForExit(750))return;
        }
#endif
        lock(gate)if(worker==child)Kill();
    }
    // Framework Process.Dispose leaves synchronous pipe streams to their owner.
    // Close the raw input pipe without flushing a writer into a terminated child.
    void ClosePipes(){
        if(worker.StartInfo.RedirectStandardInput){
            var input=worker.StandardInput.BaseStream;
            if(input!=null)input.Dispose();
        }
        if(worker.StartInfo.RedirectStandardOutput)worker.StandardOutput.Dispose();
        if(worker.StartInfo.RedirectStandardError)worker.StandardError.Dispose();
    }
    void Release(){
        try{
            Kill();
            if(worker!=null&&!worker.WaitForExit(5000))Fail("未能确认计算进程已退出。");
            if(job!=null&&!job.IsInvalid&&!job.IsClosed)ReadExtended();
        }catch(Exception e){Fail("收尾核查失败。"+Error(e));}
        finally{
            if(job!=null)job.Dispose();
            if(worker!=null){
                try{ClosePipes();}
                catch(Exception e){Fail("关闭计算管道失败。"+Error(e));}
            }
            Record("释放 Job，峰值提交 "+peak+" MiB。");
            job=null;worker=null;terminating=false;
        }
    }
    internal void Finish(Process child){
        lock(gate){
            if(worker!=child)return;
            Release();
        }
        Signal();
    }
    public void Dispose(){
        lock(gate){
            if(disposed)return;
            disposed=true;
            if(worker!=null){
                if(Live())Fail("本轮资源控制已释放，停止计算。");
                Release();
            }
            if(reason.Length==0||signaled){safety.Dispose();return;}
        }
        Signal();
    }
}
