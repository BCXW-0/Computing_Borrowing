using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.Win32.SafeHandles;

// These capabilities live only in the local provider process and are never deserialized.
internal sealed class Consent {
    int remaining=1;
    readonly DateTime expires=DateTime.UtcNow.AddMinutes(3);
    readonly bool approved;
    public Consent(bool lend, bool clean){ approved=lend && clean; }
    internal void RequirePending(){
        if(!approved || DateTime.UtcNow>expires || Volatile.Read(ref remaining)!=1)
            throw new UnauthorizedAccessException("机主需要另行同意本轮计算和本轮清理。");
    }
    public void Take(){
        if(!approved || DateTime.UtcNow>expires || Interlocked.Exchange(ref remaining,0)!=1)
            throw new UnauthorizedAccessException("机主需要另行同意本轮计算和本轮清理。");
    }
}

internal sealed class StageRoot : IDisposable {
    [StructLayout(LayoutKind.Sequential)]
    struct Info {
        public uint flags,createdLow,createdHigh,accessLow,accessHigh,writeLow,writeHigh,volume,high,low,links,idHigh,idLow;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string name,uint mode,uint share,IntPtr sa,uint how,uint attr,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool GetFileInformationByHandle(SafeFileHandle f,out Info info);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle f,StringBuilder b,uint n,uint flags);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool SetFileInformationByHandle(SafeFileHandle f,int type,ref int on,uint size);
    readonly SafeFileHandle root;
    internal readonly string Folder;
    static readonly byte[] Purpose=Encoding.ASCII.GetBytes("JieSuan/staging/2.1");
    public const int FrameSize=384+12+8192+16;
    internal static string Location {
        get {
#if LAB
            return Path.Combine(Tests.dir,"provider");
#else
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"JieSuan.Stage.v21");
#endif
        }
    }
    public StageRoot():this(Location){}
#if LAB
    internal
#else
    private
