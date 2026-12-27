using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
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

    [DllImport("kernel32.dll",SetLastError=true)]static extern IntPtr CreateJobObject(IntPtr a,string name);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool SetInformationJobObject(IntPtr j,int type,IntPtr data,int n);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool AssignProcessToJobObject(IntPtr j,IntPtr p);
    [DllImport("kernel32.dll")]static extern bool CloseHandle(IntPtr h);
    static void Limit(IntPtr job){
        IntPtr data=Marshal.AllocHGlobal(144);
        try{
            for(int i=0;i<144;i+=4)Marshal.WriteInt32(data,i,0);
            // JOBOBJECT_EXTENDED_LIMIT_INFORMATION on x64. One process, end on last handle close.
            Marshal.WriteInt32(data,16,0x2008);Marshal.WriteInt32(data,40,1);
            if(!SetInformationJobObject(job,9,data,144))throw new System.ComponentModel.Win32Exception();
            Marshal.WriteInt32(data,0,5);Marshal.WriteInt32(data,4,1000);
            if(!SetInformationJobObject(job,15,data,8))throw new System.ComponentModel.Win32Exception();
        }finally{Marshal.FreeHGlobal(data);}
    }
    public static byte[] Run(int backend,byte[] ctx,byte[] modulus,byte[] input,CancellationToken stop){
        Require(backend>=0&&backend<=3&&ctx.Length==32&&modulus.Length==384);
        CheckInput(input);stop.ThrowIfCancellationRequested();
        IntPtr job=CreateJobObject(IntPtr.Zero,null);if(job==IntPtr.Zero)throw new System.ComponentModel.Win32Exception();
        try{
            Limit(job);
            using(var child=new Process()){
                string path=Assembly.GetExecutingAssembly().Location;
#if LAB
                path=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"JieSuan.exe");
#endif
                var psi=new ProcessStartInfo(path,"--compute"){
                    UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true
                };
                psi.EnvironmentVariables["CUDA_CACHE_DISABLE"]="1";
                child.StartInfo=psi;
                if(!child.Start())throw new IOException();
                try{
                    if(!AssignProcessToJobObject(job,child.Handle))throw new System.ComponentModel.Win32Exception();
                    // The child blocks on a one-byte backend before seeing any workload.
                    // One writer and one reader, in protocol order. No orphaned async copies
                    // can outlive the input. Cancellation closes the child ends of both pipes.
                    using(var budget=CancellationTokenSource.CreateLinkedTokenSource(stop)){
                        budget.CancelAfter(35000);
                        using(budget.Token.Register(delegate{try{if(!child.HasExited)child.Kill();}catch{}})){
                            using(var stdin=child.StandardInput.BaseStream){
                                Write(stdin,new byte[]{(byte)backend},ctx,modulus,input);
                            }
                            byte[] reply;
                            using(var stdout=child.StandardOutput.BaseStream){
                                reply=Read(stdout,StageRoot.FrameSize);
                            }
                            if(!child.WaitForExit(5000))throw new TimeoutException();
                            stop.ThrowIfCancellationRequested();
                            if(budget.IsCancellationRequested)throw new TimeoutException();
                            if(child.ExitCode!=0)throw new InvalidOperationException("计算进程退出异常，清理未确认。");
                            return reply;
                        }
                    }
                }finally{if(!child.HasExited){child.Kill();child.WaitForExit(5000);}}
            }
        }finally{CloseHandle(job);}
    }
}
