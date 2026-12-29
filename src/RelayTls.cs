using System;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;

// The same short-lived TLS identities are used by the GUI and the standalone
// relay. Only certificate digests are exchanged out of band.
internal static class RelayTls {
    internal const byte Initiator=1, Provider=2, Paired=36;
    internal static X509Certificate2 Identity(int minutes=20){
#if NET8_0_OR_GREATER
        using(var key=RSA.Create()){
            key.KeySize=2048;
#else
        using(var key=new RSACng(2048)){
#endif
            var request=new CertificateRequest("CN=JieSuan",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            using(var cert=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-2),DateTimeOffset.UtcNow.AddMinutes(minutes))){
#if NET8_0_OR_GREATER
                if(!OperatingSystem.IsWindows())return new X509Certificate2(cert);
#endif
                // Windows Schannel needs a discoverable provider key.
                byte[] pfx=cert.Export(X509ContentType.Pfx);
                try{return new X509Certificate2(pfx,(string)null,X509KeyStorageFlags.UserKeySet);}
                finally{Array.Clear(pfx,0,pfx.Length);}
            }
        }
    }
    internal static string Pin(X509Certificate cert){
        using(var sha=SHA256.Create())return Hex(sha.ComputeHash(cert.GetRawCertData()));
    }
    internal static string Hex(byte[] bytes){return BitConverter.ToString(bytes).Replace("-","");}
    internal static string Normalize(string pin){
        if(pin==null||!Regex.IsMatch(pin,@"\A[0-9a-fA-F]{64}\z"))throw new FormatException("证书指纹应为 64 位十六进制数。");
        return pin.ToUpperInvariant();
    }
    internal static bool Valid(X509Certificate cert,string pin){
        if(cert==null||Pin(cert)!=pin)return false;
        using(var copy=new X509Certificate2(cert)){
            var now=DateTime.UtcNow;
            return copy.NotBefore.ToUniversalTime()<=now&&now<copy.NotAfter.ToUniversalTime();
        }
    }
    internal static void Check(SslStream tls,string expected){
        if(!tls.IsEncrypted||!tls.IsSigned||!tls.IsMutuallyAuthenticated||
            (int)tls.SslProtocol!=12288||!Valid(tls.RemoteCertificate,expected))
            throw new AuthenticationException("中继需要双方证书匹配且使用 TLS 1.3。");
    }
}

#if !RELAY
internal sealed class RelayProfile {
    internal readonly string Host,Pin;
    internal readonly int Port;
    internal string Endpoint {get{return Host+":"+Port;}}
    internal RelayProfile(string host,int port,string pin){
        if(String.IsNullOrEmpty(host)||host.Length>253||port<1||port>65535||
            !Regex.IsMatch(host,@"\A[a-zA-Z0-9.-]+\z"))throw new FormatException();
        IPAddress ip;
        if(IPAddress.TryParse(host,out ip)){
            if(ip.AddressFamily!=AddressFamily.InterNetwork||ip.ToString()!=host||
                ip.GetAddressBytes()[0]==0||ip.GetAddressBytes()[0]>=224)throw new FormatException();
        }else{
            if(Regex.IsMatch(host,@"\A[0-9.]+\z"))throw new FormatException();
            foreach(var label in host.Split('.'))
                if(label.Length<1||label.Length>63||label.StartsWith("-")||label.EndsWith("-"))throw new FormatException();
        }
        Host=host;Port=port;Pin=RelayTls.Normalize(pin);
    }
    internal SslStream Connect(TcpClient socket,X509Certificate2 identity,byte role){
        if(identity==null||!identity.HasPrivateKey||!RelayTls.Valid(identity,RelayTls.Pin(identity)))
            throw new AuthenticationException("本机临时身份已失效。");
        socket.NoDelay=true;socket.ReceiveTimeout=12000;socket.SendTimeout=12000;
        if(!socket.ConnectAsync(Host,Port).Wait(12000))throw new TimeoutException();
        var tls=new SslStream(socket.GetStream(),false,(s,c,ch,e)=>RelayTls.Valid(c,Pin),
            (s,h,certs,remote,issuers)=>identity);
        try{
            tls.AuthenticateAsClient("relay-"+Pin.Substring(0,24)+".invalid",
                new X509CertificateCollection{identity},SslProtocols.None,false);
            RelayTls.Check(tls,Pin);
            if(tls.ReadByte()!=role)throw new AuthenticationException("中继未确认当前角色。");
            return tls;
        }catch{tls.Dispose();throw;}
    }
}
#endif
