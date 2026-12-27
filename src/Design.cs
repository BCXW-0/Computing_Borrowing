using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

internal static class Look {
    public static readonly Color Ink=C(0x16233f),Body=C(0x364661),Grey=C(0x65748d),Blue=C(0x285ef5),
        Mint=C(0x078566),Red=C(0xc73e4b),Amber=C(0xb66713),Base=C(0xf4f7fb),Line=C(0xe0e6f0),
        Pale=C(0xeaf1ff),Soft=C(0xf6f9fe),White=Color.White;
    public static Color C(int rgb){return Color.FromArgb(255,Color.FromArgb(rgb));}
    // All public layout measurements use pixels at 96 DPI, including the type scale.
    public static float Scale=1;
    public static int D(int n){return (int)Math.Round(Scale*n);}
    static readonly Dictionary<string,Font> fonts=new Dictionary<string,Font>();
    public static Font F(int px,bool bold=false,bool mono=false){
        string key=px+"-"+bold+"-"+mono+"-"+Scale;
        Font font;
        if(!fonts.TryGetValue(key,out font)){
            font=new Font(mono?"Consolas":"Microsoft YaHei UI",px*Scale,bold?FontStyle.Bold:FontStyle.Regular,GraphicsUnit.Pixel);
            fonts.Add(key,font);
        }
        return font;
    }
    public static void Text(Graphics g,string s,Font f,Color fg,Rectangle rc,bool center=false,bool right=false){
        var flags=TextFormatFlags.NoPadding|TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter|
            TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix|TextFormatFlags.PreserveGraphicsClipping;
        if(center)flags|=TextFormatFlags.HorizontalCenter;
        if(right)flags|=TextFormatFlags.Right;
        TextRenderer.DrawText(g,s,f,rc,fg,flags);
    }
    public static int Width(string s,Font f){
        return TextRenderer.MeasureText(s,f,Size.Empty,TextFormatFlags.NoPadding|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix).Width;
    }
    public static GraphicsPath Round(float x,float y,float w,float h,float radius){
        var path=new GraphicsPath();
        float d=Math.Min(radius*2,Math.Min(w,h));
        if(d<=0){path.AddRectangle(new RectangleF(x,y,w,h));return path;}
        path.AddArc(x,y,d,d,180,90);path.AddArc(x+w-d,y,d,d,270,90);
        path.AddArc(x+w-d,y+h-d,d,d,0,90);path.AddArc(x,y+h-d,d,d,90,90);
        path.CloseFigure();return path;
    }
    public static void Box(Graphics g,Rectangle r,Color color,int radius,Color? outline=null){
        g.SmoothingMode=SmoothingMode.AntiAlias;
        using(var path=Round(r.X+.5f,r.Y+.5f,r.Width-1,r.Height-1,D(radius))){
            using(var brush=new SolidBrush(color))g.FillPath(brush,path);
            if(outline.HasValue)using(var p=new Pen(outline.Value,Math.Max(1,Scale)))g.DrawPath(p,path);
        }
    }
    public static void Mark(Graphics g,float x,float y,float size){
        var state=g.Save();g.TranslateTransform(x,y);g.ScaleTransform(size/40f,size/40f);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        // Two folded ribbons form the bidirectional transfer mark.
        using(var b=new LinearGradientBrush(new Point(6,1),new Point(32,38),C(0x488aff),C(0x1745de)))
        using(var path=Round(0,0,40,40,11))g.FillPath(b,path);
        using(var p=new Pen(White,3.5f)){
            p.StartCap=p.EndCap=LineCap.Round;p.LineJoin=LineJoin.Round;
            g.DrawLines(p,new PointF[]{new PointF(9,19),new PointF(9,14),new PointF(19,8),new PointF(30,14),new PointF(12,24)});
            p.Color=C(0x9df5ff);
            g.DrawLines(p,new PointF[]{new PointF(31,21),new PointF(31,26),new PointF(21,32),new PointF(10,26),new PointF(28,16)});
        }
        g.Restore(state);
    }
    public static void Icon(Graphics g,string glyph,int x,int y,int size,Color fg){
        if(String.IsNullOrEmpty(glyph))return;
        var state=g.Save();g.TranslateTransform(x,y);g.ScaleTransform(size/24f,size/24f);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        using(var p=new Pen(fg,1.8f)){
            p.LineJoin=LineJoin.Round;p.StartCap=p.EndCap=LineCap.Round;
            Action<int[]> line=a=>{
                var pts=new Point[a.Length/2];for(int i=0;i<pts.Length;i++)pts[i]=new Point(a[2*i],a[2*i+1]);
                g.DrawLines(p,pts);
            };
            Action<int,int,int,int> box=(l,t,w,h)=>{using(var path=Round(l,t,w,h,2))g.DrawPath(p,path);};
            switch(glyph){
            case "borrow":
                box(2,3,20,14);line(new[]{12,17,12,21});line(new[]{7,21,17,21});
                line(new[]{12,6,12,13});line(new[]{9,10,12,13,15,10});break;
            case "chip":
                box(5,5,14,14);g.DrawRectangle(p,9,9,6,6);
                for(int i=8;i<=16;i+=4){g.DrawLine(p,i,2,i,5);g.DrawLine(p,i,19,i,22);g.DrawLine(p,2,i,5,i);g.DrawLine(p,19,i,22,i);}break;
            case "shield":
                line(new[]{12,2,21,6,20,15,17,19,12,22,7,19,4,15,3,6,12,2});
                line(new[]{8,12,11,15,16,10});break;
            case "folder":
                line(new[]{3,19,2,6,4,4,9,4,12,7,20,7,21,9,21,18,20,20,4,20,3,19});g.DrawLine(p,3,10,21,10);break;
            case "help":
                g.DrawEllipse(p,2,2,20,20);g.DrawArc(p,9,6,6,6,180,270);g.DrawLine(p,12,12,12,14);g.DrawLine(p,12,17,12,17.2f);break;
            case "data":
                line(new[]{12,2,22,7,12,12,2,7,12,2});line(new[]{2,12,12,17,22,12});line(new[]{2,17,12,22,22,17});break;
            case "settings":
                g.DrawLine(p,3,7,6,7);g.DrawLine(p,12,7,21,7);g.DrawEllipse(p,6,4,6,6);
                g.DrawLine(p,3,17,12,17);g.DrawLine(p,18,17,21,17);g.DrawEllipse(p,12,14,6,6);break;
            case "globe":
                g.DrawEllipse(p,2,2,20,20);g.DrawEllipse(p,8,2,8,20);g.DrawLine(p,2,12,22,12);break;
            case "log":
                box(4,3,16,18);g.DrawLine(p,8,8,16,8);g.DrawLine(p,8,12,16,12);g.DrawLine(p,8,16,13,16);break;
            case "pulse":line(new[]{2,12,7,12,10,4,14,20,17,12,22,12});break;
            case "copy":box(8,8,12,13);line(new[]{5,16,3,16,3,3,15,3,15,5});break;
            case "send":line(new[]{2,10,21,3,15,22,11,14,2,10});g.DrawLine(p,11,14,21,3);break;
            case "stop":using(var b=new SolidBrush(fg))using(var path=Round(5,5,14,14,2))g.FillPath(b,path);break;
            case "play":line(new[]{7,4,20,12,7,20,7,4});break;
            case "more":line(new[]{5,9,12,16,19,9});break;
            case "open":line(new[]{6,18,18,6});line(new[]{7,6,18,6,18,17});break;
            case "check":p.Width=2.5f;line(new[]{5,12,10,17,19,7});break;
            case "alert":g.DrawLine(p,12,5,12,13);g.DrawLine(p,12,17,12,17.5f);break;
            case "min":g.DrawLine(p,5,12,19,12);break;
            case "max":g.DrawRectangle(p,5,5,14,14);break;
            case "restore":g.DrawRectangle(p,4,8,12,12);line(new[]{8,5,8,4,20,4,20,16,19,16});break;
            case "close":g.DrawLine(p,5,5,19,19);g.DrawLine(p,5,19,19,5);break;
            case "search":g.DrawEllipse(p,3,3,14,14);g.DrawLine(p,15,15,21,21);break;
            case "clock":g.DrawEllipse(p,2,2,20,20);line(new[]{12,6,12,12,16,14});break;
            case "back":line(new[]{10,5,3,12,10,19});g.DrawLine(p,3,12,21,12);break;
            }
        }
        g.Restore(state);
    }
}

