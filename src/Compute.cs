using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Reflection;
using System.Threading;


internal static class Compute {
    public const int Input=4608*4,Output=2048*4;
    const int PackedFlag=0x80,WrappedSize=384,NonceSize=12,TagSize=16;
    const int FrameOverhead=WrappedSize+NonceSize+TagSize;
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
        Require(a.Length==Input&&b.Length==Output);
        // Eight independent columns, original k order and tolerance for every result.
        var values=new float[Input/4];
        try{
            Buffer.BlockCopy(a,0,values,0,Input);
            for(int row=0;row<128;row++)for(int col=0;col<16;col+=8){
                float s0=0,s1=0,s2=0,s3=0,s4=0,s5=0,s6=0,s7=0;
                for(int k=0;k<32;k++){
                    float v=values[row*32+k];
                    int w=4096+16*k+col;
                    s0+=v*values[w];s1+=v*values[w+1];s2+=v*values[w+2];s3+=v*values[w+3];
                    s4+=v*values[w+4];s5+=v*values[w+5];s6+=v*values[w+6];s7+=v*values[w+7];
                }
                int i=(row*16+col)*4;
                CheckValue(b,i,s0);CheckValue(b,i+4,s1);CheckValue(b,i+8,s2);CheckValue(b,i+12,s3);
                CheckValue(b,i+16,s4);CheckValue(b,i+20,s5);CheckValue(b,i+24,s6);CheckValue(b,i+28,s7);
            }
        }finally{Array.Clear(values,0,values.Length);}
    }
    static void CheckValue(byte[] b,int offset,float sum){
        double v=Math.Max(0,sum),actual=BitConverter.ToSingle(b,offset);
        Require(actual>=0&&Math.Abs(v-actual)<=1e-4+1e-5*Math.Abs(v));
    }
#if LOCAL_FILE_CHECK
    internal static void Baseline(byte[] a,byte[] b,bool verify){
        if(!verify){Calculate(0,a,b);return;}
        for(int i=0;i<2048;i++){
            double v=Value(a,i),actual=BitConverter.ToSingle(b,4*i);
            Require(actual>=0&&Math.Abs(v-actual)<=1e-4+1e-5*Math.Abs(v));
        }
    }
#endif
    public static byte[] Read(Stream s,int count){
        byte[] b=new byte[count];int n=0;
        try{while(n<count){int got=s.Read(b,n,count-n);if(got<=0)throw new EndOfStreamException();n+=got;}return b;}
        catch{Cipher.Zero(b);throw;}
    }
    public static void Write(Stream s,params byte[][] parts){
        foreach(var b in parts)s.Write(b,0,b.Length);
        s.Flush();
    }
    static void CheckFrameSize(int size){
        Require(size>FrameOverhead&&size<=StageRoot.FrameSize);
    }
    // Only a packed worker pipe carries this little-endian length prefix.
    internal static byte[] ReadPackedReply(Stream stdout){
        int size=BitConverter.ToInt32(Read(stdout,4),0);
        CheckFrameSize(size);
        byte[] reply=Read(stdout,size);
        try{Require(stdout.ReadByte()==-1);return reply;}
        catch{Cipher.Zero(reply);throw;}
    }
    public static byte[] Decrypt(RSACng privateKey,byte[] context,byte[] frame){
        Require(frame!=null&&frame.Length==StageRoot.FrameSize);
        return OpenFrame(privateKey,context,frame);
    }
    public static byte[] DecryptPacked(RSACng privateKey,byte[] context,byte[] frame){
        Require(privateKey!=null&&context!=null&&context.Length==32&&frame!=null);
        CheckFrameSize(frame.Length);
        return OpenFrame(privateKey,context,frame);
    }
    static byte[] OpenFrame(RSACng privateKey,byte[] context,byte[] frame){
        byte[] wrapped=null,nonce=null,body=null,tag=null,key=null,plain=null;
        try{
            try{
                using(var s=new MemoryStream(frame,false)){
                    wrapped=Read(s,WrappedSize);nonce=Read(s,NonceSize);
                    body=Read(s,frame.Length-FrameOverhead);tag=Read(s,TagSize);
                }
                plain=new byte[body.Length];
                key=privateKey.Decrypt(wrapped,RSAEncryptionPadding.OaepSHA256);
                Cipher.Gcm(false,key,nonce,context,body,plain,tag);
            }finally{
                Cipher.Zero(key);Cipher.Zero(wrapped);Cipher.Zero(nonce);Cipher.Zero(body);Cipher.Zero(tag);
            }
            // Never parse unauthenticated bytes. A full block is already the result.
            if(plain.Length<Output)return TensorCodec.Decode(plain,Output);
            byte[] result=plain;plain=null;return result;
        }finally{Cipher.Zero(plain);}
    }
    static void Calculate(int backend,byte[] a,byte[] b){
        if(backend==0){
            float[] temp=new float[2048];
            try{
                for(int i=0;i<2048;i++)temp[i]=Value(a,i);
                Buffer.BlockCopy(temp,0,b,0,Output);
            }finally{Array.Clear(temp,0,temp.Length);Require(temp.All(x=>x==0f));}
        }else if(backend==3)CudaGpu.Execute(a,b);
        else DirectGpu.ComputeOn(a,b,backend);
    }
    public static int Child(){
        byte[] wrapped=null,nonce=null,body=null,tag=null;
        try{
            var s=Console.OpenStandardInput();
            int request=s.ReadByte();
            Require(request>=0&&(request&~(PackedFlag|3))==0);
            bool packed=(request&PackedFlag)!=0;
            byte[] context=null,modulus=null,a=null,b=null,encoded=null,key=null;
            try{
                context=Read(s,32);modulus=Read(s,WrappedSize);
                a=Read(s,Input);CheckInput(a);
                if(packed)Require(s.ReadByte()==-1);
                b=new byte[Output];
                Calculate(request&3,a,b);
                if(packed)encoded=TensorCodec.Encode(b);
                key=new byte[32];nonce=new byte[NonceSize];
                using(var rng=RandomNumberGenerator.Create()){
                    rng.GetBytes(key);rng.GetBytes(nonce);
                }
                body=new byte[(encoded??b).Length];tag=new byte[TagSize];
                Cipher.Gcm(true,key,nonce,context,encoded??b,body,tag);
                using(var pub=new RSACng()){
                    pub.ImportParameters(new RSAParameters{Modulus=modulus,Exponent=new byte[]{1,0,1}});
                    wrapped=pub.Encrypt(key,RSAEncryptionPadding.OaepSHA256);
                    Require(wrapped.Length==WrappedSize);
                }
            }finally{
                // The child may publish ciphertext only after clearing all plaintext.
                Cipher.Zero(key);Cipher.Zero(a);Cipher.Zero(b);Cipher.Zero(encoded);
                Cipher.Zero(context);Cipher.Zero(modulus);
            }
            var output=Console.OpenStandardOutput();
            if(packed)Write(output,BitConverter.GetBytes(FrameOverhead+body.Length),wrapped,nonce,body,tag);
            else Write(output,wrapped,nonce,body,tag);
            return 0;
#if FILELAB
        }catch(Exception e){return CudaGpu.ExitFor(e);}
#else
        }catch{return 3;}
