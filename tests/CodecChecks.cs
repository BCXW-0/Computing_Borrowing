using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

internal static class CodecChecks {
    static void Check(bool ok,string message){
        if(!ok)throw new InvalidOperationException(message);
    }
    static void Reject<T>(Action test) where T:Exception {
        try{test();}
        catch(T){return;}
        throw new InvalidOperationException("应当拒绝输入，预期异常 "+typeof(T).Name);
    }
    static void RoundTrip(byte[] raw,int size){
        byte[] before=(byte[])raw.Clone(),encoded=null,decoded=null;
        try{
            encoded=TensorCodec.Encode(raw);
            Check(encoded!=raw&&encoded.Length==size&&raw.SequenceEqual(before),"编码长度或输入所有权错误");
            if(size==raw.Length)Check(encoded.SequenceEqual(raw),"等长编码必须是原始副本");
            decoded=TensorCodec.Decode(encoded,raw.Length);
            Check(decoded!=encoded&&decoded.SequenceEqual(before),"张量还原失败");
            if(size==raw.Length)return;
            Reject<InvalidDataException>(()=>TensorCodec.Decode(encoded.Take(size-1).ToArray(),raw.Length));
            Reject<InvalidDataException>(()=>TensorCodec.Decode(encoded.Concat(new byte[]{0}).ToArray(),raw.Length));
            foreach(int pos in new[]{0,size/2,size-1}){
                encoded[pos]^=0x80;
                Reject<InvalidDataException>(()=>TensorCodec.Decode(encoded,raw.Length));
                encoded[pos]^=0x80;
            }
        }finally{Cipher.Zero(before);Cipher.Zero(encoded);Cipher.Zero(decoded);}
    }
    static void Patterns(int n){
        var raw=new byte[n];
        try{
            RoundTrip(raw,1);
            for(int i=0;i<n;i++)raw[i]=0xff;
            RoundTrip(raw,11); // one run, including counts above 255
            for(int i=0;i<n;i+=8)Array.Clear(raw,i,4);
            RoundTrip(raw,5+n/32+n/2); // word map, including NaN bit patterns
            Array.Clear(raw,0,n);
            for(int i=3;i<n;i+=4)raw[i]=(byte)((i&4)==0?0x80:0x3f);
            RoundTrip(raw,5+n/8+n/4); // byte map, including negative zero
            new Random(n).NextBytes(raw);
            RoundTrip(raw,n);
        }finally{Cipher.Zero(raw);}
    }
    // Give invalid payloads valid checksums so the structural checks run too.
    static void BadBlock(byte marker,params byte[] payload){
        var block=new byte[5+payload.Length];
        block[0]=marker;
        Buffer.BlockCopy(payload,0,block,1,payload.Length);
        uint a=1,b=0;
        for(int i=0;i<block.Length-4;i++){a=(a+block[i])%65521;b=(b+a)%65521;}
        Buffer.BlockCopy(BitConverter.GetBytes((b<<16)|a),0,block,block.Length-4,4);
        Reject<InvalidDataException>(()=>TensorCodec.Decode(block,2048));
    }
    static void Malformed(){
        Reject<InvalidDataException>(()=>TensorCodec.Encode(null));
        Reject<InvalidDataException>(()=>TensorCodec.Encode(new byte[Compute.Input]));
        Reject<InvalidDataException>(()=>TensorCodec.Decode(null,8192));
        Reject<InvalidDataException>(()=>TensorCodec.Decode(new byte[1],int.MaxValue));
        Reject<InvalidDataException>(()=>TensorCodec.Decode(new byte[2049],2048));
        Reject<InvalidDataException>(()=>TensorCodec.Decode(new byte[]{0x10},2048));
        BadBlock(0x23,0,0,1,2,3,4); // zero count
        BadBlock(0x23,1,2,1,2,3,4); // 513 words
        BadBlock(0x23,255,1,1,2,3,4); // 511 words
        BadBlock(0x23,0,2,1,2,3,4,5); // spare byte
        BadBlock(0x23,0,1,1,2,3,4,0,1,1,2,3,4); // duplicate adjacent runs
        var map=new byte[64+4];
        map[0]=1;
        BadBlock(0x21,map); // explicit zero in a word map
        map[0]=3;map[64]=1;
        BadBlock(0x21,map); // missing second word
        map[0]=0;
        BadBlock(0x21,map); // unused word
        BadBlock(0x22,map); // truncated byte map
    }
    static void Pipe(){
        foreach(int size in new[]{int.MinValue,0,412,StageRoot.FrameSize+1,int.MaxValue}){
            using(var s=new MemoryStream(BitConverter.GetBytes(size)))
                Reject<InvalidDataException>(()=>Compute.ReadPackedReply(s));
        }
        using(var s=new MemoryStream()){
            Compute.Write(s,BitConverter.GetBytes(413),new byte[414]);
            s.Position=0;
            Reject<InvalidDataException>(()=>Compute.ReadPackedReply(s));
            foreach(int length in new[]{3,4+412}){
                s.SetLength(length);s.Position=0;
                Reject<EndOfStreamException>(()=>Compute.ReadPackedReply(s));
            }
        }
    }

