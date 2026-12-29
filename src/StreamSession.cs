using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

internal static partial class Session {
    const int XBytes=16384, WeightBytes=2048, MaxWindow=4;
    const byte Hello=0x23, InputBlock=0x49, ResultBlock=0x4f, Commit=0x43, Credit=0x57, Proof=0x52;
    static byte[] U16(int n){return BitConverter.GetBytes(checked((ushort)n));}
    static int Read16(Stream s){return BitConverter.ToUInt16(Compute.Read(s,2),0);}
    static byte[] Context(byte[] id,int index,byte[] raw){
        // Both endpoints derive the same authenticated context, including the
        // exact weight version, even if the wire frame omitted unchanged W.
        return Hash(id.Concat(new[]{(byte)index}).Concat(Hash(raw)).ToArray());
    }
    static byte[] Extend(byte[] chain,int index,byte[] digest){
        return Hash(chain.Concat(new[]{(byte)index}).Concat(digest).ToArray());
    }
    static void ValidateProof(Stream wire,int total,byte[] id,byte[] chain,int device){
        Compute.Require(wire.ReadByte()==Proof&&wire.ReadByte()==total&&Equal(Compute.Read(wire,32),id)
            &&Equal(Compute.Read(wire,32),chain));
        RequireReceipt(Compute.Read(wire,4),device);
    }
    static byte[] Slice(byte[] data,int start,int length){
        var result=new byte[length];Buffer.BlockCopy(data,start,result,0,length);return result;
    }
    static string InviteMany(IPEndPoint endpoint,byte[] fingerprint,byte[] ticket,int count){
        byte[] b=new byte[71];
        try{
            endpoint.Address.GetAddressBytes().CopyTo(b,0);U16(endpoint.Port).CopyTo(b,4);
            fingerprint.CopyTo(b,6);ticket.CopyTo(b,38);b[70]=(byte)count;
            return "JS23-"+Convert.ToBase64String(b);
        }finally{Cipher.Zero(b);}
    }
    internal static string[] HostMany(IPAddress bind,int count,Func<int,byte[]> load,string output,
        Action<string> ready,Action<string> log,CancellationToken stop,Action<Phase> report=null,Receipt receipt=null){
        if(!IsPrivate(bind)||count<2||count>100||load==null)throw new ArgumentException();
        stop.ThrowIfCancellationRequested();
        var listener=new TcpListener(bind,0){ExclusiveAddressUse=true};
        var ticket=Cipher.Random(32);
        try{
            using(var owner=new RSACng(3072))
            using(var cert=Certificate())
            using(var expiry=CancellationTokenSource.CreateLinkedTokenSource(stop)){
                Compute.Require(owner.Key.IsEphemeral);
                expiry.CancelAfter(180000);listener.Start(1);
                log("本轮 "+count+" 批，等待机主确认。邀请有效期 3 分钟。");
                ready(InviteMany((IPEndPoint)listener.LocalEndpoint,Hash(cert.RawData),ticket,count));
                TcpClient socket;
                using(expiry.Token.Register(listener.Stop))socket=listener.AcceptTcpClient();
                listener.Stop();
                using(socket)
                using(var scope=CancellationTokenSource.CreateLinkedTokenSource(stop))
                using(scope.Token.Register(socket.Close)){
                    scope.CancelAfter(240000);ready(null);
                    Configure(socket);
                    if(!IsPrivate(((IPEndPoint)socket.Client.RemoteEndPoint).Address))throw new UnauthorizedAccessException();
                    using(var tls=new SslStream(socket.GetStream(),false)){
                        tls.AuthenticateAsServer(cert,false,SslProtocols.None,false);Guard(tls);
                        return ServeBatches(tls,owner,ticket,count,load,output,scope,log,report,receipt);
                    }
                }
            }
        }finally{listener.Stop();Cipher.Zero(ticket);}
    }
    static void ProvideMany(IPAddress ip,string code,Consent consent,int backend,Action<string> log,
        CancellationToken stop,Action<Phase> report,Receipt receipt,WorkLimits limits){
        byte[] b=Decode(code),pin=Slice(b,6,32),ticket=Slice(b,38,32);
        int port=BitConverter.ToUInt16(b,4),count=b[70];
        Cipher.Zero(b);
        try{
            using(var scope=CancellationTokenSource.CreateLinkedTokenSource(stop,
                limits==null?CancellationToken.None:limits.SafetyStop))
            using(var root=new StageRoot())
            using(var socket=new TcpClient(AddressFamily.InterNetwork))
            using(scope.Token.Register(socket.Close)){
                scope.CancelAfter(240000);
                var permit=new StageRoot.BatchPermit(root,consent,count,scope.Token);
                Configure(socket);
                if(!socket.ConnectAsync(ip,port).Wait(12000))throw new TimeoutException();
                using(var tls=new SslStream(socket.GetStream(),false,(s,c,chain,err)=>c!=null&&Equal(pin,Hash(c.GetRawCertData())))){
                    tls.AuthenticateAsClient("JieSuan",null,SslProtocols.None,false);Guard(tls);
                    SupplyBatches(tls,ticket,count,backend,permit,scope,log,report,receipt,limits);
                }
            }
        }finally{Cipher.Zero(ticket);}
    }

