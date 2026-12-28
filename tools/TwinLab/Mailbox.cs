using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// One test session at a time. No arbitrary socket destination, persisted invite or
// file transfer. The only accepted traffic after setup consists of TLS records.
internal class Mailbox {
    internal string Tag;
    internal CancellationToken Stop;
    internal Action<string> Status;
    internal Func<string,string> Read = ReadTest;
    internal Action<string> Write = Publish;
    internal int Chunk=12288;
    int serial;
    const string Prefix="JS23LAB/";
    [DllImport("user32.dll")] static extern bool OpenClipboard(IntPtr h);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint format);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr h);
    [DllImport("kernel32.dll")] static extern UIntPtr GlobalSize(IntPtr h);
    static string ReadTest(string prefix){
        if(!OpenClipboard(IntPtr.Zero))return null;
        try{
            var mem=GetClipboardData(13);
            if(mem==IntPtr.Zero)return null;
            ulong bytes=GlobalSize(mem).ToUInt64();
            if(bytes<(ulong)(2*prefix.Length+2)||bytes>65536)return null;
            var ptr=GlobalLock(mem);if(ptr==IntPtr.Zero)return null;
            try{
                // Do not materialize unrelated clipboard contents.
                for(int i=0;i<prefix.Length;i++)
                    if(Marshal.ReadInt16(ptr,i*2)!=prefix[i])return null;
                int n=prefix.Length;
                while(n<((int)bytes/2)&&Marshal.ReadInt16(ptr,n*2)!=0)n++;
                return n<((int)bytes/2)?Marshal.PtrToStringUni(ptr,n):null;
            }finally{GlobalUnlock(mem);}
        }finally{CloseClipboard();}
    }
    static void Publish(string text){
        var data=new DataObject();
        data.SetData(DataFormats.UnicodeText,text);
        data.SetData("CanIncludeInClipboardHistory",new MemoryStream(new byte[4]));
        data.SetData("CanUploadToCloudClipboard",new MemoryStream(new byte[4]));
        Clipboard.SetDataObject(data,true,4,50);
    }
    internal static string Fingerprint(byte[] modulus){
        using(var sha=SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(modulus),0,8).Replace("-","");
    }
    string Frame(string side,int index){return Prefix+Tag+"/"+side+index+"/";}
    void Send(string s){
        Stop.ThrowIfCancellationRequested();
        try{Write(s+"/"+(++serial));}catch(ExternalException){}
    }
    internal byte[] Exchange(bool provider,int index,byte[] data,Task session){
        string message=data==null?null:Frame(provider?"P":"H",index)+Convert.ToBase64String(data);
        string want=Frame(provider?"H":"P",provider?index:index+(data==null?0:1));
        string previous=Frame("H",index-1);
        var clock=Stopwatch.StartNew();
        long next=0;
        Status((provider?"P":"H")+index+"  "+(data==null?"wait":data.Length+" B"));
        while(true){
            Stop.ThrowIfCancellationRequested();
            if(session!=null&&(session.IsFaulted||session.IsCanceled))session.GetAwaiter().GetResult();
            var answer=Read(want);
            if(answer!=null){
                int end=answer.LastIndexOf('/');
                if(end>=want.Length){
                    var packet=Convert.FromBase64String(answer.Substring(want.Length,end-want.Length));
                    Compute.Require(packet.Length<=16384);
                    return packet;
                }
            }
            // Only the host retries on its timer. The provider replays its
            // previous answer if it sees the same request with a new serial.
            if(message!=null&&clock.ElapsedMilliseconds>=next){
                if(!provider||index==0||next==0||Read(previous)!=null)Send(message);
                next=clock.ElapsedMilliseconds+(provider&&index>0?850:2200);
            }
            if(clock.ElapsedMilliseconds>(index==0?135000:42000))throw new TimeoutException("frame "+index);
            Thread.Sleep(45);
        }
    }
    internal void Finish(int index){
        string msg=Frame("H",index)+"/w==";
        Send(msg);Thread.Sleep(380);Send(msg);
    }
    internal static byte[] Envelope(byte[] pub,string invite){
        using(var rsa=new RSACng()){
            rsa.ImportParameters(new RSAParameters{Modulus=pub,Exponent=new byte[]{1,0,1}});
            byte[] plain=Encoding.ASCII.GetBytes(invite);
            try{return rsa.Encrypt(plain,RSAEncryptionPadding.OaepSHA256);}
            finally{Cipher.Zero(plain);}
        }
    }
    internal static string Unwrap(RSACng key,byte[] blob,int port,int count){
        var plain=key.Decrypt(blob,RSAEncryptionPadding.OaepSHA256);
        try{
            string code=Encoding.ASCII.GetString(plain);
            Compute.Require(Session.Destination(code).Equals(System.Net.IPAddress.Loopback)&&Session.BatchCount(code)==count);
            byte[] raw=Convert.FromBase64String(code.Substring(5));
            try{
                BitConverter.GetBytes((ushort)port).CopyTo(raw,4);
                return "JS23-"+Convert.ToBase64String(raw);
            }finally{Cipher.Zero(raw);}
        }finally{Cipher.Zero(plain);}
    }
    internal static int Port(string code){
        Compute.Require(Session.Destination(code).Equals(System.Net.IPAddress.Loopback));
        byte[] raw=Convert.FromBase64String(code.Substring(5));
        try{return BitConverter.ToUInt16(raw,4);}finally{Cipher.Zero(raw);}
    }
    internal byte[] Drain(TcpClient socket,Task session){
        var watch=Stopwatch.StartNew();
        while(socket.Available==0&&!session.IsCompleted&&watch.ElapsedMilliseconds<450){
            Stop.ThrowIfCancellationRequested();Thread.Sleep(15);
        }
        if(socket.Available>0)Thread.Sleep(70);
        int n=Math.Min(Chunk,socket.Available);
        return n==0?new byte[0]:Compute.Read(socket.GetStream(),n);
    }
}
