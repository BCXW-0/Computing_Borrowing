using System;
using System.IO;

internal sealed class ReceiptItem {
    internal readonly string Name,State,Detail;
    internal readonly int Level;
    internal ReceiptItem(string name,string state,string detail,int level){
        Name=name;State=state;Detail=detail;Level=level;
    }
}

// One instance per round. The demo has two local endpoints but only one
// observer of pairing, saving, receipt delivery and traffic: the initiator.
internal sealed class Receipt {
    readonly object gate=new object();
    readonly bool provider,demo;
    int backend;
    bool paired,saved,workerExited,workerFailed,inputCleared;
    bool removed,closeFailed,abortedClose,sent,received,invalid;
    bool finished,success;
    long sentBytes,receivedBytes;
    readonly TransferFlow flow=new TransferFlow();
    internal TransferFlow Flow {get{return flow;}}
    int total=1,committed,checkedWorkers,removedFiles,stagedFiles;
    readonly System.Collections.Generic.List<string> localResults=new System.Collections.Generic.List<string>();
    internal string[] SavedPaths {get{lock(gate)return localResults.ToArray();}}
    internal int Committed {get{lock(gate)return committed;}}
    internal bool LocalDemo {get{return demo;}}
    internal void Batches(bool providing,int count){
        lock(gate){
            if(finished||providing!=provider&&!demo)return;
            total=count;
        }
    }
    internal void ResourceCounts(int workers,int removedCount,int created){
        lock(gate){
            if(finished||(!provider&&!demo))return;
            checkedWorkers=workers;removedFiles=removedCount;stagedFiles=created;
        }
    }
    internal void CommitBatch(bool providing,int number,string localPath=null){
        lock(gate){
            if(finished||providing!=provider)return;
            if(!paired||number!=committed+1||number>total)throw new InvalidDataException();
            if(!providing){
                if(String.IsNullOrEmpty(localPath))throw new InvalidDataException();
                localResults.Add(localPath);
            }
            committed=number;
            saved=committed==total;
        }
    }

    internal Receipt(bool provider,bool demo,int backend){
        this.provider=provider&&!demo;
        this.demo=demo;
        // An initiator's device selector says nothing about the peer's GPU.
        this.backend=provider||demo?backend:-1;
    }

    internal void Paired(bool providing,int device){
        lock(gate){
            if(finished||providing!=provider||paired)return;
            backend=device;
            paired=true;
        }
    }
    internal void Saved(bool providing){
        lock(gate){
            if(!finished&&providing==provider&&paired&&total==1){saved=true;committed=1;}
        }
    }
    // Run returns only after a zero exit code, including the child's buffer
    // checks and (when applicable) GPU readback and resource release.
    internal void WorkerEnded(bool normal){
        lock(gate){
            if(finished||(!provider&&!demo)||workerExited||workerFailed)return;
            workerExited=normal;
            workerFailed=!normal;
        }
    }
    internal void InputCleared(){
        lock(gate){if(!finished&&workerExited)inputCleared=true;}
    }
    internal void StageChecked(bool absent,bool aborted){
        lock(gate){
            if(finished||(!provider&&!demo))return;
            removed=absent;
            closeFailed|=!absent;
            abortedClose=aborted;
        }
    }
    internal void Sent(){
        lock(gate){if(!finished&&(provider||demo))sent=true;}
    }
    internal void Received(bool valid){
        lock(gate){
            if(finished||provider||!saved||received)return;
            received=valid;
            invalid=!valid;
        }
    }
    internal void Finish(bool success){
        lock(gate){
            if(finished)return;
            this.success=success;
            finished=true;
        }
    }

