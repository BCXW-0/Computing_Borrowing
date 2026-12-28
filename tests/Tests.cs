using System;
using System.IO;
using System.Drawing;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Reflection;
using System.Windows.Forms;

class Tests {
    static int passed;
    internal static string dir;
    static void Test(string name,Action a){
        var sw=Stopwatch.StartNew();a();Console.WriteLine("PASS {0} ({1} ms)",name,sw.ElapsedMilliseconds);passed++;
    }
    static void Denied(Action a){
        try{a();}catch(Exception){return;}
        throw new Exception("expected refusal");
    }
    static void Ok(bool v){if(!v)throw new Exception("check failed");}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CreateHardLinkW(string link,string src,IntPtr zero);
    static string Leaf(){return Guid.NewGuid().ToString("N")+".jsc";}
    static string Fixture(StageRoot r){
        string leaf=Leaf();
        using(var a=new StageRoot.Lease(r,new Consent(true,true),leaf,false)){a.Store(Cipher.Random(StageRoot.FrameSize));}
        r.Inspect(leaf);return leaf;
    }
    static void Storage(){
        var folder=Path.Combine(dir,"teststage");
        using(var r=new StageRoot(folder)){
            Test("no permission, no file",()=>{
                Denied(()=>r.New(new Consent(false,true)));Denied(()=>r.New(new Consent(true,false)));Ok(r.List().Length==0);
            });
            Test("single-use consent, exact file only",()=>{
                var c=new Consent(true,true);string leaf;
                string neighbor=Path.Combine(folder,"我的资料.txt");File.WriteAllText(neighbor,"keep");
                using(var l=r.New(c)){leaf=l.Leaf;l.Store(Cipher.Random(StageRoot.FrameSize));Denied(()=>r.New(c));}
                Ok(r.Absent(leaf)&&File.ReadAllText(neighbor)=="keep");
            });
            Test("same name at creation and replacement",()=>{
                string leaf=Fixture(r),path=Path.Combine(folder,leaf);
                Denied(()=>new StageRoot.Lease(r,new Consent(true,true),leaf,true));
                r.Inspect(leaf);
                File.Move(path,path+".retained");File.Copy(path+".retained",path);
                Denied(()=>r.RemoveConfirmed(r.Inspect(leaf),true));Ok(File.Exists(path)&&File.Exists(path+".retained"));
            });
            Test("even another valid same-name object requires fresh approval",()=>{
                string leaf=Fixture(r),path=Path.Combine(folder,leaf);
                var old=r.Inspect(leaf);
                File.Move(path,path+".original");
                using(var second=new StageRoot.Lease(r,new Consent(true,true),leaf,false)){
                    second.Store(Cipher.Random(StageRoot.FrameSize));
                }
                var current=r.Inspect(leaf);
                Denied(()=>r.RemoveConfirmed(old,true));
                Ok(File.Exists(path)&&File.Exists(path+".original"));
                r.RemoveConfirmed(current,true);Ok(r.Absent(leaf)&&File.Exists(path+".original"));
            });
            Test("interrupted stage, revoke then approve",()=>{
                string leaf=Fixture(r);
                Denied(()=>r.RemoveConfirmed(r.Inspect(leaf),false));r.Inspect(leaf);
                r.RemoveConfirmed(r.Inspect(leaf),true);Ok(r.Absent(leaf));
            });
            Test("locked orphan remains untouched",()=>{
                string leaf=Fixture(r);
                using(var f=File.OpenRead(Path.Combine(folder,leaf)))Denied(()=>r.RemoveConfirmed(r.Inspect(leaf),true));
                r.Inspect(leaf);r.RemoveConfirmed(r.Inspect(leaf),true);
            });
            Test("hard link refusal",()=>{
                string leaf=Fixture(r),path=Path.Combine(folder,leaf);
                Ok(CreateHardLinkW(path+".link",path,IntPtr.Zero));
                Denied(()=>r.RemoveConfirmed(r.Inspect(leaf),true));Ok(File.Exists(path)&&File.Exists(path+".link"));
            });
            Test("tamper, unknown, traversal rejected",()=>{
                string leaf=Fixture(r),path=Path.Combine(folder,leaf);
                using(var f=new FileStream(path,FileMode.Append,FileAccess.Write))f.WriteByte(9);
                Denied(()=>r.RemoveConfirmed(r.Inspect(leaf),true));Ok(File.Exists(path));
                Denied(()=>r.RemoveConfirmed(r.Inspect("..\\a.jsc"),true));
                var other=Leaf();File.WriteAllText(Path.Combine(folder,other),"keep");Denied(()=>r.RemoveConfirmed(r.Inspect(other),true));
                Ok(File.ReadAllText(Path.Combine(folder,other))=="keep");
            });
        }
    }
    static void ManyFiles(){
        using(var root=new StageRoot(Path.Combine(dir,"pages"))){
            for(int i=0;i<110;i++)File.WriteAllText(Path.Combine(root.Folder,Leaf()),"unrelated");
            var actual=Fixture(root);
            var first=root.List();var second=root.List(100);
            Ok(first.Length==101&&second.Length==11&&first.Take(100).Concat(second).Contains(actual));
            Ok(first.Take(100).Concat(second).Distinct().Count()==111);
            root.RemoveConfirmed(root.Inspect(actual),true);
            Ok(Directory.GetFiles(root.Folder).Length==110);
        }
    }
    static void Pair(int backend){
        using(var stop=new CancellationTokenSource(60000)){
            var invite=new TaskCompletionSource<string>();
            string destination=Path.Combine(dir,"out");
            byte[] input=Compute.Sample();
            Task<string> host=Task.Run(()=>Session.Host(IPAddress.Loopback,input,destination,v=>invite.TrySetResult(v),m=>{},stop.Token));
            try{
                if(Task.WaitAny(new Task[]{host,invite.Task},15000)!=1){host.GetAwaiter().GetResult();throw new TimeoutException();}
                Session.Provide(invite.Task.Result,new Consent(true,true),backend,m=>{},stop.Token);
                string file=host.GetAwaiter().GetResult();Compute.Verify(input,File.ReadAllBytes(file));
            }finally{stop.Cancel();}
        }
    }
    static Process LabProcess(string command){
        var info=new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,command){
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,
            RedirectStandardError=true
        };
        return Process.Start(info);
    }
    static void TwoClients(){
        using(var timeout=new CancellationTokenSource(45000))
        using(var child=LabProcess("--provider-fixture")){
            try{
                var input=Compute.Sample();
                var output=Session.Host(IPAddress.Loopback,input,Path.Combine(dir,"pair"),value=>{
                    if(value==null)return;
                    child.StandardInput.WriteLine(value);
                    child.StandardInput.Close();
                },m=>{},timeout.Token);
                Ok(child.WaitForExit(12000)&&child.ExitCode==0);
                Compute.Verify(input,File.ReadAllBytes(output));
            }finally{if(!child.HasExited)child.Kill();}
        }
    }
    static void ExitCheck(){
        using(var child=LabProcess("--exit-fixture")){
            var line=child.StandardOutput.ReadLineAsync();
            try{
                Ok(line.Wait(15000)&&line.Result!=null);
                string[] parts=line.Result.Split('/');
                Guid guid;
                Ok(parts.Length==2&&Guid.TryParseExact(parts[0],"N",out guid));
                string test=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"lab-"+parts[0],"provider");
                using(var r=new StageRoot(test)){
                    Ok(!r.Absent(parts[1]));
                    child.Kill();Ok(child.WaitForExit(10000));
                    Ok(r.Absent(parts[1]));
                }
            }finally{if(!child.HasExited)child.Kill();}
        }
    }
    static void Layouts(){
        var original=Look.Scale;
        try{
            foreach(float scale in new[]{1f,1.25f,1.5f,2f}){
                Look.Scale=scale;
                using(var f=new Desk()){
                    f.ShowInTaskbar=false;f.StartPosition=FormStartPosition.Manual;
                    f.Location=new System.Drawing.Point(-5000,-5000);f.Show();
                    Application.DoEvents();f.CheckLayout(dir,((int)(scale*100)).ToString());f.Close();
                }
            }
        }finally{Look.Scale=original;}
    }
    static bool liveGpu;
    static void Desktop(){
        Control.CheckForIllegalCrossThreadCalls=true;
        using(var f=new Desk()){
            f.ShowInTaskbar=false;f.StartPosition=FormStartPosition.Manual;f.Location=new System.Drawing.Point(-5000,-5000);f.Show();
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            Application.DoEvents();
            f.ExerciseChanges();
            for(int i=0;i<4;i++)f.Preview(i,Path.Combine(dir,"screen"+i+".png"));
            f.VerifyTools(dir);
            f.CheckWaiting(dir);
            f.Demo(0);
            var t=Stopwatch.StartNew();
            while(!f.Finished&&t.ElapsedMilliseconds<45000){Application.DoEvents();Thread.Sleep(10);}
            if(!f.Finished||!f.Complete||f.AuthorizedButtons)throw new Exception("Demo "+f.DebugStatus);
            f.Preview(1,Path.Combine(dir,"success.png"));
            f.CheckProof(dir);
            f.Demo(0);f.StopDemo();t.Restart();
            while(!f.Finished&&t.ElapsedMilliseconds<15000){Application.DoEvents();Thread.Sleep(10);}
            if(!f.Finished||f.Complete||f.AuthorizedButtons||!f.DebugStatus.Contains("未取得完整清理确认"))throw new Exception("Cancel "+f.DebugStatus);
            f.Preview(1,Path.Combine(dir,"stop.png"));
            if(liveGpu){f.ActiveGpu(dir,false);f.ActiveGpu(dir,true);}
            Test("shortening the live session deadline",f.CheckExpired);
            f.Close();
        }
    }
    [STAThread] public static int Main(string[] args){
        if(args.Length==1&&args[0]=="--compute")return Compute.Child();
        try{
            dir=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"lab-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            if(args.Length==1&&args[0]=="--exit-fixture"){
                using(var root=new StageRoot())
                using(var lease=root.New(new Consent(true,true))){
                    lease.Store(Cipher.Random(StageRoot.FrameSize));
                    Console.WriteLine(Path.GetFileName(dir).Substring(4)+"/"+lease.Leaf);
                    Console.Out.Flush();Thread.Sleep(25000);
                }
                return 0;
            }
            if(args.Length==1&&args[0]=="--provider-fixture"){
                using(var timeout=new CancellationTokenSource(45000)){
                    string invitation=Console.ReadLine();
                    Ok(IPAddress.IsLoopback(Session.Destination(invitation)));
                    Session.Provide(invitation,new Consent(true,true),0,m=>{},timeout.Token);
                    using(var r=new StageRoot())Ok(r.List().Length==0);
                }
                return 0;
            }
            if(args.Length==1&&args[0]=="--cuda"){
                Test("CUDA 2048 outputs, encrypted loopback, GPU zero readback and release",()=>Pair(3));
                Test("JS23 CUDA delayed link",()=>WanChecks.Exercise(3,3,false));
                using(var r=new StageRoot())Ok(r.List().Length==0);
                return 0;
            }
            if(args.Contains("--bundle")){
                Test("SSH batch packing",BundleChecks.Run);return 0;
            }
            if(args.Contains("--relay-portable")){
                Program.Setup();Test("JS24 desktop with .NET 8 relay",()=>Desk.CheckRelayDesktop(true));return 0;
            }
            if(args.Contains("--relay-long")){
                Test("JS24 100 batches",RelayChecks.LongRun);return 0;
            }
            if(args.Contains("--relay")){
                Test("JS24 self-hosted relay",RelayChecks.Run);
                Program.Setup();Test("JS24 desktop and standalone relay",Desk.CheckRelayDesktop);return 0;
            }
            if(args.Contains("--stream")||args.Contains("--wan")){
                if(args.Contains("--stream")){
                    Test("JS23 bounded protocol and receipt rejection",Session.BatchBoundaries);
                    Test("JS23 bounded tensor codecs and worker",CodecChecks.Run);
                    Test("JS23 pacing and adaptive windows",FlowChecks.Run);
                    Test("JS23 TLS and interruptions",StreamChecks.Run);
                }
                Test("JS23 delayed loopback",WanChecks.Run);
                if(args.Contains("--long"))Test("JS23 100 batches",()=>WanChecks.Exercise(0,100,true));
                return 0;
            }
            if(args.Contains("--gpu-controls")){
                Program.Setup();
                Control.CheckForIllegalCrossThreadCalls=true;
                using(var f=new Desk{ShowInTaskbar=false,StartPosition=FormStartPosition.Manual,Location=new Point(-5000,-5000)}){
                    f.Show();Application.DoEvents();
                    SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                    Test("GPU controls, return and proof",()=>f.ActiveGpu(dir,false));
                    Test("GPU revocation and incomplete proof",()=>f.ActiveGpu(dir,true));
                    f.Close();
                }
                return 0;
            }
            if(args.Contains("--ui23")){
                Program.Setup();Test("JS23 desktop",StreamUiChecks.Run);return 0;
            }
            if(args.Contains("--layout")){
                Program.Setup();Layouts();Desktop();StreamUiChecks.Run();Desk.CheckRelayDesktop();
                Console.WriteLine("Desktop and layout tests passed");return 0;
            }
            liveGpu=!args.Contains("--cpu");
            Test("CPU, memory and GPU limits, cancellation and exit races",LimitChecks.Run);
            Test("receipt evidence and authenticated application traffic",ReceiptChecks.Run);
            Test("real process counters",MeterChecks.Run);
            Storage();
            Test("second page remains reachable, 110 unknown files preserved",ManyFiles);
            Test("unexpected exit closes only the test lease",ExitCheck);
            Test("independent provider and initiator processes over loopback",TwoClients);
            Test("altered AES-GCM tag cannot commit",()=>{
                byte[] secret=Cipher.Random(32),nonce=Cipher.Random(12),tag=new byte[16],a=Cipher.Random(32),src=Cipher.Random(8192),dst=new byte[8192];
                try{
                    Cipher.Gcm(true,secret,nonce,a,src,dst,tag);tag[0]^=1;
                    Denied(()=>Cipher.Gcm(false,secret,nonce,a,dst,src,tag));Ok(src.All(b=>b==0));
                }finally{Cipher.Zero(secret);Cipher.Zero(src);}
            });
            Test("public IP, malformed invite and out-of-range input refused",()=>{
                Ok(!Session.IsPrivate(IPAddress.Parse("203.0.113.1")));Denied(()=>Session.Destination("invalid"));
                var bytes=Compute.Sample();Buffer.BlockCopy(BitConverter.GetBytes(float.NaN),0,bytes,0,4);Denied(()=>Compute.CheckInput(bytes));
            });
            Test("missing or wrong cleanup receipt rejected",()=>{
                Denied(()=>Session.RequireReceipt(new byte[]{0,1,1,0},1));Denied(()=>Session.RequireReceipt(new byte[]{1,0,1,1},1));
            });
            Test("TLS13 loopback CPU, 2048 verified values",()=>Pair(0));
            Test("SSH batch packing",BundleChecks.Run);
            Test("JS24 self-hosted relay",RelayChecks.Run);
            Test("JS23 bounded protocol and receipt rejection",Session.BatchBoundaries);
            Test("JS23 bounded tensor codecs and worker",CodecChecks.Run);
            Test("JS23 pacing and adaptive windows",FlowChecks.Run);
            Test("JS23 TLS and interruptions",StreamChecks.Run);
            Test("JS23 delayed loopback",WanChecks.Run);
            if(liveGpu)Test("JS23 delayed D3D11",()=>WanChecks.Exercise(1,3,false));
            if(!args.Contains("--cpu"))Test("TLS13 loopback D3D11, 2048 verified values",()=>Pair(1));
            Test("junction refused",()=>{
                string path=Environment.GetEnvironmentVariable("JS_LAB_ALIAS");
                Ok(Directory.Exists(path));
                Denied(()=>{using(var r=new StageRoot(path)){}});
            });
            Program.Setup();
            Test("GUI scaling, keyboard navigation, consent and invalid invitation",Layouts);
            Test("GUI dual consent, change resets, run, stop and no reuse",Desktop);
            Test("JS23 desktop partial save, mapping, live yielding and eight batches",StreamUiChecks.Run);
            Test("JS24 desktop and standalone relay",Desk.CheckRelayDesktop);
            Test("no live encrypted file remains",()=>{using(var r=new StageRoot())Ok(r.List().Length==0);});
            Console.WriteLine("Checks passed: "+passed);return 0;
        }catch(Exception e){Console.Error.WriteLine(e.GetType().Name+" "+e.GetBaseException().Message+" "+e.StackTrace);return 1;}
    }
}

