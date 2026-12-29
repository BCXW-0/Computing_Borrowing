using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;

internal static class RelayChecks {
    enum Scenario { Success, Role, Ticket, InnerPin, Count, Drop, Revoke, MissingProof, Cancel, Timeout, ServerPin }
    static void Check(bool ok,string why){if(!ok)throw new Exception(why);}
    static Exception Attempt(Action action){
        try{action();return null;}catch(Exception ex){return ex;}
    }
    static void Audit(string line){Check(!line.Contains("JS24-"),"Invitation in log");}
    static byte[] Sample(int i){
        var input=Compute.Sample();
        BitConverter.GetBytes((float)i+1).CopyTo(input,0);
        return input;
    }
    internal static void Run(){
        string pin=new string('A',64);
        foreach(var name in new[]{"","10.0.0.257","127.1","::1","http://localhost","a..b","x@evil","host:22","-example","server/dir","0.0.0.0"}){
            Check(Attempt(()=>new RelayProfile(name,4000,pin)) is FormatException,"Host syntax");
        }
        Check(Attempt(()=>new RelayProfile("localhost",0,pin)) is FormatException,"Port zero");
        Check(Attempt(()=>new RelayProfile("localhost",443,pin+"0")) is FormatException,"Malformed pin");
        Check(Attempt(()=>new PairRelay(pin,pin,45)) is ArgumentException,"Shared identity");
        Check(Attempt(()=>new PairRelay(pin,new string('B',64),901)) is ArgumentException,"Lifetime");
        using(var expired=RelayTls.Identity(-1))
            Check(!RelayTls.Valid(expired,RelayTls.Pin(expired)),"Expired identity");
        var quota=new PairRelay(pin,new string('B',64),45);
        using(var data=new MemoryStream(new byte[8*1024*1024]))
        using(var one=new MemoryStream(new byte[]{42}))
        using(var target=new MemoryStream()){
            quota.Copy(data,Stream.Null);
            Check(Attempt(()=>quota.Copy(one,target)) is InvalidDataException&&target.Length==0,"Transfer cap");
        }
        using(var host=RelayTls.Identity())
        using(var peer=RelayTls.Identity()){
            foreach(Scenario scenario in Enum.GetValues(typeof(Scenario))){
                ScenarioRun(scenario,host,peer);
                Console.WriteLine("  JS24 "+scenario+" OK");
            }
        }
    }
    internal static void LongRun(){
        using(var host=RelayTls.Identity())
        using(var peer=RelayTls.Identity())ScenarioRun(Scenario.Success,host,peer,100);
    }
    static void ScenarioRun(Scenario scenario,System.Security.Cryptography.X509Certificates.X509Certificate2 host,
        System.Security.Cryptography.X509Certificates.X509Certificate2 peer,int batches=4){
        bool interrupt=scenario==Scenario.Drop||scenario==Scenario.Revoke;
        int count=interrupt?12:batches;
        int timeout=count==100?180:30;
        var ready=new TaskCompletionSource<RelayProfile>();
        var invite=new TaskCompletionSource<string>();
        var relay=new PairRelay(RelayTls.Pin(host),RelayTls.Pin(peer),scenario==Scenario.Timeout?4:timeout+5);
        var a=new Receipt(false,false,0);var b=new Receipt(true,false,0);
        b.Flow.Configure(interrupt?64:4096,false);
        bool withdrawn=false;
        string[] paths=null;
        var output=Path.Combine(Tests.dir,"relay-"+scenario);
        using(var limit=new WorkLimits(5,512,false,0))
        using(var admin=new CancellationTokenSource((timeout+5)*1000))
        using(var left=new CancellationTokenSource(timeout*1000))
        using(var right=new CancellationTokenSource(timeout*1000)){
            var server=Task.Run(()=>Attempt(()=>relay.Run(IPAddress.Loopback,0,(port,digest)=>
                ready.SetResult(new RelayProfile("127.0.0.1",port,digest)),admin.Token)));
            try{
                Check(ready.Task.Wait(6000),"Relay startup");
                var profile=ready.Task.Result;
                var wrong=new RelayProfile(profile.Host,profile.Port,new string('A',64));
                var owner=Task.Run(()=>Attempt(()=>paths=Session.HostRelay(scenario==Scenario.ServerPin?wrong:profile,
                    host,count,Sample,output,k=>{if(k==null)withdrawn=true;else invite.SetResult(k);},Audit,left.Token,null,a)));
                if(scenario==Scenario.ServerPin){
                    Check(owner.Wait(10000)&&owner.Result!=null&&!invite.Task.IsCompleted&&server.Wait(3000),"Bad relay certificate");
                    return;
                }
                if(Task.WaitAny(new Task[]{invite.Task,owner},12000)!=0){
                    if(server.IsCompleted&&server.Result!=null)throw server.Result;
                    if(owner.IsCompleted&&owner.Result!=null)throw owner.Result;
                    throw new Exception("Host registration");
                }
                string code=invite.Task.Result;
                Check(Session.RelayCount(code,profile)==count&&Attempt(()=>Session.Destination(code)) is FormatException&&
                    Attempt(()=>Session.RelayCount(code,wrong)) is FormatException,"Invite binding");
                foreach(string invalid in new[]{"",code+"A",code.Substring(0,136),"JS23-"+code.Substring(5)})
                    Check(Attempt(()=>Session.RelayCount(invalid,profile)) is FormatException,"Invalid JS24 invite");
                foreach(var consent in new[]{new Consent(false,true),new Consent(true,false)}){
                    Check(Attempt(()=>Session.ProvideRelay(profile,peer,code,consent,0,Audit,right.Token)) is UnauthorizedAccessException,
                        "Both consents required");
                }
                if(scenario==Scenario.Timeout||scenario==Scenario.Cancel){
                    if(scenario==Scenario.Cancel)left.Cancel();
                    Check(owner.Wait(7000)&&owner.Result!=null&&server.Wait(4000)&&withdrawn&&a.Committed==0,"Unpaired closure");
                    if(scenario==Scenario.Timeout)Check(server.Result is TimeoutException,"Deadline diagnostic");
                    return;
                }
                if(scenario==Scenario.Ticket||scenario==Scenario.InnerPin||scenario==Scenario.Count){
                    var raw=Convert.FromBase64String(code.Substring(5));
                    raw[scenario==Scenario.Ticket?65:scenario==Scenario.Count?0:33]^=1;
                    code="JS24-"+Convert.ToBase64String(raw);Cipher.Zero(raw);
                }
                var permission=new Consent(true,true);
                var provider=Task.Run(()=>Attempt(()=>Session.ProvideRelay(profile,scenario==Scenario.Role?host:peer,
                    code,permission,0,Audit,right.Token,phase=>{
                        if(scenario==Scenario.MissingProof&&phase==Phase.Saved)throw new OperationCanceledException();
                    },b,limit)));
                if(interrupt){
                    Check(SpinWait.SpinUntil(()=>b.Committed>=1,12000),"No intermediate commit");
                    if(scenario==Scenario.Drop)admin.Cancel();else right.Cancel();
                }
                Check(Task.WaitAll(new Task[]{owner,provider,server},timeout*1000),"Relay hang");
                Check(withdrawn&&limit.WorkerId==0&&Attempt(permission.Take) is UnauthorizedAccessException,"Worker or consent left");
                using(var stage=new StageRoot())Check(stage.List().Length==0,"Staged ciphertext left");
                a.Finish(owner.Result==null);b.Finish(provider.Result==null);
                if(scenario==Scenario.Success){
                    if(server.Result!=null)throw server.Result;
                    if(provider.Result!=null)throw provider.Result;
                    if(owner.Result!=null)throw owner.Result;
                    Check(paths.Length==count&&a.Committed==count&&b.Committed==count&&limit.PeakMiB>0,"CPU completion");
                    Check(a.SentBytes==b.ReceivedBytes&&a.ReceivedBytes==b.SentBytes&&a.SentBytes>0&&a.ReceivedBytes>0&&
                        relay.Bytes>a.SentBytes+a.ReceivedBytes,"Traffic asymmetry");
                    Check(a.Rows().Concat(b.Rows()).All(r=>r.Level==1||r.Level==3),"Receipt");
                    Console.WriteLine("  Host tx/rx "+a.SentBytes+"/"+a.ReceivedBytes+", relay "+relay.Bytes+" bytes");
                }else{
                    Check(owner.Result!=null&&provider.Result!=null&&a.Rows()[6].Level==2,"Unexpected success");
                    if(interrupt)Check(a.Committed>0&&a.Committed<count,"No partial outcome");
                    else if(scenario==Scenario.MissingProof)Check(a.Committed==count&&a.Rows()[1].Level==1,"Lost saved results");
                    else Check(a.Committed==0&&limit.PeakMiB==0,"Unexpected compute");
                }
                var saved=a.SavedPaths;
                Check(saved.Length==a.Committed,"Saved count");
                for(int i=0;i<saved.Length;i++)Compute.Verify(Sample(i),File.ReadAllBytes(saved[i]));
            }finally{admin.Cancel();left.Cancel();right.Cancel();}
        }
    }
}
