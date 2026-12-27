using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

internal static class ReceiptChecks {
    static void Expect(bool ok,string what){
        if(!ok)throw new Exception("Receipt check failed - "+what);
    }
    static void Levels(Receipt r,params int[] expected){
        var rows=r.Rows();
        Expect(rows.Select(x=>x.Level).SequenceEqual(expected),"row levels "+String.Join(",",rows.Select(x=>x.Level)));
        Expect(rows.All(x=>x.Name.Length>0&&x.State.Length>0&&x.Detail.Length>0),"empty row");
    }
    static Receipt SavedHost(int device){
        var r=new Receipt(false,false,0);
        r.Paired(false,device);r.Saved(false);
        return r;
    }
    static void Proofs(){
        var empty=new Receipt(false,false,0);
        Levels(empty,0,0,0,0,0,0,0);
        empty.Finish(true); // UI completion is never evidence.
        Levels(empty,2,2,2,2,2,2,2);
        var missing=SavedHost(0);
        missing.Finish(true);
        Levels(missing,1,1,2,2,3,2,2);

        var id=new byte[32];
        byte[] frame=new byte[]{0x52}.Concat(id).Concat(new byte[]{1,1,1,1}).ToArray();
        var host=SavedHost(1);
        Session.ReadReceipt(new MemoryStream(frame),id,1,host);
        host.Finish(true);
        Levels(host,1,1,1,1,1,1,1);
        Expect(host.Rows().Skip(2).Take(4).All(x=>x.State=="对方报告"),"reported GPU evidence");
        foreach(int pos in new[]{0,1,33,34,35,36}){
            var bad=(byte[])frame.Clone();bad[pos]^=1;
            var r=SavedHost(1);
            try{Session.ReadReceipt(new MemoryStream(bad),id,1,r);throw new Exception("accepted wrong proof");}
            catch(InvalidDataException){}
            r.Finish(false);
            Levels(r,1,1,2,2,2,2,2);
            Expect(r.Rows()[6].State=="核验失败","invalid proof");
        }
        foreach(int n in new[]{0,12,36}){
            var r=SavedHost(1);
            Stream wire=r.Track(new MemoryStream(frame,0,n,false),false);
            try{Session.ReadReceipt(wire,id,1,r);throw new Exception("accepted truncated proof");}
            catch(InvalidDataException){if(n!=0)throw;}
            catch(EndOfStreamException){if(n==0)throw;}
            r.Finish(false);
            Levels(r,1,1,2,2,2,2,2);
            Expect(r.ReceivedBytes==n&&r.Rows()[6].State=="未确认","short read before EOF");
            try{wire.WriteByte(1);throw new Exception("expected read-only stream");}
            catch(NotSupportedException){}
            Expect(r.SentBytes==0,"failed write counted");
        }
    }
    static void LocalEvents(){
        var failure=new Receipt(true,false,1);
        failure.Paired(true,1);failure.WorkerEnded(false);failure.InputCleared();
        Levels(failure,1,0,2,2,2,0,0);
        failure.StageChecked(false,true);failure.Finish(false);
        Levels(failure,1,2,2,2,2,2,2);
        Expect(failure.Rows()[5].State=="复查异常","close exception");
        var retry=new Receipt(true,false,0);
        retry.StageChecked(false,false);retry.StageChecked(true,true);
        retry.Finish(false);
        Levels(retry,2,2,2,2,3,2,2);

        var demo=new Receipt(true,true,3);
        demo.Paired(false,3);demo.WorkerEnded(true);
        Levels(demo,1,0,1,0,1,0,0);
        demo.InputCleared();demo.Saved(false);demo.Saved(true);demo.StageChecked(true,false);
        demo.Sent();
        Levels(demo,1,1,1,1,1,1,0);
        demo.Finish(false);
        Levels(demo,1,1,1,1,1,1,2);
        var late=new Receipt(false,true,0);
        late.Paired(false,0);late.Saved(false);late.Received(true);
        late.Sent(); // The reader may have finished before Write returns.
        late.Finish(true);
        Levels(late,1,1,2,2,3,2,1);
        Expect(late.Rows()[6].State=="已核验","send overwrote receive");
        var snapshot=late.Rows();snapshot[0]=null;
        Expect(late.Rows()[0]!=null,"mutable snapshot");
    }
    static void ConcurrentAccess(){
        var r=new Receipt(true,true,0);
        r.Paired(false,0);r.Saved(false);
        Parallel.For(0,256,i=>{
            // Each writer owns its stream. Only the receipt is shared.
            using(var data=new MemoryStream(new byte[4])){
                var wire=r.Track(data,false);
                wire.WriteByte(1);
                Compute.Read(wire,3);
            }
            if(i==0)r.Received(true);
            if(i==1)r.Sent();
            var rows=r.Rows();
            Expect(rows[6].Level==0||rows[6].State=="已核验","inconsistent delivery snapshot");
        });
        Expect(r.SentBytes==256&&r.ReceivedBytes==768,"lost concurrent traffic");
        Expect(r.Rows()[6].State=="已核验","concurrent delivery");
    }

#if LAB
    enum Round { Normal, Demo, SaveFailure, MissingReceipt }
    static void Loopback(Round round){
        bool demo=round==Round.Demo,saveFailed=round==Round.SaveFailure;
        bool failed=saveFailed||round==Round.MissingReceipt;
        var host=new Receipt(demo,demo,0);
        var provider=demo?host:new Receipt(true,false,0);
        var input=Compute.Sample();
        string folder=Path.Combine(Tests.dir,"receipt-"+Guid.NewGuid().ToString("N"));
        // A regular file in place of the output directory prevents committing.
        if(saveFailed)using(File.Open(folder,FileMode.CreateNew)){}
        using(var stop=new CancellationTokenSource(60000)){
            var invite=new TaskCompletionSource<string>();
            Task<string> owner=Task.Run(()=>Session.Host(IPAddress.Loopback,input,folder,
                v=>invite.TrySetResult(v),m=>{},stop.Token,null,host));
            bool providerError=false,hostError=false,acknowledged=false;
            try{
                if(Task.WaitAny(new Task[]{owner,invite.Task},20000)!=1)throw new Exception("no invite");
                try{
                    Session.Provide(invite.Task.Result,new Consent(true,true),0,m=>{},stop.Token,phase=>{
                        if(phase!=Phase.Saved)return;
                        Levels(host,1,1,demo?1:0,demo?1:0,3,0,0);
                        Levels(provider,1,1,1,1,3,0,0);
                        // Close after the verified commit, before sending any receipt.
                        acknowledged=true;
                        if(round==Round.MissingReceipt)throw new OperationCanceledException();
                    },provider);
                }catch(OperationCanceledException){
                    if(round!=Round.MissingReceipt||!acknowledged)throw;
                    providerError=true;
                }catch(InvalidDataException){if(!saveFailed)throw;providerError=true;}
                catch(IOException){if(!saveFailed)throw;providerError=true;}
                try{owner.GetAwaiter().GetResult();}
                catch(InvalidDataException){if(round!=Round.MissingReceipt)throw;hostError=true;}
                catch(IOException){if(!failed)throw;hostError=true;}
                Expect(providerError==failed&&hostError==failed&&acknowledged==!saveFailed,"round outcome");
                host.Finish(!hostError);
                if(!demo)provider.Finish(!providerError);
                int saveLevel=saveFailed?2:1,proofLevel=failed?2:1;
                Levels(host,1,saveLevel,proofLevel,proofLevel,3,proofLevel,proofLevel);
                Levels(provider,1,saveLevel,1,1,3,1,proofLevel);
                if(!saveFailed){
                    Compute.Verify(input,File.ReadAllBytes(Directory.GetFiles(folder,"*.jsr").Single()));
                    Expect(host.Rows()[1].State=="本机核验","local result");
                    if(!demo)Expect(provider.Rows()[1].State=="对方报告","commit provenance");
                }
                Expect(provider.Rows()[2].State=="本机核验","local worker");
                if(!failed){
                    Expect(host.Rows()[2].State==(demo?"本机核验":"对方报告"),"cleanup provenance");
                    Expect(host.Rows()[6].State=="已核验"&&(demo||provider.Rows()[6].State=="已发送"),"delivery");
                }else Expect(provider.Rows()[5].Detail.Contains("中止"),"abort cleanup");
                // JS21: 32 + 384 + 18432 [+ 65] vs. 33 + 8604 [+ 37].
                Expect(host.SentBytes==(saveFailed?18848:18913)&&host.ReceivedBytes==(failed?8637:8674),"host traffic");
                if(!demo)Expect(provider.SentBytes==host.ReceivedBytes&&provider.ReceivedBytes==host.SentBytes,"provider traffic");
                using(var root=new StageRoot())Expect(root.List().Length==0,"stage left behind");
            }finally{
                stop.Cancel();
                try{owner.Wait();}catch(AggregateException){}
                Cipher.Zero(input);
            }
        }
    }
#endif
    internal static void Run(){
        Proofs();
        LocalEvents();
        ConcurrentAccess();
#if LAB
        Loopback(Round.Normal);
        Loopback(Round.Demo);
        Loopback(Round.SaveFailure);
        Loopback(Round.MissingReceipt);
#endif
    }
}
