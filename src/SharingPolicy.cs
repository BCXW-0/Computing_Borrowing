using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// All policy changes originate on the provider's UI thread. A peer cannot raise limits.
internal sealed class Courtesy {
    [StructLayout(LayoutKind.Sequential)] struct LastInput {public uint size,tick;}
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput input);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
    [StructLayout(LayoutKind.Sequential)] struct Bounds {public int left,top,right,bottom;}
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h,out Bounds rect);
    internal readonly int Cpu,Gap;
    internal readonly bool YieldNow;
    internal readonly string Reason;
    internal Courtesy(int cpu,int gap,bool forced,bool auto,bool onBattery,bool otherInput,bool busy){
        Reason=forced?"机主已开启让行":!auto?"按手动设置运行":onBattery?"电池供电，已让行":
            busy?"系统繁忙，已让行":otherInput?"前台优先，已让行":"按设定上限运行";
        bool reduce=auto&&(onBattery||otherInput||busy);
        YieldNow=forced||reduce;
        Cpu=forced?1:reduce?Math.Min(3,cpu):cpu;
        Gap=forced?200:reduce?Math.Max(120,gap):gap;
    }
    internal static bool OtherInput(IntPtr window){
        var foreground=GetForegroundWindow();
        if(foreground==window)return false;
        // A full-screen game or presentation can be active even with no recent input.
        Bounds rect;
        if(foreground!=IntPtr.Zero&&foreground!=GetShellWindow()&&GetWindowRect(foreground,out rect)){
            var monitor=Screen.FromHandle(foreground).Bounds;
            if(rect.left<=monitor.Left&&rect.top<=monitor.Top&&rect.right>=monitor.Right&&rect.bottom>=monitor.Bottom)
                return true;
        }
        var last=new LastInput{size=8};
        return !GetLastInputInfo(ref last)||unchecked((uint)Environment.TickCount-last.tick)<5000u;
    }
}

internal sealed partial class Desk {
    readonly Stopwatch sessionTime=new Stopwatch(),elapsed=Stopwatch.StartNew();
    readonly System.Windows.Forms.Timer pulse=new System.Windows.Forms.Timer{Interval=250};

