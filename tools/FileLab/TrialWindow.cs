using System;
using System.Diagnostics;
using System.Threading;

// The monotonic deadline cannot be extended by changing the wall clock.
internal sealed class TrialWindow:IDisposable {
    readonly CancellationTokenSource scope;
    readonly DateTime expires;
    readonly Stopwatch lifetime=Stopwatch.StartNew();
    readonly TimeSpan remaining;
    internal CancellationToken Token { get { return scope.Token; } }
    internal TrialWindow(byte[] request,CancellationToken parent){
        parent.ThrowIfCancellationRequested();
        Session.ValidateRequest(request);
        expires=new DateTime(BitConverter.ToInt64(request,4),DateTimeKind.Utc);
        remaining=expires-DateTime.UtcNow;
        if(remaining>TimeSpan.FromSeconds(120))remaining=TimeSpan.FromSeconds(120);
        scope=CancellationTokenSource.CreateLinkedTokenSource(parent);
        scope.CancelAfter(Math.Max(0,(int)remaining.TotalMilliseconds));
    }
    internal void Check(){
        Token.ThrowIfCancellationRequested();
        if(DateTime.UtcNow>=expires||lifetime.Elapsed>=remaining){
            scope.Cancel();
            throw new OperationCanceledException(Token);
        }
    }
    public void Dispose(){scope.Dispose();}
}

// Three quiet samples to resume. Missing telemetry and hard limits stop this round.
internal sealed class LoadGate {
    uint previous;
    bool sampled;
    int hot,quiet;
    internal bool Paused {get;private set;}
    internal bool Update(bool valid,uint activity,uint wattsMw,uint degrees,ulong free){
        if(!valid||activity>100||wattsMw==0||wattsMw>=180000||degrees==0||degrees>=75)
            throw new InvalidOperationException("GPU telemetry or limit");
        bool rising=sampled&&activity>previous+25;
        bool pressure=(activity>=90&&(degrees>=70||wattsMw>=155000||free<13UL*1073741824))||
            (degrees>=72&&wattsMw>=160000)||(rising&&(wattsMw>=135000||degrees>=68));
        previous=activity;sampled=true;
        if(pressure){
            hot++;quiet=0;
            if(hot>=2||rising||degrees>=74||wattsMw>=175000)Paused=true;
        }else{
            hot=0;
            if(degrees<71&&wattsMw<150000&&!rising)quiet++;else quiet=0;
            if(quiet>=3)Paused=false;
        }
        return !Paused;
    }
    readonly Stopwatch interval=Stopwatch.StartNew();
    internal void Before(Action check){
        check();
        if(sampled&&!Paused&&interval.ElapsedMilliseconds<100)return;
        for(;;){
            check();
            bool valid=FileGpu.Idle(true);
            check();
            interval.Restart();
            if(Update(valid,FileGpu.Activity,FileGpu.Power,FileGpu.Degrees,FileGpu.Free))return;
            for(int i=0;i<10;i++){check();Thread.Sleep(20);}
        }
    }
}
