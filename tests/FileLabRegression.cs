#if LOCAL_FILE_CHECK
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

internal static class FileRegression {
    static void Need(bool ok){Compute.Require(ok);}
    static void Refuse(Action action){
        try{action();}
        catch(OperationCanceledException){return;}
        catch(TimeoutException){return;}
        catch(InvalidDataException){return;}
        catch(InvalidOperationException){return;}
        throw new Exception("unexpected success");
    }
    static double Time(Action run){
        var timer=Stopwatch.StartNew();
        for(int i=0;i<200;i++)run();
        return timer.Elapsed.TotalMilliseconds*5;
    }
    static void Measure(){
        var input=Compute.Sample();var output=new byte[Compute.Output];
        Action[] ops={()=>Compute.Baseline(input,output,false),()=>Compute.Baseline(input,output,true),
            ()=>Compute.Verify(input,output)};
        foreach(var op in ops)Time(op);
        double[][] times=ops.Select(_=>new double[11]).ToArray();
        for(int i=0;i<11;i++)for(int k=0;k<3;k++){
            int j=(i+k)%3;times[j][i]=Time(ops[j]);
        }
        foreach(var sample in times)Array.Sort(sample);
        Console.WriteLine("MEDIAN 11x200 us direct={0:F2} previous={1:F2} strict={2:F2} MAC saved=0",
            times[0][5],times[1][5],times[2][5]);
        var rng=new Random(1617);
        for(int i=0;i<32;i++){
            for(int j=0;j<4608;j++)BitConverter.GetBytes((float)(rng.NextDouble()*2000-1000)).CopyTo(input,j*4);
            ops[0]();ops[1]();ops[2]();
            BitConverter.GetBytes(float.NaN).CopyTo(output,(i*67%2048)*4);
            Refuse(ops[2]);
        }
        Cipher.Zero(input);Cipher.Zero(output);
        Console.WriteLine("PASS strict all outputs, 32 varied matrices and nonfinite corruption");
    }
    static void Gates(){
        const ulong g=1073741824UL;
        Need(FileGpu.SharedBlock(100,7,12*g,24*g,179999,74)!="");
        var gate=new LoadGate();
        Need(gate.Update(true,97,132000,66,17*g));
        Need(gate.Update(true,96,156000,71,16*g));
        Need(!gate.Update(true,96,156000,71,16*g));
        Need(!gate.Update(true,55,149000,69,16*g));
        Need(!gate.Update(true,55,151000,69,16*g));
        for(int i=1;i<=3;i++)Need(gate.Update(true,45,90000,64,16*g)==(i==3));
        Need(!gate.Update(true,98,142000,69,16*g));
        Refuse(()=>gate.Update(false,0,0,0,0));
        Refuse(()=>gate.Update(true,80,180000,69,16*g));
        Refuse(()=>gate.Before(()=>{throw new OperationCanceledException();}));
        using(var pace=new GpuPacing(10)){pace.Stop();Refuse(()=>pace.Before(0));}
        Console.WriteLine("PASS load change, pressure, hysteresis, resume, telemetry loss and active stop");
    }
    static void Deadlines(RSACng key){
        var request=Session.MakeRequest(key);
        BitConverter.GetBytes(DateTime.UtcNow.AddSeconds(1).Ticks).CopyTo(request,4);
        int batches=0;
        Refuse(()=>Session.ProcessRequest(request,0,new Consent(true,true),CancellationToken.None,line=>{
            if(line.Contains("/4")){batches++;Thread.Sleep(1100);}
        }));
        Need(batches==1);
        using(var root=new StageRoot())Need(root.List().Length==0);
        FileGpu.TestReading=()=>true;
        try{
            foreach(int option in new[]{1,2,3}){
                var p=Session.MakeRequest(key);
                BitConverter.GetBytes(DateTime.UtcNow.AddMilliseconds(250).Ticks).CopyTo(p,4);
                string outcome=FileProvider.Execute(p,option,option!=3,new Consent(true,true),CancellationToken.None);
                Need(outcome=="本轮已停止");
                Need(!Directory.GetFiles(FileLab.Root,Session.Stem(p)+".*.jsb").Any());
                Need(!File.Exists(Path.Combine(FileLab.Root,Session.Stem(p)+".render.jri")));
            }
        }finally{FileGpu.TestReading=null;}
        using(var source=new CancellationTokenSource()){
            var p=Session.MakeRequest(key);
            BitConverter.GetBytes(DateTime.UtcNow.AddMilliseconds(150).Ticks).CopyTo(p,4);
            using(var window=new TrialWindow(p,source.Token)){
                string target=Path.Combine(FileLab.Root,"cancelled.bin");
                int checks=0;
                Refuse(()=>FileLab.Publish(target,new byte[100],()=>{
                    if(++checks==2){Thread.Sleep(180);source.Cancel();}
                    window.Check();
                }));
                Need(!File.Exists(target)&&!Directory.GetFiles(FileLab.Root,"cancelled.bin*.partial").Any());
            }
        }
        Console.WriteLine("PASS CPU expiry after first batch, simulated CUDA/image preflight, probe and cancelled publication");
    }
    static void Retry(RSACng key){
        var p=Session.MakeRequest(key);string stem=Session.Stem(p);
        var payload=Session.ProcessRequest(p,0,new Consent(true,true),CancellationToken.None,_=>{});
        string results=Path.Combine(FileLab.Root,"results-cpu");
        var receiver=new FileLab.Reception();
        Action accept=()=>Session.AcceptFile(key,p,0,payload,results);
        var locked=Path.Combine(results,stem+"-002.jsr");
        Directory.CreateDirectory(results);
        Session.AcceptFile(key,p,0,payload,Path.Combine(FileLab.Root,"reference"));
        File.Copy(Path.Combine(FileLab.Root,"reference",stem+"-002.jsr"),locked);
        using(var handle=File.Open(locked,FileMode.Open,FileAccess.Read,FileShare.None)){
            receiver.Try("cpu.jsb",accept);
            Need(!receiver.Complete("cpu.jsb")&&File.Exists(Path.Combine(results,stem+"-001.jsr")));
        }
        int failed=0;
        receiver.Try("cuda.jsb",()=>{failed++;throw new InvalidDataException();});
        receiver.Try("cuda.jsb",()=>{failed++;});
        Need(failed==1&&!receiver.Complete("cuda.jsb"));
        PrivateReturn.PublishLog(p,"JS24 task=probe fixture=locked");
        var file=Directory.GetFiles(FileLab.Root,stem+".r*.jlg").Single();
        string suffix=Path.GetFileName(file).Substring(stem.Length+1);
        using(var handle=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.None)){
            receiver.Scan(key,p);Need(!receiver.Complete(suffix));
        }
        Thread.Sleep(300);
        receiver.Scan(key,p);receiver.Try("cpu.jsb",accept);
        Need(receiver.Complete(suffix)&&receiver.Complete("cpu.jsb"));
        receiver.Try("cpu.jsb",()=>{throw new Exception("repeat");});
        var snapshot=File.ReadAllBytes(locked);
        Refuse(()=>FileLab.AcceptOutput(locked,new byte[snapshot.Length]));
        Need(File.ReadAllBytes(locked).SequenceEqual(snapshot));
        Console.WriteLine("PASS locked log retry, deterministic rejection, partial matrix recovery and no overwrite");
    }
    internal static int Run(){
        Measure();Gates();
        using(var key=new RSACng(3072)){Deadlines(key);Retry(key);}
        return 0;
    }
}
#endif
