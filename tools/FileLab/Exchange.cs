using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

internal static class Tests {
    internal static readonly string dir=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
        "JieSuan-lab-"+Guid.NewGuid().ToString("N").Substring(0,12));
}

internal static partial class Session {
    internal const int FileCount=4;
    const int Head=4+8+16+384;
    internal static byte[] Synthetic(int i){
        byte[] x=Compute.Sample();
        BitConverter.GetBytes((i+1)/8f).CopyTo(x,0);
        return x;
    }
    internal static string Digest(byte[] data){return RelayTls.Hex(Hash(data));}
    internal static string Stem(byte[] request){return "JieSuan24-"+Digest(request).Substring(0,20);}
    internal static byte[] MakeRequest(RSACng owner){
        Compute.Require(owner.Key.IsEphemeral);
        var rows=Enumerable.Range(0,FileCount).Select(Synthetic).ToArray();
        try{
            using(var stream=new MemoryStream()){
                Compute.Write(stream,Encoding.ASCII.GetBytes("JSF1"),BitConverter.GetBytes(DateTime.UtcNow.AddMinutes(45).Ticks),
                    Cipher.Random(16),owner.ExportParameters(false).Modulus,BatchBundle.Pack(rows));
                return stream.ToArray();
            }
        }finally{foreach(var row in rows)Cipher.Zero(row);}
    }
    internal static void ValidateRequest(byte[] request){
        Compute.Require(request.Length>Head&&request.Length<=Head+FileCount*Compute.Input+2&&
            Encoding.ASCII.GetString(request,0,4)=="JSF1"&&request[28]>=128&&(request[Head-1]&1)==1);
        var expires=new DateTime(BitConverter.ToInt64(request,4),DateTimeKind.Utc);
        if(expires<=DateTime.UtcNow||expires>DateTime.UtcNow.AddMinutes(50))throw new TimeoutException();
    }
    static byte[] FileContext(byte[] request,int device,int i,byte[] input){
        return Context(Hash(request.Concat(new[]{(byte)device}).ToArray()),i,input);
    }
    internal static byte[] ProcessRequest(byte[] request,int device,Consent consent,CancellationToken stop,Action<string> log,bool shared=false){
        using(var window=new TrialWindow(request,stop)){
            return ProcessBound(request,device,consent,window.Token,log,shared,window);
        }
    }
    static byte[] ProcessBound(byte[] request,int device,Consent consent,CancellationToken stop,Action<string> log,bool shared,TrialWindow window){
        Compute.Require((device==0&&!shared)||device==3);
        var timer=Stopwatch.StartNew();
        var pub=Slice(request,28,384);
        using(var limits=new WorkLimits(5,1024,device==3,64))
        using(var pace=device==3?new GpuPacing(shared?10:0):null)
        using(var root=new StageRoot())
        using(var reply=new MemoryStream()){
            limits.CheckDispatch=window.Check;
            if(pace!=null){limits.ConfigureWorker=pace.Configure;limits.StopTiles=pace.Stop;}
            var permit=new StageRoot.BatchPermit(root,consent,FileCount,stop);
            Compute.Require(root.List().Length==0);
            Compute.Write(reply,Encoding.ASCII.GetBytes("JSB1"),Hash(request),new byte[]{(byte)device,FileCount});
            var queue=new Stopwatch();var worker=new Stopwatch();var cleanup=new Stopwatch();
            var batch=BatchBundle.Unpack(Slice(request,Head,request.Length-Head),FileCount);
            try{
                for(int i=0;i<FileCount;i++){
                    stop.ThrowIfCancellationRequested();
                    byte[] sample=Synthetic(i);
                    try{Compute.Require(Equal(batch[i],sample));}finally{Cipher.Zero(sample);}
                    queue.Start();
                    if(shared&&i>0&&stop.WaitHandle.WaitOne(1000))stop.ThrowIfCancellationRequested();
                    window.Check();
                    if(device==3)FileGpu.RequireReady(shared,stop,log);
                    window.Check();
                    using(var lease=new StageRoot.Lease(permit)){
                        window.Check();
                        queue.Stop();
                        worker.Start();
                        var frame=Compute.RunPacked(device,FileContext(request,device,i,batch[i]),pub,batch[i],stop,limits);
                        worker.Stop();
                        byte[] stored=null,padded=null;
                        try{
                            Cipher.Zero(batch[i]);
                            padded=new byte[StageRoot.FrameSize];frame.CopyTo(padded,0);
                            stored=lease.Store(padded);
                            cleanup.Start();
                            Compute.Require(limits.WorkerId==0&&lease.CloseAndCheck());
                            cleanup.Stop();
                            Compute.Write(reply,U16(frame.Length),Slice(stored,0,frame.Length));
                        }finally{Cipher.Zero(stored);Cipher.Zero(frame);Cipher.Zero(padded);}
                    }
                    log("已完成 "+(i+1)+"/4 批，工作进程退出，本批密文暂存已移除。");
                }
            }finally{foreach(var row in batch)Cipher.Zero(row);}
            stop.ThrowIfCancellationRequested();
            Compute.Require(limits.WorkerId==0&&limits.PeakMiB>0&&limits.Reason.Length==0&&root.List().Length==0);
            Compute.Write(reply,new byte[]{(byte)device,1,1,(byte)(device==0?0:1)},
                BitConverter.GetBytes(limits.PeakMiB),BitConverter.GetBytes(timer.ElapsedMilliseconds));
            log("COST queueUs="+Micros(queue)+" workerUs="+Micros(worker)+" cleanupUs="+Micros(cleanup));
            log("工作进程峰值提交 "+limits.PeakMiB+" MiB，暂存区剩余 0 项。");
            window.Check();
            return reply.ToArray();
        }
    }
    static long Micros(Stopwatch watch){return (long)(watch.Elapsed.TotalMilliseconds*1000);}
    internal static void AcceptFile(RSACng owner,byte[] request,int device,byte[] payload,string folder){
        var timer=Stopwatch.StartNew();
        var arithmetic=new Stopwatch();
        var verified=new byte[FileCount][];
        try{
            using(var reply=new MemoryStream(payload,false)){
                Compute.Require(Encoding.ASCII.GetString(Compute.Read(reply,4))=="JSB1"&&
                    Equal(Compute.Read(reply,32),Hash(request))&&reply.ReadByte()==device&&reply.ReadByte()==FileCount);
                for(int i=0;i<FileCount;i++){
                    var input=Synthetic(i);
                    try{
                        int size=Read16(reply);
                        Compute.Require(size>=413&&size<=StageRoot.FrameSize);
                        verified[i]=Compute.DecryptPacked(owner,FileContext(request,device,i,input),Compute.Read(reply,size));
                        arithmetic.Start();
                        Compute.Verify(input,verified[i]);
                        arithmetic.Stop();
                    }finally{Cipher.Zero(input);}
                }
                RequireReceipt(Compute.Read(reply,4),device);
                int peak=BitConverter.ToInt32(Compute.Read(reply,4),0);
                long elapsed=BitConverter.ToInt64(Compute.Read(reply,8),0);
                Compute.Require(peak>0&&peak<=1024&&elapsed>=0&&elapsed<180000&&reply.ReadByte()==-1);
                for(int i=0;i<FileCount;i++)FileLab.AcceptOutput(Path.Combine(folder,Stem(request)+"-"+(i+1).ToString("D3")+".jsr"),verified[i]);
                Console.WriteLine("COST SHA256="+Digest(payload)+" verifyUs="+Micros(arithmetic)+" localMacSaved=0");
                Console.WriteLine("VERIFIED device="+device+" batches=4 values=8192 staged=0 worker=0 peakMiB="+peak+
                    " providerMs="+elapsed+" verifySaveMs="+timer.ElapsedMilliseconds+" replyBytes="+payload.Length+" SHA256="+Digest(payload));
                Console.Out.Flush();
            }
        }finally{foreach(var row in verified)Cipher.Zero(row);}
    }
}