#endif
        finally{Cipher.Zero(wrapped);Cipher.Zero(nonce);Cipher.Zero(body);Cipher.Zero(tag);}
    }

    public static byte[] Run(int backend,byte[] ctx,byte[] modulus,byte[] input,CancellationToken stop,WorkLimits limits=null){
        return RunCore(backend,ctx,modulus,input,stop,limits,false);
    }
    public static byte[] RunPacked(int backend,byte[] ctx,byte[] modulus,byte[] input,CancellationToken stop,WorkLimits limits=null){
        return RunCore(backend,ctx,modulus,input,stop,limits,true);
    }
    static byte[] RunCore(int backend,byte[] ctx,byte[] modulus,byte[] input,CancellationToken stop,WorkLimits limits,bool packed){
        Require(backend>=0&&backend<=3&&ctx!=null&&ctx.Length==32&&modulus!=null&&modulus.Length==WrappedSize&&input!=null);
        CheckInput(input);stop.ThrowIfCancellationRequested();
        // Legacy calls keep their 10% CPU cap. The explicit GPU buffers fit in 1 MiB.
        using(var defaults=limits==null?new WorkLimits(10,4096,true,1):null)
        using(var child=new Process()){
            string path=Assembly.GetExecutingAssembly().Location;
#if LAB && !FILELAB
            path=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"JieSuan.exe");
#endif
            var psi=new ProcessStartInfo(path,"--compute"){
                UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true
            };
            psi.EnvironmentVariables["CUDA_CACHE_DISABLE"]="1";
            try{
                if(limits!=null && limits.ConfigureWorker!=null)limits.ConfigureWorker(psi);
                if(psi.FileName!=path||psi.Arguments!="--compute"||psi.UseShellExecute||!psi.CreateNoWindow||
                    !psi.RedirectStandardInput||!psi.RedirectStandardOutput||!psi.RedirectStandardError)
                    throw new InvalidOperationException("计算进程或管道配置不符。");
            }catch{
                (limits??defaults).Stop("计算进程启动配置失败，未派发任务。");
                throw;
            }
            child.StartInfo=psi;
            limits=limits??defaults;
            byte[] reply=null;
            try{
                using(var budget=CancellationTokenSource.CreateLinkedTokenSource(stop,limits.SafetyStop)){
                    // Job policy sees only the actual backend. The mode bit is local to stdin.
                    limits.Start(child,backend,stop);
                    try{
                        budget.CancelAfter(35000);
                        using(budget.Token.Register(()=>limits.Interrupt(child))){
                            budget.Token.ThrowIfCancellationRequested();
#if FILELAB
                            if(limits.CheckDispatch!=null)limits.CheckDispatch();
#endif
                            using(var stdin=child.StandardInput.BaseStream){
                                Write(stdin,new byte[]{(byte)(backend|(packed?PackedFlag:0))},ctx,modulus,input);
                            }
                            using(var stdout=child.StandardOutput.BaseStream){
#if FILELAB
                                try{reply=packed?ReadPackedReply(stdout):Read(stdout,StageRoot.FrameSize);}
                                catch(EndOfStreamException){throw new CudaGpu.WorkerError(child,limits);}
#else
                                reply=packed?ReadPackedReply(stdout):Read(stdout,StageRoot.FrameSize);
#endif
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
            }catch{Cipher.Zero(reply);throw;}
        }
    }
}
