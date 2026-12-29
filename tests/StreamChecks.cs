#if LAB
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;

// 只在 LAB 中运行。两个端点使用不同的回执、时限和取消源。
internal static class StreamChecks {
    enum Case { Distinct, Reuse, BadPin, BadTicket, ChangedCount, Short, NonFinite,
                SaveFailure, StopHost, Deadline, MissingReceipt }

    sealed class Failure : Exception {
        internal Failure(string message):base(message){}
    }
    static void Check(bool ok,string message){
        if(!ok)throw new Failure(message);
    }
    static void NoInvite(string text){
        Check(text==null||(!text.Contains("JS23-")&&!text.Contains("JS21-")),"日志或回执包含邀请");
    }
    // 不把实际邀请、异常正文或会话日志交给 Tests.Main。
    static Exception Attempt(Action action){
        try{action();return null;}
        catch(Failure){throw;}
        // 保留 SslStream 抛出的认证异常，内部的 Schannel 错误可能只是 Win32Exception。
        catch(Exception e){return e;}
    }
    static string Kind(Exception e){return e==null?"正常返回":e.GetType().Name;}
    static bool BadInput(Exception e){
        return e is ArgumentException||e is InvalidDataException||e is FormatException;
    }
    static bool Disconnected(Exception e){
        return e is IOException||e is InvalidDataException||e is SocketException||
               e is OperationCanceledException||e is ObjectDisposedException||e is AuthenticationException;
    }

    // 构造仅供解析的无效凭据。这里没有监听器，也不对这些地址发起连接。
    static void InvalidCode(string code){
        Check(BadInput(Attempt(()=>Session.BatchCount(code))),"批数解析接受了无效邀请");
        Check(BadInput(Attempt(()=>Session.Destination(code))),"地址解析接受了无效邀请");
    }
    static void Boundaries(string output){
        InvalidCode(null);InvalidCode("");InvalidCode("JS23-"+new string('!',96));
        byte[] b=new byte[71];
        b[0]=127;b[3]=1;b[4]=1;
        string old="JS21-"+Convert.ToBase64String(b,0,70);
        Check(Session.BatchCount(old)==1,"单批协议兼容性");
        InvalidCode("JS23-"+old.Substring(5));
        foreach(byte n in new byte[]{0,1,101,255}){
            b[70]=n;InvalidCode("JS23-"+Convert.ToBase64String(b));
        }
        b[70]=2;InvalidCode("JS21-"+Convert.ToBase64String(b));
        b[4]=0;InvalidCode("JS23-"+Convert.ToBase64String(b));
        b[4]=1;b[0]=203;b[1]=0;b[2]=113;
        InvalidCode("JS23-"+Convert.ToBase64String(b));
        foreach(int n in new[]{0,1,101}){
            using(var stop=new CancellationTokenSource(3000)){
                var error=Attempt(()=>Session.HostMany(IPAddress.Loopback,n,
                    i=>{throw new Failure("非法批数仍加载输入");},output,
                    s=>{if(s!=null)throw new Failure("非法批数仍发布邀请");},NoInvite,stop.Token));
                Check(BadInput(error),"未拒绝非法批数 "+n);
            }
        }
    }

    // 每批首列编码序号，末列编码权重版本。不同 W 只有最后一个 float 不同。
    // 小整数乘加可精确表示，独立计算全部参考结果。
    static int X(int batch,int row,int k){
        return k==0?batch+1:k==31?1:(row*5+k*7+batch)%13-6;
    }
    static int W(int version,int k,int col){
        if(col==0)return k==0?1:0;
        if(col==15)return k==31?version+1:0;
        return (k*11+col*3)%13-6;
    }
    static byte[] Tensor(int batch,int version){
        var values=new float[4608];
        for(int i=0;i<4096;i++)values[i]=X(batch,i/32,i%32);
        for(int i=0;i<512;i++)values[4096+i]=W(version,i/16,i%16);
        var bytes=new byte[values.Length*4];
        Buffer.BlockCopy(values,0,bytes,0,bytes.Length);
        return bytes;
    }
    static void Verify(byte[] result,int batch,int version){
        Check(result.Length==8192,"成果长度错误");
        for(int i=0;i<2048;i++){
            int sum=0;
            for(int k=0;k<32;k++)sum+=X(batch,i/16,k)*W(version,k,i%16);
            if(BitConverter.ToSingle(result,4*i)!=Math.Max(0,sum))
                throw new Failure("成果数值或批次错误，批号 "+batch+"，元素 "+i);
        }
    }

