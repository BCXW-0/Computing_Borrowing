using System;
using System.IO;
using System.Linq;
using System.Threading;

// The parser sees only a fixed synthetic byte stream in this suite. Other
// integration tests use real, pinned TLS and real workers in isolated LAB paths.
internal static partial class Session {
    sealed class ScriptedWire:MemoryStream {
        internal ScriptedWire(byte[] input):base(input,false){}
        public override void Write(byte[] bytes,int start,int count){}
    }
    static void MustRefuse(Action attempt){
        try{attempt();}
        catch(InvalidDataException){return;}
        catch(EndOfStreamException){return;}
        catch(UnauthorizedAccessException){return;}
        throw new Exception("Invalid batch state accepted.");
    }
    internal static void BatchBoundaries(){
        byte[] id=Enumerable.Range(1,32).Select(i=>(byte)i).ToArray();
        byte[] first=Extend(id,0,new byte[32]),chain=Extend(first,1,new byte[32]);
        var proof=new byte[]{Proof,2}.Concat(id).Concat(chain).Concat(new byte[]{1,1,1,1}).ToArray();
        ValidateProof(new MemoryStream(proof),2,id,chain,1);
        MustRefuse(()=>ValidateProof(new MemoryStream(proof),2,id,first,1));
        for(int i=0;i<proof.Length;i++){
            var bad=(byte[])proof.Clone();bad[i]^=1;
            MustRefuse(()=>ValidateProof(new MemoryStream(bad),2,id,chain,1));
            MustRefuse(()=>ValidateProof(new MemoryStream(proof,0,i),2,id,chain,1));
        }
        using(var r=new StageRoot()){
            var consent=new Consent(true,true);
            var budget=new StageRoot.BatchPermit(r,consent,2,CancellationToken.None);
            MustRefuse(()=>new StageRoot.BatchPermit(r,consent,2,CancellationToken.None));
            for(int j=0;j<2;j++)using(var file=new StageRoot.Lease(budget)){
                file.Store(new byte[StageRoot.FrameSize]);
                Compute.Require(file.CloseAndCheck());
            }
            MustRefuse(()=>new StageRoot.Lease(budget));
            // No input may be accepted before a full X and an initial W. A
            // premature commit must never count as permission to release a slot.
            foreach(var packet in new[]{
                new byte[]{InputBlock,1},
                new byte[]{InputBlock,0,1,0,0,0},
                new byte[]{InputBlock,0,0,0,1,0},
                new byte[]{InputBlock,0,1,64,1,0},
                new byte[]{InputBlock,0,1,0,1,8},
                new byte[]{InputBlock,0,1,0,1,0,0x20,0x20},
                new byte[]{InputBlock,0,1,0,1,0,0x10},
                new byte[]{Commit,0}.Concat(id).Concat(new byte[32]).ToArray(),
                new byte[]{Commit,1},
                new byte[]{Proof}
            }){
                using(var buffer=new ScriptedWire(packet))
                using(var stop=new CancellationTokenSource(5000))
                using(var limits=new WorkLimits(3,256,false,0)){
                    var note=new Receipt(true,false,0);
                    var round=new StreamRound(buffer,stop,note,true,0,id,2,m=>{},null);
                    var permit=new StageRoot.BatchPermit(r,new Consent(true,true),2,stop.Token);
                    MustRefuse(()=>round.ProvideResults(permit,new byte[384],limits));
                    note.Finish(false);
                    Compute.Require(note.Committed==0&&note.Rows()[6].Level==2&&limits.PeakMiB==0);
                }
            }
            Compute.Require(r.List().Length==0);
        }
        foreach(var packet in new[]{
            new byte[]{ResultBlock},new byte[]{Proof},new byte[]{Credit,1,1,1,0,0,64,0},
            new byte[]{Credit,0,5,5,0,0,64,0},new byte[]{Credit,0,2,2,0,0,63,0},
            new byte[]{Credit,0,2,2,0,0,1,16}
        }){
            using(var buffer=new ScriptedWire(packet))
            using(var stop=new CancellationTokenSource(5000)){
                var note=new Receipt(false,false,0);
                var round=new StreamRound(buffer,stop,note,false,0,id,2,m=>{},null);
                bool loaded=false;
                MustRefuse(()=>round.ReceiveResults(null,i=>{loaded=true;return Compute.Sample();},Tests.dir));
                Compute.Require(!loaded&&note.Committed==0&&note.SavedPaths.Length==0);
            }
        }
    }
}
