using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using NuvioDrop.Windows;
using QRCoder;

namespace NuvioDrop.Desktop;

internal static class PromptWindow
{
    private static readonly List<Window> windows=new();
    private static (Window,StackPanel) Create(string title)
    {
        var window=new Window {Title="NuvioDrop"};
        var body=new StackPanel {Spacing=18,Margin=new Thickness(28),RequestedTheme=ElementTheme.Dark};
        body.Children.Add(new TextBlock {Text=title,FontSize=25,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
        window.Content=new Border {Background=new SolidColorBrush(ColorHelper.FromArgb(255,29,29,29)),Child=body,RequestedTheme=ElementTheme.Dark};
        window.AppWindow.Resize(new global::Windows.Graphics.SizeInt32(490,400));
        var area=Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(window.AppWindow.Id,Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
        window.AppWindow.Move(new global::Windows.Graphics.PointInt32(area.X+(area.Width-490)/2,area.Y+(area.Height-400)/2));
        windows.Add(window); window.Closed+=(_,_)=>windows.Remove(window);
        return (window,body);
    }
    internal static Task<bool> Ask(MainWindow shell,string title,string detail,string? code,string accept,CancellationToken token)
    {
        if(token.IsCancellationRequested) return Task.FromResult(false);
        var result=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (window,body)=Create(title);
        body.Children.Add(new TextBlock {Text=detail,TextWrapping=TextWrapping.Wrap,Foreground=new SolidColorBrush(ColorHelper.FromArgb(255,190,190,190))});
        if(code!=null) body.Children.Add(new TextBlock {Text=code,FontFamily=new FontFamily("Consolas"),FontSize=34});
        var buttons=new StackPanel {Orientation=Orientation.Horizontal,Spacing=12};
        var yes=new Button {Content=accept,Style=(Style)Application.Current.Resources["NuvioPrimary"]};
        var no=new Button {Content="Decline",Style=(Style)Application.Current.Resources["NuvioButton"]};
        buttons.Children.Add(yes); buttons.Children.Add(no); body.Children.Add(buttons);
        yes.Click+=(_,_)=>{result.TrySetResult(true);window.Close();}; no.Click+=(_,_)=>window.Close();
        var registration=token.Register(()=>shell.DispatcherQueue.TryEnqueue(()=>window.Close()));
        window.Closed+=(_,_)=>{registration.Dispose();result.TrySetResult(false);};
        if(token.IsCancellationRequested) window.Close(); else window.Activate();
        return result.Task;
    }
    internal static async void ShowQR(Receiver receiver)
    {
        var (window,body)=Create("Backup QR code");
        window.AppWindow.Resize(new global::Windows.Graphics.SizeInt32(490,580));
        body.Children.Add(new TextBlock {Text="On your iPhone or Android, choose Send to PC → Use backup QR. Share this code only with your own phone.",TextWrapping=TextWrapping.Wrap});
        using var stream=new global::Windows.Storage.Streams.InMemoryRandomAccessStream();
        using(var writer=new global::Windows.Storage.Streams.DataWriter(stream)) { writer.WriteBytes(Pairing.Png(receiver)); await writer.StoreAsync(); writer.DetachStream(); }
        stream.Seek(0);
        var bitmap=new BitmapImage(); await bitmap.SetSourceAsync(stream);
        body.Children.Add(new Image {Source=bitmap,Width=320,Height=320});
        var close=new Button {Content="Done",Style=(Style)Application.Current.Resources["NuvioButton"]}; close.Click+=(_,_)=>window.Close(); body.Children.Add(close);
        window.Activate();
    }
    internal static void CloseAll() { foreach(var window in windows.ToArray()) window.Close(); }
}
