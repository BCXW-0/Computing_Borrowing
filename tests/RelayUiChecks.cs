using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed partial class Desk {
    internal static void CheckRelayDesktop(){CheckRelayDesktop(false);}
    internal static void CheckRelayDesktop(bool portable){
        Control.CheckForIllegalCrossThreadCalls=true;
        using(var window=new Desk{ShowInTaskbar=false,StartPosition=FormStartPosition.Manual,Location=new Point(-5000,-5000)}){
            window.Show();Application.DoEvents();
            try{window.TestRelayDesktop(portable);}
            finally{window.Close();}
        }
    }
    void TestRelayDesktop(bool portable){
        Switch(0);
        var probe=new TcpListener(IPAddress.Loopback,0);
        probe.Start();
        int port=((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var folder=AppDomain.CurrentDomain.BaseDirectory;
        var runtime=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"dotnet","dotnet.exe");
        string command=portable?"\""+Path.Combine(folder,"portable","JieSuan.Relay.dll")+"\" ":"";
        localIdentity=RelayTls.Identity();
        using(var peer=RelayTls.Identity())
        using(var stopPeer=new CancellationTokenSource(30000))
        using(var cli=Process.Start(new ProcessStartInfo{
            FileName=portable?runtime:Path.Combine(folder,"JieSuan.Relay.exe"),
            Arguments=command+"127.0.0.1 "+port+" "+RelayTls.Pin(localIdentity)+" "+RelayTls.Pin(peer)+" 30",
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true
        })){
            try{
                var first=cli.StandardOutput.ReadLineAsync();
                ExpectUi(first.Wait(5000)&&first.Result!=null&&first.Result.StartsWith("Relay SHA256 "),"Relay startup");
                string digest=first.Result.Substring("Relay SHA256 ".Length);
                using(var form=ServerDialog()){
                    form.StartPosition=FormStartPosition.Manual;form.Location=new Point(-5000,-5000);
                    form.Show();Application.DoEvents();
                    var fields=form.Controls.OfType<Panel>().Single().Controls;
                    Func<string,TextBox> field=name=>fields.OfType<TextBox>().Single(c=>c.AccessibleName==name);
                    var apply=fields.OfType<KeyButton>().Single(c=>c.Text=="应用自建服务器");
                    field("服务器地址").Text="127.0.0.1";field("端口").Text=port.ToString();
                    field("服务器证书指纹").Text="invalid";
                    apply.PerformClick();ExpectUi(relay==null,"Malformed settings accepted");
                    field("服务器证书指纹").Text=digest;
                    var panel=form.Controls.OfType<Panel>().Single();
                    using(var image=new Bitmap(panel.Width,panel.Height)){
                        panel.DrawToBitmap(image,panel.ClientRectangle);
                        image.Save(Path.Combine(Tests.dir,"relay-dialog.png"));
                    }
                    apply.PerformClick();form.Close();
                }
                ExpectUi(relay!=null&&relay.Pin==digest&&!address.Visible&&serverAddress.Visible&&
                    inputName.Text.Contains("4 批")&&serverButton.Right<quick.Left&&caption.Right<serverButton.Left,"Host configuration");
                Preview(0,Path.Combine(Tests.dir,"relay-host.png"));
                host.PerformClick();
                PumpUntil(()=>invitation!=null||run==null,10000,"Relay invite");
                var ticket=invitation;var profile=relay;
                if(ticket==null){
                    string reason=cli.WaitForExit(2500)?cli.StandardError.ReadToEnd().Trim():"No server exit";
                    throw new Exception("No invite. "+reason+" "+summary.Text);
                }
                ExpectUi(!serverButton.Enabled&&Session.RelayCount(ticket,profile)==RelaySamples&&
                    !history.All.Contains(ticket),"Invite or server lock");
                var worker=Task.Run(()=>Session.ProvideRelay(profile,peer,ticket,new Consent(true,true),0,m=>{},stopPeer.Token));
                PumpUntil(()=>run==null&&worker.IsCompleted,20000,"Relay UI round");
                worker.GetAwaiter().GetResult();
                ExpectUi(cli.WaitForExit(4000)&&cli.ExitCode==0&&progress.Done&&receipt.Committed==RelaySamples&&
                    !history.All.Contains(ticket)&&roundResults.Length==RelaySamples,"Standalone relay completion");
                Switch(1);code.Text=ticket;
                ExpectUi(serverButton.Visible&&serverButton.Right<adjustLink.Left&&code.TextLength==137&&
                    lend.Text.Contains("4 批")&&!join.Enabled,"Relay provider scope");
                lend.Checked=clean.Checked=true;ExpectUi(join.Enabled,"Valid JS24 authorization");
                UseServer(new RelayProfile("127.0.0.1",port,new string('B',64)));
                ExpectUi(!lend.Checked&&!clean.Checked&&code.TextLength==0,"Changed server kept permission");
                code.Text=ticket;ExpectUi(!lend.Enabled&&!clean.Enabled&&!join.Enabled,"Wrong server");
                UseServer(null);code.Text=ticket;
                ExpectUi(!join.Enabled&&localIdentity==null&&code.MaxLength==128,"Direct fallback");
                Switch(0);ExpectUi(address.Visible&&!serverAddress.Visible&&inputName.Text.Contains("1 批"),"Direct restored");
            }finally{
                if(run!=null){Cancel();PumpUntil(()=>run==null,10000,"Stop relay UI");}
                stopPeer.Cancel();
                if(!cli.HasExited)cli.Kill();
            }
        }
    }
}
