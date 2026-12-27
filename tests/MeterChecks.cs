using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

internal static class MeterChecks {
    static void Check(bool ok,string reason){
        if(!ok)throw new InvalidOperationException("ResourceMeter: "+reason);
    }
    static bool Percent(double? v){return !v.HasValue||(v>=0&&v<=100);}
    static ResourceSample Measure(ResourceMeter meter,int pid,string label){
        var t=Stopwatch.StartNew();
        ResourceSample s=meter.Read(pid);
        t.Stop();
        Check(s!=null&&s.WorkingMiB>0&&s.WorkingMiB<double.MaxValue,"working set");
        Check(Percent(s.Cpu)&&Percent(s.SystemCpu)&&Percent(s.Gpu)&&Percent(s.SystemGpu),"percentage range");
        Check(!s.VramMiB.HasValue||(s.VramMiB>=0&&s.VramMiB<double.MaxValue),"dedicated memory");
        Console.WriteLine("meter {0} {1:F3} ms  CPU {2:F2}%  WS {3:F2} MiB  GPU {4:F2}%  VRAM {5:F2} MiB  system {6:F2}% / {7:F2}%",
            label,t.Elapsed.TotalMilliseconds,s.Cpu,s.WorkingMiB,s.Gpu,s.VramMiB,s.SystemCpu,s.SystemGpu);
        return s;
    }
    static void Fresh(ResourceSample s){
        Check(!s.Cpu.HasValue&&!s.Gpu.HasValue,"rate crossed a change of worker");
    }
    internal static void Run(){
        var meter=new ResourceMeter();
        using(meter)
        using(var self=Process.GetCurrentProcess()){
            var first=Measure(meter,0,"first");
            Fresh(first);
            Check(!first.SystemCpu.HasValue&&!first.SystemGpu.HasValue,"first system rate");
            var busy=Stopwatch.StartNew();
            while(busy.ElapsedMilliseconds<180)Thread.SpinWait(1024);
            Thread.Sleep(820);
            var normal=Measure(meter,0,"one second");
            Check(normal.Cpu>0&&normal.SystemCpu.HasValue,"CPU work not measured");
            Thread.Sleep(1000);
            Check(Measure(meter,self.Id,"self once").Cpu.HasValue,"self treated as a second process");
            Thread.Sleep(80);
            Check(Measure(meter,-1,"negative").Cpu.HasValue,"negative PID");
            Thread.Sleep(80);
            Check(Measure(meter,int.MaxValue,"invalid").Cpu.HasValue,"invalid PID");

            // A private, idle child blocked on our pipe. No GPU work or test files.
            var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"cmd.exe"),"/d /q /c set /p done="){
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true
            };
            using(var child=Process.Start(start)){
                try{
                    int id=child.Id;
                    Thread.Sleep(120);
                    Fresh(Measure(meter,id,"attach"));
                    Thread.Sleep(200);
                    var joined=Measure(meter,id,"client + child");
                    Check(joined.Cpu.HasValue&&joined.SystemCpu.HasValue,"live child");
                    child.StandardInput.Close();
                    Check(child.WaitForExit(5000),"child exit");
                    var gone=Measure(meter,id,"exited");
                    Fresh(gone);
                    Check(gone.WorkingMiB<joined.WorkingMiB,"exited child still included");
                    Thread.Sleep(100);
                    Check(Measure(meter,id,"stale").Cpu.HasValue,"stale PID broke client sampling");
                }finally{
                    if(!child.HasExited){child.StandardInput.Close();if(!child.WaitForExit(3000))child.Kill();}
                }
            }
        }
        meter.Dispose();
        try{meter.Read(0);}
        catch(ObjectDisposedException){return;}
        throw new Exception("ResourceMeter.Read after disposal");
    }
}