    static string[] ServeBatches(SslStream tls,RSACng owner,byte[] ticket,int count,Func<int,byte[]> load,string output,
        CancellationTokenSource scope,Action<string> log,Action<Phase> report,Receipt receipt){
        receipt=receipt??new Receipt(false,false,0);
        var wire=receipt.Track(tls,false);
        byte[] auth=Compute.Read(wire,32);
        try{if(!Equal(auth,ticket))throw new AuthenticationException();}
        finally{Cipher.Zero(auth);}
        Compute.Require(wire.ReadByte()==Hello&&wire.ReadByte()==count);
        int device=wire.ReadByte();
        Compute.Require(device>=0&&device<Backends.Length);
        var id=Cipher.Random(32);
        Compute.Write(wire,new byte[]{Hello,(byte)count},id,owner.ExportParameters(false).Modulus);
        var round=new StreamRound(wire,scope,receipt,false,device,id,count,log,report);
        return round.ReceiveResults(owner,load,output);
    }
    static void SupplyBatches(SslStream tls,byte[] ticket,int count,int backend,StageRoot.BatchPermit permit,
        CancellationTokenSource scope,Action<string> log,Action<Phase> report,Receipt receipt,WorkLimits limits){
        receipt=receipt??new Receipt(true,false,backend);
        var wire=receipt.Track(tls,true);
        Compute.Write(wire,ticket,new byte[]{Hello,(byte)count,(byte)backend});
        Compute.Require(wire.ReadByte()==Hello&&wire.ReadByte()==count);
        var id=Compute.Read(wire,32);var pub=Compute.Read(wire,384);
        var round=new StreamRound(wire,scope,receipt,true,backend,id,count,log,report);
        round.ProvideResults(permit,pub,limits);
    }

    // Each session owns its own state. SslStream has a single reader and one
    // serialized writer. Background failures wake blocked reads, queues and Jobs.
    sealed partial class StreamRound {
        readonly Stream wire;
        readonly CancellationTokenSource scope;
        readonly CancellationToken token;
        readonly Receipt receipt;
        readonly TransferFlow flow;
        readonly int device,total;
        readonly Action<string> log;
        readonly Action<Phase> report;
        readonly byte[] id;
        readonly object writes=new object();
        readonly Slot[] slots;
        byte[] chain;
        int completed,reused,ackMs;
        long encoded;
        Exception failure;

