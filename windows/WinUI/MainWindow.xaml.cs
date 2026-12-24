using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Hosting;
using NuvioDrop.Windows;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace NuvioDrop.Desktop;

public sealed record ReceivedFile(string Path, string Name, string Detail, string Modified, string Glyph);

public sealed partial class MainWindow : Microsoft.UI.Xaml.Window
{
    private DesktopService? service;
    private readonly ObservableCollection<FileInfo> selected = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer timer;
    private ReadyPhone[] listed = [];
    private CancellationTokenSource? preparation;
    private OutboundTransfer? outgoing;
    private bool ready, loading;
    private int tick;
    private int navigationVersion;
    private int libraryVersion;
    private ReceivedFile[] displayed=[];
    private string page = "recent";
    internal new bool Visible { get; private set; }
    internal nint Handle => WindowNative.GetWindowHandle(this);
    internal bool SendingFiles=>preparation!=null || outgoing is {Running:true};

    public MainWindow()
    {
        InitializeComponent();
        ElementCompositionPreview.SetIsTranslationEnabled(PageBody,true);
        AppWindow.Resize(new global::Windows.Graphics.SizeInt32(1180, 700));
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        AppWindow.Move(new global::Windows.Graphics.PointInt32(area.X + (area.Width - 1180) / 2, area.Y + (area.Height - 700) / 2));
        if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(true, false);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.Closing += (_, e) => { e.Cancel = true; HideToTray(); };
        SelectedFiles.ItemsSource = selected;
        SelectedFiles.SelectionChanged+=(_,_)=>RemoveButton.IsEnabled=SelectedFiles.SelectedItem!=null;
        timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += async (_, _) => { RefreshTransfer(); if (Visible && ++tick % 4 == 0) await RefreshLibrary(); };
        timer.Start();
        ready = true;
        Navigation.SelectedIndex = 0;
    }

