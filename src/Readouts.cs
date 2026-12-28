using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

internal sealed partial class Desk {
    KeyButton batchResults;
    readonly List<double?[]> points=new List<double?[]>();
    long sentAt,priorSent,priorGot;
    double? upload,download;
    static string Rate(double? n){return n.HasValue?(n.Value/1024).ToString("0.0")+" KiB/s":"—";}
    static string Amount(long n){return (n/1024.0).ToString("0.0")+" KiB";}
    void ResetTraffic(){
        priorSent=priorGot=0;sentAt=elapsed.ElapsedMilliseconds;upload=download=null;
    }
    void FinishTraffic(){upload=download=null;}
    void RecordSample(long now){
        if(receipt!=null&&run!=null&&now>sentAt){
            long sent=receipt.SentBytes,received=receipt.ReceivedBytes;
            upload=(sent-priorSent)*1000.0/(now-sentAt);
            download=(received-priorGot)*1000.0/(now-sentAt);
            priorSent=sent;priorGot=received;sentAt=now;
        }
        var values=sample==null?new double?[4]:new[]{sample.Cpu,sample.WorkingMiB,sample.Gpu,sample.VramMiB};
        points.Add(values);if(points.Count>60)points.RemoveAt(0);
        if(page==5)views[5].Invalidate();
    }
    void InitReadouts(){
        views[5].Draw=DrawMeter;views[6].Draw=DrawReceipt;
        views[5].AccessibleName="资源监控";views[6].AccessibleName="本轮清理回执";
        views[5].Width=views[6].Width=D(850);
        batchResults=RightEdge(Btn(views[6],"成果对照","log",709,14,117,35,Style.Link,13));
        batchResults.Click+=(s,e)=>ShowBatchList(roundInputs,roundResults);
        RefreshReadouts();
    }
    void RefreshReadouts(){
        if(views[6]==null)return;
        batchResults.Visible=run==null&&roundCount>1&&roundResults!=null;
        views[5].Invalidate();views[6].Invalidate();
    }
    static string Metric(double? value,bool percent){
        return value.HasValue?value.Value.ToString("0.0")+(percent?"%":" MiB"):"—";
    }
    static Rectangle Rect(int x,int y,int w,int h){return new Rectangle(D(x),D(y),D(w),D(h));}
    static void Heading(Graphics g,string icon,string label){
        Look.Icon(g,icon,D(24),D(23),D(21),Look.Blue);
        Look.Text(g,label,Look.F(17,true),Look.Ink,Rect(54,17,260,32));
    }
    void DrawMeter(Graphics g,Rectangle r){
        Heading(g,"pulse","实时用量");
        bool fresh=elapsed.ElapsedMilliseconds-sampleAt<3500;
        var sys=sample==null||!fresh?null:sample.SystemCpu;
        var systemVideo=sample==null||!fresh?null:sample.SystemGpu;
        var right=new Rectangle(D(205),D(17),r.Width-D(230),D(32));
        Look.Text(g,"整机 CPU  "+Metric(sys,true)+"     GPU  "+Metric(systemVideo,true)+"      ·      最近 60 次采样",Look.F(13),Look.Grey,right,false,true);
        string[] labels={"CPU 占用","内存工作集","GPU 繁忙度","专用显存"};
        var colors=new[]{Look.Blue,Look.C(0x027e83),Look.C(0x7045d6),Look.C(0xb3650a)};
        var desc="";
        int w=(r.Width-D(62))/2;
        for(int k=0;k<4;k++){
            var box=new Rectangle(D(24)+(w+D(14))*(k%2),D(55+91*(k/2)),w,D(81));
            Look.Box(g,box,Look.Soft,10,Look.Line);
            int x=box.Left+D(17),y=box.Top;
            var val=Metric(points.Count>0&&fresh?points[points.Count-1][k]:null,k%2==0);
            desc+=labels[k]+" "+val+"。";
            Look.Text(g,labels[k],Look.F(14),Look.Body,new Rectangle(x,y+D(9),D(153),D(24)));
            Look.Text(g,val,Look.F(21,true),Look.Ink,new Rectangle(x,y+D(34),D(166),D(36)));
            var chart=new Rectangle(box.Left+D(175),y+D(13),box.Width-D(193),D(55));
            using(var pen=new Pen(Look.Line))for(int j=0;j<3;j++){
                int level=chart.Top+j*chart.Height/2;g.DrawLine(pen,chart.Left,level,chart.Right,level);
            }
            double max=k%2==0?100:1;int count=0;
            foreach(var p in points)if(p[k].HasValue){max=Math.Max(max,p[k].Value);count++;}
            if(count==0||!fresh){
                Look.Text(g,k>=2?"暂无计数器读数":"等待采样",Look.F(13),Look.Grey,chart,true);
                continue;
            }
            g.SmoothingMode=SmoothingMode.AntiAlias;
            using(var pen=new Pen(colors[k],2*Look.Scale))
            using(var brush=new SolidBrush(colors[k])){
                PointF? last=null;
                for(int i=0;i<points.Count;i++){
                    if(!points[i][k].HasValue){last=null;continue;}
                    var pt=new PointF(chart.Right-(points.Count-1-i)*chart.Width/(float)Math.Max(8,points.Count-1),
                        chart.Bottom-(float)(points[i][k].Value/max*chart.Height));
                    if(last.HasValue)g.DrawLine(pen,last.Value,pt);
                    if(!last.HasValue||i==points.Count-1)g.FillEllipse(brush,pt.X-D(3),pt.Y-D(3),D(6),D(6));
                    last=pt;
                }
            }
        }
        long tx=receipt==null?0:receipt.SentBytes,rx=receipt==null?0:receipt.ReceivedBytes;
        string transfer="发送  "+Rate(upload)+"  /  "+Amount(tx)+"       接收  "+Rate(download)+"  /  "+Amount(rx);
        var line=new Rectangle(D(25),D(231),r.Width-D(50),D(27));
        Look.Text(g,transfer,Look.F(14,true),Look.Body,line);
        Look.Text(g,peakCommit>0?"进程峰值提交  "+peakCommit+" MiB":"速率 / 本轮合计",Look.F(13),Look.Grey,line,false,true);
        bool active=receipt!=null&&receipt.Flow.Active;
        string status=active?receipt.Flow.Status:receipt==null?"尚无任务":roundCount==1?"单批计算":run==null?"未建立多批传输":"正在建立多批连接";
        string detail=active?receipt.Flow.Detail:"多批任务会显示在途批数、确认耗时、权重复用和限速。";
        var band=new Rectangle(D(24),D(262),r.Width-D(48),D(53));
        Look.Box(g,band,active?Look.Pale:Look.Soft,9);
        string label=run!=null?"本轮传输":receipt!=null?"上轮传输":"传输状态";
        Look.Text(g,label,Look.F(14,true),Look.Blue,Rect(38,262,77,53));
        var value=new Rectangle(D(124),D(264),r.Width-D(160),D(24));
        Look.Text(g,status,Look.F(14,true),Look.Body,value);
        value.Y+=D(24);Look.Text(g,detail,Look.F(13),Look.Body,value);
        line.Y=D(318);Look.Text(g,Receipt.TrafficScope,Look.F(13),Look.Grey,line);
        line.Y=D(340);Look.Text(g,"GPU 显示最忙引擎的采样值。短任务可能在两次采样之间完成，缺失读数不代表零占用。",Look.F(13),Look.Grey,line);
        views[5].AccessibleDescription=desc+transfer+"。"+label+" "+status+"。"+detail;
    }
    void DrawReceipt(Graphics g,Rectangle r){
        Heading(g,"shield","核验明细");
        if(receipt==null){
            Artwork.Scene(g,new Rectangle(0,D(62),r.Width,D(151)));
            Look.Text(g,"暂无任务回执",Look.F(17,true),Look.Ink,new Rectangle(0,D(223),r.Width,D(32)),true);
            Look.Text(g,"本机试跑或加入一次计算后，可在这里逐项核对。",Look.F(14),Look.Grey,
                new Rectangle(0,D(267),r.Width,D(30)),true);
            return;
        }
        var rows=receipt.Rows();
        string desc=roleName+"   ·   "+(run==null?"上轮记录":"本轮进行中")+
            (roundCount>1?"   ·   确认保存 "+receipt.Committed+"/"+roundCount+" 批":"");
        int end=batchResults.Visible?batchResults.Left-D(12):r.Width-D(25);
        Look.Text(g,desc,Look.F(14),Look.Grey,new Rectangle(D(154),D(17),end-D(154),D(32)),false,true);
        var colors=new[]{Look.Blue,Look.Mint,Look.Amber,Look.Grey};
        for(int i=0;i<rows.Length;i++){
            int y=D(58+40*i);
            using(var pen=new Pen(Look.Line))g.DrawLine(pen,D(24),y,r.Width-D(24),y);
            var item=rows[i];Color c=colors[item.Level];
            var badge=new Rectangle(D(182),y+D(7),D(88),D(26));
            Look.Text(g,item.Name,Look.F(14,true),Look.Body,new Rectangle(D(25),y,D(152),D(40)));
            Look.Box(g,badge,Color.FromArgb(23,c),7);Look.Text(g,item.State,Look.F(13,true),c,badge,true);
            Look.Text(g,item.Detail,Look.F(13),Look.Body,new Rectangle(D(290),y,r.Width-D(312),D(40)));
            desc+="。"+item.Name+" "+item.State+" "+item.Detail;
        }
        Look.Text(g,"“对方报告”来自本次连接。核验范围限于借算管理的资源，不涵盖系统、驱动或硬盘的全部副本。",
            Look.F(13),Look.Grey,new Rectangle(D(25),D(339),r.Width-D(48),D(32)));
        views[6].AccessibleDescription=desc;
    }
}