    // 只新建测试标记。嵌套放置同扩展名文件，不影响其他测试对顶层残留的检查。
    static void Mark(string path){
        using(var f=File.Open(path,FileMode.CreateNew,FileAccess.Write))f.WriteByte(93);
    }
    static void Kept(string path){
        Check(File.Exists(path)&&File.ReadAllBytes(path).SequenceEqual(new byte[]{93}),"哨兵被改动");
    }
    sealed class Sentinels {
        readonly string top,nested;
        readonly string[] before;
        static string[] Entries(){
            return Directory.GetFileSystemEntries(StageRoot.Location).OrderBy(s=>s,StringComparer.Ordinal).ToArray();
        }
        internal Sentinels(){
            Check(StageRoot.Location==Path.Combine(Tests.dir,"provider"),"未使用 LAB 暂存区");
            using(new StageRoot()){}
            string id=Guid.NewGuid().ToString("N");
            top=Path.Combine(StageRoot.Location,id+".keep");
            nested=Path.Combine(StageRoot.Location,id,id+".jsc");
            Directory.CreateDirectory(Path.GetDirectoryName(nested));
            Mark(top);Mark(nested);before=Entries();
        }
        internal void Verify(){
            Kept(top);Kept(nested);
            Check(Entries().SequenceEqual(before),"暂存目录有残留或原有条目消失");
        }
    }

    static void Refuse(string code,Consent permission){
        var r=new Receipt(true,false,0);
        using(var stop=new CancellationTokenSource(3000)){
            var error=Attempt(()=>Session.Provide(code,permission,0,NoInvite,stop.Token,null,r));
            Check(error is UnauthorizedAccessException,"缺少授权或重复授权未拒绝，"+Kind(error));
            Check(r.Committed==0&&r.SentBytes==0&&r.ReceivedBytes==0&&r.Rows().All(x=>x.Level!=1),
                  "未授权会话已产生流量或成功记录");
        }
    }

    sealed class Round {
        readonly Case scenario;
        readonly int count;
        readonly string output;
        readonly Receipt host=new Receipt(false,false,0),provider=new Receipt(true,false,0);
        readonly List<byte[]> inputs=new List<byte[]>();
        readonly TaskCompletionSource<string> ready=new TaskCompletionSource<string>();
        string[] paths;
        bool withdrawn,acknowledged;