#endif
    StageRoot(string path){
        Folder=Path.GetFullPath(path);
        var drive=new DriveInfo(Path.GetPathRoot(Folder));
        if(drive.DriveType!=DriveType.Fixed||drive.DriveFormat!="NTFS")throw new NotSupportedException("需要本机 NTFS 暂存区。");
        Directory.CreateDirectory(Folder);
        // Do not share DELETE on this directory while any stage operation is in progress.
        root=CreateFileW(Folder,0x80,3,IntPtr.Zero,3,0x02200000,IntPtr.Zero);
        try{Identity(root,Folder,true);}catch{root.Dispose();throw;}
    }
    static string Identity(SafeFileHandle h,string expected,bool directory){
        if(h.IsInvalid)throw new Win32Exception(Marshal.GetLastWin32Error());
        Info i;
        if(!GetFileInformationByHandle(h,out i))throw new Win32Exception();
        var name=new StringBuilder(2048);
        uint len=GetFinalPathNameByHandleW(h,name,2048,0);
        if(len==0||len>=2048||!String.Equals(name.ToString(),@"\\?\"+expected,StringComparison.OrdinalIgnoreCase)
            ||(i.flags&0x400)!=0||((i.flags&16)!=0)!=directory||(!directory&&i.links!=1))
            throw new InvalidDataException("链接、路径或文件身份异常。");
        return String.Format("{0:X8}{1:X8}{2:X8}{3:X8}{4:X8}",i.volume,i.idHigh,i.idLow,i.createdHigh,i.createdLow);
    }
    string Name(string leaf){
        Guid id;
        if(leaf==null||leaf.Length!=36||!Guid.TryParseExact(leaf.Substring(0,32),"N",out id)||leaf!=id.ToString("N")+".jsc")
            throw new InvalidDataException("不是借算的随机文件名。");
        Identity(root,Folder,true);
        return Path.Combine(Folder,leaf);
    }
    public bool Absent(string leaf){
        string path=Name(leaf);
        try{File.GetAttributes(path);return false;}
        catch(FileNotFoundException){
            return !Directory.EnumerateFileSystemEntries(Folder).Any(s=>String.Equals(path,s,StringComparison.OrdinalIgnoreCase));
        }
    }
    static byte[] Evidence(string leaf,string fileId,byte[] body,long sealLength){
        using(var sha=SHA256.Create())
            return Encoding.ASCII.GetBytes("JS21/"+leaf+"/"+fileId+"/"+sealLength.ToString("X8")+"/"+Convert.ToBase64String(sha.ComputeHash(body)));
    }
    static void Exact(FileStream stream,byte[] a){
        int n=0;
        while(n<a.Length){int r=stream.Read(a,n,a.Length-n);if(r==0)throw new EndOfStreamException();n+=r;}
    }
    public sealed class Lease:IDisposable {
        readonly StageRoot owner;
        readonly FileStream stream;
        readonly string fileId;
        internal readonly string Leaf;
        internal Lease(StageRoot r,Consent permit):this(r,permit,Guid.NewGuid().ToString("N")+".jsc",true){}
#if LAB
        internal
#else
        private
#endif
        Lease(StageRoot r,Consent permit,string leaf,bool auto):this(r,Authorize(permit,leaf),auto){}
        static string Authorize(Consent permit,string leaf){
            permit.Take();
            return leaf;
        }
        internal Lease(BatchPermit batch):this(batch.Claim(),Guid.NewGuid().ToString("N")+".jsc",true){}
        private Lease(StageRoot r,string leaf,bool auto){
            owner=r;Leaf=leaf;string p=r.Name(leaf);
            stream=new FileStream(p,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,4096,
                (auto?FileOptions.DeleteOnClose:FileOptions.None)|FileOptions.WriteThrough);
            try{fileId=Identity(stream.SafeFileHandle,p,false);}catch{stream.Dispose();throw;}
        }
        public byte[] Store(byte[] frame){
            if(frame.Length!=FrameSize||stream.Length!=0)throw new InvalidDataException();
            int length=ProtectedData.Protect(Evidence(Leaf,fileId,frame,0),Purpose,DataProtectionScope.CurrentUser).Length;
            byte[] seal=ProtectedData.Protect(Evidence(Leaf,fileId,frame,length),Purpose,DataProtectionScope.CurrentUser);
            if(length!=seal.Length)throw new InvalidDataException();
            stream.Write(frame,0,frame.Length);stream.Write(seal,0,seal.Length);stream.Flush(true);
            stream.Position=0;byte[] copy=new byte[FrameSize];Exact(stream,copy);
            if(!copy.SequenceEqual(frame))throw new IOException("密文回读不一致。");
            return copy;
        }
        public bool CloseAndCheck(){
            stream.Dispose();
            return owner.Absent(Leaf);
        }
        public void Dispose(){stream.Dispose();}
    }
    public Lease New(Consent permission){return new Lease(this,permission);}
    // A local, finite capability. Only the receiver owns this object. No path
    // or deletion operation is accepted from the initiator.
    internal sealed class BatchPermit {
        readonly StageRoot owner;
        readonly CancellationToken stop;
        int left;
        internal BatchPermit(StageRoot owner,Consent consent,int count,CancellationToken stop){
            Compute.Require(count>=2 && count<=100);
            stop.ThrowIfCancellationRequested();
            consent.Take();
            this.owner=owner;this.stop=stop;left=count;
        }
        internal StageRoot Claim(){
            stop.ThrowIfCancellationRequested();
            if(Interlocked.Decrement(ref left)<0)throw new UnauthorizedAccessException();
            return owner;
        }
    }
    // The path never crosses the network. Every test, including file identity and DPAPI,
    // is repeated on the same exclusive handle used to request deletion.
    internal sealed class Candidate {
        internal readonly string Leaf,IdentityDigest;
        internal Candidate(string leaf,string digest){Leaf=leaf;IdentityDigest=digest;}
        public override string ToString(){return Leaf;}
    }
    internal Candidate Inspect(string leaf){return Review(leaf,null);}
    internal void RemoveConfirmed(Candidate selected,bool granted){
        if(!granted||selected==null)throw new UnauthorizedAccessException();
        Review(selected.Leaf,selected);
        if(!Absent(selected.Leaf))throw new IOException("路径未确认移除。");
    }
    Candidate Review(string leaf,Candidate selected){
        bool remove=selected!=null;
        string path=Name(leaf);
        using(var h=CreateFileW(path,remove?0x80010000u:0x80000000u,0,IntPtr.Zero,3,0x00200000,IntPtr.Zero)){
            string id=Identity(h,path,false);
            using(var f=new FileStream(h,FileAccess.Read)){
                long rest=f.Length-FrameSize;
                if(rest<=0||rest>4096)throw new InvalidDataException();
                byte[] frame=new byte[FrameSize],seal=new byte[(int)rest];
                Exact(f,frame);Exact(f,seal);
                if(!Evidence(leaf,id,frame,rest).SequenceEqual(ProtectedData.Unprotect(seal,Purpose,DataProtectionScope.CurrentUser)))
                    throw new InvalidDataException("缺少匹配的任务凭证。");
                // Consent is tied to the exact object seen on the previous screen, including its seal.
                string digest;
                using(var hash=SHA256.Create())digest=Convert.ToBase64String(hash.ComputeHash(seal));
                if(remove){
                    if(selected.IdentityDigest!=digest)throw new InvalidDataException("选中的文件已改变，原授权失效。");
                    if(id!=Identity(h,path,false))throw new InvalidDataException();
                    int yes=1;
                    if(!SetFileInformationByHandle(h,4,ref yes,4))throw new Win32Exception();
                }
                return new Candidate(leaf,digest);
            }
        }
    }
    public string[] List(int offset=0){
        return Directory.EnumerateFiles(Folder,"*.jsc",SearchOption.TopDirectoryOnly)
            .Skip(offset).Select(Path.GetFileName).Take(101).ToArray();
    }
    public void Dispose(){root.Dispose();}
}
