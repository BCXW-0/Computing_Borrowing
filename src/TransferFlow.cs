using System;
using System.Diagnostics;
using System.Threading;

// 每轮一份。只有本机配置和本机收到的保存确认参与调度。
internal sealed class TransferFlow {
    const int MinRate=64,MaxRate=4096,MaxWindow=4;
    readonly object gate=new object();
    int rate=512,window=2;
    bool yielding;
    long lastTick;
    double credit;
    double meanMs,meanBytes;
    int stable,localAck;
    string reason="等待确认";

    // 对端报告只用于显示，不能放宽机主的限速或在途上限。
    int total,committed,pending,peakPending,peakWindow,reused,peerWindow,peerAck,savedPercent=-1;
    internal int RateKiB {get{lock(gate)return rate;}}
    internal int Window {get{lock(gate)return window;}}
    internal bool Yielding {get{lock(gate)return yielding;}}
    internal bool Active {get{lock(gate)return total>0;}}
    internal int Pending {get{lock(gate)return pending;}}
    internal int PeakPending {get{lock(gate)return peakPending;}}
    internal int PeakWindow {get{lock(gate)return peakWindow;}}
    internal int Reused {get{lock(gate)return reused;}}
    internal int AckMs {get{lock(gate)return peerAck>0?peerAck:localAck;}}

    // 低配额下限制并行批数，避免慢链路上积压过多未提交的结果。
    int WindowLimit {get{return rate<=128?1:rate<=256?2:rate<512?3:MaxWindow;}}
    void ResetPolicy(int initialWindow){
        lastTick=0;credit=0;
        meanMs=meanBytes=0;stable=0;
        window=Math.Min(initialWindow,WindowLimit);
        reason=yielding?"机主让行":WindowLimit==1?"带宽受限":window==1?"确认偏慢":"等待确认";
    }
    internal void Configure(int kibPerSecond,bool yieldNow){
        int next=yieldNow?MinRate:Math.Max(MinRate,Math.Min(MaxRate,kibPerSecond));
        lock(gate){
            if(rate==next&&yielding==yieldNow)return;
            // 解除单批带宽限制可恢复默认窗口。因慢确认收至 1 时仍须等稳定样本。
            int initial=WindowLimit==1?2:window;
            if(next<rate)initial=Math.Min(initial,2);
            rate=next;yielding=yieldNow;
            ResetPolicy(initial);
        }
    }
    internal void Begin(int total){
        lock(gate){
            this.total=Math.Max(0,total);
            issued=committed=pending=peakPending=peakWindow=reused=peerWindow=peerAck=localAck=0;
            savedPercent=-1;
            ResetPolicy(2);
        }
    }

    // 每个非空正文帧调用一次。收发共用同一份配额，换方向不能获得第二份额度。
    // 只扣已经过去的时间，不预订未来的额度，取消大帧不会拖住下一帧。
    internal void Pace(int bytes,bool sending,CancellationToken stop){
        double left=bytes;
        while(left>0){
            stop.ThrowIfCancellationRequested();
            int wait;
            lock(gate){
                long now=Stopwatch.GetTimestamp();
                double perSecond=rate*1024.0;
                if(lastTick!=0){
                    // 保留计时器唤醒误差，空闲时最多积累 1/32 秒的额度。
                    credit=Math.Min(perSecond/32,credit+(now-lastTick)*perSecond/Stopwatch.Frequency);
                }
                lastTick=now;
                double used=Math.Min(left,credit);
                left-=used;credit-=used;
                if(left<=0)return;
                wait=(int)Math.Ceiling(Math.Min(25,1000*left/perSecond));
            }
            // 锁外等待，降速在下一小段生效，取消无需等到超时。
            if(stop.CanBeCanceled)stop.WaitHandle.WaitOne(wait);
            else Thread.Sleep(wait);
        }
    }

    internal void Observe(int ackMs,int bytes){
        if(ackMs<=0||bytes<=0)return;
        lock(gate){
            localAck=ackMs;peerAck=0;
            if(WindowLimit==1)return;
            // 应用往返包含保存耗时。相对近期水平突增时先退让，不把排队误判为可用带宽。
            bool spike=meanMs>0&&ackMs>meanMs*2&&ackMs-meanMs>80;
            meanMs=meanMs==0?ackMs:(3*meanMs+ackMs)/4;
            meanBytes=meanBytes==0?bytes:(3*meanBytes+bytes)/4;
            if(ackMs>=800||spike){
                window=ackMs>=800?1:Math.Max(1,window/2);
                stable=0;reason=ackMs>=800?"确认过慢":"确认突增";
                return;
            }

            // 一批等待确认时，按机主带宽预算估计还能传几批。往返很长时限制积压。
            double batches=rate*1024.0*meanMs/(1000*meanBytes);
            int target=1+(int)Math.Ceiling(Math.Min(MaxWindow-1,batches));
            target=Math.Min(target,WindowLimit);
            if(meanMs>=400)target=Math.Min(target,2);
            if(target>window){
                // 连续两份样本支持才多放行一批，收缩则立即执行。
                if(++stable<2){reason="观察往返";return;}
                window++;reason="平稳扩窗";
            }else{
                window=target;
                reason=meanMs>=400?"确认偏慢":window==WindowLimit&&window<MaxWindow?"带宽受限":
                    window>2?"并行等确认":"往返较短";
            }
            stable=0;
        }
    }

    // Host writer can advance while the result reader is blocked on the network.
    int issued;
    internal void UploadStarted(int count){
        lock(gate){
            issued=Math.Min(count,total);
            pending=Math.Max(0,issued-committed);
            peakPending=Math.Max(peakPending,pending);
        }
    }
    internal void Report(int committed,int pending,int reused,int peerWindow,int ackMs,long rawBytes,long codedBytes){
        lock(gate){
            this.committed=Math.Max(0,Math.Min(total,committed));
            this.pending=Math.Max(0,Math.Min(total-this.committed,Math.Max(pending,issued-this.committed)));
            this.reused=Math.Max(0,Math.Min(total,reused));
            this.peerWindow=peerWindow>=1&&peerWindow<=MaxWindow?peerWindow:0;
            peakPending=Math.Max(peakPending,this.pending);
            // 只采计收到的发放记录，或提供端实际运行期间的窗口。
            // 最后一批确认后的策略估计不会再发放，也不能抬高峰值。
            if(total>0&&this.peerWindow>0)peakWindow=Math.Max(peakWindow,this.peerWindow);
            else if(this.committed<total&&(this.pending>0||this.committed>0))
                peakWindow=Math.Max(peakWindow,window);
            peerAck=Math.Max(0,ackMs);
            savedPercent=rawBytes<=0||codedBytes<0?-1:
                (int)(100m*Math.Max(0L,rawBytes-codedBytes)/rawBytes);
        }
    }
    static string Count(int n){return n>9999?"9999+":n.ToString();}
    internal string Status {
        get{
            lock(gate){
                if(total==0)return "等待传输";
                int ms=peerAck>0?peerAck:localAck;
                return "已存"+Count(committed)+"/"+Count(total)+" · 在途"+Count(pending)+
                    (peerWindow>0?" · 对端窗口"+peerWindow:" · 窗口"+window)+
                    " · 确认"+(ms>0?Count(ms)+" ms":"—");
            }
        }
    }
    internal string Detail {
        get{
            lock(gate){
                return "权重复用"+Count(reused)+"次 · 节省"+(savedPercent<0?"—":savedPercent+"%")+
                    " · 限速"+rate+" KiB/s · "+(peerWindow>0&&!yielding?"对端调度":reason);
            }
        }
    }
}
