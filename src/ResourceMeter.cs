using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

// Percentages are 0..100. A missing counter or an unprimed rate is null.
internal sealed class ResourceSample {
    internal double? Cpu, WorkingMiB, Gpu, VramMiB; // client + current direct child
    internal double? SystemCpu, SystemGpu;         // whole machine, for yielding only
    internal double? WindowsEngine;               // PDH peak across all adapters, excludes NVML
}

internal sealed class ResourceMeter : IDisposable {
    const double MiB=1048576.0;
    readonly object gate=new object();
    readonly int self=GetCurrentProcessId();
    readonly uint processors=GetActiveProcessorCount(0xffff); // ALL_PROCESSOR_GROUPS
    readonly ushort groups=GetActiveProcessorGroupCount();
    ProcessorTimes[] groupTimes;
    long previousTime,previousCpu,previousTotal,previousIdle,previousBirth;
    int previousPid;
    bool disposed,started;
    GpuCounters gpu;

    internal ResourceMeter(){}

    // The caller supplies its own worker PID, or 0. Never enumerate processes.
    internal ResourceSample Read(int workerPid){
        lock(gate){
            if(disposed)throw new ObjectDisposedException("ResourceMeter");
            if(!started){
                started=true;
                ThreadPool.QueueUserWorkItem(PrepareGpu);
            }
            IntPtr child=IntPtr.Zero;
            try{
                long birth=0,childCpu=0;
                if(workerPid>0&&workerPid!=self){
                    child=OpenProcess(0x101000,false,workerPid); // SYNCHRONIZE | QUERY_LIMITED_INFORMATION
                    BasicInfo info;
                    int size=Marshal.SizeOf(typeof(BasicInfo)),bytes;
                    if(child==IntPtr.Zero||NtQueryInformationProcess(child,0,out info,size,out bytes)!=0||
                       bytes!=size||info.Parent.ToInt64()!=self||!Times(child,out birth,out childCpu)||!Alive(child)){
                        birth=childCpu=0;
                    }
                }
                int pid=birth==0?0:workerPid;
                var result=new ResourceSample();
                IntPtr client=GetCurrentProcess();
                long ownBirth,ownCpu;
                bool valid=Times(client,out ownBirth,out ownCpu);
                if(!valid||birth<ownBirth){pid=0;birth=childCpu=0;}
                long now=Stopwatch.GetTimestamp();
                double interval=(now-previousTime)/(double)Stopwatch.Frequency;
                // The UI suspends sampling on inactive pages. Discard old intervals.
                bool recent=previousTime!=0&&interval>0&&interval<=4;
                bool same=recent&&pid==previousPid&&birth==previousBirth;
                result.SystemCpu=ReadSystemCpu(recent);
                double? working=Working(client);
                result.WorkingMiB=pid==0?working:working+Working(child);
                if(gpu!=null)gpu.Read(result,pid,same,recent);
                if(pid!=0&&!Alive(child)){
                    pid=0;birth=childCpu=0;same=false;
                    result.WorkingMiB=working;
                    result.Gpu=result.VramMiB=null;
                }
                long cpu=ownCpu+childCpu;
                if(valid&&same&&previousCpu>=0&&cpu>=previousCpu&&processors>0)
                    result.Cpu=Math.Min(100,(cpu-previousCpu)*100.0/(interval*10000000.0*processors));
                previousCpu=valid?cpu:-1;
                previousTime=now;previousPid=pid;previousBirth=birth;
                return result;
            }finally{if(child!=IntPtr.Zero)CloseHandle(child);}
        }
    }

    double? ReadSystemCpu(bool recent){
        long idle,kernel,user;
        if(!SystemTimes(out idle,out kernel,out user)){
            previousTotal=0;return null;
        }
        long total=kernel+user; // Windows includes idle in kernel time.
        long dt=total-previousTotal,di=idle-previousIdle;
        bool ok=recent&&previousTotal>0&&dt>0&&di>=0&&di<=dt;
        previousTotal=total;previousIdle=idle;
        return ok?(double?)(100.0*(dt-di)/dt):null;
    }