internal class Canvas:Panel {
    public Action<Graphics,Rectangle> Draw;
    public Canvas(){DoubleBuffered=true;ResizeRedraw=true;TabStop=false;}
    protected override void OnPaint(PaintEventArgs e){
        base.OnPaint(e);if(Draw!=null)Draw(e.Graphics,ClientRectangle);
    }
}

internal class Card:Canvas {
    public int Radius=15;
    public Color Stroke=Look.Line;
    public Card(){BackColor=Look.White;}
    protected override void OnPaintBackground(PaintEventArgs e){
        e.Graphics.Clear(Parent.BackColor);
        Look.Box(e.Graphics,ClientRectangle,BackColor,Radius,ContainsFocus&&Radius<12?Look.Blue:Stroke);
    }
}

internal enum Style { Main,Border,Nav,Link,Chrome,Field,Danger }
internal class KeyButton:Button {
    public string Glyph;
    public Style Kind;
    public bool Active,External;
    bool hover,pressed;
    public KeyButton(){
        FlatStyle=FlatStyle.Flat;FlatAppearance.BorderSize=0;UseMnemonic=false;
        SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
        Cursor=Cursors.Hand;
    }
    protected override void OnMouseEnter(EventArgs e){hover=true;Invalidate();base.OnMouseEnter(e);}
    protected override void OnMouseLeave(EventArgs e){hover=false;pressed=false;Invalidate();base.OnMouseLeave(e);}
    protected override void OnMouseDown(MouseEventArgs e){pressed=true;Invalidate();base.OnMouseDown(e);}
    protected override void OnMouseUp(MouseEventArgs e){pressed=false;Invalidate();base.OnMouseUp(e);}
    protected override void OnPaint(PaintEventArgs e){
        var g=e.Graphics;g.Clear(Parent.BackColor);
        Color bg=Look.White,fg=Look.Body;Color? line=null;
        int rad=9;
        switch(Kind){
        case Style.Main:bg=pressed?Look.C(0x1743c7):hover?Look.C(0x1a50e5):Look.Blue;fg=Color.White;break;
        case Style.Danger:bg=hover?Look.C(0xa62737):Look.Red;fg=Color.White;break;
        case Style.Nav:bg=Active?Look.Pale:hover?Look.Soft:Look.White;fg=Active?Look.Blue:Look.Body;break;
        case Style.Link:bg=hover?Look.Pale:Parent.BackColor;fg=Look.Blue;break;
        case Style.Chrome:bg=hover?(Glyph=="close"?Look.Red:Look.Line):Parent.BackColor;fg=hover&&Glyph=="close"?Look.White:Look.Body;rad=0;break;
        default:line=Focused||hover?Look.Blue:Look.C(0xd6dfed);fg=hover?Look.Blue:Look.Body;
            if(Kind==Style.Border&&hover)bg=Look.Soft;break;
        }
        if(!Enabled&&!Active){
            fg=Look.C(0x8491a6);bg=Kind==Style.Nav?Look.White:Look.Base;
            if(Kind==Style.Main){bg=Look.C(0xe2eafb);fg=Look.C(0x627698);}
        }
        Look.Box(g,ClientRectangle,bg,rad,line);
        bool left=Kind==Style.Nav||Kind==Style.Field;
        int icon=Look.D(Kind==Style.Chrome?16:Kind==Style.Nav?21:18);
        int extra=String.IsNullOrEmpty(Glyph)?0:icon+(Text.Length>0?Look.D(Kind==Style.Nav?13:8):0);
        int x=left?Look.D(14):Math.Max(Look.D(4),(Width-Look.Width(Text,Font)-extra)/2);
        if(extra>0)Look.Icon(g,Glyph,x,(Height-icon)/2,icon,Kind==Style.Field?Look.Grey:fg);
        int end=left?Look.D(External||Kind==Style.Field?40:8):Look.D(3);
        Look.Text(g,Text,Kind==Style.Nav&&Active?Look.F(15,true):Font,fg,new Rectangle(x+extra,0,Width-x-extra-end,Height));
        if(Kind==Style.Field||External)Look.Icon(g,External?"open":"more",Width-Look.D(31),(Height-Look.D(16))/2,Look.D(16),Look.Grey);
        if(Focused&&ShowFocusCues)ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(ClientRectangle,-4,-4),fg,bg);
    }
}

internal sealed class ConsentCheck:CheckBox {
    public ConsentCheck(){DoubleBuffered=true;Cursor=Cursors.Hand;UseMnemonic=false;}
    protected override void OnPaint(PaintEventArgs e){
        var g=e.Graphics;g.Clear(Parent.BackColor);int size=Look.D(18),y=(Height-size)/2;
        var fg=Enabled?Look.Body:Look.Grey;
        var square=new Rectangle(Look.D(2),y,size,size);
        Look.Box(g,square,Checked?(Enabled?Look.Blue:Look.Grey):Look.White,4,Checked?null:(Color?)Look.C(0xa6b3c9));
        if(Checked)Look.Icon(g,"check",square.Left,y,size,Look.White);
        Look.Text(g,Text,Font,fg,new Rectangle(Look.D(31),0,Width-Look.D(31),Height));
        if(Focused&&ShowFocusCues)ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(ClientRectangle,-1,-1));
    }
}
