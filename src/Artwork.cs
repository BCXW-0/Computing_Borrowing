using System;
using System.Drawing;
using System.Drawing.Drawing2D;

// Small vector scene for the connection panel, drawn at the device's actual scale.
internal static class Artwork {
    static PointF[] Points(float[] a){
        var pts=new PointF[a.Length/2];
        for(int i=0;i<pts.Length;i++)pts[i]=new PointF(a[i*2],a[i*2+1]);
        return pts;
    }
    static void Shape(Graphics g,int c,params float[] pts){
        using(var b=new SolidBrush(Look.C(c)))g.FillPolygon(b,Points(pts));
    }
    static void Fade(Graphics g,int a,int b,float x,float y,float x2,float y2,params float[] pts){
        using(var brush=new LinearGradientBrush(new PointF(x,y),new PointF(x2,y2),Look.C(a),Look.C(b)))
            g.FillPolygon(brush,Points(pts));
    }
    static void Line(Graphics g,int c,float width,params float[] pts){
        using(var p=new Pen(Look.C(c),width)){
            p.LineJoin=LineJoin.Round;p.StartCap=p.EndCap=LineCap.Round;g.DrawLines(p,Points(pts));
        }
    }
    static void Dot(Graphics g,int c,float x,float y,float r){
        using(var b=new SolidBrush(Look.C(c)))g.FillEllipse(b,x-r,y-r,2*r,2*r);
    }
    static void Layer(Graphics g,int y,int a,int b,int top){
        Shape(g,a,172,y,215,y+21,215,y+31,172,y+10);
        Shape(g,b,215,y+21,258,y,258,y+10,215,y+31);
        Fade(g,0xf1f9ff,top,215,y-23,215,y+23,172,y,215,y-21,258,y,215,y+21);
        Line(g,0xffffff,1,172,y,215,y+21,258,y);
        for(int i=0;i<3;i++)Dot(g,0xb5ffff,180+i*5,y+9+i*2.4f,1.15f);
        Line(g,0xb6dfff,1.4f,239,y+14,252,y+8);
    }
    public static void Scene(Graphics g,Rectangle box){
        var saved=g.Save();
        float s=Math.Min(box.Width/284f,box.Height/140f);
        g.TranslateTransform(box.X+(box.Width-284*s)/2,box.Y+(box.Height-140*s)/2);
        g.ScaleTransform(s,s);g.SmoothingMode=SmoothingMode.AntiAlias;
        for(int i=0;i<18;i++)for(int j=0;j<9;j++){
            int x=i*16+(j%2)*8,y=18+j*12;
            if(Math.Pow((x-141)/138.0,2)+Math.Pow((y-70)/62.0,2)<1)
                Dot(g,0xd1e2fd,x,y,1);
        }
        // Ground planes and data links.
        Shape(g,0xeff5ff,2,84,76,49,154,87,80,125);
        Shape(g,0xe1ebff,12,86,74,57,137,89,79,119);
        Shape(g,0xecf4ff,151,82,215,50,279,82,215,115);
        Shape(g,0xe0ecff,161,82,215,55,269,82,215,109);
        Line(g,0x9dbffc,1,103,104,140,121,181,101);
        Dot(g,0x619afb,138,120,2);
        Line(g,0x87b6ff,1,98,41,133,24,169,42);
        Dot(g,0x4d8dff,133,24,2.3f);
        Line(g,0xc3dafb,1,107,51,135,37,166,52);
        using(var p=new Pen(Look.C(0x518bff),2.1f)){
            p.DashStyle=DashStyle.Dot;p.DashCap=DashCap.Round;
            g.DrawLines(p,Points(new float[]{104,65,138,81,183,59}));
            g.DrawLines(p,Points(new float[]{114,87,138,99,182,77}));
        }
        Dot(g,0x2e70f5,138,81,3);Dot(g,0x40cadf,159,89,3);
        Layer(g,74,0x4c85fc,0x234bd1,0x5392ff);
        Layer(g,60,0x5094ff,0x2b60ed,0x77c6ff);
        Layer(g,46,0x78b7ff,0x477bfb,0x9ad3ff);
        // Top processor and traces.
        for(int i=-2;i<=2;i++){
            float dx=i*5.2f,dy=i*2.55f;
            Line(g,0x5694fa,1.5f,200+dx,39-dy,193+dx,35.5f-dy);
            Line(g,0x4286f9,1.5f,230+dx,53-dy,237+dx,56.5f-dy);
            Line(g,0x4286f9,1.5f,200+dx,53+dy,193+dx,56.5f+dy);
            Line(g,0x5694fa,1.5f,230+dx,39+dy,237+dx,35.5f+dy);
        }
        Shape(g,0x345eed,187,42,215,28,243,42,243,46,215,60,187,46);
        Fade(g,0x5aabff,0x305bfa,215,27,215,57,187,42,215,28,243,42,215,56);
        Line(g,0xc6f6ff,1.2f,200,42,215,34.5f,230,42,215,49.5f,200,42);
        Shape(g,0xb2f4ff,207,42,215,38,223,42,215,46);
        // Laptop chassis, display, keyboard and trackpad.
        Shape(g,0x5188f4,15,77,74,105,117,85,117,90,74,112,15,83);
        Shape(g,0x3663df,74,104,117,85,117,90,74,112);
        Fade(g,0xf6fbff,0x8cbaff,78,57,78,109,15,77,58,57,117,85,74,107);
        for(int j=0;j<4;j++){
            for(int i=0;i<9;i++){
                float x=56+i*5.6f-j*4.6f,y=61+i*2.7f+j*2.3f;
                Shape(g,0x729ff4,x,y,x+4.4f,y+2,x+1.2f,y+3.7f,x-3.2f,y+1.7f);
            }
        }
        Shape(g,0x9dc3ff,47,83,63,91,54,95,38,87);
        Line(g,0xe0f6ff,1,16,77,74,107,116,86);
        Shape(g,0x73acff,46,17,50,15,111,44,117,85,113,87,52,57);
        Fade(g,0x487fff,0x193fc0,47,16,110,87,46,17,107,46,113,87,52,57);
        Fade(g,0xf3fbff,0xaee6ff,67,25,84,76,50,22,104,48,109,81,55,55);
        for(int i=0;i<5;i++){
            float x=64+i*8.2f,y=55+i*3.9f,h=new[]{8,15,12,21,25}[i];
            Shape(g,i==4?0x2f64ed:0x77b7ff,x,y,x+5,y+2.5f,x+5-h*.14f,y+2.5f-h,x-h*.14f,y-h);
        }
        Line(g,0x1c74eb,1.7f,58,43,70,39,81,47,93,42);
        Dot(g,0x169bfc,70,39,2);Dot(g,0x26c9df,93,42,2.3f);
        foreach(var pt in new[]{new Point(26,46),new Point(253,22),new Point(164,24),new Point(109,114)}){
            Line(g,0x8bb3fc,1.5f,pt.X-3,pt.Y,pt.X+3,pt.Y);Line(g,0x8bb3fc,1.5f,pt.X,pt.Y-3,pt.X,pt.Y+3);
        }
        g.Restore(saved);
    }
}
