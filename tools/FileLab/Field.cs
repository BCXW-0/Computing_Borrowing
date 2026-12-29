using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

static partial class CudaGpu {
    sealed class DriverError:Exception {
        internal readonly int Exit;
        internal DriverError(int code,int line,int stage){Exit=(stage<<24)|((line&4095)<<12)|(code&4095);}
    }
    internal static int ExitFor(Exception e){
        if(e is DriverError)return ((DriverError)e).Exit;
        if(e is OutOfMemoryException)return 11;
        if(e is DllNotFoundException)return 12;
        if(e is EntryPointNotFoundException)return 13;
        if(e is System.Security.Cryptography.CryptographicException)return 14;
        if(e is InvalidDataException)return 15;
        if(e is IOException)return 16;
        return 3;
    }
    internal sealed class WorkerError:Exception {
        internal WorkerError(Process child,WorkLimits limits):base(Report(child,limits)){}
        static string Report(Process child,WorkLimits limits){
            string report="workerPeakMiB="+limits.PeakMiB;
            if(!child.WaitForExit(1500))return report+" incomplete exit";
            int rc=child.ExitCode;
            if((rc>>24)>=1&&(rc>>24)<=3)
                return report+" CUDA stage="+(rc>>24)+" line="+((rc>>12)&4095)+" code="+(rc&4095);
            return report+" workerExit="+rc;
        }
    }
    [DllImport(Dll)] static extern int cuDriverGetVersion(out int version);
    internal static string Driver(){
        try{
            int version;
            if(cuDriverGetVersion(out version)==0)return "CUDA driver API="+version;
        }catch(DllNotFoundException){}catch(EntryPointNotFoundException){}
        return "CUDA driver API unavailable";
    }
    [DllImport(Dll)] static extern int cuDeviceGetAttribute(out int value,int attribute,int device);
    static void LoadBuiltIn(int device,out IntPtr module){
        int major,minor,version;
        Ok(cuDriverGetVersion(out version));
        Ok(cuDeviceGetAttribute(out major,75,device));Ok(cuDeviceGetAttribute(out minor,76,device));
        bool native=major==8&&minor==9&&
            Assembly.GetExecutingAssembly().GetManifestResourceInfo("field.cubin")!=null;
        bool jit=!native||version<13000;
#if LOCAL_FILE_CHECK
        jit=true;
#endif
        int rc=LoadResource(jit?"field.ptx":"field.cubin",out module);
        if(native&&(rc==200||rc==209||rc==218||rc==221||rc==222||rc==223||rc==500))
            rc=LoadResource(jit?"field.cubin":"field.ptx",out module);
        Ok(rc);
    }
    static int LoadResource(string name,out IntPtr module){
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream(name)){
            var data=new byte[stream.Length+1];
            Compute.Require(stream.Read(data,0,(int)stream.Length)==stream.Length);
            return cuModuleLoadData(out module,data);
        }
    }
    static void Render(byte[] output,uint seed,bool shared){
        int device;
        IntPtr ctx,m=IntPtr.Zero,fn,args=IntPtr.Zero;
        UIntPtr size=(UIntPtr)PrivateReturn.Pixels;
        ulong p=0;
        Ok(cuInit(0));Ok(cuDeviceGet(out device,0));Ok(cuCtxCreate_v2(out ctx,4,device));
        try{
            LoadBuiltIn(device,out m);
            Ok(cuModuleGetFunction(out fn,m,"field"));
            Ok(cuMemAlloc_v2(out p,size));
            args=Marshal.AllocHGlobal(16);
            Marshal.WriteInt64(args,(long)p);
            Marshal.WriteInt32(args,12,(int)(seed&65535));
            using(var pace=GpuPacing.Open())
            for(int row=0;row<448;row+=16){
                pace.Before(row/16);
                Marshal.WriteInt32(args,8,row);
                Ok(cuLaunchKernel(fn,5,16,1,128,1,1,0,IntPtr.Zero,new[]{args,args+8,args+12},IntPtr.Zero));
                Ok(cuCtxSynchronize());
            }
            Ok(cuMemcpyDtoH_v2(output,p,size));
        }finally{
            try{
                if(p!=0){
                    var zeros=new byte[PrivateReturn.Pixels];
                    try{
                        Ok(cuMemsetD8_v2(p,0,size));Ok(cuCtxSynchronize());
                        Ok(cuMemcpyDtoH_v2(zeros,p,size));Compute.Require(zeros.All(x=>x==0));
                    }finally{Cipher.Zero(zeros);}
                }
            }finally{
                if(args!=IntPtr.Zero)Marshal.FreeHGlobal(args);
                int free=p==0?0:cuMemFree_v2(p);
                int unload=m==IntPtr.Zero?0:cuModuleUnload(m);
                int destroy=cuCtxDestroy_v2(ctx);
                Ok(free);Ok(unload);Ok(destroy);
            }
        }
    }
    internal static int FieldChild(){
        byte[] pixels=new byte[PrivateReturn.Pixels],packed=null,envelope=null;
        try{
            using(var input=Console.OpenStandardInput()){
                var context=Compute.Read(input,32);
                var modulus=Compute.Read(input,384);
                int shared=input.ReadByte();
                Compute.Require((shared==0||shared==1)&&input.ReadByte()==-1);
                Render(pixels,BitConverter.ToUInt32(context,0),shared==1);
                packed=PrivateReturn.PackPixels(pixels);
                envelope=PrivateReturn.Seal(modulus,context,packed);
            }
            Cipher.Zero(pixels);Cipher.Zero(packed);
            Compute.Write(Console.OpenStandardOutput(),BitConverter.GetBytes(envelope.Length),envelope);
            return 0;
        }catch(Exception e){return ExitFor(e);}
        finally{Cipher.Zero(pixels);Cipher.Zero(packed);Cipher.Zero(envelope);}
    }
    internal static byte[] FieldRequest(byte[] packet,bool shared,CancellationToken stop,Action<string> log){
        using(var window=new TrialWindow(packet,stop)){
            return FieldBound(packet,shared,window.Token,log,window);
        }
    }
    static byte[] FieldBound(byte[] packet,bool shared,CancellationToken stop,Action<string> log,TrialWindow window){
        var timer=Stopwatch.StartNew();
        using(var limits=new WorkLimits(5,1024,true,1))
        using(var budget=CancellationTokenSource.CreateLinkedTokenSource(stop,limits.SafetyStop))
        using(var pace=new GpuPacing(shared?15:0))
        using(var child=new Process()){
            var psi=new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,"--field"){
                CreateNoWindow=true,UseShellExecute=false,RedirectStandardInput=true,
                RedirectStandardOutput=true,RedirectStandardError=true
            };
            psi.EnvironmentVariables["CUDA_CACHE_DISABLE"]="1";
            pace.Configure(psi);
            limits.CheckDispatch=window.Check;
            limits.StopTiles=pace.Stop;
            child.StartInfo=psi;
            var context=PrivateReturn.Context(packet,"render.jri");
            byte[] reply=null;
            try{
                FileGpu.RequireReady(shared,stop,log);
                window.Check();
                limits.Start(child,3,stop);
                try{
                    budget.CancelAfter(35000);
                    using(budget.Token.Register(()=>limits.Interrupt(child))){
                        window.Check();budget.Token.ThrowIfCancellationRequested();
                        using(var pipe=child.StandardInput.BaseStream)
                            Compute.Write(pipe,context,packet.Skip(28).Take(384).ToArray(),new[]{(byte)(shared?1:0)});
                        using(var pipe=child.StandardOutput.BaseStream){
                            int size=BitConverter.ToInt32(Compute.Read(pipe,4),0);
                            Compute.Require(size>PrivateReturn.Overhead&&size<=PrivateReturn.MaxImage);
                            reply=Compute.Read(pipe,size);
                            Compute.Require(pipe.ReadByte()==-1);
                        }
                        Compute.Require(child.WaitForExit(5000)&&child.ExitCode==0);
                        budget.Token.ThrowIfCancellationRequested();
                    }
                }catch(EndOfStreamException){throw new WorkerError(child,limits);}
                finally{limits.Finish(child);}
                Compute.Require(limits.WorkerId==0&&limits.PeakMiB>0&&limits.Reason.Length==0);
                stop.ThrowIfCancellationRequested();
                log("CUDA 640x448, 4 samples/pixel, 28 tiles, buffer zero readback="+PrivateReturn.Pixels+
                    " B, worker=0, peakMiB="+limits.PeakMiB+", providerMs="+timer.ElapsedMilliseconds);
                window.Check();
                return reply;
            }catch{Cipher.Zero(reply);throw;}
        }
    }
}
