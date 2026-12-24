using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Threading;
using System.Threading.Tasks;
using QRCoder;
using Microsoft.Win32;

namespace NuvioDrop.Windows;

internal static class Pairing
{
    static Window Dialog(string title,StackPanel body) => new Window {
        Title="NuvioDrop · "+title,Width=420,SizeToContent=SizeToContent.Height,
        WindowStartupLocation=WindowStartupLocation.CenterScreen,ResizeMode=ResizeMode.NoResize,
        ShowInTaskbar=false,Content=body,Topmost=true,Background=Brushes.White
    };
    static TextBlock Text(string text,int size=15)=>new() {
        Text=text,FontSize=size,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,14)
    };
    internal static BitmapImage Code(Receiver server)
    {
        var payload=JsonSerializer.Serialize(new { name=Environment.MachineName,url=server.Url,pin=server.Pin,key=server.Key,nearby=server.NearbyAvailable });
        return Render(payload);
    }
    internal static BitmapImage Render(string payload)
    {
        using var qr=QRCodeGenerator.GenerateQrCode(payload,QRCodeGenerator.ECCLevel.M);
        using var png=new PngByteQRCode(qr);
        using var stream=new MemoryStream(png.GetGraphic(8));
        var image=new BitmapImage();
        image.BeginInit();image.StreamSource=stream;image.CacheOption=BitmapCacheOption.OnLoad;image.EndInit();
        image.Freeze(); return image;
    }
    internal static Window QR(Receiver receiver)
    {
        var panel=new StackPanel { Margin=new Thickness(24) };
        panel.Children.Add(Text(Environment.MachineName,24));
        panel.Children.Add(Text("На Android или iPhone выберите Send to PC → Use backup QR. Показывайте этот код только своему устройству."));
        panel.Children.Add(new Image { Source=Code(receiver),Width=320,Height=320 });
        panel.Children.Add(Text("Код действует до остановки приёма или перезапуска. Для каждой передачи потребуется ваше согласие.",14));
        var win=Dialog("Подключение",panel);
        var close=new Button { Content="Готово",Height=36 };
        close.Click+=(_,_)=>win.Close();panel.Children.Add(close);
        return win;
    }
    internal static Task<bool> Compare(string code,CancellationToken token)
    {
        var result=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var body=new StackPanel { Margin=new Thickness(24) };
        body.Children.Add(Text("Сверьте код на Android или iPhone",23));
        body.Children.Add(Text(code,32));
        body.Children.Add(Text("Подтвердите, только если код полностью совпадает. Сопряжённый телефон сможет отправлять файлы поблизости по BLE без повторного запроса. Приём по Wi-Fi требует подтверждения."));
        var win=Dialog("Сопряжение",body);
        var yes=new Button { Content="Код совпадает",Height=40 };
        var no=new Button { Content="Отклонить",Height=36,Margin=new Thickness(0,10,0,0) };
        body.Children.Add(yes);body.Children.Add(no);
        yes.Click+=(_,_)=>{result.TrySetResult(true);win.Close();};
        no.Click+=(_,_)=>win.Close();
        var registration=token.Register(()=>win.Dispatcher.BeginInvoke(new Action(()=>{if(win.IsVisible)win.Close();})));
        win.Closed+=(_,_)=>{registration.Dispose();result.TrySetResult(false);};
        if(token.IsCancellationRequested){registration.Dispose();result.TrySetResult(false);}
        else win.Show();
        return result.Task;
    }
    internal static Task<string?> Ask(Offer offer,string folder,CancellationToken token)
    {
        var result=new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var body=new StackPanel { Margin=new Thickness(24) };
        body.Children.Add(Text($"Принять файлы с {offer.Sender}?",23));
        body.Children.Add(Text("Подключение по локальной сети"));
        body.Children.Add(Text($"Файлов: {offer.Files.Length}   ·   {offer.Total/1048576d:F2} МБ\n\n{folder}"));
        body.Children.Add(Text("Форматы: "+string.Join(", ",offer.Files.Select(f=>f.Ext.Length==0?"без расширения":"."+f.Ext).Distinct()),14));
        var win=Dialog("Запрос на передачу",body);
        var receive=new Button { Content="Принять",Height=40 };
        var reject=new Button { Content="Отклонить",Height=36,Margin=new Thickness(0,10,0,0),IsCancel=true };
        body.Children.Add(receive);body.Children.Add(reject);
        receive.Click+=(_,_)=>{result.TrySetResult(folder);win.Close();};
        reject.Click+=(_,_)=>win.Close();
        var registration=token.Register(()=>win.Dispatcher.BeginInvoke(new Action(()=>{if(win.IsVisible)win.Close();})));
        win.Closed+=(_,_)=>{registration.Dispose();result.TrySetResult(null);};
        if(token.IsCancellationRequested){registration.Dispose();result.TrySetResult(null);}
        else win.Show();
        return result.Task;
    }
}