    internal void Attach(DesktopService connection)
    {
        service = connection;
        loading = true;
        ReceiveToggle.IsOn = service.Enabled;
        MotionToggle.IsOn = service.Motion;
        SoundToggle.IsOn = service.Sound;
        EdgeSendToggle.IsOn = service.EdgeSending;
        StartupToggle.IsOn = service.Startup;
        loading = false;
        UpdateService();
    }
    internal void UpdateService()
    {
        if (service == null) return;
        ReceiverState.Text = service.Status;
        StateDot.Fill = new SolidColorBrush(service.Receiver != null ? ColorHelper.FromArgb(255,73,202,131) : ColorHelper.FromArgb(255,146,146,146));
        FolderPath.Text = service.FolderPath ?? "Choose a folder for received files.";
        BluetoothState.Text = Proximity.Status;
        loading = true;
        ReceiveToggle.IsOn = service.Enabled;
        EdgeSendToggle.IsOn = service.EdgeSending;
        loading = false;
    }
    internal void ShowPage(string name)
    {
        var item = Navigation.Items.OfType<ListViewItem>().FirstOrDefault(i => i.Tag as string == name);
        if (item != null) Navigation.SelectedItem = item;
        Visible = true;
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Minimized) p.Restore();
        Activate();
        _ = RefreshLibrary();
    }
    internal void HideToTray() { Visible = false; AppWindow.Hide(); }
    internal void Message(string text)
    {
        Notice.Message = text; Notice.Severity = InfoBarSeverity.Informational; Notice.IsOpen = true;
    }
    private async void Navigate(object sender, SelectionChangedEventArgs args)
    {
        if (!ready || Navigation.SelectedItem is not ListViewItem item || item.Tag is not string target) return;
        int version=++navigationVersion;
        bool animate=Visible && PageBody.IsLoaded && new global::Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        var visual=ElementCompositionPreview.GetElementVisual(PageBody);
        if(animate)
        {
            var fade=visual.Compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1,0); fade.Duration=TimeSpan.FromMilliseconds(85);
            visual.StartAnimation("Opacity",fade);
            await Task.Delay(85);
            if(version!=navigationVersion) return;
        }
        page = target;
        PageTitle.Text = target switch { "shared" => "Shared from phones", "send" => "Send to phone", "images" => "Images", "downloads" => "Downloads", "settings" => "Settings", _ => "Recent files" };
        LibraryPage.Visibility = target is "send" or "settings" ? Visibility.Collapsed : Visibility.Visible;
        SendPage.Visibility = target == "send" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = target == "settings" ? Visibility.Visible : Visibility.Collapsed;
        Hero.Visibility = target is "recent" or "shared" ? Visibility.Visible : Visibility.Collapsed;
        FileHeading.Text = target == "images" ? "Received images" : target == "downloads" ? "Received downloads" : "Recently received";
        Notice.IsOpen = false;
        await RefreshLibrary();
        if(version!=navigationVersion) return;
        if(animate)
        {
            var easing=visual.Compositor.CreateCubicBezierEasingFunction(new Vector2(.18f,.72f),new Vector2(.2f,1));
            var fade=visual.Compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0,0);fade.InsertKeyFrame(1,1,easing);fade.Duration=TimeSpan.FromMilliseconds(240);
            var move=visual.Compositor.CreateVector3KeyFrameAnimation();
            move.InsertKeyFrame(0,new Vector3(0,10,0));move.InsertKeyFrame(1,Vector3.Zero,easing);move.Duration=TimeSpan.FromMilliseconds(320);
            visual.StartAnimation("Opacity",fade);visual.StartAnimation("Translation",move);
        }
        else {visual.StopAnimation("Opacity");visual.StopAnimation("Translation");visual.Opacity=1;visual.Properties.InsertVector3("Translation",Vector3.Zero);}
    }
    private void ArtworkResized(object sender,SizeChangedEventArgs args)
    {
        HeroArtwork.Clip=new RectangleGeometry {Rect=new global::Windows.Foundation.Rect(0,0,args.NewSize.Width,args.NewSize.Height)};
        HeroImage.Width=args.NewSize.Width;HeroImage.Height=args.NewSize.Width*4/3;
    }
    private async Task RefreshLibrary()
    {
        if (service == null || page is "send" or "settings") return;
        int version=++libraryVersion;
        bool images = page == "images";
        string requestedPage = page;
        try
        {
            var files = await Task.Run(() => {
                return service.History.Read().OrderByDescending(e=>e.Saved)
                    .Select(entry=>(entry,file:new FileInfo(entry.Path))).Where(e=>e.file.Exists && (!images || ImageFile(e.file.Extension)))
                    .Take(250).Select(e => new ReceivedFile(e.file.FullName,e.file.Name,
                        Size(e.file.Length)+" · From "+e.entry.Sender,e.entry.Saved.LocalDateTime.ToString("dd MMM, HH:mm"),ImageFile(e.file.Extension) ? "\uE91B" : "\uE8A5")).ToArray();
            });
            if (page != requestedPage || version!=libraryVersion) return;
            if(!files.SequenceEqual(displayed)) {RecentFiles.ItemsSource=files;displayed=files;}
            FileHeading.Visibility = files.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            EmptyHint.Text = files.Length == 0 ? "No recent files here.\nTo receive files, open NuvioDrop on your iPhone or Android, select files and tap Send to PC." : $"{files.Length} received files. Select a file to open it.";
            LibraryHint.Text = files.Length == 0 && Hero.Visibility != Visibility.Visible ? "No files here yet. Files received from your phone will appear here." : "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { LibraryHint.Text = error.Message; }
    }
    private static bool ImageFile(string ext) => new[] {".jpg",".jpeg",".png",".heic",".webp",".gif",".bmp",".tif",".tiff",".avif"}.Contains(ext.ToLowerInvariant());
    private static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):F2} GB" : bytes >= 1L << 20 ? $"{bytes / 1048576d:F1} MB" : bytes >= 1024 ? $"{bytes / 1024d:F1} KB" : $"{bytes} bytes";
    private void OpenRecent(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is not ReceivedFile file) return;
        try { Process.Start(new ProcessStartInfo(file.Path) { UseShellExecute = true }); }
        catch (Exception error) { Message(error.Message); }
    }
    private void MinimizeClick(object sender, RoutedEventArgs args) => HideToTray();
    private void CloseClick(object sender, RoutedEventArgs args) => HideToTray();
    private void MaximizeClick(object sender, RoutedEventArgs args)
    {
        if (AppWindow.Presenter is OverlappedPresenter p) { if (p.State == OverlappedPresenterState.Maximized) p.Restore(); else p.Maximize(); }
    }
    private void SendClick(object sender, RoutedEventArgs args) => ShowPage("send");
    private async void PickFiles(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new FileOpenPicker(); InitializeWithWindow.Initialize(picker, Handle); picker.FileTypeFilter.Add("*");
            AddFiles((await picker.PickMultipleFilesAsync()).Select(f => f.Path));
        }
        catch (Exception error) { Message(error.Message); }
    }
    private void AddFiles(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            if (selected.Count >= 500) { Message("Select up to 500 files."); break; }
            if (File.Exists(path) && selected.All(f => !string.Equals(f.FullName,path,StringComparison.OrdinalIgnoreCase))) selected.Add(new FileInfo(path));
        }
        SelectionTitle.Text = selected.Count == 1 ? "1 file selected" : $"{selected.Count} files selected";
        ContinueButton.IsEnabled = selected.Count > 0;
    }
    private void RemoveSelected(object sender, RoutedEventArgs args)
    {
        if (SelectedFiles.SelectedItem is FileInfo file) selected.Remove(file);
        AddFiles([]);
    }
    private void FilesDragOver(object sender, DragEventArgs args) { if (args.DataView.Contains(StandardDataFormats.StorageItems)) args.AcceptedOperation = DataPackageOperation.Copy; }
    private async void FilesDropped(object sender, DragEventArgs args)
    {
        if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = args.GetDeferral();
        try { AddFiles((await args.DataView.GetStorageItemsAsync()).OfType<StorageFile>().Select(f => f.Path)); }
        catch (Exception error) { Message(error.Message); }
        finally { deferral.Complete(); }
    }
    private async void ChoosePhone(object sender, RoutedEventArgs args)
    {
        if (service == null || selected.Count == 0) return;
        if (service.Receiver == null) await service.SetEnabled(true);
        if (service.Receiver == null) return;
        SelectPanel.Visibility = Visibility.Collapsed; PhonesPanel.Visibility = Visibility.Visible;
        listed = []; RefreshTransfer();
    }
    private void PhoneChanged(object sender, SelectionChangedEventArgs args) { SendButton.IsEnabled = Phones.SelectedItem is ReadyPhone; }
    private void BackToFiles(object sender, RoutedEventArgs args) => FilesPage();
    private void FilesPage()
    {
        SelectPanel.Visibility = Visibility.Visible; PhonesPanel.Visibility = WaitingPanel.Visibility = Visibility.Collapsed; AddFiles([]);
    }
    private void RefreshTransfer()
    {
        UpdateService();
        if (outgoing is { Running: false } finished)
        {
            foreach (var sent in finished.Files.Take(finished.Next))
            {
                var match = selected.FirstOrDefault(f => string.Equals(f.FullName,sent.Path,StringComparison.OrdinalIgnoreCase));
                if (match != null) selected.Remove(match);
            }
            outgoing = null; FilesPage();
            Message(finished.Done ? $"Sent {finished.Next} files." : $"Transfer stopped. Sent {finished.Next} files.");
        }
        if (PhonesPanel.Visibility != Visibility.Visible || service?.Receiver == null) return;
        var phones = service.Receiver.Outgoing.Phones();
        if (phones.Select(p => (p.Id,p.Name)).SequenceEqual(listed.Select(p => (p.Id,p.Name)))) return;
        string? previous = (Phones.SelectedItem as ReadyPhone)?.Id;
        listed = phones; Phones.ItemsSource = listed;
        Phones.SelectedItem = listed.FirstOrDefault(p => p.Id == previous);
        if (Phones.SelectedItem == null && listed.Length == 1) Phones.SelectedIndex = 0;
    }
    private async void SendFiles(object sender, RoutedEventArgs args)
    {
        if(service?.EdgeBusy==true) {Message("Finish or cancel the screen-edge transfer first.");return;}
        if (Phones.SelectedItem is not ReadyPhone phone || service?.Receiver is not Receiver receiver || preparation != null) return;
        var cancel = new CancellationTokenSource(); preparation = cancel;
        PhonesPanel.Visibility = Visibility.Collapsed; WaitingPanel.Visibility = Visibility.Visible;
        WaitingTitle.Text = "Preparing files…"; WaitingDetail.Text = phone.Name;
        try
        {
            var files = await Outbox.Prepare(selected.Select(f => f.FullName).ToArray(),cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            receiver.Outgoing.Offer(phone,files); outgoing = receiver.Outgoing.Current;
            WaitingTitle.Text = "Waiting for approval"; WaitingDetail.Text = $"Accept the transfer on {phone.Name}.";
        }
        catch (OperationCanceledException) { FilesPage(); }
        catch (Exception error) { Message(error.Message); FilesPage(); }
        finally { preparation = null; cancel.Dispose(); }
    }
    internal void TransferStarted() { HideToTray(); }
    private void CancelSending(object sender, RoutedEventArgs args) { preparation?.Cancel(); outgoing?.Stop.Cancel(); FilesPage(); }
    private async void ReceiveToggled(object sender, RoutedEventArgs args) { if (!loading && service != null) await service.SetEnabled(ReceiveToggle.IsOn); }
    private void MotionToggled(object sender, RoutedEventArgs args) { if (!loading && service != null) service.SetPreference("Motion",MotionToggle.IsOn); }
    private void SoundToggled(object sender, RoutedEventArgs args) { if (!loading && service != null) service.SetPreference("Audio",SoundToggle.IsOn); }
    private void EdgeSendToggled(object sender, RoutedEventArgs args) {if(!loading && service!=null) service.SetPreference("EdgeSend",EdgeSendToggle.IsOn);}
    private void StartupToggled(object sender, RoutedEventArgs args)
    {
        if (loading || service == null) return;
        try { service.Startup = StartupToggle.IsOn; } catch (Exception error) { Message(error.Message); }
    }
    private async void PickFolder(object sender, RoutedEventArgs args)
    {
        if (service == null) return;
        if (service.Busy) { Message("Wait for the current transfer to finish."); return; }
        try
        {
            var picker = new FolderPicker(); picker.FileTypeFilter.Add("*"); InitializeWithWindow.Initialize(picker,Handle);
            var folder = await picker.PickSingleFolderAsync();
            if (folder != null) { service.SetFolder(folder.Path); UpdateService(); }
        }
        catch (Exception error) { Message(error.Message); }
    }
    private void OpenFolder(object sender, RoutedEventArgs args)
    {
        try { if (Directory.Exists(service?.FolderPath)) Process.Start(new ProcessStartInfo(service!.FolderPath!) { UseShellExecute = true }); }
        catch (Exception error) { Message(error.Message); }
    }
    private async void ShowQR(object sender, RoutedEventArgs args) { if (service != null) await service.ShowQR(); }
    private async void ForgetPhones(object sender, RoutedEventArgs args)
    {
        if (service == null) return;
        var dialog = new ContentDialog { XamlRoot=Root.XamlRoot, RequestedTheme=ElementTheme.Dark, Title="Forget paired phones?", Content="The phones will need to pair again. Current transfers will stop.", PrimaryButtonText="Forget", CloseButtonText="Cancel", DefaultButton=ContentDialogButton.Close };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) await service.Forget();
    }
    private void PreviewAnimation(object sender, RoutedEventArgs args) { service?.Preview(); }
}
