using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Reflection;
using System.Threading;


internal static class Compute {
    public const int Input=4608*4,Output=2048*4;
    public static void Require(bool ok){if(!ok)throw new InvalidDataException("任务格式或结果校验不符。");}
    public static byte[] Sample(){
        byte[] a=new byte[Input];
        for(int i=0;i<4608;i++)Buffer.BlockCopy(BitConverter.GetBytes(((i*37+i/7+11)%23-11)/8f),0,a,4*i,4);
        return a;
    }
    public static void CheckInput(byte[] a){
        Require(a.Length==Input);
        for(int i=0;i<Input;i+=4)Require(Math.Abs(BitConverter.ToSingle(a,i))<=1000f);
    }
    static float Value(byte[] a,int i){
        float s=0;for(int k=0;k<32;k++)s+=BitConverter.ToSingle(a,4*(i/16*32+k))*BitConverter.ToSingle(a,4*(4096+k*16+i%16));
        return Math.Max(0,s);
    }
    public static void Verify(byte[] a,byte[] b){
        Require(b.Length==Output);
        for(int i=0;i<2048;i++){
            double v=Value(a,i),actual=BitConverter.ToSingle(b,4*i);
            Require(actual>=0&&Math.Abs(v-actual)<=1e-4+1e-5*Math.Abs(v));
        }
    }
    public static byte[] Read(Stream s,int count){
        byte[] b=new byte[count];int n=0;
        try{while(n<count){int got=s.Read(b,n,count-n);if(got<=0)throw new EndOfStreamException();n+=got;}return b;}
        catch{Cipher.Zero(b);throw;}
    }
    public static void Write(Stream s,params byte[][] parts){
        foreach(var b in parts)s.Write(b,0,b.Length);
        s.Flush();
    }
    public static byte[] Decrypt(RSACng privateKey,byte[] context,byte[] frame){
        Require(frame.Length==StageRoot.FrameSize);
        var key=privateKey.Decrypt(frame.Take(384).ToArray(),RSAEncryptionPadding.OaepSHA256);
        var result=new byte[Output];
        try{
            Cipher.Gcm(false,key,frame.Skip(384).Take(12).ToArray(),context,frame.Skip(396).Take(Output).ToArray(),result,frame.Skip(396+Output).ToArray());
            return result;
        }catch{Cipher.Zero(result);throw;}
        finally{Cipher.Zero(key);}
    }
    public static int Child(){
        byte[] a=null,b=null,key=null;
        try{
            var s=Console.OpenStandardInput();
            int backend=s.ReadByte();Require(backend>=0&&backend<=3);
            byte[] context=Read(s,32),modulus=Read(s,384);
            a=Read(s,Input);CheckInput(a);
            b=new byte[Output];
            if(backend==0){
                float[] temp=new float[2048];
                try{
                    for(int i=0;i<2048;i++)temp[i]=Value(a,i);
                    Buffer.BlockCopy(temp,0,b,0,Output);
                }finally{Array.Clear(temp,0,temp.Length);Require(temp.All(x=>x==0f));}
            }else if(backend==3)CudaGpu.Execute(a,b);
            else DirectGpu.ComputeOn(a,b,backend);
            key=Cipher.Random(32);byte[] nonce=Cipher.Random(12),body=new byte[Output],tag=new byte[16],wrapped;
            Cipher.Gcm(true,key,nonce,context,b,body,tag);
            using(var pub=new RSACng()){
                pub.ImportParameters(new RSAParameters{Modulus=modulus,Exponent=new byte[]{1,0,1}});
                wrapped=pub.Encrypt(key,RSAEncryptionPadding.OaepSHA256);
            }
            Cipher.Zero(a);Cipher.Zero(b);Cipher.Zero(key);
            Write(Console.OpenStandardOutput(),wrapped,nonce,body,tag);
            return 0;
        }catch{return 3;}
        finally{Cipher.Zero(a);Cipher.Zero(b);Cipher.Zero(key);}
    }

    public static byte[] Run(int backend,byte[] ctx,byte[] modulus,byte[] input,CancellationToken stop,WorkLimits limits=null){
        Require(backend>=0&&backend<=3&&ctx.Length==32&&modulus.Length==384);
        CheckInput(input);stop.ThrowIfCancellationRequested();
        // Legacy calls keep their 10% CPU cap. The explicit GPU buffers fit in 1 MiB.
        using(var defaults=limits==null?new WorkLimits(10,4096,true,1):null)
        using(var child=new Process()){
            string path=Assembly.GetExecutingAssembly().Location;
#if LAB
            path=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"JieSuan.exe");
#endif
            var psi=new ProcessStartInfo(path,"--compute"){
                UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true
            };
            psi.EnvironmentVariables["CUDA_CACHE_DISABLE"]="1";
            try{
                if(limits!=null && limits.ConfigureWorker!=null)limits.ConfigureWorker(psi);
                if(psi.FileName!=path||psi.Arguments!="--compute"||psi.UseShellExecute||
                    !psi.RedirectStandardInput||!psi.RedirectStandardOutput||!psi.RedirectStandardError)
                    throw new InvalidOperationException("计算进程或管道配置不符。");
            }catch{
                (limits??defaults).Stop("计算进程启动配置失败，未派发任务。");
                throw;
            }
            child.StartInfo=psi;
            limits=limits??defaults;
            byte[] reply;
            using(var budget=CancellationTokenSource.CreateLinkedTokenSource(stop,limits.SafetyStop)){
                limits.Start(child,backend,stop);
                try{
                    budget.CancelAfter(35000);
                    using(budget.Token.Register(()=>limits.Interrupt(child))){
                        // Only the verified worker can receive the backend byte or any input.
                        budget.Token.ThrowIfCancellationRequested();
                        using(var stdin=child.StandardInput.BaseStream){
                            Write(stdin,new byte[]{(byte)backend},ctx,modulus,input);
                        }
                        using(var stdout=child.StandardOutput.BaseStream){
                            reply=Read(stdout,StageRoot.FrameSize);
                        }
                        if(!child.WaitForExit(5000))throw new TimeoutException();
                        if(child.ExitCode!=0)throw new InvalidOperationException("计算进程退出异常，清理未确认。");
                        budget.Token.ThrowIfCancellationRequested();
                    }
                }catch(Exception e){
                    // A killed worker breaks the pipes. Preserve the cancellation cause.
                    if(limits.Reason.Length!=0)throw new OperationCanceledException(limits.Reason,limits.SafetyStop);
                    if(stop.IsCancellationRequested){
                        limits.Stop("本轮计算已取消。");
                        throw new OperationCanceledException(stop);
                    }
                    if(budget.IsCancellationRequested||e is TimeoutException){
                        limits.Stop("等待计算进程超时。");
                        throw new TimeoutException(limits.Reason,e);
                    }
                    limits.Stop("计算进程未正常返回，未确认清理。");
                    throw;
                }finally{limits.Finish(child);}
            }
            if(limits.Reason.Length!=0)throw new OperationCanceledException(limits.Reason,limits.SafetyStop);
            stop.ThrowIfCancellationRequested();
            return reply;
        }
    }
}
