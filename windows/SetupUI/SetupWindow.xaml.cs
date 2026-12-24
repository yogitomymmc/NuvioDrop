using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace NuvioDrop.Setup;

public partial class SetupWindow : Window
{
    private enum Page { Welcome, Options, Installing, Finished }
    private Page page;
    private string destination="";
    private bool initialized,busy,allowClose,cancelling;
    private CancellationTokenSource? installation;
    private string? smokeResult;
    private bool smokeCancel;
    private readonly List<int> observedProgress=[];

    public SetupWindow()
    {
        InitializeComponent();
        Width=Math.Min(1040,SystemParameters.WorkArea.Width-24);
        Height=Math.Min(650,SystemParameters.WorkArea.Height-24);
        destination=DefaultFolder();
        InstallFolder.Text=destination;
        initialized=true;
        if(Environment.GetCommandLineArgs().Contains("--capture"))
        {ShowActivated=false;ShowInTaskbar=false;WindowStartupLocation=WindowStartupLocation.Manual;Left=-10000;Top=-10000;}
        SourceInitialized+=(_,_)=>{
            int round=2;
            _=DwmSetWindowAttribute(new WindowInteropHelper(this).Handle,33,ref round,sizeof(int));
        };
        Closing+=ClosingWindow;
        Loaded+=LoadedWindow;
        if(InstallRunner.IsTest) {Title="NuvioDrop · тест установщика";BuildLabel.Text="ТЕСТ УСТАНОВЩИКА";}
    }

