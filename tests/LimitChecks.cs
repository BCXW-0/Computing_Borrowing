using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

internal static class LimitChecks {
    static void Check(bool ok,string message){
        if(!ok)throw new InvalidOperationException(message);
    }
    static void Cancelled(Action action){
        try{action();}
        catch(OperationCanceledException){return;}
        throw new Exception("expected cancellation");
    }
    static void Invalid(int cpu,int memory,int vram){
        try{using(new WorkLimits(cpu,memory,true,vram)){}}
        catch(ArgumentOutOfRangeException){return;}
        throw new Exception("invalid limits accepted");
    }
    static void FailedSetup(){
        using(var limits=new WorkLimits(10,512,false,0)){
            limits.ConfigureWorker=psi=>{throw new InvalidOperationException();};
            try{Compute.Run(0,new byte[32],new byte[384],Compute.Sample(),CancellationToken.None,limits);}
            catch(InvalidOperationException){
                Check(limits.WorkerId==0&&limits.SafetyStop.IsCancellationRequested&&limits.Reason.Contains("配置"),limits.Audit);
                return;
            }
            throw new Exception("configuration failure ignored");
        }
    }
    static Process WaitingWorker(){
        string path=Assembly.GetExecutingAssembly().Location;
#if LAB
        path=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"JieSuan.exe");
#endif
        return new Process{StartInfo=new ProcessStartInfo(path,"--compute"){
            CreateNoWindow=true,UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true
        }};
    }
    static void Dynamic(){
        using(var limits=new WorkLimits(10,512,true,1))
        using(var child=WaitingWorker()){
            limits.Update(1,4096,true,int.MaxValue);
            Check(limits.WorkerId==0&&!limits.Audit.Contains("已回读"),"pending limits");
            limits.Start(child,0,CancellationToken.None);
            try{
                Check(limits.WorkerId==child.Id&&child.PriorityClass==ProcessPriorityClass.Idle,"worker identity/priority");
                Check(limits.Audit.Contains("派发前已回读 CPU 硬限制 1%，进程提交上限 4096 MiB"),limits.Audit);
                limits.Update(50,256,false,0);
                Check(limits.Audit.Contains("运行中已回读 CPU 硬限制 50%，进程提交上限 256 MiB"),limits.Audit);
                limits.Update(7,768,true,0);
                Check(limits.Audit.Contains("运行中已回读 CPU 硬限制 7%，进程提交上限 768 MiB"),limits.Audit);
                Check(limits.WorkerId==child.Id&&!limits.SafetyStop.IsCancellationRequested,"GPU policy affected CPU");
                child.StandardInput.Close();
                Check(child.WaitForExit(5000)&&limits.WorkerId==0,"worker exit");
                limits.Update(20,512,true,1);
                Check(limits.Reason==""&&!limits.SafetyStop.IsCancellationRequested,"late update");
            }finally{limits.Finish(child);}
            Check(limits.PeakMiB>0&&limits.WorkerId==0,"peak/release");
            Console.WriteLine(limits.Audit);
        }
    }
    static void Denied(int backend,bool allow,int mib,string expected){
        using(var limits=new WorkLimits(5,512,allow,mib))
        using(var linked=CancellationTokenSource.CreateLinkedTokenSource(limits.SafetyStop)){
            Cancelled(()=>Compute.Run(backend,new byte[32],new byte[384],Compute.Sample(),CancellationToken.None,limits));
            Check(limits.WorkerId==0&&limits.PeakMiB==0&&linked.IsCancellationRequested&&
                limits.Reason.Contains(expected)&&!limits.Audit.Contains("PID="),limits.Audit);
        }
    }
    static void StopActive(int backend,bool allow,int mib,string expected){
        // Real child, held on stdin. Revocation must work before any GPU driver is loaded.
        using(var limits=new WorkLimits(5,512,true,1))
        using(var child=WaitingWorker())
        using(var linked=CancellationTokenSource.CreateLinkedTokenSource(limits.SafetyStop)){
            limits.Start(child,backend,CancellationToken.None);
            try{
                Check(limits.WorkerId!=0,"worker never attached");
                limits.Update(backend==0?51:5,512,allow,mib);
                Check(linked.IsCancellationRequested&&limits.Reason.Contains(expected),limits.Audit);
                Check(child.WaitForExit(5000)&&limits.WorkerId==0,"revoked worker still active");
            }finally{limits.Finish(child);}
        }
    }
    static void Release(){
        using(var limits=new WorkLimits(10,256,false,0))
        using(var other=new WorkLimits(10,256,false,0))
        using(var first=WaitingWorker())
        using(var second=WaitingWorker()){
            limits.Start(first,0,CancellationToken.None);
            other.Start(second,0,CancellationToken.None);
            try{
                var input=first.StandardInput.BaseStream;
                var output=first.StandardOutput.BaseStream;
                var errors=first.StandardError.BaseStream;
                limits.Dispose();limits.Dispose();
                Check(first.HasExited&&limits.WorkerId==0&&limits.SafetyStop.IsCancellationRequested,"dispose");
                Check(!input.CanWrite&&!output.CanRead&&!errors.CanRead,"pipe handles still open");
                Check(other.WorkerId==second.Id&&!other.SafetyStop.IsCancellationRequested,"unrelated job affected");
            }finally{other.Finish(second);limits.Finish(first);}
            Check(second.HasExited,"second worker leaked");
        }
    }
    static void Race(){
        for(int i=0;i<8;i++){
            using(var limits=new WorkLimits(10,512,true,1))
            using(var child=WaitingWorker()){
                limits.Start(child,3,CancellationToken.None);
                child.StandardInput.Close();
                var updates=Task.Run(delegate{
                    while(limits.WorkerId!=0){
                        limits.Update(15,512,true,1);
                        Thread.Sleep(1);
                    }
                });
                try{Check(child.WaitForExit(5000),"race exit");}
                finally{limits.Finish(child);}
                limits.Update(20,256,false,0);
                Check(updates.Wait(5000)&&limits.WorkerId==0&&limits.Reason=="",limits.Audit);
            }
        }
    }
    static void RoundTrip(){
        using(var key=new RSACng(3072))
        using(var limits=new WorkLimits(10,256,false,0)){
            var pub=key.ExportParameters(false).Modulus;
            byte[] input=Compute.Sample(),ctx=new byte[32];
            int calls=0;
            limits.ConfigureWorker=psi=>{
                Check(psi.Arguments=="--compute"&&psi.RedirectStandardInput&&limits.WorkerId==0,"pre-start hook");
                calls++;psi.EnvironmentVariables["JS_LIMIT_CHECK"]="1";
            };
            var frame=Compute.Run(0,ctx,pub,input,CancellationToken.None,limits);
            Compute.Verify(input,Compute.Decrypt(key,ctx,frame));
            Check(calls==1&&limits.PeakMiB>0&&limits.WorkerId==0&&limits.Reason=="",limits.Audit);
            Console.WriteLine(limits.Audit);
            frame=Compute.Run(0,ctx,pub,input,CancellationToken.None);
            Compute.Verify(input,Compute.Decrypt(key,ctx,frame));
            using(var stop=new CancellationTokenSource()){
                var run=Task.Run(()=>Cancelled(()=>Compute.Run(0,ctx,pub,input,stop.Token,limits)));
                Check(SpinWait.SpinUntil(()=>limits.WorkerId!=0||run.IsCompleted,5000)&&!run.IsCompleted,"worker startup");
                stop.Cancel();
                Check(run.Wait(5000)&&limits.WorkerId==0,"pipe cancellation");
            }
        }
    }
    internal static void Run(){
        Invalid(0,256,0);Invalid(51,256,0);Invalid(1,255,0);Invalid(1,4097,0);Invalid(1,256,-1);
        FailedSetup();
        Dynamic();
        Denied(1,false,1,"禁用");
        Denied(2,true,0,"53248");
        Denied(3,true,0,"26624");
        StopActive(1,false,1,"禁用");
        StopActive(3,true,0,"预算");
        StopActive(0,false,0,"CPU");
        Release();
        Race();
        RoundTrip();
#if LIMIT_CHECKS
        CommitProbe();
#endif
        Console.WriteLine("PASS limits: live updates, GPU refusal/revocation, cancellation, disposal, exit races, CPU reply");
    }

