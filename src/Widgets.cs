using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

internal sealed class InvitationField:TextBox {
    // Keep the actual edit control in the tab order. Paint only the empty-state hint.
    protected override void WndProc(ref Message m){
        base.WndProc(ref m);
        if((m.Msg==15||(m.Msg==0x318&&m.WParam!=IntPtr.Zero))&&!Focused&&TextLength==0&&IsHandleCreated){
            using(var g=m.Msg==15?CreateGraphics():Graphics.FromHdc(m.WParam))
                Look.Text(g,"试跑时留空",Look.F(13),Look.Grey,ClientRectangle);
        }
    }
}

internal sealed class Choice:KeyButton {
    public readonly List<string> Items=new List<string>();
    public event EventHandler SelectedIndexChanged;
    int index=-1;
    readonly ContextMenuStrip menu=new ContextMenuStrip();
    public int SelectedIndex {
        get{return index;}
        set{
            if(index==value)return;
            index=value;Text=Items[value];
            if(SelectedIndexChanged!=null)SelectedIndexChanged(this,EventArgs.Empty);
        }
    }
    public Choice(){
        Kind=Style.Field;
        AccessibleRole=AccessibleRole.ComboBox;
        Click+=(s,e)=>OpenMenu();
    }
#if LAB
    internal void ExerciseMenu(int item){
        Message msg=new Message();
        if(!ProcessCmdKey(ref msg,Keys.Down)||!menu.Visible||menu.Items.Count!=Items.Count)throw new Exception("Keyboard menu");
        menu.Items[item].PerformClick();menu.Close();if(SelectedIndex!=item)throw new Exception("Menu selection");
    }
#endif
    void OpenMenu(){
        if(menu.Visible)return;
        while(menu.Items.Count>0){
            var old=menu.Items[0];menu.Items.RemoveAt(0);old.Dispose();
        }
        menu.ShowImageMargin=false;menu.ShowCheckMargin=true;
        for(int i=0;i<Items.Count;i++){
            int n=i;
            var row=new ToolStripMenuItem(Items[n]){
                AutoSize=false,Checked=n==index,Font=Font,Width=Width-2,Height=Look.D(36),
                ForeColor=n==index?Look.Blue:Look.Ink,BackColor=Look.White
            };
            row.Click+=(s,e)=>{SelectedIndex=n;};
            menu.Items.Add(row);
        }
        menu.Show(this,0,Height);if(index>=0)menu.Items[index].Select();
    }
    protected override bool ProcessCmdKey(ref Message m,Keys key){
        if(key==Keys.Down||key==Keys.Up||key==Keys.F4||key==(Keys.Alt|Keys.Down)){OpenMenu();return true;}
        return base.ProcessCmdKey(ref m,key);
    }
    protected override void Dispose(bool disposing){if(disposing)menu.Dispose();base.Dispose(disposing);}
}

internal sealed class Journal:Canvas {
    readonly List<string> times=new List<string>();
    readonly List<string> lines=new List<string>();
    readonly VScrollBar bar=new VScrollBar();
    public string All {get{return String.Join("\n",lines);}}
    public Journal(){
        BackColor=Look.White;AccessibleName="运行记录";AccessibleRole=AccessibleRole.List;
        TabStop=true;SetStyle(ControlStyles.Selectable,true);
        Controls.Add(bar);bar.Dock=DockStyle.Right;
        bar.ValueChanged+=(s,e)=>Invalidate();bar.Visible=false;
        Resize+=(s,e)=>UpdateRange();MouseDown+=(s,e)=>Focus();
    }
    int Rows{get{return Math.Max(1,Height/Look.D(29));}}
    int Limit{get{return Math.Max(0,lines.Count-Rows);}}
    void UpdateRange(){
        bar.Maximum=Math.Max(0,lines.Count-1);bar.LargeChange=Rows;bar.SmallChange=1;
        bar.Visible=Limit>0;bar.Value=Limit;Invalidate();
    }
    public void Add(string line){
        if(lines.Count>=100){times.RemoveAt(0);lines.RemoveAt(0);}
        times.Add(DateTime.Now.ToString("HH:mm:ss"));lines.Add(line);AccessibleDescription=All;UpdateRange();
    }
    public void Clear(){times.Clear();lines.Clear();AccessibleDescription=null;UpdateRange();}
    void ScrollBy(int d){bar.Value=Math.Max(0,Math.Min(Limit,bar.Value+d));}
    protected override void OnMouseWheel(MouseEventArgs e){ScrollBy(-e.Delta/120*3);}
    protected override bool ProcessCmdKey(ref Message m,Keys k){
        if(k==Keys.Up||k==Keys.Down){ScrollBy(k==Keys.Up?-1:1);return true;}
        return base.ProcessCmdKey(ref m,k);
    }
    protected override void OnPaint(PaintEventArgs e){
        base.OnPaint(e);
        int h=Look.D(29),w=Width-(bar.Visible?bar.Width:0);
        for(int n=0;n<Rows&&n+bar.Value<lines.Count;n++){
            int i=n+bar.Value,y=n*h;
            Look.Text(e.Graphics,times[i],Look.F(14,false,true),Look.Grey,new Rectangle(0,y,Look.D(83),h));
            Look.Text(e.Graphics,lines[i],Font,Look.Body,new Rectangle(Look.D(86),y,w-Look.D(86),h));
        }
        if(Focused&&ShowFocusCues)ControlPaint.DrawFocusRectangle(e.Graphics,ClientRectangle);
    }
}