// These helpers are compiled into Tests.exe only.
internal sealed partial class Desk {
    internal void CheckLayout(string folder,string suffix){
        var original=Size;
        foreach(int width in new[]{1104,1010,1340}){
            Size=new Size(D(width),D(732));
            Switch(1);Application.DoEvents();
            if(backend.Right>views[1].Width||Look.Width(clean.Text,clean.Font)>clean.Width-D(31)||
                Look.Width(lend.Text,lend.Font)>lend.Width-D(31)||backend.Left<=code.Parent.Right||
                progress.Left<=views[1].Right||progress.Right>body.Width||local.Bottom>views[1].Height)
                throw new Exception("Layout "+width+" "+suffix);
            if(width==1010){
                backend.SelectedIndex=3;
                Preview(1,Path.Combine(folder,"small"+suffix+".png"));
                backend.SelectedIndex=0;
                Switch(4);Application.DoEvents();
                ExpectUi(policy.Left>views[4].Right&&cpu.Right<views[4].Width&&
                    ramChooser.Right<timeChooser.Left&&gpuChooser.Right<vramChooser.Left&&
                    autoYield.Right<policy.Width&&giveWay.Bottom<policy.Height,"control layout");
                Switch(6);
                ExpectUi(views[6].Visible&&!progress.Visible&&!policy.Visible,"receipt layout");
                Switch(5);
                ExpectUi(views[5].Visible&&!views[6].Visible,"resource layout");
            }
        }
        Size=new Size(D(856),D(560));Application.DoEvents();
        if(!scroll.HorizontalScroll.Visible||!scroll.VerticalScroll.Visible)
            throw new Exception("Expected scrollable layout");
        Size=original;Switch(0);Application.DoEvents();
        if(!quick.Visible)throw new Exception("Missing demo shortcut");
        quick.PerformClick();
        if(page!=1||AuthorizedButtons||lend.Checked||clean.Checked||code.TextLength!=0)
            throw new Exception("Trial cannot grant consent");
        lend.Checked=clean.Checked=true;
        Preview(1,Path.Combine(folder,"ready"+suffix+".png"));
        Switch(3);
        if(lend.Checked||clean.Checked||AuthorizedButtons)throw new Exception("Leaving provider must reset");
        helpExit.PerformClick();
        if(page!=1)throw new Exception("Help return");
        code.Text=new string('z',101);lend.Checked=clean.Checked=true;
        if(AuthorizedButtons||!join.Visible||local.Visible)throw new Exception("Rejected invitation");
        Switch(0);Application.DoEvents();
    }
    internal void CheckWaiting(string folder){
        Switch(0);address.SelectedIndex=0;
        host.PerformClick();
        var t=Stopwatch.StartNew();
        while(!copy.Enabled&&run!=null&&t.ElapsedMilliseconds<20000){Application.DoEvents();Thread.Sleep(10);}
        if(!copy.Enabled||!stop.Visible||stop.Right>bar.Width-D(270)||!progress.Visible||
            host.Enabled||invitation==null||history.All.Contains(invitation))throw new Exception("Waiting controls");
        Switch(1);if(page!=0)throw new Exception("Busy navigation");
        Preview(0,Path.Combine(folder,"waiting.png"));
        var m=new Message();
        ProcessCmdKey(ref m,Keys.Escape);t.Restart();
        while(!Finished&&t.ElapsedMilliseconds<10000){Application.DoEvents();Thread.Sleep(10);}
        if(!Finished||copy.Enabled||invitation!=null||!host.Enabled||stop.Visible||Complete)
            throw new Exception("Invite was not cancelled");
        progress.Set(Phase.Saved);progress.Interrupted();
        if(!progress.Saved||progress.Done)throw new Exception("Missing cleanup receipt");
        progress.Set(Phase.Ready);
    }
    internal void Preview(int i,string path){
        Switch(i);Application.DoEvents();
        using(var img=new Bitmap(Width,Height)){DrawToBitmap(img,new Rectangle(0,0,Width,Height));img.Save(path);}
    }
    internal void ExerciseChanges(){
        Switch(1);lend.Checked=true;clean.Checked=true;
        if(!local.Enabled)throw new Exception("demo disabled");
        backend.ExerciseMenu(1);
        if(lend.Checked||clean.Checked||AuthorizedButtons)throw new Exception("backend consent leak");
        lend.Checked=true;clean.Checked=true;code.Text="invalid";
        if(lend.Checked||clean.Checked||AuthorizedButtons)throw new Exception("input consent leak");
        code.Clear();backend.ExerciseMenu(0);
        var msg=new Message();
        ProcessCmdKey(ref msg,Keys.F1);
        if(page!=3)throw new Exception("Help shortcut");
        ProcessCmdKey(ref msg,Keys.Escape);
        if(page!=1||AuthorizedButtons)throw new Exception("Return shortcut");
        ProcessCmdKey(ref msg,Keys.Control|Keys.Tab);
        if(page!=2)throw new Exception("Navigation shortcut");
    }
    internal void StopDemo(){Cancel();}
    internal bool AuthorizedButtons{get{return local.Enabled||join.Enabled;}}
    internal void Demo(int n){

        Switch(1);backend.SelectedIndex=n;lend.Checked=true;
        if(AuthorizedButtons)throw new Exception("cleanup must be opt-in");
        clean.Checked=true;
        if(!local.CanSelect)throw new Exception("Both consents should enable demo.");
        local.PerformClick();if(run==null)throw new Exception("did not start");
    }
    internal bool Finished{get{return run==null;}}
    internal string DebugStatus {get{return summary.Text+" "+history.All;}}
    internal bool Complete{get{return progress.Done&&summary.Text=="成果已保存，应用清理已确认";}}
}
