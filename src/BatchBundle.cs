using System;
using System.IO;
using System.IO.Compression;
using System.Linq;

// Only tensor bytes. No paths, commands, serialized objects or user-defined operators.
internal static class BatchBundle {
    const int X=16384,W=2048;
    internal static byte[] Pack(byte[][] batch){
        Compute.Require(batch!=null&&batch.Length>=2&&batch.Length<=100);
        foreach(var item in batch)Compute.CheckInput(item);
        bool share=batch.Skip(1).All(a=>a.Skip(X).SequenceEqual(batch[0].Skip(X)));
        int length=X*batch.Length+(share?W:W*batch.Length);
        var raw=new byte[length];
        try{
            int stride=share?X:X+W;
            for(int i=0;i<batch.Length;i++)Buffer.BlockCopy(batch[i],0,raw,i*stride,stride);
            if(share)Buffer.BlockCopy(batch[0],X,raw,length-W,W);
            using(var compressed=new MemoryStream()){
                using(var zip=new DeflateStream(compressed,CompressionLevel.Fastest,true))
                    zip.Write(raw,0,length);
                bool useZip=compressed.Length<length;
                byte[] result=new byte[2+(useZip?(int)compressed.Length:length)];
                result[0]=(byte)batch.Length;result[1]=(byte)((share?1:0)|(useZip?2:0));
                Buffer.BlockCopy(useZip?compressed.GetBuffer():raw,0,result,2,result.Length-2);
                Cipher.Zero(compressed.GetBuffer());
                return result;
            }
        }finally{Cipher.Zero(raw);}
    }
    internal static byte[][] Unpack(byte[] packet,int approved){
        Compute.Require(packet!=null&&packet.Length>2&&approved>=2&&approved<=100&&
            packet[0]==approved&&packet[1]<=3&&packet.Length<=approved*Compute.Input+2);
        bool share=(packet[1]&1)!=0,zip=(packet[1]&2)!=0;
        int length=X*approved+(share?W:W*approved);
        Compute.Require(zip?packet.Length-2<length:packet.Length-2==length);
        var batch=new byte[approved][];
        byte[] raw=null;
        try{
            using(var stream=new MemoryStream(packet,2,packet.Length-2,false))
            using(Stream source=zip?(Stream)new DeflateStream(stream,CompressionMode.Decompress):stream){
                raw=Compute.Read(source,length);
                Compute.Require(source.ReadByte()==-1);
            }
            for(int i=0;i<approved;i++){
                var row=batch[i]=new byte[Compute.Input];
                int start=i*(share?X:X+W);
                Buffer.BlockCopy(raw,start,row,0,X);
                Buffer.BlockCopy(raw,share?length-W:start+X,row,X,W);
                Compute.CheckInput(row);
            }
            return batch;
        }catch{foreach(var row in batch)Cipher.Zero(row);throw;}
        finally{Cipher.Zero(raw);}
    }
}