        internal Round(Case scenario,string folder){
            this.scenario=scenario;
            count=Complete?4:Interrupt?100:2;
            output=Path.Combine(folder,scenario.ToString());
            if(scenario==Case.SaveFailure)Mark(output);
            else Directory.CreateDirectory(output);
        }
        bool Complete {get{return scenario==Case.Distinct||scenario==Case.Reuse;}}
        bool Interrupt {get{return scenario==Case.StopHost||scenario==Case.Deadline;}}
        bool RejectPair {get{return scenario==Case.BadPin||scenario==Case.BadTicket||scenario==Case.ChangedCount;}}
        int Version(int batch){return scenario==Case.Distinct?batch:batch/2;}
        byte[] Load(int index){
            Check(index==inputs.Count&&index<count,"加载顺序或次数错误");
            Check(index-provider.Committed<(Interrupt?1:4),"超出机主允许的在途批数");
            byte[] data=Tensor(index,Version(index));
            if(scenario==Case.Short)Array.Resize(ref data,data.Length-4);
            if(scenario==Case.NonFinite)Buffer.BlockCopy(BitConverter.GetBytes(float.NaN),0,data,data.Length-4,4);
            inputs.Add(data);
            return data;
        }
        void Ready(string code){
            if(code==null){withdrawn=true;return;}
            Check(ready.TrySetResult(code),"重复发出邀请");
        }
        string Invitation(){
            string code=ready.Task.Result;
            Check(code.StartsWith("JS23-",StringComparison.Ordinal)&&Session.BatchCount(code)==count&&
                  Session.Destination(code).Equals(IPAddress.Loopback),"邀请的版本、批数或回环地址错误");
            if(!RejectPair)return code;
            // 只修改指纹、一次性凭据或已声明批数，绝不修改地址和端口。
            var raw=Convert.FromBase64String(code.Substring(5));
            try{
                raw[scenario==Case.BadPin?6:scenario==Case.BadTicket?38:70]^=1;
                string changed="JS23-"+Convert.ToBase64String(raw);
                Check(Session.Destination(changed).Equals(IPAddress.Loopback),"测试地址越界");
                return changed;
            }finally{Cipher.Zero(raw);}
        }
        void Progress(Phase phase){
            if(phase!=Phase.Saved)return;
            Check(provider.Committed==count&&host.Committed==count,"未全部提交就报告保存成功");
            Check(host.Rows()[6].Level!=1&&provider.Rows()[6].Level!=1,"提前确认清理");
            acknowledged=true;
            if(scenario==Case.MissingReceipt)throw new OperationCanceledException();
        }
        void AwaitCommit(int target,Task owner,Task peer){
            Check(SpinWait.SpinUntil(()=>provider.Committed>=target||owner.IsCompleted||peer.IsCompleted,15000)
                  &&provider.Committed>=target&&provider.Committed<count,"没有观察到中间提交");
        }
        void Drive(Task owner,Task peer,CancellationTokenSource left,CancellationTokenSource right){
            if(!Interrupt&&scenario!=Case.Reuse)return;
            AwaitCommit(1,owner,peer);
            Check(host.Flow.Active&&provider.Flow.Active,"传输状态未激活");
            if(scenario==Case.Reuse){
                provider.Flow.Configure(4096,true);
                Check(provider.Flow.Detail.Contains("64 KiB/s")&&provider.Flow.Detail.Contains("让行")
                      &&provider.Flow.Status.Contains("窗口1"),"机主让行未压低带宽和窗口");
                AwaitCommit(2,owner,peer);
                provider.Flow.Configure(4096,false);
                Check(provider.Flow.Detail.Contains("4096 KiB/s")&&!provider.Flow.Detail.Contains("让行"),
                      "恢复后仍在让行");
            }else{
                // 只停止一端，另一端必须自行感知断线。不能用共享超时掩盖阻塞。
                if(scenario==Case.StopHost)left.Cancel();
                else right.CancelAfter(80);
            }
        }
        void Outcomes(Exception a,Exception b,WorkLimits limits){
            string reason="，发起端 "+Kind(a)+"，提供端 "+Kind(b);
            Check(withdrawn,"首个连接未撤销邀请");
            Check(limits.WorkerId==0,"存在未退出的计算进程");
            Check(inputs.All(x=>x.All(v=>v==0)),"加载器交出的数组未清零");
            if(Complete){
                Check(a==null&&b==null&&acknowledged&&inputs.Count==count,"未完成全部批次"+reason);
                Check(limits.PeakMiB>0&&limits.Reason.Length==0,"未经过受控 CPU 工作进程");
                Check(host.SentBytes>0&&host.ReceivedBytes>0&&host.SentBytes==provider.ReceivedBytes&&
                      host.ReceivedBytes==provider.SentBytes,"两端应用层收发统计不对称");
                return;
            }
            Check(paths==null&&Disconnected(b),"异常轮次未中止"+reason);
            if(RejectPair){
                Check(inputs.Count==0&&limits.PeakMiB==0,"配对失败后仍派发任务"+reason);
                if(scenario==Case.BadPin){
                    // 客户端必须拒认证书。服务端有时只能观察到 Schannel 的本机错误。
                    Check(b is AuthenticationException&&(Disconnected(a)||a is System.ComponentModel.Win32Exception),
                          "指纹错误未导致预期的 TLS 握手失败"+reason);
                    Check(provider.SentBytes==0&&host.SentBytes==0,"指纹失败后仍发送应用数据");
                }
                if(scenario==Case.BadTicket)Check(a is AuthenticationException,"未拒绝错误凭据"+reason);
                if(scenario==Case.ChangedCount)Check(a is InvalidDataException,"未拒绝批数篡改"+reason);
            }else if(scenario==Case.Short||scenario==Case.NonFinite){
                Check(BadInput(a)&&inputs.Count==1&&limits.PeakMiB==0,"非法输入未在计算前拒绝"+reason);
            }else if(scenario==Case.SaveFailure){
                Check(a is IOException&&limits.PeakMiB>0,"没有在本地保存步骤失败"+reason);
            }else{
                Check(Disconnected(a),"断线处理异常"+reason);
                if(Interrupt)Check(provider.Committed>0&&host.Committed<count,"未在部分完成时停止");
                else Check(acknowledged&&b is OperationCanceledException,"未能在保存后、清理回执前断开"+reason);
            }
        }
        void Evidence(Receipt r,bool providing){
            r.Finish(Complete);
            var rows=r.Rows();
            Check(rows.Length==7&&rows.All(x=>x.Level!=0&&!String.IsNullOrEmpty(x.Name)&&
                  !String.IsNullOrEmpty(x.State)&&!String.IsNullOrEmpty(x.Detail)),"回执项目不完整");
            foreach(var row in rows)NoInvite(row.Name+row.State+row.Detail);
            NoInvite(r.Flow.Status);NoInvite(r.Flow.Detail);
            bool saved=Complete||scenario==Case.MissingReceipt;
            Check(Interrupt?r.Committed>0&&r.Committed<count:r.Committed==(saved?count:0),"本端提交数错误");
            Check(rows[1].Level==(saved?1:2)&&rows[6].Level==(Complete?1:2),"保存或清理回执误报");
            if(RejectPair){
                Check(rows.All(x=>x.Level!=1),"配对失败仍有成功记录");
                return;
            }
            string local="本机核验",remote="对方报告";
            Check(rows[0].Level==1&&rows[0].State==local&&rows[4].Level==3,"配对证据或 CPU 显存标记错误");
            Check(rows[1].Detail.Contains(r.Committed+"/"+count),"回执批次进度错误");
            if(saved)Check(rows[1].State==(providing?remote:local),"保存证据来源错误");
            if(Complete){
                Check(rows[6].State==(providing?"已发送":"已核验"),"回执交付来源错误");
                Check(r.Flow.Active&&r.Flow.Status.Contains(count+"/"+count)&&r.Flow.Status.Contains("在途0")&&
                      r.Flow.Detail.Contains(scenario==Case.Reuse?"复用2次":"复用0次"),"最终传输统计错误");
                foreach(int i in new[]{2,3,5})
                    Check(rows[i].Level==1&&rows[i].State==(providing?local:remote),"清理证据来源错误");
            }else if(!providing){
                Check(rows[2].Level==2&&rows[3].Level==2&&rows[5].Level==2,"缺少回执仍确认对端清理");
            }else{
                if(Interrupt||scenario==Case.SaveFailure||saved)
                    Check(rows[5].Level==1&&rows[5].State==local&&rows[5].Detail.Contains("中止"),"中断后未复查暂存路径");
                if(Interrupt)Check(rows[2].Level==2&&rows[3].Level==2,"部分执行误报全部清零");
                if(saved)Check(rows[2].Level==1&&rows[3].Level==1,"断线丢失了已核验的本机清理事实");
            }
        }
        void Results(){
            Check(provider.Committed<=host.Committed&&host.Committed<=inputs.Count,"确认数超过实际提交或加载数");
            if(scenario==Case.SaveFailure){Kept(output);return;}
            var files=Directory.GetFiles(output,"*.jsr");
            Check(files.Length==host.Committed&&Directory.GetFileSystemEntries(output).Length==files.Length,
                  "成果缺失、重复或存在未提交文件");
            if(Complete)Check(paths!=null&&paths.Length==count,"未返回全部成果路径");
            var seen=new HashSet<int>();
            foreach(string path in files){
                byte[] bytes=File.ReadAllBytes(path);
                Check(bytes.Length==8192,"成果长度错误");
                int index=(int)BitConverter.ToSingle(bytes,0)-1;
                Check(index>=0&&index<files.Length&&seen.Add(index),"成果重复或缺失前序批次");
                if(Complete)Check(String.Equals(paths[index],path,StringComparison.OrdinalIgnoreCase),"返回路径顺序错误");
                Verify(bytes,index,Version(index));
            }
        }
        internal long Execute(Sentinels guard,Consent consent,Consent used,CancellationToken budget){
            using(var left=CancellationTokenSource.CreateLinkedTokenSource(budget))
            using(var right=CancellationTokenSource.CreateLinkedTokenSource(budget))
            using(var limits=new WorkLimits(5,512,false,0)){
                left.CancelAfter(40000);right.CancelAfter(40000);
                provider.Flow.Configure(Interrupt||scenario==Case.Reuse?64:4096,false);
                var owner=Task.Run(()=>Attempt(()=>paths=Session.HostMany(IPAddress.Loopback,count,Load,output,
                    Ready,NoInvite,left.Token,null,host)));
                Task done=owner;
                try{
                    int first=Task.WaitAny(new Task[]{ready.Task,owner},15000);
                    Check(first==0,"等待邀请失败"+(first==1?"，"+Kind(owner.Result):"，超时"));
                    string code=Invitation();
                    if(scenario==Case.Distinct){
                        Refuse(code,new Consent(false,true));Refuse(code,new Consent(true,false));
                        Refuse(code,new Consent(false,false));
                    }
                    if(used!=null)Refuse(code,used);
                    guard.Verify();
                    var peer=Task.Run(()=>Attempt(()=>Session.Provide(code,consent,0,NoInvite,right.Token,
                        Progress,provider,limits)));
                    done=Task.WhenAll(owner,peer);
                    Drive(owner,peer,left,right);
                    Check(done.Wait(Interrupt?6000:20000),"双端未按时退出");
                    Check(!budget.IsCancellationRequested&&left.IsCancellationRequested==(scenario==Case.StopHost)&&
                          right.IsCancellationRequested==(scenario==Case.Deadline),"取消来源或截止时间错误");
                    Outcomes(owner.Result,peer.Result,limits);
                    Evidence(host,false);Evidence(provider,true);
                    Results();
                    return host.SentBytes;
                }finally{
                    left.Cancel();right.Cancel();
                    Check(done.Wait(6000),"取消后任务仍未退出");
                    guard.Verify();
                }
            }
        }
    }
    static void Suite(CancellationToken budget){
        string folder=Path.Combine(Tests.dir,"stream-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var guard=new Sentinels();
        Boundaries(folder);
        var used=new Consent(true,true);
        long baseline=0;
        foreach(Case scenario in Enum.GetValues(typeof(Case))){
            Check(!budget.IsCancellationRequested,"流式验收总时限已到");
            try{
                long sent=new Round(scenario,folder).Execute(guard,
                    scenario==Case.Distinct?used:new Consent(true,true),scenario==Case.Reuse?used:null,budget);
                if(scenario==Case.Distinct)baseline=sent;
                if(scenario==Case.Reuse){
                    Check(baseline-sent>=1024,"两次复用未减少相应的实际传输量");
                    Console.WriteLine("四批发起端发送量，逐批换权重 {0} B，复用两次 {1} B",baseline,sent);
                }
            }catch(Exception e){
                var cause=e.GetBaseException();
                throw new Failure(scenario+"，"+(cause is Failure?cause.Message:Kind(cause)));
            }
        }
    }
    internal static void Run(){
        // 包住同步回调、取消和资源释放。即使被测代码卡住也不会挂死总验收。
        try{
            using(var budget=new CancellationTokenSource(100000)){
                var token=budget.Token;
                Check(Task.Run(()=>Suite(token)).Wait(106000),"流式验收取消后未退出");
            }
        }
        catch(AggregateException e){
            var cause=e.GetBaseException();
            throw new Failure("流式验收失败，"+(cause is Failure?cause.Message:Kind(cause)));
        }
    }
}
#endif