    ReceiptItem Pending(string name,string detail){
        return new ReceiptItem(name,finished?"未确认":"待确认",detail,finished?2:0);
    }
    ReceiptItem Cleanup(string name,bool local,string detail){
        if(local)return new ReceiptItem(name,"本机核验",detail,1);
        if(!provider&&!demo&&received)return new ReceiptItem(name,"对方报告",detail,1);
        if(workerFailed)return new ReceiptItem(name,"未确认",(total>1?"已核验 "+checkedWorkers+"/"+total+" 批。":"")+"未取得完整的进程退出与清理证据。",2);
        return Pending(name,provider||demo?"尚无本机核验结果。":"尚无提供端的有效清理回执。");
    }
    ReceiptItem Gpu(){
        const string name="显存清零与释放";
        if(backend==0)return new ReceiptItem(name,"不适用","CPU 任务不使用 GPU。",3);
        if(backend<0)return Pending(name,"尚未确定本轮计算设备。");
        return Cleanup(name,workerExited,"本轮 GPU 缓冲区已回读为零，相关资源已释放。");
    }
    ReceiptItem Stage(){
        const string name="临时密文移除";
        if(closeFailed)return new ReceiptItem(name,"复查异常",removed?
            "首次复查异常，随后复查时暂存路径已不存在。":"暂存路径未确认移除，请检查残留。",2);
        if((provider||demo)&&!removed)return Pending(name,"尚未完成暂存文件关闭和路径复查。");
        string count=total>1?(provider||demo?removedFiles+"/"+stagedFiles:total+"/"+total)+" 份。":"";
        return Cleanup(name,removed,count+(abortedClose?"中止后已关闭暂存文件，复查时路径不存在。":"已关闭本轮暂存文件并复查路径不存在。"));
    }
    ReceiptItem Delivery(){
        string name=provider?"回执发送":"回执接收";
        string suffix=finished&&!success?"本轮异常结束。":"";
        if(provider&&sent)return new ReceiptItem(name,"已发送","已写入本机 TLS 流，对端是否收到未知。"+suffix,1);
        if(received)return new ReceiptItem(name,"已核验","发起端已核对本轮会话、设备和清理状态。"+suffix,1);
        if(invalid)return new ReceiptItem(name,"核验失败","收到的回执与本轮要求不符。",2);
        return Pending(name,(provider?"未确认完整发送。":sent?"提供端已发送，发起端尚未核验。":"发起端尚未取得完整回执。")+suffix);
    }
    internal ReceiptItem[] Rows(){
        lock(gate){
            string progress=total>1?committed+"/"+total+" 批。":"";
            return new[]{
                paired?new ReceiptItem("配对","本机核验",provider?"已核验证书指纹并收到本轮输入。":"已核验一次性凭据和计算后端编号。",1)
                      :Pending("配对","尚未完成 TLS 配对。"),
                saved?(provider?new ReceiptItem("发起端成果保存","对方报告",progress+"已核对保存确认的会话和密文摘要。",1)
                               :new ReceiptItem("发起端成果保存","本机核验",progress+"成果已校验、保存并重读一致。",1))
                     :Pending("发起端成果保存",progress+(provider?"尚未收到全部保存确认。":"尚未完成全部保存和重读核验。")),
                Cleanup("计算进程退出",workerExited,"计算进程已正常退出，退出码为零。"),
                Cleanup("受控内存清零",inputCleared,"提供端受控输入、输出和临时密钥已清零复核。"),
                Gpu(),Stage(),Delivery()
            };
        }
    }

    internal const string TrafficScope="TLS 应用层收发量，含配对和回执，不含邀请文本、握手及传输开销。试跑按发起端计。";
    internal long SentBytes {get{lock(gate)return sentBytes;}}
    internal long ReceivedBytes {get{lock(gate)return receivedBytes;}}
    internal Stream Track(Stream tls,bool providing){
        return providing==provider?new Meter(tls,this):tls;
    }

    // Non-owning: Session disposes SslStream. Count individual synchronous
    // operations, including short reads before EOF and writes before failure.
    sealed class Meter : Stream {
        readonly Stream stream;
        readonly Receipt owner;
        internal Meter(Stream stream,Receipt owner){this.stream=stream;this.owner=owner;}
        public override int Read(byte[] buffer,int offset,int count){
            int n=stream.Read(buffer,offset,count);
            lock(owner.gate)owner.receivedBytes+=n;
            return n;
        }
        public override void Write(byte[] buffer,int offset,int count){
            stream.Write(buffer,offset,count);
            lock(owner.gate)owner.sentBytes+=count;
        }
        public override void Flush(){stream.Flush();}
        public override bool CanRead {get{return stream.CanRead;}}
        public override bool CanWrite {get{return stream.CanWrite;}}
        public override bool CanSeek {get{return false;}}
        public override long Length {get{throw new NotSupportedException();}}
        public override long Position {get{throw new NotSupportedException();}set{throw new NotSupportedException();}}
        public override long Seek(long offset,SeekOrigin origin){throw new NotSupportedException();}
        public override void SetLength(long value){throw new NotSupportedException();}
    }
}
