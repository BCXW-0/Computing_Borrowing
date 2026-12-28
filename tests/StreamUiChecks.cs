using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Called on the STA after Program.Setup(), alongside the existing desktop checks.
internal static class StreamUiChecks {
    internal static void Run(){
        Control.CheckForIllegalCrossThreadCalls=true;
        using(var desk=new Desk{ShowInTaskbar=false,StartPosition=FormStartPosition.Manual,Location=new Point(-5000,-5000)}){
            desk.Show();Application.DoEvents();
            try{desk.VerifyStreamUi();}
            finally{desk.Close();}
        }
    }
}

internal sealed partial class Desk {
    static void PumpUntil(Func<bool> done,int milliseconds,string failure){
        var watch=Stopwatch.StartNew();
        while(!done()&&watch.ElapsedMilliseconds<milliseconds){Application.DoEvents();Thread.Sleep(10);}
        ExpectUi(done(),failure);
    }

    internal void VerifyStreamUi(){
        try{
            Size=new Size(D(1010),D(732));Switch(0);Application.DoEvents();
            string dir=Path.Combine(Tests.dir,"stream-ui-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string[] ordered=Enumerable.Range(1,100).Select(i=>Path.Combine(dir,i.ToString("D3")+".jst")).ToArray();
            for(int i=0;i<ordered.Length;i++){
                byte[] data=TrialInput(i);
                try{File.WriteAllBytes(ordered[i],data);}finally{Cipher.Zero(data);}
            }
            SetInputs(new[]{ordered[0]});
            ExpectUi(restore.Visible&&!orderLink.Visible&&inputName.Text.Contains("1 批"),"single .jst selection");
            restore.PerformClick();
            ExpectUi(inputFiles==null&&!restore.Visible&&inputName.Text.Contains("内置样本"),"restore sample");
            SetInputs(ordered.Reverse().ToArray());
            ExpectUi(orderLink.Visible&&orderLink.Right<=restore.Left&&inputName.Text.Contains("100 批")&&
                inputFiles.SequenceEqual(ordered),"sorted inputs or batch controls");
            string bad=Path.Combine(dir,"bad.jst");File.WriteAllBytes(bad,new byte[1]);
            SetInputs(new string[0]);SetInputs(ordered.Concat(new[]{ordered[0]}).ToArray());
            SetInputs(new[]{ordered[0],bad});SetInputs(new[]{ordered[0],Path.ChangeExtension(bad,"txt")});
            ExpectUi(inputFiles.SequenceEqual(ordered),"invalid selection replaced previous inputs");
            CheckPartialStream(ordered);
            CheckMultiTrial();
        }finally{
            if(run!=null){Cancel();PumpUntil(()=>run==null,20000,"UI could not stop the round");}
        }
    }

    void CheckPartialStream(string[] ordered){
        // Lock the fifth input after selection. With at most four in flight,
        // sending it requires at least one real commit. There is no timing race
        // between observing a progress tick and the final receipt.
        address.SelectedIndex=0;
        Preview(0,Path.Combine(Tests.dir,"multi-input.png"));
        string ticket;
        using(var locked=File.Open(ordered[4],FileMode.Open,FileAccess.Read,FileShare.None))
        using(var timeout=new CancellationTokenSource(60000)){
            host.PerformClick();
            PumpUntil(()=>copy.Enabled||run==null,25000,"multi invite timeout");
            ticket=invitation;
            ExpectUi(copy.Enabled&&!restore.Enabled&&!orderLink.Enabled&&Session.BatchCount(ticket)==100&&
                IPAddress.IsLoopback(Session.Destination(ticket))&&!history.All.Contains(ticket),"multi invite or selection lock");
            var peer=Task.Run(delegate{
                try{Session.Provide(ticket,new Consent(true,true),0,m=>{},timeout.Token);return false;}
                catch{return true;}
            });
            try{
                PumpUntil(()=>run==null&&peer.IsCompleted,60000,"interrupted round timeout");
                ExpectUi(peer.Result&&!progress.Done&&invitation==null&&!history.All.Contains(ticket),"partial round reported success");
            }finally{timeout.Cancel();}
        }
        int saved=receipt.Committed;
        ExpectUi(saved>0&&saved<=4&&roundResults.SequenceEqual(receipt.SavedPaths)&&roundResults.Length==saved&&
            roundInputs.SequenceEqual(ordered)&&summary.Text.Contains(saved+"/100"),"partial result mapping");
        VerifyBatchFiles();
        restore.PerformClick();Switch(6);
        ExpectUi(batchResults.Visible&&roundInputs.SequenceEqual(ordered)&&receipt.Rows()[6].Level!=1,"partial receipt lost");
        Switch(1);lend.Checked=clean.Checked=true;
        code.Text=ticket;
        ExpectUi(code.MaxLength==128&&!AuthorizedButtons&&!lend.Checked&&!clean.Checked&&join.Visible&&
            !manyDemo.Visible&&inviteHint.Text.Contains("100 批")&&lend.Text.Contains("100 批")&&
            clean.Text.Contains("100 份")&&Look.Width(clean.Text,clean.Font)<=clean.Width-D(31),"invitation consent or layout");
        string prompt=Confirmation("发起端  "+IPAddress.Loopback,100);
        ExpectUi(prompt.Contains("100 批")&&prompt.Contains("本轮缓存")&&prompt.Contains("100 份")&&
            !prompt.Contains(ticket),"confirmation scope");
        lend.Checked=clean.Checked=true;ExpectUi(join.Enabled,"valid multi invite rejected");
        code.Clear();code.ClearUndo();ticket=null;
        ExpectUi(!AuthorizedButtons&&manyDemo.Visible,"stale remote permission");
    }

    // Off-screen timing probe. Only posts an in-process UI callback, never
    // synthesizes keyboard/mouse input or reads unrelated applications.
    void ProbeMessages(Func<bool> done,int timeout,string scenario){
        var sw=Stopwatch.StartNew();
        var samples=new System.Collections.Generic.List<double>();
        int pending=0;
        using(var timer=new System.Threading.Timer(_=>{
            if(Interlocked.CompareExchange(ref pending,1,0)!=0)return;
            long posted=sw.ElapsedTicks;
            try{BeginInvoke(new Action(()=>{
                samples.Add((sw.ElapsedTicks-posted)*1000.0/Stopwatch.Frequency);
                Interlocked.Exchange(ref pending,0);
            }));}catch(InvalidOperationException){}
        },null,0,30)){
            PumpUntil(done,timeout,scenario+" timeout");
        }
        if(samples.Count<2)return;
        samples.Sort();
        Console.WriteLine("UI {0} callbacks={1} P50={2:F1}ms P95={3:F1}ms (10ms pump)",
            scenario,samples.Count,samples[samples.Count/2],samples[(int)Math.Ceiling(samples.Count*0.95)-1]);
    }
    void CheckMultiTrial(){
        Switch(5);
        var baseline=Stopwatch.StartNew();
        ProbeMessages(()=>baseline.ElapsedMilliseconds>=2500,15000,"idle");
        Switch(4);
        ExpectUi(network.Minimum==64&&network.Maximum==4096&&network.Value==512&&
            cpu.Right<network.Parent.Left&&network.Parent.Right<views[4].Width,"network defaults or layout");
        autoYield.Checked=false;cpu.Percent=3;gpuChooser.SelectedIndex=0;
        Switch(1);backend.SelectedIndex=0;lend.Checked=clean.Checked=true;
        manyDemo.PerformClick();
        ExpectUi(manyDemo.Active&&!lend.Checked&&!clean.Checked&&!local.Enabled&&
            lend.Text.Contains(TrialBatches+" 批")&&clean.Text.Contains(TrialBatches+" 份"),"trial batch consent");
        lend.Checked=clean.Checked=true;singleDemo.PerformClick();
        ExpectUi(!AuthorizedButtons&&singleDemo.Active,"trial switch retained permission");
        manyDemo.PerformClick();lend.Checked=true;ExpectUi(!local.Enabled,"missing cleanup permission");
        clean.Checked=true;local.PerformClick();
        ExpectUi(run!=null&&!manyDemo.Enabled&&!singleDemo.Enabled&&receipt.Flow.RateKiB==512,"multi trial did not start");
        Switch(4);network.Value=64;ExpectUi(receipt.Flow.RateKiB==64,"minimum rate");
        network.Value=4096;ExpectUi(receipt.Flow.RateKiB==4096,"maximum rate");
        // The CPU and GPU settings already match automatic courtesy limits.
        busyUntil=elapsed.ElapsedMilliseconds+5000;autoYield.Checked=true;
        ExpectUi(receipt.Flow.Yielding&&receipt.Flow.RateKiB==64,"automatic network yield");
        autoYield.Checked=false;ExpectUi(!receipt.Flow.Yielding&&receipt.Flow.RateKiB==4096,"automatic resume");
        instant.PerformClick();network.Value=317;
        ExpectUi(receipt.Flow.Yielding&&receipt.Flow.RateKiB==64,"manual yield bypassed");
        giveWay.PerformClick();
        ExpectUi(!receipt.Flow.Yielding&&receipt.Flow.RateKiB==317,"manual resume lost edited rate");
        Switch(5);ProbeMessages(()=>run==null,65000,"8-batch CPU");
        ExpectUi(progress.Done&&receipt.Flow.Active&&receipt.Committed==TrialBatches&&roundResults.Length==TrialBatches&&
            !AuthorizedButtons&&!lend.Checked&&!clean.Checked&&demoCount==1,"trial progress or reset");
        VerifyBatchFiles();
        Preview(5,Path.Combine(Tests.dir,"multi-meter.png"));
        using(var bitmap=new Bitmap(views[5].Width,views[5].Height)){
            views[5].DrawToBitmap(bitmap,views[5].ClientRectangle);
            ExpectUi(views[5].AccessibleDescription.Contains(receipt.Flow.Status)&&
                views[5].AccessibleDescription.Contains(receipt.Flow.Detail),"transfer display");
            Switch(6);views[6].DrawToBitmap(bitmap,views[6].ClientRectangle);
            ExpectUi(batchResults.Visible&&views[6].AccessibleDescription.Contains(TrialBatches+"/"+TrialBatches)&&
                receipt.Rows().All(r=>r.Level==1||r.Level==3),"multi receipt or mapping");
        }
        Preview(6,Path.Combine(Tests.dir,"multi-receipt.png"));
        using(var root=new StageRoot())ExpectUi(root.List().Length==0,"trial ciphertext left");
    }

    void VerifyBatchFiles(){
        for(int i=0;i<roundResults.Length;i++){
            byte[] input=TrialInput(i),output=File.ReadAllBytes(roundResults[i]);
            try{Compute.Verify(input,output);}
            finally{Cipher.Zero(input);Cipher.Zero(output);}
        }
    }
}
