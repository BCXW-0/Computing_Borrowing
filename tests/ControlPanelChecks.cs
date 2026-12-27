using System;
using System.IO;
using System.Drawing;
using System.Windows.Forms;
using System.Threading;
using System.Diagnostics;
using System.Linq;

internal sealed partial class Desk {
    static void ExpectUi(bool ok,string problem){if(!ok)throw new Exception(problem);}
    internal void VerifyTools(string dir){
        Switch(1);lend.Checked=clean.Checked=true;
        adjustLink.PerformClick();
        ExpectUi(page==4&&!AuthorizedButtons&&policy.Visible,"settings must not grant access");
        ExpectUi(cpu.Percent==10&&duration==60&&gpuAllowed,"default settings");
        ExpectUi(autoYield.Checked&&CurrentPolicy().Cpu<=10,"auto default");
        foreach(var opt in new[]{
            new Courtesy(17,40,true,false,false,false,false),new Courtesy(17,40,false,true,false,true,false),
            new Courtesy(17,40,false,true,true,false,false),new Courtesy(17,40,false,true,false,false,true)
        })ExpectUi(opt.Cpu<=3&&opt.Gap>=120,"foreground policy");
        var low=new Courtesy(1,120,false,true,true,true,true);
        ExpectUi(low.Cpu==1&&low.Gap==120,"auto must not raise ceilings");
        giveWay.PerformClick();ExpectUi(forced&&CurrentPolicy().Cpu==1&&CurrentPolicy().Gap==200,"one click");
        giveWay.PerformClick();autoYield.Checked=false;cpu.Percent=15;
        ExpectUi(CurrentPolicy().Cpu==15,"manual mode");
        gpuChooser.SelectedIndex=3;toolsBack.PerformClick();backend.SelectedIndex=1;
        lend.Checked=clean.Checked=true;ExpectUi(!local.Enabled&&!join.Enabled,"disabled GPU");
        Switch(4);gpuChooser.SelectedIndex=1;autoYield.Checked=true;cpu.Percent=10;ramChooser.SelectedIndex=2;
        Preview(4,Path.Combine(dir,"controls.png"));
        Switch(5);Application.DoEvents();
        var t=Stopwatch.StartNew();
        while((sample==null||!sample.Cpu.HasValue||points.Count<3)&&t.ElapsedMilliseconds<12000){
            Application.DoEvents();Thread.Sleep(15);
        }
        ExpectUi(sample!=null&&sample.WorkingMiB>0&&sample.Cpu.HasValue,"no live process data");
        Preview(5,Path.Combine(dir,"meter.png"));
        Switch(1);backend.SelectedIndex=0;
    }
    internal void CheckExpired(){
        // No task is sent. Arm only the provider-side deadline, then shorten it
        // after 10 seconds have already elapsed to catch accidental timer restarts.
        Switch(1);ArmRound(true,true,0);Busy(true);Switch(4);
        var watch=Stopwatch.StartNew();
        while(watch.ElapsedMilliseconds<10100){Application.DoEvents();Thread.Sleep(25);}
        ExpectUi(!run.IsCancellationRequested,"early expiry");
        timeChooser.SelectedIndex=0;
        ExpectUi(run.IsCancellationRequested&&!stop.Enabled,"new deadline ignored");
        EndRound(false);Busy(false);timeChooser.SelectedIndex=3;
    }
    internal void CheckProof(string folder){
        var rows=receipt.Rows();
        ExpectUi(rows.Length==7&&rows[4].Level==3&&rows.All(r=>r.Level==1||r.Level==3),"incomplete CPU receipt");
        ExpectUi(receipt.ReceivedBytes==8674&&receipt.SentBytes==18913&&peakCommit>0,"traffic and memory");
        detailsLink.PerformClick();
        ExpectUi(page==6,"open receipt");
        Preview(6,Path.Combine(folder,"proof.png"));
        toolsBack.PerformClick();
    }
    internal void ActiveGpu(string folder,bool revoke){
        Switch(4);gpuChooser.SelectedIndex=0;autoYield.Checked=false;cpu.Percent=12;
        vramChooser.SelectedIndex=4;timeChooser.SelectedIndex=3;
        Demo(1);
        var t=Stopwatch.StartNew();
        while(!Finished&&limits.WorkerId==0&&t.ElapsedMilliseconds<20000){Application.DoEvents();Thread.Sleep(10);}
        ExpectUi(!Finished&&limits.WorkerId!=0,"GPU job not started "+DebugStatus);
        int pid=limits.WorkerId;
        var control=limits;
        nav[4].PerformClick();ExpectUi(page==4&&stop.Visible&&instant.Visible,"live controls");
        cpu.Percent=7;ramChooser.SelectedIndex=1;timeChooser.SelectedIndex=2;
        ExpectUi(lastCpu==7&&lastRam==512&&lastDuration==30&&limits.WorkerId==pid,"live change");
        var response=Stopwatch.StartNew();
        instant.PerformClick();ExpectUi(lastCpu==1&&lastGap==200,"instant yield");
        ExpectUi(control.Audit.Contains("运行中已回读 CPU 硬限制 1%"),"missing OS confirmation");
        ExpectUi(control.Confirmed(1,512),"kernel reading is stale");
        Console.WriteLine("Yield click to OS confirmation {0:F2} ms",response.Elapsed.TotalMilliseconds);
        Preview(4,Path.Combine(folder,"active.png"));
        if(!revoke){
            nav[5].PerformClick();
            var live=Stopwatch.StartNew();
            while(!Finished&&live.ElapsedMilliseconds<3300){Application.DoEvents();Thread.Sleep(10);}
            ExpectUi(!Finished&&sample!=null&&workerSample==pid,"live monitoring failed");
            Preview(5,Path.Combine(folder,"live-meter.png"));
            Console.WriteLine("Sample during D3D: CPU {0}%, WS {1} MiB, GPU {2}%, dedicated {3} MiB",sample.Cpu,sample.WorkingMiB,sample.Gpu,sample.VramMiB);
        }
        instant.PerformClick();ExpectUi(lastCpu==7&&lastGap==120,"resume");
        nav[5].PerformClick();ExpectUi(page==5&&stop.Visible&&instant.Visible,"monitor while running");
        nav[6].PerformClick();ExpectUi(page==6&&stop.Visible,"proof while running");
        nav[4].PerformClick();
        response.Restart();
        if(revoke)gpuChooser.SelectedIndex=3;
        else gpuChooser.SelectedIndex=1;
        while(!Finished&&t.ElapsedMilliseconds<35000){Application.DoEvents();Thread.Sleep(10);}
        ExpectUi(Finished&&control.WorkerId==0&&!stop.Visible&&!AuthorizedButtons,"worker or consent left");
        if(revoke)Console.WriteLine("GPU revoke to UI completion {0:F2} ms",response.Elapsed.TotalMilliseconds);
        ExpectUi(revoke?!Complete:Complete,"unexpected D3D outcome "+DebugStatus);
        var rows=receipt.Rows();
        ExpectUi(rows[5].Level==1,"temporary data not removed");
        if(revoke)ExpectUi(rows[4].Level==2&&rows[6].Level==2,"cancelled GPU must not be certified");
        else ExpectUi(rows.All(r=>r.Level==1),"GPU receipt incomplete");
        Preview(6,Path.Combine(folder,revoke?"revoked.png":"gpu-proof.png"));
        gpuChooser.SelectedIndex=1;autoYield.Checked=true;ramChooser.SelectedIndex=2;timeChooser.SelectedIndex=3;
        vramChooser.SelectedIndex=2;cpu.Percent=10;
    }
}
