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
        ValidateRequest(request);
        Compute.Require((device==0&&!shared)||device==3);
        var timer=Stopwatch.StartNew();
        var pub=Slice(request,28,384);
        using(var limits=new WorkLimits(5,1024,device==3,64))
        using(var pace=shared?new GpuPacing(10):null)
        using(var root=new StageRoot())
        using(var reply=new MemoryStream()){
            if(pace!=null)limits.ConfigureWorker=pace.Configure;
            var permit=new StageRoot.BatchPermit(root,consent,FileCount,stop);
            Compute.Require(root.List().Length==0);
            Compute.Write(reply,Encoding.ASCII.GetBytes("JSB1"),Hash(request),new byte[]{(byte)device,FileCount});
            var batch=BatchBundle.Unpack(Slice(request,Head,request.Length-Head),FileCount);
            try{
                for(int i=0;i<FileCount;i++){
                    stop.ThrowIfCancellationRequested();
                    byte[] sample=Synthetic(i);
                    try{Compute.Require(Equal(batch[i],sample));}finally{Cipher.Zero(sample);}
                    if(shared&&i>0&&stop.WaitHandle.WaitOne(1000))stop.ThrowIfCancellationRequested();
                    if(device==3)FileGpu.RequireReady(shared,stop,log);
                    using(var lease=new StageRoot.Lease(permit)){
                        var frame=Compute.RunPacked(device,FileContext(request,device,i,batch[i]),pub,batch[i],stop,limits);
                        Cipher.Zero(batch[i]);
                        var padded=new byte[StageRoot.FrameSize];frame.CopyTo(padded,0);
                        var stored=lease.Store(padded);
                        Compute.Require(limits.WorkerId==0&&lease.CloseAndCheck());
                        Compute.Write(reply,U16(frame.Length),Slice(stored,0,frame.Length));
                        Cipher.Zero(stored);Cipher.Zero(frame);Cipher.Zero(padded);
                    }
                    log("已完成 "+(i+1)+"/4 批，工作进程退出，本批密文暂存已移除。");
                }
            }finally{foreach(var row in batch)Cipher.Zero(row);}
            stop.ThrowIfCancellationRequested();
            Compute.Require(limits.WorkerId==0&&limits.PeakMiB>0&&limits.Reason.Length==0&&root.List().Length==0);
            Compute.Write(reply,new byte[]{(byte)device,1,1,(byte)(device==0?0:1)},
                BitConverter.GetBytes(limits.PeakMiB),BitConverter.GetBytes(timer.ElapsedMilliseconds));
            log("工作进程峰值提交 "+limits.PeakMiB+" MiB，暂存区剩余 0 项。");
            return reply.ToArray();
        }
    }
    internal static void AcceptFile(RSACng owner,byte[] request,int device,byte[] payload,string folder){
        var timer=Stopwatch.StartNew();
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
                        Compute.Verify(input,verified[i]);
                    }finally{Cipher.Zero(input);}
                }
                RequireReceipt(Compute.Read(reply,4),device);
                int peak=BitConverter.ToInt32(Compute.Read(reply,4),0);
                long elapsed=BitConverter.ToInt64(Compute.Read(reply,8),0);
                Compute.Require(peak>0&&peak<=1024&&elapsed>=0&&elapsed<180000&&reply.ReadByte()==-1);
                for(int i=0;i<FileCount;i++)Save(verified[i],folder,m=>{},Stem(request)+"-"+(i+1).ToString("D3"));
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
    internal static void Publish(string path,byte[] data){
        string tmp=path+".partial";
        using(var f=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
            f.Write(data,0,data.Length);f.Flush(true);
        }
        Compute.Require(Read(tmp,data.Length).SequenceEqual(data));
        File.Move(tmp,path);
        Compute.Require(Read(path,data.Length).SequenceEqual(data));
    }
    static void Owner(){
        using(var key=new RSACng(3072)){
            var request=Session.MakeRequest(key);
            var name=Session.Stem(request);
            Publish(Path.Combine(Root,name+".jsq"),request);
            Console.WriteLine("READY "+name+" raw="+(4*Compute.Input)+" request="+request.Length);
            Console.Out.Flush();
            bool cpu=false,cuda=false;
            var received=new HashSet<string>();
            var watch=Stopwatch.StartNew();
            while(watch.Elapsed.TotalMinutes<45){
                foreach(int device in new[]{0,3}){
                    if(device==0?cpu:cuda)continue;
                    string suffix=device==0?"cpu":"cuda";
                    string path=Path.Combine(Root,name+"."+suffix+".jsb");
                    if(!File.Exists(path))continue;
                    Session.AcceptFile(key,request,device,Read(path,40000),Path.Combine(Root,"results-"+suffix));
                    if(device==0)cpu=true;else cuda=true;
                }
                foreach(string file in Directory.EnumerateFiles(Root,name+".*")){
                    string leaf=Path.GetFileName(file);
                    if(!leaf.StartsWith(name+".",StringComparison.Ordinal))continue;
                    string suffix=leaf.Substring(name.Length+1);
                    if(suffix!="render.jri"&&!suffix.EndsWith(".jlg",StringComparison.Ordinal))continue;
                    if(received.Count>=24||!received.Add(suffix))continue;
                    try{PrivateReturn.Receive(key,request,suffix);}
                    catch{Console.WriteLine("REJECTED private return");Console.Out.Flush();}
                }
                if(File.Exists(Path.Combine(Root,"finish.local")))break;
                Thread.Sleep(250);
            }
            Console.WriteLine("END cpu="+cpu+" cuda="+cuda);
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