internal static class FileLab {
    internal static string Root {get{return AppDomain.CurrentDomain.BaseDirectory;}}
    internal static byte[] Read(string path,int cap){
        var item=new FileInfo(path);
        Compute.Require(item.Exists&&(item.Attributes&FileAttributes.ReparsePoint)==0);
        using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read)){
            Compute.Require(file.Length>0&&file.Length<=cap);
            return Compute.Read(file,(int)file.Length);
        }
    }
    internal static void Publish(string path,byte[] data,Action check=null){
        if(check!=null)check();
        string tmp=path+"."+Guid.NewGuid().ToString("N")+".partial";
        bool ours=false;
        try{
            using(var f=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                ours=true;
                f.Write(data,0,data.Length);f.Flush(true);
            }
            RequireSame(tmp,data);
            if(check!=null)check();
            File.Move(tmp,path);ours=false;
            RequireSame(path,data);
        }finally{if(ours)File.Delete(tmp);}
    }
    internal static void RequireSame(string path,byte[] data){
        var copy=Read(path,data.Length);
        try{Compute.Require(copy.SequenceEqual(data));}finally{Cipher.Zero(copy);}
    }
    internal static void AcceptOutput(string path,byte[] data){
        string folder=Path.GetDirectoryName(path);
        Directory.CreateDirectory(folder);
        Compute.Require((File.GetAttributes(folder)&FileAttributes.ReparsePoint)==0);
        // An earlier attempt may have committed a prefix before the next file was locked.
        if(File.Exists(path))RequireSame(path,data);
        else Publish(path,data);
    }

    internal sealed class Reception {
        sealed class Attempt {
            internal int Tries;
            internal long Next;
            internal bool Done,Rejected;
        }
        readonly Dictionary<string,Attempt> packets=new Dictionary<string,Attempt>(StringComparer.Ordinal);
        readonly Stopwatch time=Stopwatch.StartNew();
        internal bool Complete(string suffix){
            Attempt item;
            return packets.TryGetValue(suffix,out item)&&item.Done;
        }
        internal void Try(string suffix,Action receive){
            Attempt item;
            if(!packets.TryGetValue(suffix,out item)){
                if(packets.Count>=26)return;
                packets.Add(suffix,item=new Attempt());
            }
            if(item.Done||item.Rejected||time.ElapsedMilliseconds<item.Next)return;
            item.Tries++;
            try{
                receive();
                item.Done=true;
                return;
            }catch(IOException e){
                if(!(e is EndOfStreamException)&&item.Tries<5){
                    item.Next=time.ElapsedMilliseconds+(250L<<(item.Tries-1));
                    return;
                }
            }catch(InvalidDataException){}
            catch(CryptographicException){}
            catch(UnauthorizedAccessException){}
            catch(ArgumentException){}
            catch(OverflowException){}
            item.Rejected=true;
            Console.WriteLine("REJECTED return "+suffix);
            Console.Out.Flush();
        }
        internal void Scan(RSACng key,byte[] request){
            string name=Session.Stem(request);
            foreach(int device in new[]{0,3}){
                string kind=device==0?"cpu":"cuda",suffix=kind+".jsb";
                string path=Path.Combine(Root,name+"."+suffix);
                if(File.Exists(path))Try(suffix,()=>Session.AcceptFile(key,request,device,
                    Read(path,40000),Path.Combine(Root,"results-"+kind)));
            }
            string[] files;
            try{files=Directory.GetFiles(Root,name+".*");}catch(IOException){return;}
            foreach(string file in files){
                string leaf=Path.GetFileName(file);
                if(!leaf.StartsWith(name+".",StringComparison.Ordinal))continue;
                string suffix=leaf.Substring(name.Length+1);
                if(suffix=="render.jri"||System.Text.RegularExpressions.Regex.IsMatch(suffix,@"^r[0-9a-f]{12}\.jlg\z"))
                    Try(suffix,()=>PrivateReturn.Receive(key,request,suffix));
            }
        }
    }

    static void Owner(){
        using(var key=new RSACng(3072)){
            var request=Session.MakeRequest(key);
            var name=Session.Stem(request);
            Publish(Path.Combine(Root,name+".jsq"),request);
            Console.WriteLine("READY "+name+" raw="+(4*Compute.Input)+" request="+request.Length);
            Console.Out.Flush();
            var reception=new Reception();
            var watch=Stopwatch.StartNew();
            while(watch.Elapsed.TotalMinutes<45){
                reception.Scan(key,request);
                if(File.Exists(Path.Combine(Root,"finish.local")))break;
                Thread.Sleep(250);
            }
            Console.WriteLine("END cpu="+reception.Complete("cpu.jsb")+" cuda="+reception.Complete("cuda.jsb"));
        }
    }
    static void Deny(Action action){
        try{action();}catch(InvalidDataException){return;}catch(CryptographicException){return;}
        catch(UnauthorizedAccessException){return;}catch(OperationCanceledException){return;}
        throw new Exception("Unexpected acceptance");
    }
    static void Self(){
        using(var key=new RSACng(3072)){
            var input=Session.MakeRequest(key);
            var permit=new Consent(true,true);
            Deny(()=>Session.ProcessRequest(input,0,new Consent(true,false),CancellationToken.None,m=>{}));
            Deny(()=>Session.ProcessRequest(input,0,new Consent(false,true),CancellationToken.None,m=>{}));
            var reply=Session.ProcessRequest(input,0,permit,CancellationToken.None,m=>{});
            Deny(permit.Take);
            var bad=(byte[])reply.Clone();bad[500]^=1;
            Deny(()=>Session.AcceptFile(key,input,0,bad,Tests.dir));
            Deny(()=>Session.AcceptFile(key,input,3,reply,Tests.dir));
            Deny(()=>Session.AcceptFile(key,Session.MakeRequest(key),0,reply,Tests.dir));
            Compute.Require(!Directory.EnumerateFiles(Tests.dir,"*.jsr").Any());
            Session.AcceptFile(key,input,0,reply,Tests.dir);
            using(var cancel=new CancellationTokenSource()){
                Deny(()=>Session.ProcessRequest(input,0,new Consent(true,true),cancel.Token,m=>cancel.Cancel()));
                using(var stage=new StageRoot())Compute.Require(stage.List().Length==0);
            }
            Console.WriteLine("PASS synthetic, double consent, replay, changed frame, cancellation and staging");
        }
    }
    [STAThread] public static int Main(string[] args){
        if(args.Length==1&&args[0]=="--compute")return Compute.Child();
        if(args.Length==1&&args[0]=="--field")return CudaGpu.FieldChild();
        try{
            if(args.Length==1&&args[0]=="--owner"){Owner();return 0;}
            if(args.Length==1&&args[0]=="--check"){Self();return 0;}
            if(args.Length!=0)return 2;
            Program.Setup();System.Windows.Forms.Application.Run(new FileProvider());return 0;
        }catch(Exception e){Console.Error.WriteLine("Stopped "+e.GetType().Name);return 1;}
    }
}