    private static string DefaultFolder()
    {
        if(!InstallRunner.IsTest)
        {
            using var key=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{E07D6470-F76E-41C6-A34B-8BA438C754F1}_is1");
            if(key?.GetValue("InstallLocation") is string previous && Path.IsPathFullyQualified(previous)) return previous.TrimEnd(Path.DirectorySeparatorChar);
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs",InstallRunner.IsTest?"NuvioDrop Installer Test":"NuvioDrop");
    }
    private async void LoadedWindow(object sender,RoutedEventArgs args)
    {
        string[] command=Environment.GetCommandLineArgs();
        int capture=Array.IndexOf(command,"--capture");
        if(capture>=0 && capture+1<command.Length)
        {
            await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
            var content=(FrameworkElement)Content;
            content.UpdateLayout();
            var bitmap=new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth),(int)Math.Ceiling(content.ActualHeight),96,96,PixelFormats.Pbgra32);
            bitmap.Render(content);
            var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));
            string path=Path.GetFullPath(command[capture+1]);Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using(var output=File.Create(path)) png.Save(output);
            allowClose=true;Close();return;
        }
        if(SystemParameters.ClientAreaAnimation)
        {
            Hero.BeginAnimation(OpacityProperty,new DoubleAnimation(0,1,TimeSpan.FromMilliseconds(650)));
            HeroShift.BeginAnimation(TranslateTransform.YProperty,new DoubleAnimation(14,0,TimeSpan.FromMilliseconds(800)){EasingFunction=new CubicEase{EasingMode=EasingMode.EaseOut}});
        }
        if(InstallRunner.IsTest && command.Contains("--smoke"))
        {
            Hide();
            string? read(string name) { int i=Array.IndexOf(command,name);return i>=0 && i+1<command.Length?command[i+1]:null; }
            destination=read("--dir") ?? throw new ArgumentException("A test install directory is required.");
            smokeResult=read("--result") ?? throw new ArgumentException("A test result file is required.");
            smokeCancel=command.Contains("--cancel");
            InstallFolder.Text=destination;
            LaunchApp.IsChecked=false;
            await StartInstall();
        }
    }
    private async Task ShowPage(Page next)
    {
        bool animate=SystemParameters.ClientAreaAnimation && IsLoaded;
        if(animate)
        {
            PageHost.BeginAnimation(OpacityProperty,new DoubleAnimation(0,TimeSpan.FromMilliseconds(90)));
            await Task.Delay(90);
        }
        page=next;
        WelcomePage.Visibility=next==Page.Welcome?Visibility.Visible:Visibility.Collapsed;
        OptionsPage.Visibility=next==Page.Options?Visibility.Visible:Visibility.Collapsed;
        ProgressPage.Visibility=next==Page.Installing?Visibility.Visible:Visibility.Collapsed;
        FinishedPage.Visibility=next==Page.Finished?Visibility.Visible:Visibility.Collapsed;
        BackButton.Visibility=next==Page.Options?Visibility.Visible:Visibility.Collapsed;
        PrimaryButton.Content=next switch {Page.Options=>"Установить",Page.Installing=>"Отменить",Page.Finished=>LaunchApp.IsChecked==true?"Запустить NuvioDrop":"Завершить",_=>"Начать установку"};
        StepLabel.Text=next switch {Page.Options=>"ПАРАМЕТРЫ УСТАНОВКИ",Page.Installing=>"УСТАНОВКА",Page.Finished=>"ГОТОВО",_=>"ДОБРО ПОЖАЛОВАТЬ"};
        var active=new SolidColorBrush(Color.FromRgb(82,175,255));
        var inactive=new SolidColorBrush(Color.FromRgb(52,57,67));
        StepOne.Background=active;StepTwo.Background=(int)next>=(int)Page.Options?active:inactive;StepThree.Background=(int)next>=(int)Page.Installing?active:inactive;
        if(animate)
        {
            PageHost.BeginAnimation(OpacityProperty,new DoubleAnimation(0,1,TimeSpan.FromMilliseconds(250)));
            PageShift.BeginAnimation(TranslateTransform.YProperty,new DoubleAnimation(10,0,TimeSpan.FromMilliseconds(300)){EasingFunction=new CubicEase{EasingMode=EasingMode.EaseOut}});
        }
        else PageHost.Opacity=1;
    }
    private async void PrimaryClick(object sender,RoutedEventArgs args)
    {
        if(busy) {CancelDialog.Visibility=Visibility.Visible;return;}
        switch(page)
        {
            case Page.Welcome: await ShowPage(Page.Options);break;
            case Page.Options: await StartInstall();break;
            case Page.Finished:
                if(LaunchApp.IsChecked==true)
                {
                    try {Process.Start(new ProcessStartInfo(Path.Combine(destination,"NuvioDrop.exe")){Arguments="--show",UseShellExecute=true});}
                    catch(Exception error) {ShowNotice("Приложение установлено. Не удалось открыть его: "+error.Message);return;}
                }
                allowClose=true;Close();break;
        }
    }
    private async void BackClick(object sender,RoutedEventArgs args) {Notice.Visibility=Visibility.Collapsed;await ShowPage(Page.Welcome);}
    private void PickFolder(object sender,RoutedEventArgs args)
    {
        var picker=new OpenFolderDialog {Title="Папка для установки NuvioDrop",InitialDirectory=Directory.Exists(destination)?destination:Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)};
        if(picker.ShowDialog(this)!=true) return;
        destination=Path.GetFileName(picker.FolderName.TrimEnd(Path.DirectorySeparatorChar)).Equals("NuvioDrop",StringComparison.OrdinalIgnoreCase)?picker.FolderName:Path.Combine(picker.FolderName,"NuvioDrop");
        InstallFolder.Text=destination;
    }
    private void ShowNotice(string text) {NoticeText.Text=text;Notice.Visibility=Visibility.Visible;}
    private static bool ApplicationRunning()
    {
        if(InstallRunner.IsTest) return false;
        if(!Mutex.TryOpenExisting(@"Local\NuvioDrop.Windows.Tray",out var existing)) return false;
        existing.Dispose();return true;
    }
    private async Task StartInstall()
    {
        if(busy) return;
        Notice.Visibility=Visibility.Collapsed;
        if(!Path.IsPathFullyQualified(destination)) {ShowNotice("Выбери папку для установки.");return;}
        if(ApplicationRunning()) {ShowNotice("NuvioDrop уже работает. Выбери «Выход» в его меню в трее, затем нажми «Установить» ещё раз.");return;}
        busy=true;cancelling=false;installation=new CancellationTokenSource();
        PrimaryButton.IsEnabled=true;
        Percent.Text="—";ProgressDetail.Text="Подготавливаем файлы…";ProgressPhase.Text="ПОДГОТОВКА";
        ProgressFill.BeginAnimation(WidthProperty,null);ProgressFill.Width=0;
        await ShowPage(Page.Installing);
        InstallResult? outcome=null;
        string? failure=null;
        try
        {
            var progress=new Progress<int>(value=>{
                if(observedProgress.Count==0 || observedProgress[^1]!=value) observedProgress.Add(value);
                if(!cancelling) {ProgressDetail.Text=value>=100?"Завершаем установку…":"Копируем файлы и создаём ярлыки…";ProgressPhase.Text=value>=100?"ЗАВЕРШЕНИЕ":"УСТАНОВКА";}
                Percent.Text=value.ToString()+"%";
                double width=Math.Max(0,ProgressTrack.ActualWidth*value/100);
                if(SystemParameters.ClientAreaAnimation) ProgressFill.BeginAnimation(WidthProperty,new DoubleAnimation(width,TimeSpan.FromMilliseconds(140)));
                else ProgressFill.Width=width;
                if(smokeCancel && value is >=2 and <100 && !cancelling) RequestCancellation();
            });
            outcome=await InstallRunner.Run(destination,DesktopIcon.IsChecked==true,progress,installation.Token);
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or System.Security.SecurityException or System.ComponentModel.Win32Exception)
        {failure=error.Message;}
        finally {installation.Dispose();installation=null;busy=false;cancelling=false;CancelDialog.Visibility=Visibility.Collapsed;PrimaryButton.IsEnabled=true;}
        if(outcome?.Success==true)
        {
            FinishedDetail.Text=outcome.Restart?"Установка завершена. Для применения изменений потребуется перезагрузка Windows.":"Открывай из меню «Пуск».\nПосле закрытия окна приложение останется в трее.";
            await ShowPage(Page.Finished);
        }
        else
        {
            await ShowPage(Page.Options);
            ShowNotice(outcome?.Cancelled==true?"Установка отменена. Можно начать заново.":failure ?? $"Не удалось завершить установку (код {outcome?.ExitCode}). Журнал находится в папке NuvioDrop\\Logs в LocalAppData.");
        }
        if(smokeResult!=null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(smokeResult))!);
            await File.WriteAllTextAsync(smokeResult,JsonSerializer.Serialize(new{success=outcome?.Success==true,cancelled=outcome?.Cancelled==true,exitCode=outcome?.ExitCode,error=failure,destination,progress=observedProgress}));
            Environment.ExitCode=outcome?.Success==true?0:outcome?.Cancelled==true?2:1;
            allowClose=true;Close();
        }
    }
    private void LaunchChanged(object sender,RoutedEventArgs args) {if(initialized && page==Page.Finished) PrimaryButton.Content=LaunchApp.IsChecked==true?"Запустить NuvioDrop":"Завершить";}
    private void HeroResized(object sender,SizeChangedEventArgs args)
    {
        Hero.Width=args.NewSize.Width;Hero.Height=args.NewSize.Width*4/3;
        Hero.Margin=new Thickness(-4,-args.NewSize.Width*.12,-4,0);
    }
    private void Minimize(object sender,RoutedEventArgs args) {WindowState=WindowState.Minimized;}
    private void CloseClick(object sender,RoutedEventArgs args) {Close();}
    private void ClosingWindow(object? sender,CancelEventArgs args)
    {
        if(allowClose || !busy) return;
        args.Cancel=true;CancelDialog.Visibility=Visibility.Visible;
    }
    private void ContinueClick(object sender,RoutedEventArgs args) {CancelDialog.Visibility=Visibility.Collapsed;}
    private void ConfirmCancel(object sender,RoutedEventArgs args) {CancelDialog.Visibility=Visibility.Collapsed;RequestCancellation();}
    private void RequestCancellation()
    {
        if(!busy || cancelling) return;
        cancelling=true;installation?.Cancel();PrimaryButton.IsEnabled=false;
        ProgressDetail.Text="Отменяем установку и возвращаем изменения…";
        ProgressPhase.Text="ОТМЕНА";
    }
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd,int attribute,ref int value,int size);
}
