#if LOCAL_FILE_CHECK
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using System.Threading;

// Only compiled by Check-Pair.ps1, in an isolated local directory.
// No LAR calls, remote actions, GUI control, service or credential files.
internal static class LocalPair {
    static void Preflight(){
        const ulong g=1073741824UL;
        Compute.Require(FileGpu.SharedBlock(97,7,17*g,24*g,132000,66)=="");
        Compute.Require(FileGpu.SharedBlock(97,7,11*g,24*g,132000,66)!="");
        Compute.Require(FileGpu.SharedBlock(97,7,17*g,24*g,180000,66)!="");
        Compute.Require(FileGpu.SharedBlock(97,7,17*g,24*g,132000,75)!="");
        Compute.Require(FileGpu.SharedBlock(97,4,17*g,24*g,132000,66)!="");
        Compute.Require(FileGpu.SharedBlock(97,7,17*g,24*g,0,66)!="");
        using(var form=new FileProvider()){
            Compute.Require(!form.Controls.OfType<TextBoxBase>().Any());
            Compute.Require(!form.Controls.OfType<CheckBox>().Any(c=>c.Checked));
        }
        using(var rsa=new RSACng(3072)){
            var request=Session.MakeRequest(rsa);
            var aad=PrivateReturn.Context(request,"render.jri");
            var data=Encoding.UTF8.GetBytes("JS24 local-only diagnostic");
            var enc=PrivateReturn.Seal(rsa.ExportParameters(false).Modulus,aad,data);
            Compute.Require(!Encoding.UTF8.GetString(enc).Contains("local-only")&&PrivateReturn.Open(rsa,aad,enc,16384).SequenceEqual(data));
            bool refused=false;
            try{PrivateReturn.Open(rsa,PrivateReturn.Context(request,"different"),enc,16384);}
            catch(CryptographicException){refused=true;}
            Compute.Require(refused);
            enc[enc.Length-1]^=1;
            refused=false;
            try{PrivateReturn.Open(rsa,aad,enc,16384);}catch(CryptographicException){refused=true;}
            Compute.Require(refused);
            var pixels=Cipher.Random(PrivateReturn.Pixels);
            Compute.Require(PrivateReturn.PixelsFrom(PrivateReturn.PackPixels(pixels)).SequenceEqual(pixels));
        }
        Console.WriteLine("PASS private UI, encrypted log types, corrupted envelope, pixel codec, 6 shared-mode limits");
        Compute.Require(FileGpu.BlockedBy(5,0,0,20*g,24*g)=="");
        Compute.Require(FileGpu.BlockedBy(6,0,0,20*g,24*g).Contains("内核活动"));
        Compute.Require(FileGpu.BlockedBy(0,27,7,22*g,24*g).Contains("计算上下文"));
        Compute.Require(FileGpu.BlockedBy(0,0,7,22*g,24*g).Contains("计算上下文"));
        Compute.Require(FileGpu.BlockedBy(0,1,0,22*g,24*g).Contains("计算上下文"));
        Compute.Require(FileGpu.BlockedBy(0,0,4,22*g,24*g).Contains("未知"));
        Compute.Require(FileGpu.BlockedBy(0,0,0,16*g,20*g).Contains("显存"));
        Compute.Require(FileGpu.BlockedBy(0,0,0,4*g,4*g).Contains("显存"));
        Compute.Require(FileGpu.BlockedBy(0,0,0,25*g,24*g).Contains("异常"));
        Compute.Require(FileGpu.BlockedBy(101,0,0,24*g,24*g).Contains("异常"));
        string live=FileGpu.BlockedBy(97,27,7,17301UL*1048576,24*g);
        Compute.Require(live.Contains("显存")&&live.Contains("计算上下文")&&live.Contains("内核活动"));
        var token=CancellationToken.None;
        Func<bool> yes=()=>true,no=()=>false;
        Func<bool> broken=()=>{throw new InvalidDataException("private data");};
        Func<bool> absent=()=>{throw new WebException("private data",WebExceptionStatus.ConnectFailure);};
        Compute.Require(ComfyProbe.Diagnose(token,yes,yes,yes,yes).Contains("检查通过"));
        Compute.Require(ComfyProbe.Diagnose(token,no,broken,broken,broken).Contains("队列忙"));
        Compute.Require(ComfyProbe.Diagnose(token,yes,no,broken,broken).Contains("单卡"));
        Compute.Require(ComfyProbe.Diagnose(token,yes,yes,no,broken).Contains("检查点"));
        Compute.Require(ComfyProbe.Diagnose(token,yes,yes,yes,no).Contains("SaveImageWebsocket"));
        Compute.Require(ComfyProbe.Diagnose(token,absent,broken,broken,broken).Contains("任务队列连接失败"));
        var notice=ComfyProbe.Diagnose(token,yes,yes,broken,yes);
        Compute.Require(notice.Contains("模型列表响应不兼容")&&!notice.Contains("private data"));
        bool canceled=false;
        try{ComfyProbe.Diagnose(new CancellationToken(true),yes,yes,yes,yes);}
        catch(OperationCanceledException){canceled=true;}
        Compute.Require(canceled);
        Console.WriteLine("PASS 11 GPU admission cases + 8 ComfyUI diagnostics, no live requests");
    }
    static void Await(Func<bool> ready){
        if(!SpinWait.SpinUntil(ready,15000))throw new TimeoutException();
    }
    // Isolated CPU fixture for interrupted Inbox tests. Exercise real encryption and owner receipts.
    static void ReplayImage(){
        using(var key=new RSACng(3072)){
            byte[] request=Session.MakeRequest(key),ctx=PrivateReturn.Context(request,"render.jri");
            string stem=Session.Stem(request),root=FileLab.Root;
            FileLab.Publish(Path.Combine(root,stem+".jsq"),request);
            var field=new ushort[640*448];
            for(int y=0;y<896;y++)for(int x=0;x<1280;x++){
                long a=(2*x+1-1280)*22282L+ctx[0]*53,b=(2*y+1-896)*22282L-ctx[1]*53;
                for(int n=0;n<240&&a*a+b*b<(1L<<50);n++){
                    field[(y/2)*640+x/2]++;
                    long next=((a*a-b*b)>>24)-13421773;
                    b=((a*b)>>23)+2617246;
                    a=next;
                }
            }
            var raw=new byte[PrivateReturn.Pixels];
            Buffer.BlockCopy(field,0,raw,0,raw.Length);
            var sealedImage=PrivateReturn.Seal(key.ExportParameters(false).Modulus,ctx,PrivateReturn.PackPixels(raw));
            FileLab.Publish(Path.Combine(root,stem+".render.jri"),sealedImage);
            PrivateReturn.PublishLog(request,"JS24 task=render fixture=cpu 74C worker=0 SHA256="+Session.Digest(sealedImage));
            string leaf=Path.GetFileName(Directory.GetFiles(root,stem+".r*.jlg").Single());
            PrivateReturn.Receive(key,request,leaf.Substring(stem.Length+1));
            PrivateReturn.Receive(key,request,"render.jri");
        }
    }
    [STAThread] public static int Main(string[] args){
        if(args.Length==1&&args[0]=="--regression"){
            try{return FileRegression.Run();}
            catch(Exception ex){Console.Error.WriteLine(ex.GetType().Name+" "+ex.StackTrace);return 1;}
        }
        if(args.Length==1&&args[0]=="--replay-image"){ReplayImage();return 0;}
        if(args.Length==1&&args[0]=="--compute")return Compute.Child();
        if(args.Length==1&&args[0]=="--field")return CudaGpu.FieldChild();
        if(args.Length==1&&args[0]=="--observe"){
            FileGpu.Observe(CancellationToken.None,Console.WriteLine);
            return 0;
        }
        bool cuda=args.Length==1&&args[0]=="--local-cuda";
        if(args.Length!=0&&!cuda)return 2;
        Preflight();
        string root=FileLab.Root;
        using(var owner=Process.Start(new ProcessStartInfo(Path.Combine(root,"Owner.exe"),"--owner"){
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true
        })){
            try{
                Await(()=>Directory.GetFiles(root,"*.jsq").Length==1);
                string path=Directory.GetFiles(root,"*.jsq").Single();
                byte[] packet=FileLab.Read(path,80000);
                Compute.Require(Session.Stem(packet)==Path.GetFileNameWithoutExtension(path));
                var refused=false;
                try{FileProvider.Execute(packet,0,false,new Consent(true,false),CancellationToken.None);}
                catch(UnauthorizedAccessException){refused=true;}
                Compute.Require(refused&&!Directory.EnumerateFiles(root,"*.jlg").Any());
                Compute.Require(FileProvider.Execute(packet,0,false,new Consent(true,true),CancellationToken.None)=="本轮完成");
                var response=FileLab.Read(Path.ChangeExtension(path,"cpu.jsb"),40000);
                Await(()=>Directory.GetFiles(root,"*.jlg.txt").Length==1);
                Compute.Require(File.ReadAllText(Directory.GetFiles(root,"*.jlg.txt").Single()).Contains(Session.Digest(response)));
                Compute.Require(FileProvider.Execute(packet,0,false,new Consent(true,true),new CancellationToken(true))=="本轮已停止");
                Await(()=>Directory.GetFiles(root,"*.jlg.txt").Length==2);
                if(cuda){
                    Compute.Require(FileProvider.Execute(packet,1,true,new Consent(true,true),CancellationToken.None)=="本轮完成");
                    Await(()=>Directory.Exists(Path.Combine(root,"results-cuda"))&&
                        Directory.GetFiles(Path.Combine(root,"results-cuda"),"*.jsr").Length==4);
                    Compute.Require(FileProvider.Execute(packet,2,true,new Consent(true,true),CancellationToken.None)=="本轮完成");
                    Await(()=>File.Exists(Path.Combine(root,"render.u16")));
                    Await(()=>Directory.GetFiles(root,"*.jlg.txt").Length==4);
                }
                Await(()=>Directory.Exists(Path.Combine(root,"results-cpu"))&&
                    Directory.GetFiles(Path.Combine(root,"results-cpu"),"*.jsr").Length==4);
                FileLab.Publish(Path.Combine(root,"finish.local"),new byte[]{1});
                Compute.Require(owner.WaitForExit(10000)&&owner.ExitCode==0);
                string evidence=owner.StandardOutput.ReadToEnd();
                File.WriteAllText(Path.Combine(root,"owner.log"),evidence);
                Compute.Require(evidence.Contains("VERIFIED device=0 batches=4 values=8192 staged=0 worker=0")&&
                    evidence.Contains("SHA256="+Session.Digest(response))&&evidence.Contains("END cpu=True cuda="+cuda));
                Console.WriteLine("PASS local two-process file round, independent receive and key lifetime");
                return 0;
            }catch(Exception e){
                Console.Error.WriteLine("Local pair check: "+e.GetType().Name);return 1;
            }finally{if(!owner.HasExited)owner.Kill();}
        }
    }
}
#endif
