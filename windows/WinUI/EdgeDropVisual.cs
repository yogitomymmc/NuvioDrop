using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace NuvioDrop.Desktop;

// The same renderer supplies the native layered window and exported UI previews.
internal static class EdgeDropVisual
{
    internal const float CardWidth=280,CardHeight=306,Inset=18,OuterWidth=322;

    internal static RectangleF Card(float height,float center) =>
        new(Inset,Math.Clamp(center-CardHeight/2,18,Math.Max(18,height-CardHeight-18)),CardWidth,CardHeight);

    internal static Bitmap Render(Size size,float scale,float center,float reveal,float active,int count)
    {
        var bitmap=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppPArgb);
        using var g=Graphics.FromImage(bitmap);
        g.SmoothingMode=SmoothingMode.AntiAlias;g.PixelOffsetMode=PixelOffsetMode.HighQuality;
        g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
        g.ScaleTransform(scale,scale);
        float height=size.Height/scale;
        var card=Card(height,center);
        float progress=1-MathF.Pow(1-Math.Clamp(reveal,0,1),3);
        float alpha=.06f+.94f*progress;

        // The small nonzero edge is an OLE target even before the card appears.
        using(var rail=new SolidBrush(Color.FromArgb(10,110,183,255))) g.FillRectangle(rail,0,0,5,height);
        Glow(g,new RectangleF(-26,card.Top+25,64,card.Height-50),Color.FromArgb((int)(65*alpha),75,161,255));
        using(var line=new LinearGradientBrush(new PointF(0,card.Top),new PointF(0,card.Bottom),Color.Transparent,Color.Transparent))
        {
            line.InterpolationColors=new ColorBlend{Colors=[Color.Transparent,Color.FromArgb((int)(170*alpha),109,190,255),Color.Transparent],Positions=[0,.5f,1]};
            g.FillRectangle(line,0,card.Top,2,card.Height);
        }
        g.TranslateTransform(-16*(1-progress),0);
        // Successive translucent rounded outlines form a soft, bounded shadow.
        for(int i=18;i>=1;i--)
        {
            var shadow=card;shadow.Inflate(i*.72f,i*.72f);shadow.Offset(0,5);
            using var shape=Round(shadow,28+i*.45f);
            using var ink=new SolidBrush(Color.FromArgb((int)(3*alpha),0,0,0));g.FillPath(ink,shape);
        }
        using var outline=Round(card,27);
        using(var fill=new LinearGradientBrush(card,Color.FromArgb((int)(253*alpha),30,34,44),Color.FromArgb((int)(253*alpha),17,20,28),100f)) g.FillPath(fill,outline);
        var clipped=g.Save();g.SetClip(outline);
        Glow(g,new RectangleF(card.Left+112,card.Top-80,230,190),Color.FromArgb((int)((22+12*active)*alpha),77,117,220));
        Glow(g,new RectangleF(card.Left-70,card.Top+65,235,185),Color.FromArgb((int)((12+15*active)*alpha),94,128,255));
        g.Restore(clipped);
        using(var rim=new LinearGradientBrush(card,Color.FromArgb((int)((67+65*active)*alpha),147,185,235),Color.FromArgb((int)(25*alpha),100,127,164),70f))
        using(var pen=new Pen(rim,1)) g.DrawPath(pen,outline);
        if(active>0)
        {
            using var pen=new Pen(Color.FromArgb((int)(48*active*alpha),103,187,255),1.5f);
            g.DrawPath(pen,outline);
        }

        float x=card.Left,y=card.Top;
        var brand=new RectangleF(x+21,y+21,22,22);
        using(var logo=Round(brand,7))
        using(var blue=new LinearGradientBrush(brand,Color.FromArgb((int)(255*alpha),62,194,249),Color.FromArgb((int)(255*alpha),73,102,233),60f)) g.FillPath(blue,logo);
        using(var n=new Pen(Color.FromArgb((int)(245*alpha),255,255,255),1.8f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round})
            g.DrawLines(n,[new PointF(x+28,y+36),new PointF(x+28,y+28),new PointF(x+36,y+36),new PointF(x+36,y+28)]);
        Text(g,"NuvioDrop",12,FontStyle.Bold,new RectangleF(x+52,y+21,128,24),Color.FromArgb(230,234,244),alpha);
        Text(g,"SEND",8,FontStyle.Bold,new RectangleF(x+214,y+23,45,20),Color.FromArgb(113,131,160),alpha,StringAlignment.Far);