internal sealed class ProgressCard:Card {
    Phase phase;
    bool uncertain;
    public string Role;
    public bool Saved{get{return phase>=Phase.Saved;}}
    public bool Done{get{return phase==Phase.Cleared;}}
    public void Set(Phase p,bool failed=false){
        phase=p;uncertain=failed;
        string[] names={"未开始","等待配对","计算中","等待清理","已完成"};
        AccessibleName="任务进度，"+(failed?(Saved?"已保存，清理未确认":"未获完整确认"):names[(int)p]);
        Invalidate();
    }
    public void Advance(Phase p){if(p>phase)Set(p);}
    public void Interrupted(){Set(phase,true);}
    protected override void OnPaint(PaintEventArgs e){
        base.OnPaint(e);
        var g=e.Graphics;
        int pad=Look.D(24);
        Look.Icon(g,"pulse",pad,Look.D(24),Look.D(21),Look.Blue);
        Look.Text(g,"任务进度",Look.F(17,true),Look.Ink,new Rectangle(pad+Look.D(30),Look.D(18),Look.D(120),Look.D(32)));
        if(phase!=Phase.Ready)
            Look.Text(g,(uncertain||Done?"上轮 · ":"本轮 · ")+Role,Look.F(13),Look.Grey,
                new Rectangle(Width-pad-Look.D(123),Look.D(18),Look.D(123),Look.D(32)),false,true);
        Artwork.Scene(g,new Rectangle(Look.D(10),Look.D(55),Width-Look.D(20),Look.D(142)));
        string[] names={"连接配对","成果保存","资源清理"};
        for(int i=0;i<3;i++){
            bool ok=(int)phase>=i+2,live=(int)phase==i+1&&!uncertain;
            Color accent=ok?Look.Mint:uncertain?Look.Amber:live?Look.Blue:Look.Grey;
            int y=Look.D(223+i*54),x=pad+Look.D(12),r=Look.D(12);
            if(i!=2)using(var pen=new Pen(ok?Look.C(0x9ddacd):Look.Line,Look.D(2)))
                g.DrawLine(pen,x,y+r+Look.D(4),x,y+Look.D(38));
            var rc=new Rectangle(x-r,y-r,2*r,2*r);
            Look.Box(g,rc,ok?Look.Mint:live?Look.Pale:uncertain?Look.C(0xfff2df):Look.Base,12);
            if(ok||uncertain)Look.Icon(g,ok?"check":"alert",x-Look.D(8),y-Look.D(8),Look.D(16),ok?Look.White:accent);
            else Look.Text(g,(i+1).ToString(),Look.F(13,true),accent,rc,true);
            Look.Text(g,names[i],Look.F(14,true),Look.Body,new Rectangle(pad+Look.D(36),y-r,Look.D(98),2*r));
            string label=ok?new[]{"已连接","已保存","已确认"}[i]:uncertain?"未确认":live?new[]{"配对中","计算中","待确认"}[i]:i==0?"未开始":"等待中";
            Look.Text(g,label,Look.F(13),accent,new Rectangle(Width-pad-Look.D(92),y-r,Look.D(92),2*r),false,true);
        }
    }
}
