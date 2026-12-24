using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace NuvioDrop.Desktop;

// A top-down premultiplied BGRA DIB, retained between animation frames.
internal sealed class EdgeLayeredSurface : IDisposable
{
    private nint dc,bitmap,old,bits;
    private byte[] pixels=[];
    private Size size;
    internal void Present(nint window,Point location,Bitmap frame)
    {
        if(size!=frame.Size || dc==0)
        {
            Dispose();size=frame.Size;
            dc=CreateCompatibleDC(0);
            if(dc==0) throw new Win32Exception(Marshal.GetLastWin32Error());
            var info=new BitmapInfo{Size=40,Width=size.Width,Height=-size.Height,Planes=1,BitCount=32,ImageSize=(uint)checked(size.Width*size.Height*4)};
            bitmap=CreateDIBSection(dc,ref info,0,out bits,0,0);
            if(bitmap==0) throw new Win32Exception(Marshal.GetLastWin32Error());
            old=SelectObject(dc,bitmap);pixels=new byte[checked(size.Width*size.Height*4)];
        }
        var locked=frame.LockBits(new Rectangle(Point.Empty,size),ImageLockMode.ReadOnly,PixelFormat.Format32bppPArgb);
        try
        {
            for(int y=0;y<size.Height;y++) Marshal.Copy(nint.Add(locked.Scan0,y*locked.Stride),pixels,y*size.Width*4,size.Width*4);
            Marshal.Copy(pixels,0,bits,pixels.Length);
        }
        finally {frame.UnlockBits(locked);}
        var position=new NativePoint{X=location.X,Y=location.Y};var origin=new NativePoint();
        var extent=new NativeSize{Width=size.Width,Height=size.Height};
        var blend=new Blend{ConstantAlpha=255,AlphaFormat=1};
        if(!UpdateLayeredWindow(window,0,ref position,ref extent,dc,ref origin,0,ref blend,2)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }
    public void Dispose()
    {
        if(dc!=0 && old!=0) SelectObject(dc,old);
        if(bitmap!=0) DeleteObject(bitmap);
        if(dc!=0) DeleteDC(dc);
        dc=bitmap=old=bits=0;pixels=[];size=Size.Empty;
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint {internal int X,Y;}
    [StructLayout(LayoutKind.Sequential)] private struct NativeSize {internal int Width,Height;}
    [StructLayout(LayoutKind.Sequential,Pack=1)] private struct Blend {internal byte Operation,Flags,ConstantAlpha,AlphaFormat;}
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo
    {internal uint Size;internal int Width,Height;internal ushort Planes,BitCount;internal uint Compression,ImageSize;internal int XPixels,YPixels;internal uint Colors,Important;}
    [DllImport("gdi32.dll",SetLastError=true)] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll",SetLastError=true)] private static extern nint CreateDIBSection(nint dc,ref BitmapInfo info,uint usage,out nint bits,nint section,uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc,nint value);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint value);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool UpdateLayeredWindow(nint window,nint screen,ref NativePoint destination,ref NativeSize size,nint source,ref NativePoint origin,uint key,ref Blend blend,uint flags);
}
