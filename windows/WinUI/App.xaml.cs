using System;
using System.IO;
using System.Threading;
using Microsoft.UI.Xaml;

namespace NuvioDrop.Desktop;

public partial class App : Application
{
    private Mutex? single;
    private DesktopService? service;
    private readonly CancellationTokenSource activationStop = new();
    private bool quitting;
    private Window? testHost;
    internal static MainWindow Shell = null!;
    public App()
    {
        UnhandledException += (_,e) => {
            Log(e.Exception);
            try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory,"NuvioDrop-error.log"),"\nXAML detail: "+e.Message); } catch(IOException) { }
        };
        AppDomain.CurrentDomain.UnhandledException += (_,e) => Log(e.ExceptionObject as Exception);
        DebugSettings.IsXamlResourceReferenceTracingEnabled=true;
        DebugSettings.XamlResourceReferenceFailed+=(_,e)=>{try {File.AppendAllText(Path.Combine(AppContext.BaseDirectory,"NuvioDrop-xaml.log"),e.Message+"\n");}catch(IOException) { }};
        InitializeComponent();
    }
    private static void Log(Exception? error)
    {
        try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"NuvioDrop-error.log"),error?.ToString() ?? "Unexpected error"); } catch(IOException) { }
    }
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        string[] command = Environment.GetCommandLineArgs();
        int edgeArt=Array.IndexOf(command,"--edge-art");
        if(edgeArt>=0 && edgeArt+1<command.Length)
        {
            string directory=Path.GetFullPath(command[edgeArt+1]);Directory.CreateDirectory(directory);
            using(var normal=EdgeDropVisual.Render(new System.Drawing.Size(322,470),1,235,1,0,3)) normal.Save(Path.Combine(directory,"NuvioDrop-Edge-Ready.png"),System.Drawing.Imaging.ImageFormat.Png);
            using(var active=EdgeDropVisual.Render(new System.Drawing.Size(322,470),1,235,1,1,3)) active.Save(Path.Combine(directory,"NuvioDrop-Edge-Hover.png"),System.Drawing.Imaging.ImageFormat.Png);
            Exit();return;
        }
        if(Array.IndexOf(command,"--edge-test")>=0)
        {
            testHost=new Window{Title="NuvioDrop test host"};_=testHost.AppWindow;
            Environment.ExitCode=await EdgeDropChecks.Run();Exit();return;
        }
        if (Array.IndexOf(command,"--activation-test") >= 0)
        {
            int result=await WindowActivation.Check() ? 0 : 1;
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"activation-test-result.txt"),result.ToString());
            Environment.ExitCode=result;
            Exit(); return;
        }
        if (Array.IndexOf(command, "--transfer-test") >= 0)
        {
            int result = await NuvioDrop.Windows.ReceiverTest.Run();
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "transfer-test-result.txt"), result.ToString());
            Environment.ExitCode = result;
            Exit();
            return;
        }
        single = new Mutex(false, @"Local\NuvioDrop.Windows.Tray", out bool first);
        if (!first)
        {
            if (Array.IndexOf(command,"--show") >= 0 && !await WindowActivation.ShowExisting())
                System.Windows.Forms.MessageBox.Show("NuvioDrop уже работает. Откройте окно двойным щелчком по значку в трее. Если запущена предыдущая версия, закройте её перед обновлением.", "NuvioDrop");
            Exit(); return;
        }
        Shell = new MainWindow();
        service = new DesktopService(Shell);
        Shell.Attach(service);
        _ = WindowActivation.Listen(Shell,activationStop.Token);
        if (Array.IndexOf(command, "--show") >= 0 || Array.IndexOf(command,"--ui-smoke") >= 0) Shell.ShowPage("recent");
        await service.Start();
        if (Array.IndexOf(command,"--ui-smoke") >= 0)
        {
            var timer = Shell.DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(8);
            timer.Tick += async (_, _) => { timer.Stop(); await service.Stop(); single?.Dispose(); Exit(); };
            timer.Start();
        }
    }
    internal async void Quit()
    {
        if(quitting) return;
        quitting = true;
        activationStop.Cancel();
        if (service != null) await service.Stop();
        single?.Dispose();
        Exit();
    }
}
