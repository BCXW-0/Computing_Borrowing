using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Windows.Forms;

internal sealed partial class Desk {
    const int TrialBatches=8;
    int demoCount=1,roundCount=1;
    string[] inputFiles,roundInputs,roundResults;

    // Replace the whole selection only after validation. A running loader keeps
    // its own reference to this ordered array and never reads a UI control.
    void SetInputs(string[] paths){
        if(run!=null)return;
        if(paths!=null){
            if(paths.Length<1||paths.Length>100){
                Log("请选择 1 至 100 个文件。已保留原选择。");return;
            }
            try{
                if(paths.Any(x=>!String.Equals(Path.GetExtension(x),".jst",StringComparison.OrdinalIgnoreCase)
                    ||new FileInfo(x).Length!=Compute.Input)){
                    Log("每个文件须为 18 KiB 的 .jst 张量。已保留原选择。");return;
                }
                paths=paths.OrderBy(x=>Path.GetFileName(x),StringComparer.OrdinalIgnoreCase)
                    .ThenBy(x=>x,StringComparer.Ordinal).ToArray();
            }catch{Log("无法检查全部文件，请核对位置和权限。已保留原选择。");return;}
        }
        inputFiles=paths;
        bool sampleOnly=paths==null,many=!sampleOnly&&paths.Length>1;
        inputName.Text=sampleOnly?"1 批   ·   内置样本":many?paths.Length+" 批   ·   按文件名升序":"1 批   ·   "+Path.GetFileName(paths[0]);
        inputSize.Text=sampleOnly?"18 KiB   ·   可多选至 100 批":many?"每批 18 KiB   ·   独立计算":"18 KiB   ·   发送前核验";
        if(sampleOnly&&relay!=null){
            inputName.Text=RelaySamples+" 批   ·   内置样本";
            inputSize.Text="每批 18 KiB   ·   独立计算";
        }
        select.Text=sampleOnly?"选择文件":"重新选择";
        restore.Visible=!sampleOnly;orderLink.Visible=many;
    }

    void ShowBatchList(string[] inputs,string[] saved){
        if(run!=null||(inputs==null&&saved==null))return;
        int count=saved==null?inputs.Length:roundCount;
        var area=Screen.FromControl(this).WorkingArea;
        using(var dialog=new Form{Text=saved==null?"借算 · 核对批次顺序":"借算 · 本轮成果对照",Font=Look.F(14),
            BackColor=Look.White,ForeColor=Look.Ink,StartPosition=FormStartPosition.CenterParent,
            ShowInTaskbar=false,MinimizeBox=false,AutoScaleMode=AutoScaleMode.None,
            ClientSize=new Size(Math.Min(D(762),area.Width-D(48)),Math.Min(D(466),area.Height-D(70)))}){
            dialog.MinimumSize=dialog.Size;
            int w=dialog.ClientSize.Width,h=dialog.ClientSize.Height;
            string titleText=saved==null?count+" 批   ·   按文件名升序，忽略大小写，数字按字符排列":
                "确认保存 "+saved.Length+"/"+count+" 批   ·   按计算顺序排列，文件位于「本机成果」";
            var header=L(dialog,titleText,20,9,560,40,14,true);
            header.Width=w-D(40);Stretch(header);
            var list=new ListView{View=View.Details,FullRowSelect=true,MultiSelect=false,
                HeaderStyle=ColumnHeaderStyle.Nonclickable,AccessibleName="批次对照",BorderStyle=BorderStyle.FixedSingle,
                ForeColor=Look.Body,Font=Look.F(14),Anchor=AnchorStyles.Top|AnchorStyles.Bottom|AnchorStyles.Left|AnchorStyles.Right};
            list.SetBounds(D(20),D(55),w-D(40),h-D(124));dialog.Controls.Add(list);
            list.Columns.Add("批次",D(62));
            list.Columns.Add("输入",Math.Max(D(168),list.Width-D(saved==null?88:438)));
            if(saved!=null)list.Columns.Add("成果文件",D(350));
            for(int i=0;i<count;i++){
                var item=list.Items.Add((i+1).ToString());
                item.SubItems.Add(inputs==null?"内置样本 "+(i+1):Path.GetFileName(inputs[i]));
                if(saved!=null)item.SubItems.Add(i<saved.Length?Path.GetFileName(saved[i]):"保存未确认");
            }
            var close=Btn(dialog,"关闭",null,0,0,98,36);
            close.Location=new Point(w-D(118),h-D(52));close.Anchor=AnchorStyles.Bottom|AnchorStyles.Right;
            close.DialogResult=DialogResult.Cancel;dialog.CancelButton=close;
            dialog.ShowDialog(this);
        }
    }

    void ChooseDemo(int count){
        if(run!=null||code.TextLength!=0||demoCount==count)return;
        demoCount=count;
        ResetConsent();
    }

    static byte[] TrialInput(int index){
        byte[] data=Compute.Sample();
        // Independent, reproducible inputs make a batch/order mismatch observable.
        Buffer.BlockCopy(BitConverter.GetBytes((index+1)/8f),0,data,0,4);
        return data;
    }

    string[] HostInputs(IPAddress bind,int count,string[] files,Action<string> readyInvite,
        CancellationToken token,Action<Phase> report,Receipt round){
        if(count>1){
            // HostMany owns and clears each fresh buffer returned by the loader.
            return Session.HostMany(bind,count,i=>files==null?TrialInput(i):Input(files[i]),
                results,readyInvite,Log,token,report,round);
        }
        byte[] data=Input(files==null?null:files[0]);
        try{return new[]{Session.Host(bind,data,results,readyInvite,Log,token,report,round)};}
        finally{Cipher.Zero(data);}
    }
}
