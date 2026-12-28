using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

// TLS remains end-to-end. The loopback relay only delays opaque TCP reads,
// never changes OS networking settings or writes the traffic to disk.
internal static class WanChecks {
    static void Check(bool condition,string message){
        if(!condition)throw new Exception("WAN test: "+message);
    }
    static void Relay(TcpClient from,TcpClient to,CancellationToken stop){
        var bytes=new byte[65536];
        try{
            var source=from.GetStream();var dest=to.GetStream();
            for(;;){
                int size=source.Read(bytes,0,bytes.Length);
                if(size==0)break;
                if(stop.WaitHandle.WaitOne(25))return;
                dest.Write(bytes,0,size);
            }
            to.Client.Shutdown(SocketShutdown.Send);
        }catch(IOException){if(!stop.IsCancellationRequested)throw;}
        finally{Cipher.Zero(bytes);}
    }
    static void Bridge(TcpListener local,int destination,CancellationToken stop){
        using(stop.Register(local.Stop))
        using(var incoming=local.AcceptTcpClient())
        using(var outgoing=new TcpClient(AddressFamily.InterNetwork))
        using(stop.Register(incoming.Close))
        using(stop.Register(outgoing.Close)){
            incoming.NoDelay=true;outgoing.NoDelay=true;
            outgoing.Connect(IPAddress.Loopback,destination);
            var a=Task.Run(()=>Relay(incoming,outgoing,stop));
            var b=Task.Run(()=>Relay(outgoing,incoming,stop));
            Task.WaitAll(a,b);
        }
    }
    static string Route(string code,int port,out int target){
        Check(Session.Destination(code).Equals(IPAddress.Loopback),"loopback only");
        byte[] data=Convert.FromBase64String(code.Substring(5));
        try{
            target=BitConverter.ToUInt16(data,4);
            BitConverter.GetBytes((ushort)port).CopyTo(data,4);
            return "JS23-"+Convert.ToBase64String(data);
        }finally{Cipher.Zero(data);}
    }
    static byte[] Data(int i){
        var x=Compute.Sample();
        Buffer.BlockCopy(BitConverter.GetBytes(i+0.5f),0,x,4,4);
        if(i>=6)Buffer.BlockCopy(BitConverter.GetBytes(-3.5f),0,x,16384,4);
        return x;
    }
    internal static void Run(){Exercise(0,12,true);}
    internal static void Exercise(int device,int count,bool change){
        var local=new TcpListener(IPAddress.Loopback,0);
        local.Start(1);
        string folder=Path.Combine(Tests.dir,"delayed-"+Guid.NewGuid().ToString("N"));
        var host=new Receipt(false,false,0);var client=new Receipt(true,false,device);
        client.Flow.Configure(1024,false);
        using(var cancel=new CancellationTokenSource(120000))
        using(var limits=new WorkLimits(10,512,true,256)){
            var stop=cancel.Token;
            var invitation=new TaskCompletionSource<string>();
            var owner=Task.Run(()=>Session.HostMany(IPAddress.Loopback,count,Data,folder,
                key=>{if(key!=null)invitation.TrySetResult(key);},m=>{},stop,null,host));
            Task bridge=null,peer=null;
            try{
                Check(Task.WaitAny(new Task[]{invitation.Task,owner},15000)==0,"invitation unavailable");
                int target;
                string routed=Route(invitation.Task.Result,((IPEndPoint)local.LocalEndpoint).Port,out target);
                bridge=Task.Run(()=>Bridge(local,target,stop));
                var sw=Stopwatch.StartNew();
                peer=Task.Run(()=>Session.Provide(routed,new Consent(true,true),device,m=>{},stop,null,client,limits));
                if(change){
                    Check(SpinWait.SpinUntil(()=>client.Committed>=4||peer.IsCompleted,30000),"first commits");
                    client.Flow.Configure(1024,true);
                    Check(client.Flow.Window==1&&client.Flow.RateKiB==64,"yield must take precedence");
                    Check(SpinWait.SpinUntil(()=>client.Committed>=8||peer.IsCompleted,30000),"progress during yield");
                    Check(client.Flow.Window==1&&client.Flow.RateKiB==64,"yield must persist");
                    client.Flow.Configure(512,false);
                }
                Task.WaitAll(owner,peer,bridge);
                sw.Stop();
                Check(host.Committed==count&&client.Committed==count&&client.Flow.Pending==0,"commit count");
                Check(client.Flow.AckMs>=45&&client.Flow.PeakPending>=2&&client.Flow.PeakPending<=4,"bounded overlap");
                Check(client.Flow.Reused==count-(count>6?2:1),"weight versions");
                Check(host.SentBytes==client.ReceivedBytes&&host.ReceivedBytes==client.SentBytes,"traffic accounting");
                Check(host.Rows().All(r=>r.Level==1||r.Level==3)&&client.Rows().All(r=>r.Level==1||r.Level==3),"receipt");
                Check(limits.WorkerId==0&&limits.Reason.Length==0,"worker still active or interrupted");
                Check(owner.Result.SequenceEqual(host.SavedPaths),"saved order");
                for(int i=0;i<count;i++)Compute.Verify(Data(i),File.ReadAllBytes(owner.Result[i]));
                using(var root=new StageRoot())Check(root.List().Length==0,"staged residue");
                Console.WriteLine("WAN device={0} batches={1} delay/read=25ms elapsed={2}ms sent={3} received={4} peakPending={5} peakWindow={6} finalAck={7}ms reused={8} peakWorker={9}MiB",
                    device,count,sw.ElapsedMilliseconds,host.SentBytes,host.ReceivedBytes,client.Flow.PeakPending,
                    client.Flow.PeakWindow,client.Flow.AckMs,client.Flow.Reused,limits.PeakMiB);
            }finally{
                cancel.Cancel();local.Stop();
                foreach(var task in new Task[]{owner,peer,bridge})if(task!=null)try{task.Wait(3000);}catch{}
            }
        }
    }
}