#if LIMIT_CHECKS
    // Standalone fixture. No probe command is compiled into the application or LAB.
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern IntPtr VirtualAlloc(IntPtr address,UIntPtr bytes,uint allocation,uint protection);
    [DllImport("kernel32.dll")]
    static extern bool VirtualFree(IntPtr address,UIntPtr bytes,uint kind);
    static int Probe(){
        // Commit without touching the pages. The probe allocates only in its own process.
        Console.WriteLine("ready");
        for(;;){
            string request=Console.ReadLine();
            if(request==null)return 0;
            if(request=="busy"){
                var clock=Stopwatch.StartNew();
                while(clock.ElapsedMilliseconds<1000)Thread.SpinWait(1000);
                Console.WriteLine("done");
                continue;
            }
            IntPtr buffer=VirtualAlloc(IntPtr.Zero,(UIntPtr)(272*1024*1024),0x3000,4);
            Console.WriteLine(buffer==IntPtr.Zero?"blocked":"allowed");
            if(buffer!=IntPtr.Zero&&request=="release"&&!VirtualFree(buffer,UIntPtr.Zero,0x8000))return 1;
        }
    }
    static void Expect(Process probe,string response){
        var read=probe.StandardOutput.ReadLineAsync();
        Check(read.Wait(5000)&&read.Result==response,"commit probe expected "+response);
    }
    static void CommitProbe(){
        using(var limits=new WorkLimits(10,512,false,0))
        using(var probe=WaitingWorker()){
            probe.StartInfo.Arguments="--commit-probe";
            limits.Start(probe,0,CancellationToken.None);
            try{
                Expect(probe,"ready");
                foreach(int percent in new[]{1,50}){
                    limits.Update(percent,512,false,0);
                    var before=probe.TotalProcessorTime;
                    var elapsed=Stopwatch.StartNew();
                    probe.StandardInput.WriteLine("busy");
                    Expect(probe,"done");
                    // Scheduling load varies. Use the kernel readback as the assertion.
                    Console.WriteLine("CPU cap {0}%: single thread used {1:F0} CPU ms in {2} ms",percent,
                        (probe.TotalProcessorTime-before).TotalMilliseconds,elapsed.ElapsedMilliseconds);
                }
                limits.Update(10,256,false,0);
                probe.StandardInput.WriteLine("release");
                Expect(probe,"blocked");
                limits.Update(10,512,false,0);
                probe.StandardInput.WriteLine("hold");
                Expect(probe,"allowed");
                Check(limits.PeakMiB>=272,"live peak");
                limits.Update(10,256,false,0);
                Check(limits.SafetyStop.IsCancellationRequested&&probe.WaitForExit(5000)&&limits.Reason.Length!=0,limits.Audit);
            }finally{limits.Finish(probe);}
            Check(limits.PeakMiB>=272,"peak lost");
            Console.WriteLine(limits.Audit);
        }
    }
    // Opt in on a machine with an available AMD/Intel D3D11 adapter.
    static void DirectGpuCancellation(){
        using(var key=new RSACng(3072))
        using(var pacing=new GpuPacing(40))
        using(var limits=new WorkLimits(10,1024,true,1)){
            limits.ConfigureWorker=pacing.Configure;
            byte[] pub=key.ExportParameters(false).Modulus,input=Compute.Sample(),ctx=new byte[32];
            var timer=Stopwatch.StartNew();
            var frame=Compute.Run(1,ctx,pub,input,CancellationToken.None,limits);
            Compute.Verify(input,Compute.Decrypt(key,ctx,frame));
            Check(timer.ElapsedMilliseconds>=1000,"worker did not observe GPU pacing");
            Console.WriteLine("D3D11 result verified with 40 ms pacing ({0} ms)",timer.ElapsedMilliseconds);
            pacing.Set(200);
            var run=Task.Run(()=>Cancelled(()=>Compute.Run(1,ctx,pub,input,CancellationToken.None,limits)));
            Check(SpinWait.SpinUntil(()=>limits.WorkerId!=0,5000),"GPU startup");
            Thread.Sleep(1000);
            Check(limits.WorkerId!=0&&!run.IsCompleted,"GPU worker exited before revocation");
            limits.Update(10,1024,true,0);
            Check(run.Wait(5000)&&limits.SafetyStop.IsCancellationRequested&&limits.WorkerId==0&&
                limits.Reason.Contains("53248"),limits.Audit);
            Console.WriteLine(limits.Audit);
            Console.WriteLine("PASS D3D11 active task cancelled on zero budget");
        }
    }
    static int Main(string[] args){
        if(args.Length==1&&args[0]=="--compute")return Compute.Child();
        if(args.Length==1&&args[0]=="--commit-probe")return Probe();
        try{
            Run();
            if(args.Length==1&&args[0]=="--d3d")DirectGpuCancellation();
            return 0;
        }catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
#endif
}
