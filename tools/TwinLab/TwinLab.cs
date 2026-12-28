using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class Tests {
    internal static readonly string dir=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
        "lab-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N").Substring(0,8));
}

internal static class TwinLab {
    internal static readonly string[] Names={"CPU","D3D integrated","D3D NVIDIA","CUDA"};
    internal static void Log(string message){
        lock(Tests.dir){
            Directory.CreateDirectory(Tests.dir);
            File.AppendAllText(Path.Combine(Tests.dir,"status.txt"),DateTime.UtcNow.ToString("HH:mm:ss.fff")+" "+message+Environment.NewLine);
        }
    }
    static byte[] Input(int index){
        byte[] a=Compute.Sample();
        Buffer.BlockCopy(BitConverter.GetBytes((index+1)/8f),0,a,0,4);
        return a;
    }
    static string Info(Receipt r){
        return String.Format("batches={0} tx={1} rx={2} peak={3} reuse={4} ack={5}ms",
            r.Committed,r.SentBytes,r.ReceivedBytes,r.Flow.PeakPending,r.Flow.Reused,r.Flow.AckMs);
    }
    static void Verify(Receipt r,int count){
        Compute.Require(r.Committed==count&&r.Rows().All(row=>row.Level==1||row.Level==3));
        if(r.SavedPaths.Length>0){
            Compute.Require(r.SavedPaths.Length==count);
            for(int i=0;i<count;i++)Compute.Verify(Input(i),File.ReadAllBytes(r.SavedPaths[i]));
        }
    }
    static void Record(string role,Receipt r,Stopwatch timer,int count){
        Verify(r,count);
        Log(role+" PASS "+Info(r)+" elapsed="+timer.ElapsedMilliseconds+"ms");
        foreach(var row in r.Rows())Log(row.Name+" "+row.State+" "+row.Detail);
    }
    static void Join(Task t){
        if(t==null)return;
        try{t.Wait(6000);}catch(AggregateException){}
    }
    static Task<string[]> BeginHost(int count,Receipt r,CancellationTokenSource c,out string code){
        var ready=new TaskCompletionSource<string>();
        string folder=Path.Combine(Tests.dir,"results-"+Guid.NewGuid().ToString("N"));
        var task=Task.Run(()=>Session.HostMany(IPAddress.Loopback,count,Input,folder,
            value=>{if(value!=null)ready.TrySetResult(value);},Log,c.Token,null,r));
        int signaled=Task.WaitAny(new Task[]{ready.Task,task},30000);
        if(signaled==1)task.GetAwaiter().GetResult();
        if(signaled!=0)throw new TimeoutException();
        code=ready.Task.Result;
        return task;
    }
    static void Initiate(Mailbox box,int count,CancellationTokenSource cancel){
        var host=new Receipt(false,false,0);
        Task task=null;
        try{
            var pub=box.Exchange(false,0,null,null);
            Compute.Require(pub.Length==384&&Mailbox.Fingerprint(pub)==box.Tag);
            string invite;
            task=BeginHost(count,host,cancel,out invite);
            byte[] offer=Mailbox.Envelope(pub,invite);
            Stopwatch sw=Stopwatch.StartNew();
            var packet=box.Exchange(false,0,offer,task);
            using(var socket=new TcpClient(AddressFamily.InterNetwork))
            using(cancel.Token.Register(socket.Close)){
                socket.NoDelay=true;socket.SendTimeout=5000;
                socket.Connect(IPAddress.Loopback,Mailbox.Port(invite));
                for(int seq=1;seq<=300;seq++){
                    if(packet.Length>0)Compute.Write(socket.GetStream(),packet);
                    byte[] reply=box.Drain(socket,task);
                    if(task.IsCompleted){
                        task.GetAwaiter().GetResult();
                        Record("HOST",host,sw,count);
                        box.Finish(seq);
                        return;
                    }
                    packet=box.Exchange(false,seq,reply,task);
                }
                throw new TimeoutException();
            }
        }finally{cancel.Cancel();Join(task);Log("HOST end "+Info(host));}
    }
    internal static string Provide(Mailbox box,int device,int count,bool demo,Consent consent,CancellationTokenSource cancel){
        var host=new Receipt(false,false,0);
        var client=new Receipt(true,false,device);
        var timer=new Stopwatch();
        Task task=null,owner=null;
        var listener=new TcpListener(IPAddress.Loopback,0);
        client.Flow.Configure(256,false);
        using(var limits=new WorkLimits(5,1024,device!=0,64)){
            try{
                Log((demo?"loopback ":"two machines ")+Names[device]+" count="+count);
                using(var root=new StageRoot())Compute.Require(!Directory.EnumerateFileSystemEntries(root.Folder).Any());
                string invitation;
                if(demo)owner=BeginHost(count,host,cancel,out invitation);
                else{
                    using(var key=new RSACng(3072)){
                        var pub=key.ExportParameters(false).Modulus;
                        box.Tag=Mailbox.Fingerprint(pub);
                        var response=box.Exchange(true,0,pub,null);
                        listener.ExclusiveAddressUse=true;listener.Start(1);
                        invitation=Mailbox.Unwrap(key,response,((IPEndPoint)listener.LocalEndpoint).Port,count);
                    }
                }
                timer.Start();
                task=Task.Run(()=>Session.Provide(invitation,consent,device,Log,cancel.Token,null,client,limits));
                if(!demo){
                    var accepted=listener.AcceptTcpClientAsync();
                    int signaled=Task.WaitAny(new Task[]{accepted,task},15000);
                    if(signaled==1)task.GetAwaiter().GetResult();
                    if(signaled!=0)throw new TimeoutException();
                    using(var socket=accepted.Result)
                    using(cancel.Token.Register(socket.Close)){
                        listener.Stop();socket.NoDelay=true;socket.SendTimeout=5000;
                        bool done=false;
                        for(int seq=1;seq<=300;seq++){
                            var data=box.Drain(socket,task);
                            var reply=box.Exchange(true,seq,data,task);
                            if(reply.Length==1&&reply[0]==255&&task.IsCompleted){done=true;break;}
                            if(reply.Length>0)Compute.Write(socket.GetStream(),reply);
                        }
                        if(!done)throw new TimeoutException();
                    }
                }
                task.GetAwaiter().GetResult();
                if(demo){
                    owner.GetAwaiter().GetResult();
                    Compute.Require(host.SentBytes==client.ReceivedBytes&&host.ReceivedBytes==client.SentBytes);
                    Record("LOOP HOST",host,timer,count);
                }
                timer.Stop();
                Compute.Require(limits.WorkerId==0&&limits.Reason.Length==0);
                using(var root=new StageRoot())Compute.Require(!Directory.EnumerateFileSystemEntries(root.Folder).Any());
                Record("PROVIDER",client,timer,count);
                return String.Format("PASS  {0}   {1} 批   {2} ms   TX {3}  RX {4}\r\n清理  {1}/{1}   剩余 0   worker 0   峰值 {5} MiB   复用 {6}   ACK {7} ms",
                    Names[device],count,timer.ElapsedMilliseconds,client.SentBytes,client.ReceivedBytes,limits.PeakMiB,client.Flow.Reused,client.Flow.AckMs);
            }finally{
                listener.Stop();cancel.Cancel();Join(task);Join(owner);
                Log("PROVIDER end "+Info(client)+" worker="+limits.WorkerId+" peak="+limits.PeakMiB+"MiB");
                if(Directory.Exists(StageRoot.Location))Log("stage remaining="+Directory.EnumerateFileSystemEntries(StageRoot.Location).Count());
            }
        }
    }
    static void SelfCheck(int count){
        // In-memory transport, unrelated to either Windows clipboard.
        string slot=null;
        Func<string,string> read=p=>{string s=Volatile.Read(ref slot);return s!=null&&s.StartsWith(p,StringComparison.Ordinal)?s:null;};
        Action<string> send=s=>Volatile.Write(ref slot,s);
        using(var a=new CancellationTokenSource(120000))
        using(var b=new CancellationTokenSource(120000)){
            var p=new Mailbox{Read=read,Write=send,Status=Log,Stop=a.Token,Chunk=3072};
            var h=new Mailbox{Read=read,Write=send,Status=Log,Stop=b.Token,Chunk=3072};
            var provider=Task.Run(()=>Provide(p,0,count,false,new Consent(true,true),a));
            try{
                if(!SpinWait.SpinUntil(()=>Volatile.Read(ref slot)!=null||provider.IsCompleted,30000))throw new TimeoutException();
                if(provider.IsCompleted)provider.GetAwaiter().GetResult();
                h.Tag=p.Tag;
                Initiate(h,count,b);
                Log(provider.GetAwaiter().GetResult());
            }finally{a.Cancel();Join(provider);}
        }
    }
    internal static string Failure(Exception ex){
        ex=ex.GetBaseException();
        string detail=ex.GetType().Name+" "+ex.HResult.ToString("X8")+" "+(ex.TargetSite==null?"":ex.TargetSite.Name);
        Log("FAIL "+detail+" "+ex.StackTrace);return detail;
    }
    [STAThread] public static int Main(string[] args){
        if(args.Length==1&&args[0]=="--compute")return Compute.Child();
        try{
            if(args.Length==0){Program.Setup();Application.Run(new LabForm());return 0;}
            if(args.Length==1&&args[0]=="--self"){SelfCheck(4);return 0;}
            if(args.Length==3&&args[0]=="--host"&&args[1].Length==16&&args[1].All(Uri.IsHexDigit)){
                int n=int.Parse(args[2]);Compute.Require(n>=2&&n<=12);
                using(var cancel=new CancellationTokenSource(220000))
                    Initiate(new Mailbox{Tag=args[1].ToUpperInvariant(),Stop=cancel.Token,Status=Log},n,cancel);
                return 0;
            }
            return 2;
        }catch(Exception e){Failure(e);return 1;}
    }
}
