using System;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Threading;

// One integer in an ephemeral mapping. No tensor, user data or command is shared here.
internal sealed class GpuPacing:IDisposable {
    const string Key="JIESUAN_BATCH_INTERVAL";
    const string Prefix=@"Local\JieSuan.Gap.";
    readonly string name;
    MemoryMappedFile map;
    MemoryMappedViewAccessor view;
    internal const int Batches=32, Rows=4, RowBytes=32*4, TileBytes=Rows*16*4;
    internal GpuPacing(int delay){
        name=Prefix+Guid.NewGuid().ToString("N");
        try{
            map=MemoryMappedFile.CreateNew(name,4,MemoryMappedFileAccess.ReadWrite);
            view=map.CreateViewAccessor(0,4);
            Set(delay);
        }catch{Dispose();throw;}
    }
    internal void Configure(ProcessStartInfo start){start.EnvironmentVariables[Key]=name;}
    internal void Set(int delay){
        if(delay<0||delay>200)throw new ArgumentOutOfRangeException();
        view.Write(0,delay);
    }
    GpuPacing(string source){
        if(source==null)return;
        Guid id;
        if(!source.StartsWith(Prefix,StringComparison.Ordinal)||!Guid.TryParseExact(source.Substring(Prefix.Length),"N",out id))
            throw new InvalidOperationException();
        try{
            map=MemoryMappedFile.OpenExisting(source,MemoryMappedFileRights.Read);
            view=map.CreateViewAccessor(0,4,MemoryMappedFileAccess.Read);
        }catch{Dispose();throw;}
    }
    internal static GpuPacing Open(){return new GpuPacing(Environment.GetEnvironmentVariable(Key));}
    internal void Before(int batch){
        if(batch==0||view==null)return;
        var sw=Stopwatch.StartNew();
        for(;;){
            int delay=view.ReadInt32(0);
            if(delay<0||delay>200)throw new InvalidOperationException();
            int left=delay-(int)sw.ElapsedMilliseconds;
            if(left<=0)return;
            Thread.Sleep(Math.Min(20,left));
        }
    }
    public void Dispose(){if(view!=null)view.Dispose();if(map!=null)map.Dispose();}
}
