using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

internal static class FlowChecks {
    const int KiB=1024;
    static void Check(bool ok,string reason){
        if(!ok)throw new InvalidOperationException("TransferFlow: "+reason);
    }
    internal static void Run(){
        Policy();
        Readouts();
        Peaks();
        Frames();
        ChangeWhileWaiting();
    }
    static void Peaks(){
        var f=new TransferFlow();
        f.Begin(8);
        f.Report(0,0,0,0,0,0,0);
        Check(f.PeakWindow==0&&f.PeakPending==0,"尚未发放不能计入默认窗口");
        f.Configure(1024,true);
        f.Report(0,1,0,0,0,0,0);
        Check(f.PeakWindow==1&&f.Pending==1&&f.PeakPending==1,"让行运行峰值");
        f.Configure(1024,false);
        for(int i=0;i<4;i++)f.Observe(100,16*KiB);
        Check(f.Window==4&&f.PeakWindow==1&&f.AckMs==100,"仅估算不记录峰值");
        f.Report(4,3,3,0,0,400,300);
        f.Configure(64,true);
        f.Report(5,2,4,0,0,500,350);
        Check(f.PeakWindow==4&&f.PeakPending==3&&f.Pending==2&&f.Reused==4&&f.AckMs==100,
            "收窗后保留峰值，在途可暂时大于新窗口");
        f.Report(8,0,7,0,0,800,600);
        Check(f.Pending==0&&f.PeakPending==3&&f.Reused==7,"结束保留运行读数");

        f.Begin(8);
        Check(f.Pending==0&&f.PeakPending==0&&f.PeakWindow==0&&f.Reused==0&&f.AckMs==0,"新轮重置");
        f.Report(0,0,0,3,0,0,0);
        Check(f.PeakWindow==3&&f.Window==1,"对端发放和本地调度分离");
        f.Report(1,2,0,2,94,100,80);
        Check(f.PeakWindow==3&&f.PeakPending==2&&f.AckMs==94,"远端窗口和延迟");
        f.Begin(1);
        f.Report(0,1,0,0,0,0,0);
        f.Configure(4096,false);
        f.Report(1,0,0,0,25,100,90);
        Check(f.PeakWindow==1&&f.AckMs==25,"尾批确认不产生新窗口");
    }
    static void Policy(){
        var f=new TransferFlow();
        Check(!f.Active&&!f.Yielding&&f.RateKiB==512&&f.Window==2,"初始配置");
        f.Begin(32);
        f.Observe(120,24*KiB);
        Check(f.Active&&f.Window==2,"单次采样不扩窗");
        for(int i=0;i<6;i++){
            f.Configure(512,false);
            f.Observe(120,24*KiB);
        }
        Check(f.Window==4,"稳定往返扩窗，同配置刷新不重置");
        f.Observe(350,24*KiB);
        Check(f.Window==2&&f.Detail.Contains("确认突增"),"排队突增退让");
        f.Observe(1200,24*KiB);
        Check(f.Window==1&&f.Detail.Contains("确认过慢"),"长时间未确认");
        f.Observe(0,24*KiB);f.Observe(100,0);
        Check(f.Window==1,"缺测不扩窗");
        for(int i=0;i<12;i++)f.Observe(120,24*KiB);
        Check(f.Window==4,"确认恢复后逐步扩窗");

        f.Begin(32);
        for(int i=0;i<6;i++)f.Observe(120,96*KiB);
        Check(f.Window==2,"同往返大批次无需扩窗");
        f.Configure(256,false);
        for(int i=0;i<6;i++)f.Observe(120,8*KiB);
        Check(f.Window==2,"低带宽限制积压");
        f.Configure(int.MinValue,false);
        Check(f.RateKiB==64&&f.Window==1&&!f.Yielding,"下限");
        f.Configure(int.MaxValue,false);
        Check(f.RateKiB==4096&&f.Window==2,"上限");
        f.Configure(4096,true);
        f.Begin(16);
        for(int i=0;i<6;i++)f.Observe(100,KiB);
        Check(f.Yielding&&f.RateKiB==64&&f.Window==1&&f.Detail.Contains("让行"),"跨 Begin 保持让行");
        f.Configure(1024,false);
        Check(!f.Yielding&&f.RateKiB==1024&&f.Window==2,"解除让行");
        f.Observe(1200,24*KiB);
        f.Configure(512,false);
        Check(f.Window==1&&f.RateKiB==512,"降速不能解除慢确认造成的收窗");
        f.Observe(120,24*KiB);
        Check(f.Window==1,"调速后单次确认不能扩窗");
        f.Observe(120,24*KiB);
        Check(f.Window==2,"调速后确认稳定再恢复");
    }
    static void Readouts(){
        var f=new TransferFlow();
        f.Begin(16);
        Check(f.Status.Contains("确认—"),"缺测显示");
        f.Report(3,2,2,4,135,1000,750);
        string status=f.Status,detail=f.Detail;
        Check(status.Contains("3/16")&&status.Contains("在途2")&&status.Contains("窗口4")&&
            status.Contains("135 ms"),"进度与对端读数");
        Check(detail.Contains("复用2次")&&detail.Contains("节省25%")&&detail.Contains("512 KiB/s"),"累计节省");
        f.Report(3,2,2,4,135,1000,750);
        Check(f.Status==status&&f.Detail==detail&&f.Window==2&&f.RateKiB==512,"只读快照，重复上报不累计");
        f.Observe(45,24*KiB);
        f.Report(4,1,3,0,0,long.MaxValue,long.MaxValue/2);
        Check(f.Status.Contains("窗口2")&&f.Status.Contains("45 ms")&&f.Detail.Contains("节省50%"),"本地读数与大计数");
        f.Report(5,1,4,0,0,1,2);
        Check(f.Detail.Contains("节省0%"),"编码增长不虚报节省");
        f.Begin(8);
        Check(f.Status.Contains("0/8")&&f.Status.Contains("确认—")&&f.Detail.Contains("节省—"),"新轮清空读数");
        f.Configure(2048,true);
        f.Report(6,2,5,4,20,100,40);
        Check(f.Window==1&&f.RateKiB==64&&f.Yielding,"对端不能更改让行");
        Check(f.Status.Length<=40&&f.Detail.Length<=40,"监控行长度");
    }
    static Task Worker(Action action){
        return Task.Factory.StartNew(action,CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
    }
    static void Frames(){
        var f=new TransferFlow();
        f.Begin(8);
        using(var stop=new CancellationTokenSource(5000)){
            var watch=Stopwatch.StartNew();
            for(int i=0;i<4;i++){
                f.Pace(16*KiB,true,stop.Token);
                f.Pace(0,false,stop.Token);
                f.Pace(8*KiB,false,stop.Token);
            }
            long serial=watch.ElapsedMilliseconds;
            Check(serial>=180,"96 KiB 按默认额度应至少约 188 ms");
            f.Configure(4096,true);
            watch.Restart();
            Task.WaitAll(Worker(()=>f.Pace(8*KiB,true,stop.Token)),
                Worker(()=>f.Pace(8*KiB,false,stop.Token)));
            long parallel=watch.ElapsedMilliseconds;
            Check(parallel>=240,"并发收发必须合计限速，16 KiB 让行应至少约 250 ms");
            Console.WriteLine("flow 96 KiB @512: {0} ms, duplex 16 KiB @64: {1} ms",serial,parallel);
        }
    }
    static void ChangeWhileWaiting(){
        var f=new TransferFlow();
        f.Begin(4);
        f.Configure(256,false);
        using(var stop=new CancellationTokenSource(5000))
        using(var entered=new ManualResetEventSlim()){
            bool cancelled=false;
            Task frame=Worker(()=>{
                entered.Set();
                try{f.Pace(96*KiB,false,stop.Token);}
                catch(OperationCanceledException e){cancelled=e.CancellationToken==stop.Token;}
            });
            try{
                Check(entered.Wait(1500),"等待线程未启动");
                Thread.Sleep(50);
                f.Configure(4096,true);
                f.Report(1,1,0,0,0,100,90);
                Check(f.RateKiB==64&&f.Window==1&&!frame.Wait(420),"等待中降速须作用于当前整帧");
            }finally{
                stop.Cancel();
                Check(frame.Wait(1000),"取消未唤醒等待线程");
            }
            Check(cancelled,"传播调用方的取消令牌");
            try{
                f.Pace(1,true,stop.Token);
                Check(false,"预先取消仍然放行");
            }catch(OperationCanceledException e){Check(e.CancellationToken==stop.Token,"预先取消令牌");}
        }
        using(var stop=new CancellationTokenSource(600)){
            f.Pace(KiB,true,stop.Token);
        }
    }
}
