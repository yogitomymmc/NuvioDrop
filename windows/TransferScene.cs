using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using static System.Math;

namespace NuvioDrop.Windows;

public sealed class TransferScene : FrameworkElement
{
    public const double Duration = 4.8;
    public double Seconds { get; set; }
    public bool Reduced { get; set; }
    public bool Outgoing { get; set; }
    static double Sat(double v) => Clamp(v, 0, 1);
    static double Smooth(double v) { v = Sat(v); return v*v*(3-2*v); }
    static readonly System.Collections.Generic.Dictionary<string, SolidColorBrush> Palette = new();
    static SolidColorBrush Ink(string hex)
    {
        if (Palette.TryGetValue(hex, out var brush)) return brush;
        brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return Palette[hex] = brush;
    }
    static readonly DrawingImage[] Art = { Icon(0), Icon(1), Icon(2), Icon(3) };
    static DrawingImage Icon(int i)
    {
        var group = new DrawingGroup();
        using (var d = group.Open())
        {
            var a = new[]{"#527DFF","#EC6970","#774FFE","#14A5BA"}[i];
            var b = new[]{"#96EAFF","#FFD680","#EB95FC","#B7F9D7"}[i];
            d.DrawRoundedRectangle(Brushes.White, null, new Rect(0,0,96,96),21,21);
            d.PushClip(new RectangleGeometry(new Rect(5,5,86,86),17,17));
            d.DrawRectangle(new LinearGradientBrush(Ink(a).Color,Ink(b).Color,70),null,new Rect(5,5,86,86));
            d.DrawEllipse(Ink("#FAFFF5DA"),null,new Point(i==1?33:64,31),11,11);
            d.DrawGeometry(Ink("#6031236C"),null,Geometry.Parse("M0,72 Q20,29 43,52 T100,41 L100,100 H0 Z"));
            d.DrawGeometry(Ink("#A0182249"),null,Geometry.Parse("M0,62 Q24,81 54,61 T100,62 L100,100 H0 Z"));
            d.DrawGeometry(Ink("#CE101733"),null,Geometry.Parse("M0,83 Q21,60 46,77 T100,69 L100,100 H0 Z"));
            if(i==2)
            {
                d.DrawEllipse(Ink("#A71A1025"),null,new Point(48,48),23,23);
                d.DrawGeometry(Brushes.White,null,Geometry.Parse("M42,36 L60,48 42,60 Z"));
            }
            d.Pop();
        }
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }
    static void Bloom(DrawingContext d, double x,double y,double w,double h,string color)
    {
        var c = Ink(color).Color;
        var glow = new RadialGradientBrush(c,Color.FromArgb(0,c.R,c.G,c.B));
        glow.GradientStops.Insert(1,new GradientStop(Color.FromArgb((byte)(c.A*0.42),c.R,c.G,c.B),0.44));
        d.DrawEllipse(glow,null,new Point(x,y),w,h);
    }
    protected override void OnRender(DrawingContext d)
    {
        var w=ActualWidth; var h=ActualHeight;
        if(w<=0 || h<=0) return;
        // Play the shared trajectory from the light down to the desktop.
        var t=Outgoing ? .6+Seconds*1.21 : Max(0,6.4-Seconds-Max(0,Seconds-3.2));
        var u=Min(w/1280,h/720);
        var cx=w/2;

        double light=Smooth((t-.85)/1.1)*(1-Smooth((t-5.48)/.7));
        double pulse=0;
        for(int i=0;i<4;i++) pulse+=Exp(-Pow((t-3.32-i*.66)/.15,2));
        if(Reduced) pulse=0;
        d.PushOpacity(light);
        Bloom(d,cx,0,w*.55,h*.59,"#80390C0D");
        double r=Max(w*.53,h*.8);
        for(int side=-1;side<=1;side+=2)
        {
            var center=new Point(cx+side*(r*.94+u*(Reduced?0:42*(1-light))),-r*.31);
            foreach(var width in new[]{18,7,2})
                d.DrawEllipse(null,new Pen(Ink(width==18?"#0BFF4D19":width==7?"#19FF5D17":"#C5FF602F"),width*u),center,r,r);
        }
        Bloom(d,cx,0,w*.41,h*.43,"#B9D73B0A");
        Bloom(d,cx,0,w*.27,h*(.24+pulse*.11),"#EDFF770D");
        Bloom(d,cx,0,w*.17,h*.13,"#FFFFDA68");
        Bloom(d,cx,0,w*.12,h*(.078+pulse*.055),"#FFFFFFFF");
        Bloom(d,cx,0,w*.39,h*.013,"#FFFFF5B6");
        if(!Reduced)
        for(int n=0;n<68;n++)
        {
            var p=(n*.618+t*(.15+.02*(n%7)))%1;
            var x=cx+Sin(n*716.1)*w*.32*Pow(1-p,1.65);
            var y=h*(1-p)*.51;
            d.PushOpacity(Sin(PI*p)*.62);
            d.DrawEllipse(Ink("#FFE4A9"),null,new Point(x,y),u*(.6+n%3*.35),u*(1+p*2));
            d.Pop();
        }
        d.Pop();
        for(int i=0;i<4;i++)
        {
            int order=new[]{2,0,1,3}[i];
            double appear=Smooth((t-.25-.09*i)/.58);
            double p=Sat((t-1.85-order*.66)/1.52);
            if(p>=1 || appear<=0) continue;
            double fly=Pow(p,2.4);
            var dx=(i-1.5)*155*u;
            var x=cx+dx*(Reduced?1:1-Smooth(Pow(p,1.7)));
            var y=h*.56+(Reduced?0:u*(Sin(t*2.7+i)*5+32*(1-appear)+18*Sin(p*PI))-h*.59*fly);
            double size=u*96*(Reduced?1:(.78+.22*appear)*(1-.83*fly));
            d.PushOpacity(appear*(1-Smooth((p-.87)/.13)));
            if(!Reduced && p>.3)
            {
                d.PushOpacity((p-.3)*.65);
                Bloom(d,x,y+size*.52,size*.53,size*1.6,"#F7FFAD4B");
                d.Pop();
            }
            d.PushTransform(new RotateTransform(Reduced?0:(i-1.5)*(3+12*Sin(p*PI)),x,y));
            d.DrawImage(Art[i],new Rect(x-size/2,y-size/2,size,size));
            d.Pop();
            d.Pop();
        }
    }
}

