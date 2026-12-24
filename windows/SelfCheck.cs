using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NuvioDrop.Windows;

internal static class SelfCheck
{
    public static int Run()
    {
        var dir = Directory.CreateTempSubdirectory("NuvioDrop-");
        try
        {
            var file = Path.Combine(dir.FullName, "config", "settings.json");
            var prefs = new FolderSettings(file);
            if (prefs.Read() != null) return 1;
            prefs.Save(dir.FullName);
            try { prefs.Save(Path.Combine(dir.FullName, "missing")); return 2; }
            catch (DirectoryNotFoundException) { }
            var restored = new FolderSettings(file);
            if (restored.Read() != dir.FullName) return 3;
            if (!PlatformCheck.HasDnsSd()) return 4;
            var window = new MainWindow(new FolderSettings(Path.Combine(dir.FullName, "empty.json")));
            if (window.Laptop.Source is not BitmapSource image || image.PixelWidth < 500) return 6;
            var view = (FrameworkElement)window.Content;
            var size = new Size(1100, 600);
            view.Measure(size);
            view.Arrange(new Rect(size));
            view.UpdateLayout();
            var bitmap = new RenderTargetBitmap(1100, 600, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(view);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new FileStream("NuvioDrop-check.png", FileMode.CreateNew);
            encoder.Save(stream);
            foreach (var bottom in new[] { 672, 640 })
            {
                var bounds = new Rect(0,0,1280,720);
                var work = new Rect(0,0,1280,bottom);
                var layer = new TransferLayer();
                layer.Measure(bounds.Size);
                layer.Arrange(bounds);
                foreach(var time in new[] { 2.2, 5.3, 6.2, 7.3, 11.6 })
                {
                    layer.Update(time, work);
                    layer.Measure(bounds.Size);
                    layer.Arrange(bounds);
                    layer.UpdateLayout();
                    var panel = (FrameworkElement)layer.Children[2];
                    if(time < 4.8 && panel.Opacity != 0) return 7;
                    if(time == 7.3 && (Math.Abs(System.Windows.Controls.Canvas.GetLeft(panel)+panel.ActualWidth-1262)>1
                        || Math.Abs(System.Windows.Controls.Canvas.GetTop(panel)+panel.ActualHeight-bottom+18)>1
                        || layer.Children[0].Opacity!=0 || panel.Opacity<.99)) return 8;
                    if(time == 11.6 && panel.Opacity>.001) return 9;
                }
            }
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(Pairing.Render(new string('X',210))));
            using var qr = new FileStream("Pairing-check.png",FileMode.CreateNew);
            png.Save(qr);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 5; }
        finally { dir.Delete(true); }
    }
}

