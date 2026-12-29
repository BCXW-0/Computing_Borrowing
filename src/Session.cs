using System;
using System.Linq;
using System.IO;
using System.Text;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

internal enum Phase { Ready,Connecting,Paired,Saved,Cleared }

internal static partial class Session {
    internal static readonly string[] Backends={"CPU","Direct3D 11 · AMD / Intel","Direct3D 11 · NVIDIA","CUDA · NVIDIA（试验）"};
    public static bool IsPrivate(IPAddress ip){
        if(ip.AddressFamily!=AddressFamily.InterNetwork)return false;
        byte[] a=ip.GetAddressBytes();
        return IPAddress.IsLoopback(ip)||a[0]==10||(a[0]==192&&a[1]==168)||(a[0]==172&&a[1]>=16&&a[1]<=31);
    }
    static bool Equal(byte[] a,byte[] b){
        if(a==null||b==null||a.Length!=b.Length)return false;
        int v=0;for(int i=0;i<a.Length;i++)v|=a[i]^b[i];return v==0;
    }
    static byte[] Hash(byte[] x){using(var h=SHA256.Create())return h.ComputeHash(x);}
    static X509Certificate2 Certificate(){
        return RelayTls.Identity(7);
    }
    static void Guard(SslStream s){
        if(!s.IsEncrypted||!s.IsSigned||(int)s.SslProtocol!=12288)
            throw new AuthenticationException("连接要求 TLS 1.3。");
    }
    static void Configure(TcpClient t){t.NoDelay=true;t.ReceiveTimeout=60000;t.SendTimeout=15000;}
    static string Save(byte[] data,string folder,Action<string> log,string localName=null){
        Directory.CreateDirectory(folder);
        string final=Path.Combine(folder,(localName??Guid.NewGuid().ToString("N"))+".jsr");
        string part=final+".partial";
        bool committed=false;
        try{
            using(var f=new FileStream(part,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None)){
                f.Write(data,0,data.Length);f.Flush(true);f.Position=0;
                byte[] check=Compute.Read(f,data.Length);
                try{Compute.Require(Equal(check,data)&&f.Length==data.Length);}finally{Cipher.Zero(check);}
            }
            File.Move(part,final);committed=true;
            using(var f=File.OpenRead(final)){
                byte[] saved=Compute.Read(f,data.Length);
                try{Compute.Require(Equal(saved,data)&&f.Length==data.Length);}finally{Cipher.Zero(saved);}
            }
        }catch{
            log(committed?"结果已在本机生成，但重读未通过。请核对本机 .jsr，未发送提交确认。":
                "成果未提交。本机结果目录可能有 .partial 文件，请手动复核。");
            throw;
        }
        return final;
    }
    static string Invite(IPEndPoint endpoint,byte[] fingerprint,byte[] ticket){
        return "JS21-"+Convert.ToBase64String(endpoint.Address.GetAddressBytes()
            .Concat(BitConverter.GetBytes((ushort)endpoint.Port)).Concat(fingerprint).Concat(ticket).ToArray());
    }
    static byte[] Decode(string code){
        if(code==null||code.Length!=101)throw new FormatException();
        bool many=code.StartsWith("JS23-",StringComparison.Ordinal);
        if(!many&&!code.StartsWith("JS21-",StringComparison.Ordinal))throw new FormatException();
        byte[] b=Convert.FromBase64String(code.Substring(5));
        if(b.Length!=(many?71:70)||BitConverter.ToUInt16(b,4)==0||
            (many&&(b[70]<2||b[70]>100))||Convert.ToBase64String(b)!=code.Substring(5)){
            Cipher.Zero(b);throw new FormatException();
        }
        return b;
    }
    internal static int BatchCount(string code){
        byte[] b=Decode(code);
        try{
            if(!IsPrivate(new IPAddress(b.Take(4).ToArray())))throw new FormatException();
            return b.Length==71?b[70]:1;
        }finally{Cipher.Zero(b);}
    }
    public static IPAddress Destination(string code){
        byte[] b=Decode(code);
        try{
            var ip=new IPAddress(b.Take(4).ToArray());
            if(!IsPrivate(ip))throw new FormatException();
            return ip;
        }finally{Cipher.Zero(b);}
    }
    static void Check(Stream s,int marker,byte expected,byte[] id){
        if(marker!=expected||!Equal(Compute.Read(s,32),id))throw new InvalidDataException("本轮确认缺失。");
    }
    public static string Host(IPAddress bind,byte[] input,string output,Action<string> ready,Action<string> log,CancellationToken stop,Action<Phase> report=null,Receipt receipt=null){
        Compute.CheckInput(input);
        if(!IsPrivate(bind))throw new ArgumentException();
        var listener=new TcpListener(bind,0);listener.Server.ExclusiveAddressUse=true;
        byte[] ticket=Cipher.Random(32),id=Cipher.Random(32),result=null;
        string saved=null;
        bool confirmed=false;
        try{
            using(var owner=new RSACng(3072))
            using(var cert=Certificate())
            using(var expiry=CancellationTokenSource.CreateLinkedTokenSource(stop)){
                Compute.Require(owner.Key.IsEphemeral);
                expiry.CancelAfter(180000);listener.Start(1);
                log("正在等待机主。邀请限用一次，3 分钟内加入。");
                ready(Invite((IPEndPoint)listener.LocalEndpoint,Hash(cert.RawData),ticket));
                TcpClient socket;
                using(expiry.Token.Register(listener.Stop)){socket=listener.AcceptTcpClient();}
                listener.Stop();
                ready(null);
                using(socket)
                using(stop.Register(socket.Close))
                using(var tls=new SslStream(socket.GetStream(),false)){
                    Configure(socket);
                    if(!IsPrivate(((IPEndPoint)socket.Client.RemoteEndPoint).Address))throw new UnauthorizedAccessException();
                    tls.AuthenticateAsServer(cert,false,SslProtocols.None,false);Guard(tls);
                    Stream wire=receipt==null?tls:receipt.Track(tls,false);
                    byte[] received=Compute.Read(wire,32);
                    try{if(!Equal(ticket,received))throw new AuthenticationException();}
                    finally{Cipher.Zero(received);}
                    int backend=wire.ReadByte();Compute.Require(backend>=0&&backend<Backends.Length);
                    if(receipt!=null)receipt.Paired(false,backend);
                    if(report!=null)report(Phase.Paired);
                    log("TLS 1.3 配对通过。机主已授权本轮计算与清理。");
                    log("已选 "+Backends[backend]+"。正在发送 18 KiB 输入。");
                    stop.ThrowIfCancellationRequested();
                    Compute.Write(wire,id,owner.ExportParameters(false).Modulus,input);
                    byte[] frame=Compute.Read(wire,StageRoot.FrameSize);
                    result=Compute.Decrypt(owner,id,frame);
                    Compute.Verify(input,result);stop.ThrowIfCancellationRequested();
                    saved=Save(result,output,log);
                    if(receipt!=null)receipt.Saved(false);
                    if(report!=null)report(Phase.Saved);
                    log("成果已核对并保存到本机。等待提供端清理回执。");
                    Compute.Write(wire,new byte[]{0x43},id,Hash(frame));
                    ReadReceipt(wire,id,backend,receipt);
                    confirmed=true;
                    log("提供端报告工作进程已退出，受控内存已清零。"+(backend==0?"本轮未用 GPU。":"GPU 缓冲区已回读为零并释放。"));
                    log("提供端报告本次加密暂存文件已移除。清理回执已核验。");
                    return saved;
                }
            }
        }catch{
            if(saved!=null&&!confirmed)log("本地成果已保存。清理未确认，请联系机主核对。");
            throw;
        }finally{listener.Stop();Cipher.Zero(ticket);Cipher.Zero(result);}
    }
    internal static void RequireReceipt(byte[] p,int backend){
        Compute.Require(Equal(p,new byte[]{(byte)backend,1,1,(byte)(backend==0?0:1)}));
    }
    internal static void ReadReceipt(Stream wire,byte[] id,int backend,Receipt receipt){
        int marker=wire.ReadByte();
        try{
            Check(wire,marker,0x52,id);
            RequireReceipt(Compute.Read(wire,4),backend);
        }catch(InvalidDataException){
            // Preserve the original exception on EOF without claiming a receipt arrived.
            if(marker>=0&&receipt!=null)receipt.Received(false);
            throw;
        }
        if(receipt!=null)receipt.Received(true);
    }
    static bool CloseStage(StageRoot.Lease file,Receipt receipt,bool aborted){
        bool absent=false;
        try{absent=file.CloseAndCheck();return absent;}
        finally{if(receipt!=null)receipt.StageChecked(absent,aborted);}
    }
    public static void Provide(string code,Consent consent,int backend,Action<string> log,CancellationToken stop,Action<Phase> report=null,Receipt receipt=null,WorkLimits limits=null){
        if(backend<0||backend>=Backends.Length)throw new ArgumentException();
        IPAddress ip=Destination(code);
        if(code.StartsWith("JS23-",StringComparison.Ordinal)){
            ProvideMany(ip,code,consent,backend,log,stop,report,receipt,limits);
            return;
        }
        byte[] b=Decode(code);
        int port=BitConverter.ToUInt16(b,4);
        byte[] pin=b.Skip(6).Take(32).ToArray(),ticket=b.Skip(38).ToArray();
        Cipher.Zero(b);
        byte[] input=null;
        bool removed=false;
        try{
            stop.ThrowIfCancellationRequested();
            using(var root=new StageRoot())
            using(var file=root.New(consent)){
                try{
                    log("已取得本轮授权，暂存文件以独占方式新建。");
                    using(var socket=new TcpClient(AddressFamily.InterNetwork))
                    using(stop.Register(socket.Close)){
                        Configure(socket);
                        var connecting=socket.ConnectAsync(ip,port);
                        if(!connecting.Wait(12000))throw new TimeoutException();
                        using(var tls=new SslStream(socket.GetStream(),false,(s,c,chain,err)=>c!=null&&Equal(pin,Hash(c.GetRawCertData())))){
                            tls.AuthenticateAsClient("JieSuan",null,SslProtocols.None,false);Guard(tls);
                            Stream wire=receipt==null?tls:receipt.Track(tls,true);
                            Compute.Write(wire,ticket,new byte[]{(byte)backend});
                            byte[] id=Compute.Read(wire,32),pub=Compute.Read(wire,384);
                            input=Compute.Read(wire,Compute.Input);
                            if(receipt!=null)receipt.Paired(true,backend);
                            if(report!=null)report(Phase.Paired);
                            log("已连接发起端，正在计算。仅执行内置矩阵运算。");
                            byte[] encrypted=null;
                            try{encrypted=Compute.Run(backend,id,pub,input,stop,limits);}
                            finally{
                                if(receipt!=null)receipt.WorkerEnded(encrypted!=null);
                                Cipher.Zero(input);
                            }
                            if(receipt!=null)receipt.InputCleared();
                            log("计算进程已退出，输入和结果缓冲已清零。"+(backend==0?"":"GPU 清零回读通过。"));
                            byte[] staged=file.Store(encrypted);
                            Compute.Write(wire,staged);
                            log("密文已发出，等待发起端确认保存。");
                            Check(wire,wire.ReadByte(),0x43,id);
                            Compute.Require(Equal(Hash(staged),Compute.Read(wire,32)));
                            if(receipt!=null)receipt.Saved(true);
                            if(report!=null)report(Phase.Saved);
                            removed=CloseStage(file,receipt,false);
                            if(!removed)throw new IOException("暂存文件路径待复核。");
                            Compute.Write(wire,new byte[]{0x52},id,new byte[]{(byte)backend,1,1,(byte)(backend==0?0:1)});
                            if(receipt!=null)receipt.Sent();
                            log("已收到保存确认。本次暂存文件已移除，回执已发送。");
                        }
                    }
                }finally{
                    if(!removed){
                        try{removed=CloseStage(file,receipt,true);}
                        finally{log(removed?"本轮已中止，暂存路径已复查。完整回执未确认。":"本轮暂存未确认，请打开残留检查。");}
                    }
                }
            }
        }finally{Cipher.Zero(input);Cipher.Zero(ticket);}
    }
}