        sealed class Slot {
            internal byte[] Input,Frame,Digest;
            internal StageRoot.Lease Lease;
            internal int InputBytes;
            internal long SentAt;
            internal bool Reused;
            internal void ClearInput(){Cipher.Zero(Input);Input=null;}
        }
        internal StreamRound(Stream wire,CancellationTokenSource scope,Receipt receipt,bool providing,
            int device,byte[] id,int total,Action<string> log,Action<Phase> report){
            this.wire=wire;this.scope=scope;token=scope.Token;this.receipt=receipt;
            this.device=device;this.id=id;chain=id;this.total=total;this.log=log;this.report=report;
            slots=Enumerable.Range(0,total).Select(i=>new Slot()).ToArray();
            // Local demo uses provider counters for feedback and initiator byte totals.
            flow=!providing&&receipt.LocalDemo?new TransferFlow():receipt.Flow;
            flow.Begin(total);receipt.Batches(providing,total);receipt.Paired(providing,device);
            if(report!=null)report(Phase.Paired);
            log("多批连接已核验，使用 "+Backends[device]+"，共 "+total+" 批。");
        }
        void Send(params byte[][] parts){
            // Coalesce small fields into one TLS write. Clear the scratch copy
            // even on a partial send. Only locally bounded lengths reach here.
            byte[] data=new byte[parts.Sum(p=>p.Length)];
            try{
                int n=0;
                foreach(var part in parts){Buffer.BlockCopy(part,0,data,n,part.Length);n+=part.Length;}
                lock(writes){
                    token.ThrowIfCancellationRequested();
                    wire.Write(data,0,n);wire.Flush();
                }
            }finally{Cipher.Zero(data);}
        }
        void Abort(Exception e){
            if(Interlocked.CompareExchange(ref failure,e,null)==null)scope.Cancel();
        }
        Task Start(Action work){
            return Task.Factory.StartNew(()=>{
                try{work();}catch(Exception ex){Abort(ex);}
            },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        }
        void Join(params Task[] workers){
            foreach(var worker in workers)if(worker!=null)worker.GetAwaiter().GetResult();
            if(failure!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            token.ThrowIfCancellationRequested();
        }
        void Count(Slot slot,bool providing,int resultLength,string path=null){
            if(slot.Reused)reused++;
            encoded+=slot.InputBytes+resultLength-412;
            chain=Extend(chain,completed,slot.Digest);
            receipt.CommitBatch(providing,Interlocked.Increment(ref completed),path);
            if(completed==total&&report!=null)report(Phase.Saved);
        }
        void Display(int issued,int peerWindow){
            flow.Report(completed,Math.Max(0,issued-completed),reused,peerWindow,ackMs,
                completed*(Compute.Input+Compute.Output),encoded);
        }
        byte[] Flags(){return new byte[]{(byte)device,1,1,(byte)(device==0?0:1)};}
        internal string[] ReceiveResults(RSACng owner,Func<int,byte[]> load,string output){
            var paths=new string[total];
            string prefix=Guid.NewGuid().ToString("N")+"-";
            bool verified=false;
            using(var credits=new SemaphoreSlim(0,MaxWindow)){
                Task sender=null;
                try{
                    sender=Start(()=>Upload(load,credits));
                    try{
                        int granted=0,confirmed=-1,peerWindow=0;
                        while(completed<total||confirmed<total){
                            token.ThrowIfCancellationRequested();
                            int marker=wire.ReadByte();
                            if(marker==Credit){
                                int done=wire.ReadByte(),allowed=wire.ReadByte(),window=wire.ReadByte();
                                int ms=Read16(wire),rate=Read16(wire);
                                Compute.Require(done==confirmed+1&&done<=completed&&allowed>=granted&&
                                    allowed<=Math.Min(total,done+MaxWindow)&&window>=1&&window<=MaxWindow&&
                                    allowed==Math.Max(granted,Math.Min(total,done+window))&&rate>=64&&rate<=4096);
                                confirmed=done;peerWindow=window;ackMs=ms;
                                flow.Configure(rate,false);
                                if(allowed>granted)credits.Release(allowed-granted);
                                granted=allowed;Display(Volatile.Read(ref issued),peerWindow);
                                continue;
                            }
                            Compute.Require(marker==ResultBlock&&completed<granted&&wire.ReadByte()==completed);
                            int size=Read16(wire);
                            Compute.Require(size>=413&&size<=StageRoot.FrameSize);
                            var slot=slots[completed];
                            receiving.Start();
                            var frame=Compute.Read(wire,size);
                            receiving.Stop();
                            byte[] raw=Volatile.Read(ref slot.Input);
                            Compute.Require(raw!=null);
                            byte[] result=null;
                            try{
                                result=Compute.DecryptPacked(owner,Context(id,completed,raw),frame);
                                checking.Start();
                                Compute.Verify(raw,result);
                                checking.Stop();
                                token.ThrowIfCancellationRequested();
                                paths[completed]=Save(result,output,log,prefix+(completed+1).ToString("D3"));
                            }finally{Cipher.Zero(result);slot.ClearInput();}
                            slot.Digest=Hash(frame);
                            int index=completed;
                            Count(slot,false,size,paths[index]);
                            Display(Volatile.Read(ref issued),peerWindow);
                            Send(new byte[]{Commit,(byte)index},id,slot.Digest);
                        }
                        try{
                            ValidateProof(wire,total,id,chain,device);
                        }catch(InvalidDataException){receipt.Received(false);throw;}
                        receipt.Received(true);verified=true;
                    }catch(Exception e){Abort(e);}
                    Join(sender);
                    log(string.Format("本端写入 {0:F2} ms，回传正文读取 {1:F2} ms，全量复验 {2:F2} ms。各阶段可重叠。",
                        sending.Elapsed.TotalMilliseconds,receiving.Elapsed.TotalMilliseconds,checking.Elapsed.TotalMilliseconds));
                    log("全部 "+total+" 批已保存并重读，已核验本轮清理回执。");
                    return paths;
                }finally{
                    foreach(var slot in slots)slot.ClearInput();
                    if(!verified)log("本机已保存 "+completed+"/"+total+" 批。已保存的成果保留，整轮清理未确认。");
                }
            }
        }
        readonly Stopwatch sending=new Stopwatch(),receiving=new Stopwatch(),checking=new Stopwatch();
        int issued;
        void Upload(Func<int,byte[]> load,SemaphoreSlim credits){
            byte[] cache=null;
            try{
                for(int i=0;i<total;i++){
                    credits.Wait(token);token.ThrowIfCancellationRequested();
                    var slot=slots[i];
                    byte[] raw=null,x=null,w=null,ex=null,ew=null;
                    try{
                        raw=load(i);Compute.CheckInput(raw);
                        x=Slice(raw,0,XBytes);w=Slice(raw,XBytes,WeightBytes);
                        slot.Reused=cache!=null&&Equal(cache,w);
                        ex=TensorCodec.Encode(x);
                        ew=slot.Reused?new byte[0]:TensorCodec.Encode(w);
                        if(!slot.Reused){Cipher.Zero(cache);cache=w;w=null;}
                        slot.InputBytes=ex.Length+ew.Length;
                        flow.Pace(slot.InputBytes,true,token);
                        Volatile.Write(ref slot.Input,raw);raw=null;
                        Volatile.Write(ref issued,i+1);
                        flow.UploadStarted(i+1);
                        sending.Start();
                        Send(new byte[]{InputBlock,(byte)i},U16(ex.Length),U16(ew.Length),ex,ew);
                        sending.Stop();
                    }finally{Cipher.Zero(raw);Cipher.Zero(x);Cipher.Zero(w);Cipher.Zero(ex);Cipher.Zero(ew);}
                }
            }finally{Cipher.Zero(cache);}
        }
    }
}