        float middle=card.Left+CardWidth/2, top=card.Top+76-4*active;
        Glow(g,new RectangleF(middle-88,top-12,176,112),Color.FromArgb((int)((18+18*active)*alpha),80,133,255));
        Tile(g,middle-35,top+38,-19,Color.FromArgb(79,106,177),false,alpha);
        Tile(g,middle+35,top+36,17,Color.FromArgb(110,88,168),false,alpha);
        Tile(g,middle,top+29,-3+3*active,Color.FromArgb(143,198,245),true,alpha);
        float badgeX=middle+28,badgeY=top+59;
        using(var badge=new SolidBrush(Color.FromArgb((int)(255*alpha),79,156,246))) g.FillEllipse(badge,badgeX-13,badgeY-13,26,26);
        using(var edge=new Pen(Color.FromArgb((int)(255*alpha),24,32,49),3)) g.DrawEllipse(edge,badgeX-13,badgeY-13,26,26);
        using(var arrow=new Pen(Color.FromArgb((int)(255*alpha),246,251,255),1.7f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round})
        {
            g.DrawLine(arrow,badgeX,badgeY+5,badgeX,badgeY-5);
            g.DrawLines(arrow,[new PointF(badgeX-4,badgeY-1),new PointF(badgeX,badgeY-5),new PointF(badgeX+4,badgeY-1)]);
        }
        Text(g,active>.4f?"Release to send":"Drop your files",21,FontStyle.Bold,new RectangleF(x+10,y+177,CardWidth-20,34),Color.FromArgb(242,245,251),alpha,StringAlignment.Center);
        Text(g,"To your iPhone or Android",10.5f,FontStyle.Regular,new RectangleF(x+12,y+215,CardWidth-24,24),Color.FromArgb(148,159,179),alpha,StringAlignment.Center);
        using(var divider=new Pen(Color.FromArgb((int)(25*alpha),148,164,188),1)) g.DrawLine(divider,x+22,y+258,x+CardWidth-22,y+258);
        Text(g,count>0?(count==1?"1 file selected":$"{count} files selected"):"Local transfer",9,FontStyle.Regular,new RectangleF(x+22,y+272,129,20),Color.FromArgb(170,186,211),alpha);
        Text(g,"Keep originals",9,FontStyle.Regular,new RectangleF(x+150,y+272,108,20),Color.FromArgb(119,134,157),alpha,StringAlignment.Far);
        return bitmap;
    }

    private static void Tile(Graphics g,float cx,float cy,float angle,Color tint,bool front,float alpha)
    {
        var saved=g.Save();g.TranslateTransform(cx,cy);g.RotateTransform(angle);
        var rect=new RectangleF(-29,-35,58,70);
        using(var shadow=Round(new RectangleF(-31,-31,62,72),12))
        using(var brush=new SolidBrush(Color.FromArgb((int)(26*alpha),0,0,0))) g.FillPath(brush,shadow);
        using var shape=Round(rect,11);
        using(var fill=new LinearGradientBrush(rect,Color.FromArgb((int)(255*alpha),front?225:tint.R,front?236:tint.G,front?250:tint.B),Color.FromArgb((int)(255*alpha),tint),100f)) g.FillPath(fill,shape);
        using(var rim=new Pen(Color.FromArgb((int)((front?205:75)*alpha),228,238,255),1)) g.DrawPath(rim,shape);
        if(front)
        {
            using var picture=Round(new RectangleF(-21,-27,42,38),6);
            using(var blue=new LinearGradientBrush(new RectangleF(-21,-27,42,38),Color.FromArgb((int)(255*alpha),84,158,240),Color.FromArgb((int)(255*alpha),155,205,247),70f)) g.FillPath(blue,picture);
            var clipped=g.Save();g.SetClip(picture);
            using(var sun=new SolidBrush(Color.FromArgb((int)(255*alpha),247,239,201))) g.FillEllipse(sun,6,-21,8,8);
            using(var mountain=new SolidBrush(Color.FromArgb((int)(255*alpha),67,112,180))) g.FillPolygon(mountain,[new PointF(-26,12),new PointF(-10,-8),new PointF(10,12)]);
            using(var mountain=new SolidBrush(Color.FromArgb((int)(255*alpha),43,80,136))) g.FillPolygon(mountain,[new PointF(-8,12),new PointF(11,-3),new PointF(30,12)]);
            g.Restore(clipped);
        }
        using(var line=new Pen(Color.FromArgb((int)(75*alpha),front?67:230,front?110:235,front?166:255),2){StartCap=LineCap.Round,EndCap=LineCap.Round})
        {g.DrawLine(line,-17,21,15,21);g.DrawLine(line,-17,28,4,28);}
        g.Restore(saved);
    }
    private static void Glow(Graphics g,RectangleF bounds,Color center)
    {
        using var ellipse=new GraphicsPath();ellipse.AddEllipse(bounds);
        using var gradient=new PathGradientBrush(ellipse){CenterColor=center,SurroundColors=[Color.FromArgb(0,center)]};g.FillEllipse(gradient,bounds);
    }
    private static void Text(Graphics g,string value,float size,FontStyle weight,RectangleF rect,Color color,float alpha,StringAlignment align=StringAlignment.Near)
    {
        using var font=new Font("Segoe UI",size,weight,GraphicsUnit.Point);
        using var ink=new SolidBrush(Color.FromArgb((int)(255*alpha),color));
        using var format=new StringFormat{Alignment=align,LineAlignment=StringAlignment.Center,Trimming=StringTrimming.EllipsisCharacter,FormatFlags=StringFormatFlags.NoWrap};
        g.DrawString(value,font,ink,rect,format);
    }
    private static GraphicsPath Round(RectangleF rect,float radius)
    {
        var path=new GraphicsPath();float d=radius*2;
        path.AddArc(rect.Left,rect.Top,d,d,180,90);path.AddArc(rect.Right-d,rect.Top,d,d,270,90);
        path.AddArc(rect.Right-d,rect.Bottom-d,d,d,0,90);path.AddArc(rect.Left,rect.Bottom-d,d,d,90,90);path.CloseFigure();return path;
    }
}
