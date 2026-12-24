using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using static System.Math;

namespace NuvioDrop.Windows;

internal sealed class TransferDemo : Window
{
    readonly Stopwatch clock = new();
    readonly TransferLayer layer = new();
    [DllImport("user32.dll", EntryPoint="GetWindowLongW")]
    static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint="SetWindowLongW", SetLastError=true)]
    static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    readonly TransferSession? session;
    readonly OutboundTransfer? outgoing;
    double? ended;
    internal bool Live => session!=null || outgoing!=null;
    internal TransferDemo(TransferSession? transfer=null,bool motion=true,OutboundTransfer? outgoing=null)
    {
        session=transfer;
        this.outgoing=outgoing;
        layer.Motion=motion;
        WindowStyle=WindowStyle.None;
        ResizeMode=ResizeMode.NoResize;
        AllowsTransparency=true;
        Background=Brushes.Transparent;
        ShowActivated=false;
        Focusable=false;
        Topmost=true;
        ShowInTaskbar=false;
        IsHitTestVisible=false;
        Left=0; Top=0;
        Width=SystemParameters.PrimaryScreenWidth;
        Height=SystemParameters.PrimaryScreenHeight;
        Content=layer;
        SourceInitialized+=(_,_)=>{
            var hwnd=new WindowInteropHelper(this).Handle;
            const int exStyle=-20, transparent=0x20, noActivate=0x08000000, toolWindow=0x80;
            SetWindowLong(hwnd,exStyle,GetWindowLong(hwnd,exStyle)|transparent|noActivate|toolWindow);
        };
        Loaded+=(_,_)=>{
            clock.Start();
            CompositionTarget.Rendering+=Frame;
        };
        Closed+=(_,_)=> CompositionTarget.Rendering-=Frame;
    }
    void Frame(object? sender,EventArgs e)
    {
        double t=clock.Elapsed.TotalSeconds;
        if(!Live && t>=TransferLayer.End) { Close(); return; }
        if((session!=null && (session.Done || session.Stop.IsCancellationRequested)) || outgoing is {Running:false}){
            ended ??= t;
            if(t>=Max(ended.Value+1.8,outgoing==null ? 0 : 7.3)){Close();return;}
        }
        layer.Update(t,SystemParameters.WorkArea,session,ended,outgoing);
    }
}

internal sealed class TransferLayer : Canvas
{
    internal bool Motion=true;
    public const double End=11.6;
    readonly TransferScene scene = new() { Reduced = !SystemParameters.ClientAreaAnimation };
    readonly Rectangle shade = new() { Fill=Brushes.Black };
    readonly Border panel;
    readonly TextBlock percent = new() { Foreground=Brushes.White, FontWeight=FontWeights.SemiBold };
    readonly TextBlock title = new() { Foreground=Brushes.White, Text="NuvioDrop   ·   Демо приёма" };
    readonly Border fill = new() { HorizontalAlignment=HorizontalAlignment.Left,
        Background=new LinearGradientBrush(Colors.DeepSkyBlue,Colors.Aquamarine,0), CornerRadius=new CornerRadius(3) };
    public TransferLayer()
    {
        var row=new DockPanel();
        DockPanel.SetDock(percent,Dock.Right);
        row.Children.Add(percent); row.Children.Add(title);
        var body=new StackPanel();
        body.Children.Add(row);
        body.Children.Add(new Border { Background=new SolidColorBrush(Color.FromArgb(50,255,255,255)),
            Height=5, Child=fill, CornerRadius=new CornerRadius(3), Margin=new Thickness(0,12,0,0) });
        panel=new Border { Background=new SolidColorBrush(Color.FromArgb(242,26,28,36)),
            BorderBrush=new SolidColorBrush(Color.FromArgb(72,255,255,255)), BorderThickness=new Thickness(1),
            CornerRadius=new CornerRadius(18), Padding=new Thickness(19,15,19,15), Child=body };
        Children.Add(shade); Children.Add(scene); Children.Add(panel);
        shade.Opacity=scene.Opacity=panel.Opacity=0;
    }
    static double Ease(double v) { v=Clamp(v,0,1); return v*v*(3-2*v); }
    internal void Update(double t,Rect area,TransferSession? session=null,double? ended=null,OutboundTransfer? outgoing=null)
    {
        shade.Width=scene.Width=ActualWidth;
        shade.Height=scene.Height=ActualHeight;
        shade.Opacity=Motion ? .32*Ease(t/.42)*(1-Ease((t-5.7)/.95)) : 0;
        scene.Opacity=Motion ? Ease(t/.42)*(1-Ease((t-4.25)/.55)) : 0;
        if(Motion && t<TransferScene.Duration) { scene.Outgoing=outgoing!=null; scene.Seconds=t; scene.InvalidateVisual(); }
        var progress=session?.Fraction ?? outgoing?.Fraction ?? Clamp((t-5.1)/5.5,0,1);
        var slide=!Motion || scene.Reduced ? 1 : Ease((t-5.7)/.95);
        var width=Min(area.Width-32,400-86*slide);
        panel.Width=width;
        var fade=session==null && outgoing==null ? 11.05 :
            Max((ended ?? double.PositiveInfinity)+1.25,outgoing==null ? 0 : 6.75);
        panel.Opacity=Ease((t-4.8)/.3)*(1-Ease((t-fade)/.55));
        percent.Text=$"{(int)(100*progress)}%";
        title.Text=progress>=1 ? "NuvioDrop   ·   Демо завершено" : "NuvioDrop   ·   Демо приёма";
        if(session!=null) title.Text=session.Done ? $"Сохранено с {session.Manifest.Sender}: {session.Next}" :
            session.Stop.IsCancellationRequested ? $"Остановлено · сохранено {session.Next}" :
            $"С {session.Manifest.Sender}  {session.Next+1}/{session.Manifest.Files.Length} · {session.Speed:F1} МБ/с";
        if(outgoing!=null) title.Text=outgoing.Done ? $"Отправлено: {outgoing.Next}" :
            !outgoing.Running ? $"Остановлено · отправлено {outgoing.Next}" :
            $"{outgoing.Name}  {outgoing.Next+1}/{outgoing.Files.Length} · {outgoing.Speed:F1} МБ/с";
        fill.Width=Max(0,width-40)*progress;
        panel.Measure(new Size(width,double.PositiveInfinity));
        var height=panel.DesiredSize.Height;
        SetLeft(panel,area.Left+(area.Width-width)/2*(1+slide)-18*slide);
        SetTop(panel,area.Top+(area.Height-height)/2*(1+slide)-18*slide);
    }
}
