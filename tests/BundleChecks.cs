using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

internal static class BundleChecks {
    static void Reject(Action trial){
        try{trial();}catch(InvalidDataException){return;}catch(EndOfStreamException){return;}
        throw new Exception("Invalid batch packet accepted");
    }
    static void Exercise(int count,bool same,bool dense){
        var batch=new byte[count][];
        var random=new Random(20261228);
        for(int i=0;i<count;i++){
            byte[] row=Compute.Sample();
            if(dense){
                var f=new float[4608];
                for(int j=0;j<f.Length;j++)f[j]=(float)(random.NextDouble()*2-1);
                Buffer.BlockCopy(f,0,row,0,row.Length);
                if(same&&i!=0)Buffer.BlockCopy(batch[0],16384,row,16384,2048);
            }else{
                BitConverter.GetBytes((i+1)/8f).CopyTo(row,0);
                if(!same)BitConverter.GetBytes((i+1)/8f).CopyTo(row,row.Length-4);
            }
            batch[i]=row;
        }
        var clock=Stopwatch.StartNew();
        var packet=BatchBundle.Pack(batch);
        double packing=clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        var decoded=BatchBundle.Unpack(packet,count);
        double unpacking=clock.Elapsed.TotalMilliseconds;
        Compute.Require(((packet[1]&1)!=0)==same);
        for(int i=0;i<count;i++)Compute.Require(batch[i].SequenceEqual(decoded[i]));
        Console.WriteLine("Bundle batches={0} sharedW={1} dense={2} raw={3} packed={4} packMs={5:F2} unpackMs={6:F2}",
            count,same,dense,count*Compute.Input,packet.Length,packing,unpacking);
        Reject(()=>BatchBundle.Unpack(packet,count-1));
        var shortened=packet.Take(packet.Length/2).ToArray();
        Reject(()=>BatchBundle.Unpack(shortened,count));
        packet[1]=4;Reject(()=>BatchBundle.Unpack(packet,count));
    }
    internal static void Run(){
        Reject(()=>BatchBundle.Pack(new[]{Compute.Sample()}));
        Reject(()=>BatchBundle.Unpack(new byte[2000000],100));
        foreach(int n in new[]{2,4,32,100})foreach(bool same in new[]{true,false})
            foreach(bool dense in new[]{false,true})Exercise(n,same,dense);
        byte[] row=Compute.Sample();BitConverter.GetBytes(float.PositiveInfinity).CopyTo(row,0);
        Reject(()=>BatchBundle.Pack(new[]{Compute.Sample(),row}));
    }
}