    ResourceMeter meter;
    ResourceSample sample;
    Receipt receipt;
    WorkLimits limits;
    GpuPacing pacing;
    int activeDevice,lastCpu,lastRam,lastVideo,lastGap,lastDuration,peakCommit;
    long sampleAt=-5000,startedSample=-5000,busyUntil;
    bool forced,sharing,sampling,meterClosed;
    string roleName,stopReason;
    int duration{get{return periods[timeChooser.SelectedIndex];}}
    bool gpuAllowed{get{return gpuChooser.SelectedIndex!=3;}}
    int videoBudget{get{return gpuAllowed?videoValues[vramChooser.SelectedIndex]:0;}}
    int memory{get{return memoryValues[ramChooser.SelectedIndex];}}
    Courtesy CurrentPolicy(){
        if(forced||!autoYield.Checked)
            return new Courtesy(cpu.Percent,gaps[gpuChooser.SelectedIndex],forced,false,false,false,false);
        bool battery=SystemInformation.PowerStatus.PowerLineStatus==PowerLineStatus.Offline;
        return new Courtesy(cpu.Percent,gaps[gpuChooser.SelectedIndex],forced,autoYield.Checked,
            battery,Courtesy.OtherInput(Handle),busyUntil>elapsed.ElapsedMilliseconds);
    }
    void ArmRound(bool provider,bool demo,int device,int count=1){
        stopReason=null;lastDuration=0;
        activeDevice=device;sharing=provider;
        var round=new Receipt(provider,demo,device);
        try{
            if(provider){
                var policyNow=CurrentPolicy();
                round.Flow.Configure(networkLimit,policyNow.YieldNow);
                lastCpu=policyNow.Cpu;lastRam=memory;lastVideo=videoBudget;lastGap=policyNow.Gap;
                limits=new WorkLimits(lastCpu,lastRam,gpuAllowed,lastVideo);
                if(device!=0){
                    pacing=new GpuPacing(lastGap);
                    limits.ConfigureWorker=pacing.Configure;
                }
                run=CancellationTokenSource.CreateLinkedTokenSource(limits.SafetyStop);
            }else run=new CancellationTokenSource();
        }catch{
            if(pacing!=null)pacing.Dispose();pacing=null;
            if(limits!=null)limits.Dispose();limits=null;sharing=false;
            throw;
        }
        isDemo=demo;taskPage=page;
        roleName=demo?"本机试跑":provider?"提供算力":"借用算力";
        receipt=round;roundCount=count;roundInputs=roundResults=null;
        detailsLink.Enabled=true;
        sessionTime.Restart();peakCommit=0;
        // Preserve the pre-existing total wall-clock cap, including invitation wait.
        lastDuration=provider?duration:240;run.CancelAfter(lastDuration*1000);
        ResetTraffic();RefreshReadouts();
    }
    void EndRound(bool success){
        sessionTime.Stop();receipt.Finish(success);
        if(limits!=null){
            try{peakCommit=limits.PeakMiB;}catch{peakCommit=0;}
            if(!String.IsNullOrEmpty(limits.Reason))Log(limits.Reason);
            limits.Dispose();limits=null;
        }
        if(pacing!=null){pacing.Dispose();pacing=null;}
        run.Dispose();run=null;sharing=false;
        FinishTraffic();RefreshNetworkLimit();RefreshReadouts();
    }
    void GuardStop(string why){
        if(run==null||run.IsCancellationRequested)return;
        stopReason=why;Log(why);Cancel();
    }
    void Adjust(bool changed){
        var rule=CurrentPolicy();
        int seconds=duration;
        if(sharing&&run!=null&&!run.IsCancellationRequested){
            long left=duration*1000L-sessionTime.ElapsedMilliseconds;
            seconds=(int)Math.Ceiling(Math.Max(0,left)/1000.0);
            if(left<=0){GuardStop("达到共享时限，已停止本轮。");return;}
            if(lastDuration!=duration){lastDuration=duration;run.CancelAfter((int)left);}
            if(activeDevice!=0&&!gpuAllowed){GuardStop("机主已关闭 GPU，停止本轮。");return;}
            // Configure is idempotent. A yield transition matters even if the
            // current CPU and GPU limits already meet the courtesy ceilings.
            receipt.Flow.Configure(networkLimit,rule.YieldNow);
            if(lastCpu!=rule.Cpu||lastRam!=memory||lastVideo!=videoBudget||lastGap!=rule.Gap){
                try{
                    if(pacing!=null)pacing.Set(rule.Gap);
                    limits.Update(rule.Cpu,memory,gpuAllowed,videoBudget);
                    lastCpu=rule.Cpu;lastGap=rule.Gap;lastRam=memory;lastVideo=videoBudget;
                    if(!changed&&!run.IsCancellationRequested)Log(rule.Reason+"。CPU 上限 "+lastCpu+"%。");
                }catch{GuardStop("资源设置未生效，停止本轮。");return;}
            }
            if(activeDevice!=0&&sample!=null&&sample.VramMiB.HasValue&&
                workerSample!=0&&limits.WorkerId==workerSample&&sample.VramMiB.Value>videoBudget){
                GuardStop("借算的专用显存读数超过警戒线，停止本轮。");return;
            }
        }
        bool verified=limits!=null&&limits.Confirmed(rule.Cpu,memory);
        reasonText.Text=rule.Reason+(verified?" · 已回读限额":"");
        policyText.Text="CPU ≤ "+rule.Cpu+"%    ·    "+(gpuAllowed?"GPU 间隔 "+rule.Gap+" ms":"GPU 已禁用");
        remainingTime.Text=sharing?"本轮剩余 "+seconds+" 秒   ·   "+memory+" MiB":"每轮最多 "+seconds+" 秒   ·   "+memory+" MiB";
        RefreshNetworkLimit();
        if(page==1&&run!=null&&sharing)caption.Text=rule.Reason+"。CPU ≤ "+rule.Cpu+"%"+
            (activeDevice!=0?"   ·   GPU 间隔 "+rule.Gap+" ms":"")+"   ·   剩余 "+seconds+" 秒";
    }
    int workerSample;
    void InstallMeter(){
        pulse.Tick+=(s,e)=>TickPolicy();
        Shown+=(s,e)=>{pulse.Start();TickPolicy();};
        FormClosed+=(s,e)=>{
            pulse.Dispose();
            meterClosed=true;
            var retiring=meter;
            if(retiring!=null)ThreadPool.QueueUserWorkItem(_=>retiring.Dispose());
        };
    }
    void TickPolicy(){
        if(sharing||page==4)Adjust(false);
        if(run!=null&&roundCount>1&&receipt.Flow.Active&&!run.IsCancellationRequested&&!progress.Saved)
            summary.Text="确认保存 "+receipt.Committed+"/"+roundCount+" 批   ·   计算与传输中";
        if(page==6&&run!=null)views[6].Invalidate();
        if(page==5&&run!=null)views[5].Invalidate();
        if(sampling||elapsed.ElapsedMilliseconds-startedSample<1000)return;
        if(run==null&&page!=1&&page!=4&&page!=5)return;
        Collect();
    }
    async void Collect(){
        if(sampling||meterClosed)return;
        sampling=true;startedSample=elapsed.ElapsedMilliseconds;
        var owner=limits;
        int pid=owner==null?0:owner.WorkerId;
        ResourceSample measurement=null;
        try{
            if(meter==null)meter=new ResourceMeter();
            measurement=await Task.Run(()=>meter.Read(pid));
        }catch{ /* Missing telemetry is unknown, never zero. */ }
        finally{sampling=false;}
        if(meterClosed||IsDisposed||Disposing)return;
        long now=elapsed.ElapsedMilliseconds;
        if(now-sampleAt>4000)points.Clear();
        sample=measurement;sampleAt=now;
        workerSample=owner==limits?pid:0;
        if(sample!=null&&(sample.SystemCpu>=75||sample.SystemGpu>=80))busyUntil=now+5000;
        if(sharing||page==4)Adjust(false);
        RecordSample(now);
    }
}