    // Positive, distinct adjacent float32 values. W selects the first 16 columns.
    static void Dense(byte[] input){
        Array.Clear(input,0,input.Length);
        for(int row=0;row<128;row++)for(int col=0;col<16;col++){
            int p=(row*32+col)*4;
            input[p]=(byte)(col+1);input[p+1]=(byte)(row+1);
            input[p+2]=0x81;input[p+3]=0x3f;
        }
        for(int col=0;col<16;col++){
            int p=16384+4*(col*16+col);
            input[p+2]=0x80;input[p+3]=0x3f;
        }
    }
    static void Authentication(RSACng key,byte[] context,byte[] frame){
        Reject<InvalidDataException>(()=>Compute.Decrypt(key,context,frame));
        Reject<InvalidDataException>(()=>Compute.DecryptPacked(key,context,new byte[412]));
        Reject<InvalidDataException>(()=>Compute.DecryptPacked(key,context,new byte[StageRoot.FrameSize+1]));
        Reject<InvalidDataException>(()=>Compute.DecryptPacked(key,new byte[31],frame));
        context[31]^=1;
        try{Reject<CryptographicException>(()=>Compute.DecryptPacked(key,context,frame));}
        finally{context[31]^=1;}
        foreach(int i in new[]{384,396,frame.Length-1}){
            frame[i]^=1;
            try{Reject<CryptographicException>(()=>Compute.DecryptPacked(key,context,frame));}
            finally{frame[i]^=1;}
        }
    }
    static void Workers(){
        using(var key=new RSACng(3072))
        using(var limits=new WorkLimits(10,256,false,0)){
            int starts=0;
            limits.ConfigureWorker=psi=>{
                Check(psi.CreateNoWindow&&psi.Arguments=="--compute"&&limits.WorkerId==0,"子进程启动配置异常");
                starts++;
            };
            var stop=CancellationToken.None;
            byte[] context=new byte[32],pub=key.ExportParameters(false).Modulus,input=Compute.Sample();
            byte[] legacy=null,reference=null,frame=null,result=null;
            try{
                Reject<InvalidDataException>(()=>Compute.RunPacked(128,context,pub,input,stop,limits));
                Reject<InvalidDataException>(()=>Compute.RunPacked(0,new byte[33],pub,input,stop,limits));
                Reject<OperationCanceledException>(()=>Compute.RunPacked(0,context,pub,input,new CancellationToken(true),limits));
                Check(starts==0&&limits.WorkerId==0,"无效或已取消任务启动了子进程");
                legacy=Compute.Run(0,context,pub,input,stop,limits);
                Check(legacy.Length==StageRoot.FrameSize,"JS21 帧长改变");
                reference=Compute.Decrypt(key,context,legacy);
                Compute.Verify(input,reference);
                int sampleSize=0;
                for(int batch=0;batch<3;batch++){
                    if(batch==1)Array.Clear(input,0,input.Length);
                    if(batch==2)Dense(input);
                    try{
                        frame=Compute.RunPacked(0,context,pub,input,stop,limits);
                        Check(starts==batch+2&&limits.WorkerId==0&&limits.PeakMiB>0&&limits.Reason=="","批次 Job 未正常释放");
                        result=Compute.DecryptPacked(key,context,frame);
                        Compute.Verify(input,result);
                        if(batch==0){
                            sampleSize=frame.Length;
                            Check(sampleSize>413&&sampleSize<StageRoot.FrameSize&&result.SequenceEqual(reference),"样本与 JS21 不一致");
                            Authentication(key,context,frame);
                        }else if(batch==1)Check(frame.Length==413,"全零帧长度不符");
                        else Check(frame.Length==StageRoot.FrameSize,"密集结果未按原样回退");
                    }finally{Cipher.Zero(result);Cipher.Zero(frame);}
                }
                Console.WriteLine("PASS codec: CPU sample {0} B, zero 413 B, raw/JS21 {1} B",sampleSize,legacy.Length);
            }finally{
                Cipher.Zero(input);Cipher.Zero(context);Cipher.Zero(pub);
                Cipher.Zero(legacy);Cipher.Zero(reference);
            }
        }
    }
    internal static void Run(){
        foreach(int n in new[]{16384,2048,8192})Patterns(n);
        Malformed();Pipe();Workers();
    }
}
