using System;
using System.Drawing;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Windows.Forms;

internal sealed partial class Desk {
    const int RelaySamples=4;
    KeyButton serverButton;
    Label serverAddress;
    RelayProfile relay;
    X509Certificate2 localIdentity;

    void ReleaseIdentity(){
        if(localIdentity!=null){localIdentity.Dispose();localIdentity=null;}
    }
    bool IdentityReady(){
        return localIdentity!=null&&localIdentity.NotAfter.ToUniversalTime()>DateTime.UtcNow;
    }
    int InviteCount(string value){
        if(relay==null)return Session.BatchCount(value);
        if(!IdentityReady())throw new FormatException();
        return Session.RelayCount(value,relay);
    }
    void UpdateConnection(){
        address.Visible=relay==null;
        serverAddress.Visible=relay!=null;
        serverAddress.Text=relay==null?"":"  "+relay.Endpoint;
        scope.Text=relay!=null?"自建服务器   ·   端到端 TLS   ·   2 至 100 批":address.SelectedIndex==0?
            "仅限本机连接。跨设备时，请选择局域网地址。":"确认对方能访问此地址。请私下发送邀请。";
        serverButton.Text=relay==null?"自建服务器":"已选自建服务器";
        serverButton.Kind=relay==null?Style.Border:Style.Main;serverButton.Invalidate();
    }
    void UpdateCaption(int index){
        serverButton.Visible=index<2;
        caption.Width=(index<2?serverButton.Left:toolsBack.Left)-caption.Left-D(12);
        caption.Text=relay!=null&&index<2?"自建服务器   ·   "+relay.Endpoint+"   ·   仅本窗口生效":subtitles[index];
    }
    void UseServer(RelayProfile next){
        if(run!=null)return;
        relay=next;
        if(relay==null)ReleaseIdentity();
        ClearInvitation();code.MaxLength=relay==null?128:137;
        ResetConsent();UpdateConnection();UpdateCaption(page);
        if(inputFiles==null)SetInputs(null);
        Log(relay==null?"已恢复直连。":"已选自建服务器，创建或加入邀请时才连接。请核对服务器和双方身份。");
    }
    void EditServer(){
        if(run!=null)return;
        try{
            if(!IdentityReady()){
                ReleaseIdentity();ClearInvitation();ResetConsent();
                localIdentity=RelayTls.Identity();
            }
            using(var dialog=ServerDialog())dialog.ShowDialog(this);
        }catch{Log("无法准备临时证书或服务器设置，请检查系统时间和证书权限。");}
    }
    TextBox ServerField(Control form,string name,string value,int x,int y,int width){
        return Add(form,new TextBox{AccessibleName=name,Text=value,Font=Look.F(14,false,true),
            ForeColor=Look.Ink,BackColor=Look.Soft,BorderStyle=BorderStyle.FixedSingle},x,y,width,29);
    }
    Form ServerDialog(){
        var area=Screen.FromControl(this).WorkingArea;
        var form=new Form{Text="借算 · 自建服务器",Font=Look.F(14),ForeColor=Look.Ink,BackColor=Look.White,
            ShowInTaskbar=false,MinimizeBox=false,MaximizeBox=false,StartPosition=FormStartPosition.CenterParent,
            FormBorderStyle=FormBorderStyle.FixedDialog,AutoScaleMode=AutoScaleMode.None,AutoScroll=true,
            ClientSize=new Size(Math.Min(D(676),area.Width-D(50)),Math.Min(D(465),area.Height-D(75)))};
        var panel=Add(form,new Panel{BackColor=Look.White},0,0,676,465);
        L(panel,"1   将本机证书指纹交给服务器管理员",24,14,520,32,17,true);
        L(panel,"本机临时身份到期时间   "+localIdentity.NotAfter.ToString("yyyy-MM-dd HH:mm:ss")+"   ·   退出借算后失效",24,50,630,24,13,false,Look.Grey);
        var mine=ServerField(panel,"本机 SHA-256 指纹",RelayTls.Pin(localIdentity),24,83,535);
        mine.ReadOnly=true;mine.TabStop=false;
        var copyPin=Btn(panel,"复制","copy",568,77,84,34,Style.Border,13);
        copyPin.Click+=(s,e)=>{
            try{Clipboard.SetText(mine.Text);copyPin.Text="已复制";}
            catch{mine.Focus();mine.SelectAll();}
        };
        Rule(panel,131,628);
        L(panel,"2   核对并填写服务器信息",24,145,560,32,17,true);
        L(panel,"服务器地址（域名或 IPv4）",24,186,450,25,14,true);
        L(panel,"端口",522,186,130,25,14,true);
        var hostname=ServerField(panel,"服务器地址",relay==null?"":relay.Host,24,219,482);
        var port=ServerField(panel,"端口",relay==null?"":relay.Port.ToString(),522,219,130);
        L(panel,"服务器证书 SHA-256 指纹",24,258,610,25,14,true);
        var pin=ServerField(panel,"服务器证书指纹",relay==null?"":relay.Pin,24,291,628);
        const string hint="请通过可信渠道核对 64 位指纹。应用设置会清空旧邀请和本轮授权。";
        var status=L(panel,hint,24,329,628,41,13,false,Look.Grey);
        foreach(var field in new[]{hostname,port,pin})
            field.TextChanged+=(s,e)=>{status.Text=hint;status.ForeColor=Look.Grey;};
        var direct=Btn(panel,"恢复直连","back",24,394,126,42,Style.Link);
        direct.Enabled=relay!=null;
        var cancel=Btn(panel,"取消",null,380,394,105,42);
        var apply=Btn(panel,"应用自建服务器","globe",496,394,156,42,Style.Main);
        direct.Click+=(s,e)=>{UseServer(null);form.DialogResult=DialogResult.OK;};
        cancel.Click+=(s,e)=>form.DialogResult=DialogResult.Cancel;
        form.KeyPreview=true;
        form.KeyDown+=(s,e)=>{if(e.KeyCode==Keys.Escape)form.DialogResult=DialogResult.Cancel;};
        apply.Click+=(s,e)=>{
            int number;
            status.ForeColor=Look.Red;
            if(!IdentityReady()){status.Text="本机证书已过期，请重新打开设置并登记新指纹。";return;}
            if(!int.TryParse(port.Text.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out number)||number<1||number>65535){
                status.Text="端口须为 1 至 65535 的整数。";port.Focus();return;
            }
            string serverPin;
            try{serverPin=RelayTls.Normalize(pin.Text.Trim());}
            catch(FormatException){status.Text="请粘贴完整的 64 位十六进制服务器指纹。";pin.Focus();return;}
            if(serverPin==mine.Text){status.Text="这里需要服务器的指纹，请核对后重试。";return;}
            RelayProfile profile;
            try{profile=new RelayProfile(hostname.Text.Trim(),number,serverPin);}
            catch(FormatException){status.Text="地址仅填写域名或 IPv4，不含协议、端口和路径。";hostname.Focus();return;}
            UseServer(profile);form.DialogResult=DialogResult.OK;
        };
        return form;
    }
}
