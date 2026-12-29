using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

// One process, one pair. No client-supplied destinations, filenames or commands.
internal sealed class PairRelay {
    readonly string hostPin,providerPin;
    readonly int lifetime;
    const int MaxBytes=8*1024*1024;
    long sent;
    internal long Bytes {get{return Interlocked.Read(ref sent);}}
    internal PairRelay(string host,string provider,int seconds){
        hostPin=RelayTls.Normalize(host);providerPin=RelayTls.Normalize(provider);
        if(hostPin==providerPin||seconds<1||seconds>900)throw new ArgumentException();
        lifetime=seconds;
    }
    static SslStream Accept(TcpClient peer,X509Certificate2 server,string expected,byte role){
        peer.NoDelay=true;peer.SendTimeout=12000;peer.ReceiveTimeout=12000;
        var tls=new SslStream(peer.GetStream(),false,(s,c,ch,e)=>RelayTls.Valid(c,expected));
        try{
            tls.AuthenticateAsServer(server,true,SslProtocols.None,false);
            RelayTls.Check(tls,expected);
            tls.WriteByte(role);
            return tls;
        }catch{tls.Dispose();throw;}
    }
    internal void Copy(Stream from,Stream to){
        var buffer=new byte[16384];
        try{
            int n;
            while((n=from.Read(buffer,0,buffer.Length))!=0){
                if(Interlocked.Add(ref sent,n)>MaxBytes)throw new InvalidDataException();
                to.Write(buffer,0,n);
            }
        }finally{Array.Clear(buffer,0,buffer.Length);}
    }
    static int Deadline(X509Certificate cert){
        using(var c=new X509Certificate2(cert)){
            double ms=(c.NotAfter.ToUniversalTime()-DateTime.UtcNow).TotalMilliseconds;
            if(ms<1)throw new AuthenticationException();
            return (int)Math.Min(900000,ms);
        }
    }
    void Bridge(TcpClient a,SslStream left,TcpClient b,SslStream right,CancellationToken stop){
        using(var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop)){
            deadline.CancelAfter(Deadline(right.RemoteCertificate));
            using(deadline.Token.Register(a.Close))
            using(deadline.Token.Register(b.Close)){
                a.ReceiveTimeout=b.ReceiveTimeout=75000;
                left.WriteByte(RelayTls.Paired);
                var up=Task.Run(()=>Copy(left,right));
                var down=Task.Run(()=>Copy(right,left));
                var finished=Task.WhenAny(up,down).GetAwaiter().GetResult();
                // A single EOF ends the round. Wake the other blocking read and
                // observe both tasks before disposing the two TLS streams.
                a.Close();b.Close();
                try{Task.WaitAll(up,down);}catch(AggregateException){}
                deadline.Token.ThrowIfCancellationRequested();
                finished.GetAwaiter().GetResult();
            }
        }
    }
    void Pair(TcpListener listener,TcpClient a,SslStream left,X509Certificate2 cert,CancellationToken stop){
        using(var first=CancellationTokenSource.CreateLinkedTokenSource(stop))
        using(var wait=CancellationTokenSource.CreateLinkedTokenSource(first.Token)){
            first.CancelAfter(Deadline(left.RemoteCertificate));
            wait.CancelAfter(180000);
            // Nothing may be sent by the initiator until the second role joins.
            while(!listener.Pending()){
                if(a.Client.Poll(100000,SelectMode.SelectRead))throw new IOException();
                wait.Token.ThrowIfCancellationRequested();
            }
            using(var b=listener.AcceptTcpClient()){
                listener.Stop();
                SslStream accepted;
                using(wait.Token.Register(b.Close))accepted=Accept(b,cert,providerPin,RelayTls.Provider);
                using(accepted){
                    wait.Token.ThrowIfCancellationRequested();
                    Bridge(a,left,b,accepted,first.Token);
                }
            }
        }
    }
    internal void Run(IPAddress bind,int port,Action<int,string> ready,CancellationToken stop){
        if(bind.AddressFamily!=AddressFamily.InterNetwork)throw new ArgumentException();
        var listener=new TcpListener(bind,port){ExclusiveAddressUse=true};
        using(var cert=RelayTls.Identity())
        using(var ttl=CancellationTokenSource.CreateLinkedTokenSource(stop)){
            ttl.CancelAfter(lifetime*1000);
            listener.Start(2);
            try{
                ttl.Token.ThrowIfCancellationRequested();
                ready(((IPEndPoint)listener.LocalEndpoint).Port,RelayTls.Pin(cert));
                TcpClient initiator;
                using(ttl.Token.Register(listener.Stop))initiator=listener.AcceptTcpClient();
                using(initiator)
                using(ttl.Token.Register(initiator.Close))
                using(var link=Accept(initiator,cert,hostPin,RelayTls.Initiator))
                    Pair(listener,initiator,link,cert,ttl.Token);
            }catch(Exception ex){
                if(stop.IsCancellationRequested)throw new OperationCanceledException(stop);
                if(ttl.IsCancellationRequested)throw new TimeoutException("Relay lifetime elapsed.",ex);
                throw;
            }finally{listener.Stop();}
        }
    }
#if RELAY
    public static int Main(string[] args){
        IPAddress address;int port,seconds=420;
        if((args.Length!=4&&args.Length!=5)||!IPAddress.TryParse(args[0],out address)||
            address.AddressFamily!=AddressFamily.InterNetwork||address.ToString()!=args[0]||
            !Int32.TryParse(args[1],out port)||port<1||port>65535||
            (args.Length==5&&!Int32.TryParse(args[4],out seconds))){
            Console.Error.WriteLine("JieSuan.Relay <bind-ipv4> <port> <initiator-sha256> <provider-sha256> [seconds 1..900]");
            return 2;
        }
        try{
            var server=new PairRelay(args[2],args[3],seconds);
            using(var stop=new CancellationTokenSource()){
                Console.CancelKeyPress+=(s,e)=>{e.Cancel=true;stop.Cancel();};
                server.Run(address,port,(p,pin)=>{
                    Console.WriteLine("Relay SHA256 "+pin);
                    Console.WriteLine("Waiting for initiator, then provider. Lifetime "+seconds+" s.");
                },stop.Token);
                Console.WriteLine("Stream closed. Bytes observed "+server.Bytes);
            }
            return 0;
        }catch(TimeoutException){Console.Error.WriteLine("Relay expired. Start a new round with a new server fingerprint.");return 1;}
        catch(OperationCanceledException){Console.Error.WriteLine("Relay canceled or pairing deadline reached.");return 1;}
        catch(AuthenticationException){Console.Error.WriteLine("TLS 1.3, certificate or role verification failed. Check fingerprints and clocks.");return 1;}
        catch(ArgumentException){Console.Error.WriteLine("Use two distinct SHA256 certificate fingerprints and a lifetime of 1..900 seconds.");return 2;}
        catch(FormatException){Console.Error.WriteLine("Each SHA256 certificate fingerprint must have 64 hex digits.");return 2;}
        catch(Exception ex){Console.Error.WriteLine("Relay stopped: "+ex.GetType().Name);return 1;}
    }
#endif
}
