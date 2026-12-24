using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using static System.Math;

namespace NuvioDrop.Windows;

// Receives render state over stdin. This process neither starts the receiver
// nor accesses the trust store. EOF closes it when the WinUI app exits.
internal static class OverlayHost
{
    internal static async void Run(Application app)
    {
        OverlaySurface? window=null;
        try
        {
            string? line;
            while((line=await Task.Run(()=>Console.In.ReadLine()))!=null)
            {
                using var json=JsonDocument.Parse(line);
                var data=json.RootElement;
                if(data.GetProperty("type").GetString()=="start")
                {
                    window?.Close();
                    window=new OverlaySurface(data.GetProperty("outgoing").GetBoolean(),data.GetProperty("motion").GetBoolean(),data.GetProperty("demo").GetBoolean());
                    window.Closed+=(_,_)=>app.Shutdown();
                    window.Show();
                }
                else if(window!=null)
                {
                    window.Progress=data.GetProperty("fraction").GetDouble();
                    window.Message=data.GetProperty("text").GetString() ?? "NuvioDrop";
                    if(data.GetProperty("done").GetBoolean()) window.Finish();
                }
            }
        }
        catch(Exception error) when(error is IOException or JsonException or InvalidOperationException) { }
        window?.Close(); app.Shutdown();
    }
}

internal sealed class OverlaySurface : Window
{
    private readonly Stopwatch clock=new();
    private readonly bool motion,demo;
    private readonly Canvas canvas=new();
    private readonly Rectangle shade=new() {Fill=Brushes.Black};
    private readonly TransferScene scene=new() {Reduced=!SystemParameters.ClientAreaAnimation};
    private readonly Border panel;
    private readonly Border fill=new() {Background=new LinearGradientBrush(Colors.DeepSkyBlue,Colors.Aquamarine,0),CornerRadius=new CornerRadius(3),HorizontalAlignment=HorizontalAlignment.Left};
    private readonly TextBlock title=new() {Foreground=Brushes.White,Text="NuvioDrop"};
    private readonly TextBlock percent=new() {Foreground=Brushes.White,FontWeight=FontWeights.SemiBold};
    private double? ended;
    internal double Progress;
    internal string Message="NuvioDrop";
    internal void Finish() { ended ??= clock.Elapsed.TotalSeconds; }
    internal OverlaySurface(bool outgoing,bool motion,bool demo)
    {
        this.motion=motion;this.demo=demo;scene.Outgoing=outgoing;
        WindowStyle=WindowStyle.None; ResizeMode=ResizeMode.NoResize; AllowsTransparency=true;Background=Brushes.Transparent;
        Topmost=true;ShowInTaskbar=false;ShowActivated=false;Focusable=false;IsHitTestVisible=false;
        Left=0;Top=0;Width=SystemParameters.PrimaryScreenWidth;Height=SystemParameters.PrimaryScreenHeight;
        var row=new DockPanel();DockPanel.SetDock(percent,Dock.Right);row.Children.Add(percent);row.Children.Add(title);
        var body=new StackPanel();body.Children.Add(row);body.Children.Add(new Border {Background=new SolidColorBrush(Color.FromArgb(50,255,255,255)),Height=5,Child=fill,CornerRadius=new CornerRadius(3),Margin=new Thickness(0,12,0,0)});
        panel=new Border {Background=new SolidColorBrush(Color.FromArgb(242,26,28,36)),BorderBrush=new SolidColorBrush(Color.FromArgb(72,255,255,255)),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(18),Padding=new Thickness(19,15,19,15),Child=body};
        canvas.Children.Add(shade);canvas.Children.Add(scene);canvas.Children.Add(panel);Content=canvas;
        shade.Opacity=scene.Opacity=panel.Opacity=0;
        SourceInitialized+=(_,_)=> {nint hwnd=new WindowInteropHelper(this).Handle;SetWindowLong(hwnd,-20,GetWindowLong(hwnd,-20)|0x20|0x08000000|0x80);};
        Loaded+=(_,_)=>{clock.Start();CompositionTarget.Rendering+=Frame;};
        Closed+=(_,_)=>CompositionTarget.Rendering-=Frame;
    }
    private static double Ease(double v) {v=Clamp(v,0,1);return v*v*(3-2*v);}
    private void Frame(object? sender,EventArgs args)
    {
        double t=clock.Elapsed.TotalSeconds;
        if(demo) {Progress=Clamp((t-5.1)/5.5,0,1);Message=Progress>=1 ? "NuvioDrop · Preview complete" : "NuvioDrop · Preview";if(t>11.6) {Close();return;}}
        if(ended is double end && t>=Max(end+1.8,motion ? 7.3 : 1.8)) {Close();return;}
        shade.Width=scene.Width=ActualWidth;shade.Height=scene.Height=ActualHeight;
        shade.Opacity=motion ? .32*Ease(t/.42)*(1-Ease((t-5.7)/.95)) : 0;
        scene.Opacity=motion ? Ease(t/.42)*(1-Ease((t-4.25)/.55)) : 0;
        if(motion && t<TransferScene.Duration) {scene.Seconds=t;scene.InvalidateVisual();}
        var area=SystemParameters.WorkArea;
        double slide=!motion || scene.Reduced ? 1 : Ease((t-5.7)/.95);
        double width=Min(area.Width-32,400-86*slide);panel.Width=width;
        double fade=demo ? 11.05 : Max((ended ?? double.PositiveInfinity)+1.25,motion ? 6.75 : 0);
        panel.Opacity=Ease((t-(motion?4.8:0))/.3)*(1-Ease((t-fade)/.55));
        title.Text=Message;percent.Text=$"{(int)(100*Clamp(Progress,0,1))}%";fill.Width=Max(0,width-40)*Clamp(Progress,0,1);
        panel.Measure(new Size(width,double.PositiveInfinity));double height=panel.DesiredSize.Height;
        Canvas.SetLeft(panel,area.Left+(area.Width-width)/2*(1+slide)-18*slide);
        Canvas.SetTop(panel,area.Top+(area.Height-height)/2*(1+slide)-18*slide);
    }
    [DllImport("user32.dll",EntryPoint="GetWindowLongW")] private static extern int GetWindowLong(nint hwnd,int index);
    [DllImport("user32.dll",EntryPoint="SetWindowLongW")] private static extern int SetWindowLong(nint hwnd,int index,int value);
}