    // GetSystemTimes alone covers only the calling processor group on large hosts.
    // Reject partial data, including a topology change during a sample.
    bool SystemTimes(out long idle,out long kernel,out long user){
        if(groups==1)return GetSystemTimes(out idle,out kernel,out user);
        idle=kernel=user=0;
        if(groupTimes==null)groupTimes=new ProcessorTimes[64];
        int size=Marshal.SizeOf(typeof(ProcessorTimes)),seen=0;
        for(ushort group=0;group<groups;group++){
            int count=(int)GetActiveProcessorCount(group),bytes;
            if(count<=0||count>groupTimes.Length||
                NtQuerySystemInformationEx(8,ref group,2,groupTimes,count*size,out bytes)!=0||bytes!=count*size)return false;
            seen+=count;
            for(int i=0;i<count;i++){
                idle+=groupTimes[i].Idle;kernel+=groupTimes[i].Kernel;user+=groupTimes[i].User;
            }
        }
        return seen==processors&&seen>0;
    }

    static bool Alive(IntPtr handle){return WaitForSingleObject(handle,0)==258;}
    static bool Times(IntPtr handle,out long birth,out long cpu){
        long exit,kernel,user;
        bool ok=GetProcessTimes(handle,out birth,out exit,out kernel,out user);
        cpu=kernel+user;
        return ok&&exit==0;
    }
    static double? Working(IntPtr handle){
        MemoryCounters memory;
        if(!GetProcessMemoryInfo(handle,out memory,Marshal.SizeOf(typeof(MemoryCounters))))return null;
        return memory.Working.ToUInt64()/MiB;
    }
    [StructLayout(LayoutKind.Sequential)] struct BasicInfo {
        public IntPtr Exit,Peb,Affinity,Priority,Id,Parent;
    }
    [StructLayout(LayoutKind.Sequential)] struct ProcessorTimes {
        public long Idle,Kernel,User,Dpc,Interrupt;
        public uint InterruptCount,Padding;
    }
    [StructLayout(LayoutKind.Sequential)] struct MemoryCounters {
        public uint Size,Faults;
        public UIntPtr Peak,Working,PeakPaged,Paged,PeakNonPaged,NonPaged,PageFile,PeakPageFile;
    }
    [DllImport("kernel32.dll")] static extern int GetCurrentProcessId();
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern uint GetActiveProcessorCount(ushort group);
    [DllImport("kernel32.dll")] static extern ushort GetActiveProcessorGroupCount();
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle,out long kernel,out long user);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr p,out long birth,out long exit,out long kernel,out long user);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int rights,bool inherit,int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr p);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr p,uint ms);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr p,int type,out BasicInfo info,int size,out int bytes);
    [DllImport("ntdll.dll")] static extern int NtQuerySystemInformationEx(int type,ref ushort group,int length,[Out]ProcessorTimes[] times,int size,out int bytes);
    [DllImport("psapi.dll")] static extern bool GetProcessMemoryInfo(IntPtr p,out MemoryCounters memory,int size);

    // Loading the local PDH name table can take hundreds of milliseconds.
    // Publish only a fully initialized query. Dispose never waits for this work.
    void PrepareGpu(object unused){
        var counters=new GpuCounters();
        try{
            counters.Open(self);
            lock(gate){
                if(!disposed){gpu=counters;counters=null;}
            }
        }catch(DllNotFoundException){}catch(EntryPointNotFoundException){}catch(BadImageFormatException){}
        finally{if(counters!=null)counters.Dispose();}
    }
    public void Dispose(){
        lock(gate){
            disposed=true;
            if(gpu!=null){gpu.Dispose();gpu=null;}
        }
    }

    sealed class GpuCounters : IDisposable {
        IntPtr query,systemEngine,clientEngine,clientMemory,workerEngine,workerMemory;
        readonly Nvidia nvidia=new Nvidia();
        string clientPrefix,workerPrefix;
        int worker;
        bool primed;
        readonly Dictionary<string,double> engines=new Dictionary<string,double>(StringComparer.OrdinalIgnoreCase);
        static string Prefix(int pid){return "pid_"+pid.ToString(CultureInfo.InvariantCulture)+"_";}
        IntPtr Add(string path){
            IntPtr counter;
            return PdhAddEnglishCounterW(query,path,IntPtr.Zero,out counter)==0?counter:IntPtr.Zero;
        }
        void Bind(string prefix,out IntPtr engine,out IntPtr memory){
            engine=Add(@"\GPU Engine("+prefix+@"*)\Utilization Percentage");
            memory=Add(@"\GPU Process Memory("+prefix+@"*)\Dedicated Usage");
        }
        internal void Open(int pid){
            nvidia.Open();
            if(PdhOpenQueryW(IntPtr.Zero,IntPtr.Zero,out query)!=0){query=IntPtr.Zero;return;}
            clientPrefix=Prefix(pid);
            Bind(clientPrefix,out clientEngine,out clientMemory);
            systemEngine=Add(@"\GPU Engine(*)\Utilization Percentage");
            primed=PdhCollectQueryData(query)==0;
        }
        internal void Read(ResourceSample result,int pid,bool same,bool recent){
            // Long compute submissions can be busy while WDDM reports little
            // progress. Device-wide utilization is only for the system signal.
            if(recent)result.SystemGpu=nvidia.Read();
            if(query==IntPtr.Zero)return;
            bool changed=pid!=worker||(!same&&pid!=0);
            if(changed){
                if(workerEngine!=IntPtr.Zero)PdhRemoveCounter(workerEngine);
                if(workerMemory!=IntPtr.Zero)PdhRemoveCounter(workerMemory);
                workerEngine=workerMemory=IntPtr.Zero;
                worker=pid;
                if(pid!=0){
                    workerPrefix=Prefix(pid);
                    Bind(workerPrefix,out workerEngine,out workerMemory);
                }
            }
            bool ready=primed;
            primed=PdhCollectQueryData(query)==0;
            if(!primed)return;
            double? a=Values(clientMemory,clientPrefix,true);
            double? b=pid==0?null:Values(workerMemory,workerPrefix,true);
            if(clientMemory!=IntPtr.Zero&&(pid==0||workerMemory!=IntPtr.Zero)&&(a.HasValue||b.HasValue))
                result.VramMiB=(a.GetValueOrDefault()+b.GetValueOrDefault())/MiB;
            if(ready&&same&&!changed&&clientEngine!=IntPtr.Zero&&(pid==0||workerEngine!=IntPtr.Zero)){
                engines.Clear();
                Values(clientEngine,clientPrefix,false);
                if(pid!=0)Values(workerEngine,workerPrefix,false);
                result.Gpu=Peak(null);
            }
            if(ready&&recent){
                engines.Clear();
                double? idle=Values(systemEngine,null,false);
                result.WindowsEngine=Peak(idle);
                result.SystemGpu=Peak(result.SystemGpu??idle);
            }
        }
        // Sum simultaneous users of the same adapter/physical GPU/engine,
        // then take the busiest engine. Parallel engines are not additive.
        double? Peak(double? best){
            foreach(double v in engines.Values)best=Math.Min(100,Math.Max(best??0,v));
            return best;
        }
        // For the system aggregate, skip the process field in the native buffer.
        // Only the engine suffix enters managed memory. Never retain PID rows.
        static string EngineKey(IntPtr name,string prefix){
            int n=0;
            if(prefix!=null){
                while(n<prefix.Length){
                    if(Marshal.ReadInt16(name,n*2)!=prefix[n])return null;
                    n++;
                }
            }else{
                int separators=0;
                while(separators<2&&n<16){
                    int ch=Marshal.ReadInt16(name,2*n++);
                    if(ch==0)return null;
                    if(ch=='_')separators++;
                }
                if(separators!=2)return null;
            }
            string key=Marshal.PtrToStringUni(name+2*n);
            if(!key.StartsWith("luid_",StringComparison.OrdinalIgnoreCase))return null;
            int end=key.IndexOf("_engtype_",StringComparison.OrdinalIgnoreCase);
            return end<0?key:key.Substring(0,end);
        }
        // PDH_FMT_COUNTERVALUE_ITEM_W on x64. Free each transient array here.
        double? Values(IntPtr counter,string prefix,bool memory){
            if(counter==IntPtr.Zero||IntPtr.Size!=8)return null;
            const uint fmtDouble=0x200,moreData=0x800007d2;
            uint bytes=0,count;
            if(PdhGetFormattedCounterArrayW(counter,fmtDouble,ref bytes,out count,IntPtr.Zero)!=moreData||
               bytes==0||bytes>8388608)return null;
            IntPtr data=Marshal.AllocHGlobal((int)bytes);
            try{
                uint capacity=bytes;
                if(PdhGetFormattedCounterArrayW(counter,fmtDouble,ref bytes,out count,data)!=0||count>capacity/24)return null;
                double? sum=null;
                for(int i=0;i<count;i++){
                    IntPtr item=data+24*i;
                    if((uint)Marshal.ReadInt32(item,8)>1)continue; // VALID_DATA or NEW_DATA
                    double value=BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item,16));
                    if(!(value>=0)||double.IsInfinity(value))continue;
                    IntPtr name=Marshal.ReadIntPtr(item);
                    if(name==IntPtr.Zero)continue;
                    if(memory){
                        if(Marshal.PtrToStringUni(name).StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
                            sum=sum.GetValueOrDefault()+value;
                    }
                    else{
                        // Idle system rows need no string allocation or grouping.
                        if(prefix==null&&value==0){sum=0;continue;}
                        string engine=EngineKey(name,prefix);
                        if(engine==null)continue;
                        double old;
                        engines.TryGetValue(engine,out old);
                        engines[engine]=old+value;
                    }
                }
                return sum;
            }finally{Marshal.FreeHGlobal(data);}
        }
        public void Dispose(){
            if(query!=IntPtr.Zero){PdhCloseQuery(query);query=IntPtr.Zero;}
            nvidia.Dispose();
        }
        [DllImport("pdh.dll")] static extern uint PdhOpenQueryW(IntPtr source,IntPtr data,out IntPtr query);
        [DllImport("pdh.dll",CharSet=CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(IntPtr query,string path,IntPtr data,out IntPtr counter);
        [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll")] static extern uint PdhGetFormattedCounterArrayW(IntPtr counter,uint format,ref uint bytes,out uint count,IntPtr data);
        [DllImport("pdh.dll")] static extern uint PdhRemoveCounter(IntPtr counter);
        [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr query);
    }

    // Optional, read-only NVML. Use only the driver DLL in System32. Cache the
    // devices once and read GPU busy time, never memory bandwidth or process lists.
    sealed class Nvidia : IDisposable {
        [StructLayout(LayoutKind.Sequential)] struct Rates { public uint Gpu,Memory; }
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlInit_v2();
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlShutdown();
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetCount_v2(out uint count);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetHandleByIndex_v2(uint index,out IntPtr device);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvml.dll",CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetUtilizationRates(IntPtr device,out Rates rates);
        readonly List<IntPtr> devices=new List<IntPtr>();
        bool initialized;
        internal void Open(){
            try{
                if(nvmlInit_v2()!=0)return;
                initialized=true;
                uint count;
                if(nvmlDeviceGetCount_v2(out count)!=0)return;
                for(uint i=0;i<count;i++){
                    IntPtr device;
                    if(nvmlDeviceGetHandleByIndex_v2(i,out device)==0&&device!=IntPtr.Zero)devices.Add(device);
                }
            }catch(DllNotFoundException){}catch(EntryPointNotFoundException){}catch(BadImageFormatException){}
        }
        internal double? Read(){
            double? peak=null;
            try{
                foreach(IntPtr device in devices){
                    Rates rates;
                    if(nvmlDeviceGetUtilizationRates(device,out rates)==0&&rates.Gpu<=100)
                        peak=Math.Max(peak??0,rates.Gpu);
                }
            }catch(EntryPointNotFoundException){devices.Clear();}
            return peak;
        }
        public void Dispose(){
            if(initialized){
                initialized=false;
                try{nvmlShutdown();}catch(EntryPointNotFoundException){}
            }
        }
    }
}
