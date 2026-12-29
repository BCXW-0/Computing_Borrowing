using System;
using System.IO;

// Equal lengths always mean raw bytes. A short block starts with a shape
// and mode byte. Only an all-zero tensor fits in that byte alone.
internal static class TensorCodec {
    const int Zero=0,WordMap=1,ByteMap=2,Runs=3;
    const int Overhead=1+4; // marker and little-endian Adler-32

    static int Shape(int size){
        switch(size){
            case 16384:return 0x10;
            case 2048:return 0x20;
            case 8192:return 0x40;
            default:throw new InvalidDataException("张量长度不符。");
        }
    }
    static void Require(bool valid){
        if(!valid)throw new InvalidDataException("张量编码不符。");
    }
    // Only detects accidental corruption. Authentication belongs to TLS/GCM.
    // The 16 KiB bound allows both sums to be reduced just once.
    static uint Checksum(byte[] data,int end){
        uint a=1;
        ulong b=0;
        for(int i=0;i<end;i++){a+=data[i];b+=a;}
        return ((uint)(b%65521)<<16)|(a%65521);
    }
    static bool Present(byte[] data,int pos,int width){
        return width==1?data[pos]!=0:BitConverter.ToInt32(data,pos)!=0;
    }
    public static byte[] Encode(byte[] raw){
        Require(raw!=null);
        int shape=Shape(raw.Length),words=0,bytes=0,runs=0,previous=0;
        // Count first. No scratch tensor, dictionary or growing stream.
        for(int i=0;i<raw.Length;i+=4){
            int word=BitConverter.ToInt32(raw,i);
            if(i==0||word!=previous)runs++;
            previous=word;
            if(word==0)continue;
            words++;
            for(int j=i;j<i+4;j++)if(raw[j]!=0)bytes++;
        }
        if(words==0)return new byte[]{(byte)(shape|Zero)};
        int mode=WordMap,size=raw.Length/32+words*4;
        int byteSize=raw.Length/8+bytes;
        if(byteSize<size){mode=ByteMap;size=byteSize;}
        if(runs*6<size){mode=Runs;size=runs*6;}
        if(size+Overhead>=raw.Length)return (byte[])raw.Clone();

        byte[] data=new byte[size+Overhead];
        try{
            data[0]=(byte)(shape|mode);
            int p=1;
            if(mode==Runs){
                // A run is a positive UInt16 count followed by one 32-bit word.
                for(int i=0;i<raw.Length;){
                    int word=BitConverter.ToInt32(raw,i),next=i+4;
                    while(next<raw.Length&&BitConverter.ToInt32(raw,next)==word)next+=4;
                    int count=(next-i)/4;
                    data[p++]=(byte)(count&255);data[p++]=(byte)(count>>8);
                    Buffer.BlockCopy(raw,i,data,p,4);p+=4;
                    i=next;
                }
            }else{
                // One bit per word or byte, low bit first, then nonzero values.
                int width=mode==WordMap?4:1;
                p+=raw.Length/width/8;
                for(int i=0,bit=0;i<raw.Length;i+=width,bit++){
                    if(!Present(raw,i,width))continue;
                    data[1+bit/8]|=(byte)(1<<(bit%8));
                    for(int j=0;j<width;j++)data[p++]=raw[i+j];
                }
            }
            Require(p==data.Length-4);
            uint sum=Checksum(data,p);
            for(int j=0;j<4;j++){data[p++]=(byte)(sum&255);sum>>=8;}
            return data;
        }catch{Cipher.Zero(data);throw;}
    }

    public static byte[] Decode(byte[] data,int expected){
        int shape=Shape(expected);
        Require(data!=null&&data.Length>0&&data.Length<=expected);
        if(data.Length==expected)return (byte[])data.Clone();
        int mode=data[0]^shape;
        if(mode==Zero){Require(data.Length==1);return new byte[expected];}
        Require((mode==WordMap||mode==ByteMap||mode==Runs)&&data.Length>Overhead);
        int end=data.Length-4;
        Require(Checksum(data,end)==BitConverter.ToUInt32(data,end));

        byte[] raw=new byte[expected];
        try{
            int p=1;
            if(mode==Runs){
                int pos=0;
                while(p<end){
                    Require(end-p>=6);
                    int count=BitConverter.ToUInt16(data,p);p+=2;
                    Require(count>0&&count<=(expected-pos)/4);
                    int word=BitConverter.ToInt32(data,p);
                    Require(pos==0||word!=BitConverter.ToInt32(raw,pos-4));
                    Require(word!=0||count!=expected/4);
                    for(int i=0;i<count;i++){
                        for(int j=0;j<4;j++)raw[pos++]=data[p+j];
                    }
                    p+=4;
                }
                Require(pos==expected);
            }else{
                int width=mode==WordMap?4:1;
                p+=expected/width/8;
                Require(p<end);
                for(int i=0,bit=0;i<expected;i+=width,bit++){
                    if((data[1+bit/8]&(1<<(bit%8)))==0)continue;
                    Require(end-p>=width&&Present(data,p,width));
                    for(int j=0;j<width;j++)raw[i+j]=data[p++];
                }
            }
            Require(p==end);
            return raw;
        }catch{Cipher.Zero(raw);throw;}
    }
}
