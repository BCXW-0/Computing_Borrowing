using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

internal static partial class Session {
    sealed partial class StreamRound {
        // Absolute, monotonically increasing credit bounds even a stalled
        // receiver. Shrinking a window also gates new compute starts.
        int granted,workersDone,staged,removed;
        bool failedClose;
        void Grant(){
            int window=flow.Window;
            granted=Math.Max(granted,Math.Min(total,completed+window));
            Send(new byte[]{Credit,(byte)completed,(byte)granted,(byte)window},
                U16(ackMs),U16(flow.RateKiB));
        }
        void ReadInput(Slot slot,ref byte[] cache){
            int nx=Read16(wire),nw=Read16(wire);
            Compute.Require(nx>0&&nx<=XBytes&&nw<=WeightBytes&&(nw!=0||cache!=null));
            slot.InputBytes=nx+nw;slot.Reused=nw==0;
            flow.Pace(slot.InputBytes,false,token);
            byte[] x=null,code=null;
            try{
                code=Compute.Read(wire,nx);
                x=TensorCodec.Decode(code,XBytes);
                Cipher.Zero(code);code=null;
                if(nw>0){
                    code=Compute.Read(wire,nw);
                    Cipher.Zero(cache);cache=null;
                    cache=TensorCodec.Decode(code,WeightBytes);
                }
                slot.Input=new byte[Compute.Input];
                x.CopyTo(slot.Input,0);cache.CopyTo(slot.Input,XBytes);
                Compute.CheckInput(slot.Input);
            }finally{Cipher.Zero(x);Cipher.Zero(code);}
        }
        void ProcessInputs(BlockingCollection<int> incoming,BlockingCollection<int> outgoing,
            StageRoot.BatchPermit permit,byte[] pub,WorkLimits limits){
            for(int next=0;next<total;next++){
                int index=incoming.Take(token);
                Compute.Require(index==next);
                // Yielding also spaces CPU process launches for all-zero or
                // otherwise tiny frames that barely touch the byte budget.
                var pause=Stopwatch.StartNew();
                while(index>=Volatile.Read(ref completed)+flow.Window||
                    (index>0&&flow.Yielding&&pause.ElapsedMilliseconds<200)){
                    if(token.WaitHandle.WaitOne(25))token.ThrowIfCancellationRequested();
                }
                token.ThrowIfCancellationRequested();
                var slot=slots[index];
                slot.Lease=new StageRoot.Lease(permit);staged++;
                byte[] frame;
                try{
                    frame=Compute.RunPacked(device,Context(id,index,slot.Input),pub,slot.Input,token,limits);
                    workersDone++;
                }finally{slot.ClearInput();}
                Compute.Require(frame.Length>=413&&frame.Length<=StageRoot.FrameSize);
                // Keep the exact fixed-size, authenticated NTFS container used by
                // recovery in 2.2. Only encrypted bytes and zero padding hit disk.
                var padded=new byte[StageRoot.FrameSize];
                frame.CopyTo(padded,0);
                slot.Frame=Slice(slot.Lease.Store(padded),0,frame.Length);
                slot.Digest=Hash(slot.Frame);
                outgoing.Add(index,token);
            }
        }
        void ReturnResults(BlockingCollection<int> outgoing){
            for(int i=0;i<total;i++){
                int index=outgoing.Take(token);
                Compute.Require(index==i);
                var slot=slots[index];
                byte[] frame=slot.Frame;
                flow.Pace(frame.Length,true,token);
                lock(writes){
                    slot.SentAt=Stopwatch.GetTimestamp();
                    Send(new byte[]{ResultBlock,(byte)index},U16(frame.Length),frame);
                }
            }
        }
        void CloseSlot(Slot slot){
            var lease=slot.Lease;
            if(lease==null)return;
            slot.Lease=null;
            bool absent=false;
            try{
                absent=lease.CloseAndCheck();
                if(!absent)throw new IOException("本批暂存路径未确认移除。");
                removed++;
            }finally{
                if(!absent)failedClose=true;
                lease.Dispose();
            }
        }
        void Confirm(){
            Compute.Require(wire.ReadByte()==completed&&Equal(Compute.Read(wire,32),id));
            var digest=Compute.Read(wire,32);
            var slot=slots[completed];
            lock(writes){
                Compute.Require(slot.SentAt!=0&&Equal(digest,slot.Digest));
                ackMs=(int)Math.Min(65535,Math.Max(1,(Stopwatch.GetTimestamp()-slot.SentAt)*1000L/Stopwatch.Frequency));
            }
            int size=slot.Frame.Length;
            slot.Frame=null;
            flow.Observe(ackMs,slot.InputBytes+size);
            Count(slot,true,size);
            CloseSlot(slot);
            Display(issued,0);
            // Include the final saving latency, even though no more slots open.
            Grant();
        }
        internal void ProvideResults(StageRoot.BatchPermit permit,byte[] pub,WorkLimits limits){
            byte[] cache=null;
            bool normal=false;
            using(var incoming=new BlockingCollection<int>(MaxWindow))
            using(var outgoing=new BlockingCollection<int>(MaxWindow)){
                Task process=null,send=null;
                try{
                    try{
                        process=Start(()=>ProcessInputs(incoming,outgoing,permit,pub,limits));
                        send=Start(()=>ReturnResults(outgoing));
                        Grant();
                        while(completed<total){
                            token.ThrowIfCancellationRequested();
                            int marker=wire.ReadByte();
                            if(marker==Commit){Confirm();continue;}
                            Compute.Require(marker==InputBlock&&issued<granted&&issued<completed+MaxWindow
                                &&wire.ReadByte()==issued);
                            ReadInput(slots[issued],ref cache);
                            incoming.Add(issued,token);
                            issued++;Display(issued,0);
                        }
                    }catch(Exception e){Abort(e);}
                    Join(process,send);
                    normal=true;
                }finally{
                    // All workers have joined. Even a bad lease cannot prevent
                    // closing the rest. The cache is never shared across rounds.
                    Cipher.Zero(cache);
                    foreach(var slot in slots){
                        slot.ClearInput();
                        try{CloseSlot(slot);}catch{failedClose=true;}
                    }
                    receipt.ResourceCounts(workersDone,removed,staged);
                    receipt.WorkerEnded(workersDone==total);
                    if(workersDone==total)receipt.InputCleared();
                    if(staged>0)receipt.StageChecked(!failedClose&&removed==staged,!normal);
                    if(!normal)log("本轮中止，确认保存 "+completed+"/"+total+" 批，核实移除 "+removed+"/"+staged+" 份临时密文。");
                }
            }
            Compute.Require(completed==total&&workersDone==total&&removed==total&&!failedClose);
            token.ThrowIfCancellationRequested();
            Send(new byte[]{Proof,(byte)total},id,chain,Flags());
            receipt.Sent();
            log("已核对全部 "+total+" 批保存确认，暂存文件逐一复查通过，已发送回执。");
        }
    }
}
