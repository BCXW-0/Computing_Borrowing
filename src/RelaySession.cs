using System;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

internal static partial class Session {
    // There is deliberately no destination in JS24. Only the local profile
    // can choose a server. The invitation binds its pinned identity.
    static string RelayInvite(RelayProfile server,X509Certificate2 endpoint,byte[] ticket,int count){
        var b=new byte[97];
        try{
            b[0]=(byte)count;
            for(int i=0;i<32;i++)b[1+i]=Convert.ToByte(server.Pin.Substring(2*i,2),16);
            Hash(endpoint.RawData).CopyTo(b,33);ticket.CopyTo(b,65);
            return "JS24-"+Convert.ToBase64String(b);
        }finally{Cipher.Zero(b);}
    }
    static byte[] DecodeRelay(string code,RelayProfile server){
        if(server==null||code==null||code.Length!=137||!code.StartsWith("JS24-",StringComparison.Ordinal))
            throw new FormatException();
        var b=Convert.FromBase64String(code.Substring(5));
        if(b.Length!=97||b[0]<2||b[0]>100||RelayTls.Hex(Slice(b,1,32))!=server.Pin||
            Convert.ToBase64String(b)!=code.Substring(5)){
            Cipher.Zero(b);throw new FormatException();
        }
        return b;
    }
    internal static int RelayCount(string code,RelayProfile server){
        var b=DecodeRelay(code,server);
        try{return b[0];}finally{Cipher.Zero(b);}
    }

    internal static string[] HostRelay(RelayProfile server,X509Certificate2 identity,int count,
        Func<int,byte[]> load,string output,Action<string> ready,Action<string> log,CancellationToken stop,
        Action<Phase> report=null,Receipt receipt=null){
        if(server==null||count<2||count>100||load==null)throw new ArgumentException();
        stop.ThrowIfCancellationRequested();
        var ticket=Cipher.Random(32);
        try{
            using(var scope=CancellationTokenSource.CreateLinkedTokenSource(stop))
            using(var socket=new TcpClient(AddressFamily.InterNetwork))
            using(scope.Token.Register(socket.Close))
            using(var owner=new RSACng(3072))
            using(var cert=Certificate()){
                Compute.Require(owner.Key.IsEphemeral);
                scope.CancelAfter(30000);
                using(var link=server.Connect(socket,identity,RelayTls.Initiator)){
                    socket.ReceiveTimeout=185000;scope.CancelAfter(180000);
                    log("已核验自建服务器，等待机主确认 "+count+" 批。邀请最长有效 3 分钟。");
                    ready(RelayInvite(server,cert,ticket,count));
                    try{
                        if(link.ReadByte()!=RelayTls.Paired)throw new AuthenticationException();
                    }finally{ready(null);}
                    scope.CancelAfter(240000);Configure(socket);
                    using(var inner=new SslStream(link,true)){
                        inner.AuthenticateAsServer(cert,false,SslProtocols.None,false);Guard(inner);
                        return ServeBatches(inner,owner,ticket,count,load,output,scope,log,report,receipt);
                    }
                }
            }
        }finally{Cipher.Zero(ticket);}
    }

    internal static void ProvideRelay(RelayProfile server,X509Certificate2 identity,string code,Consent consent,
        int backend,Action<string> log,CancellationToken stop,Action<Phase> report=null,Receipt receipt=null,WorkLimits limits=null){
        if(backend<0||backend>=Backends.Length)throw new ArgumentException();
        var b=DecodeRelay(code,server);int count=b[0];
        string pin=RelayTls.Hex(Slice(b,33,32));
        var ticket=Slice(b,65,32);Cipher.Zero(b);
        try{
            using(var scope=CancellationTokenSource.CreateLinkedTokenSource(stop,
                limits==null?CancellationToken.None:limits.SafetyStop))
            using(var root=new StageRoot())
            using(var socket=new TcpClient(AddressFamily.InterNetwork))
            using(scope.Token.Register(socket.Close)){
                scope.CancelAfter(240000);
                var permit=new StageRoot.BatchPermit(root,consent,count,scope.Token);
                using(var link=server.Connect(socket,identity,RelayTls.Provider)){
                    Configure(socket);
                    using(var inner=new SslStream(link,true,(s,c,ch,e)=>RelayTls.Valid(c,pin))){
                        inner.AuthenticateAsClient("batch-"+pin.Substring(0,24)+".invalid",null,SslProtocols.None,false);
                        Guard(inner);
                        if(!RelayTls.Valid(inner.RemoteCertificate,pin))throw new AuthenticationException();
                        SupplyBatches(inner,ticket,count,backend,permit,scope,log,report,receipt,limits);
                    }
                }
            }
        }finally{Cipher.Zero(ticket);}
    }
}
