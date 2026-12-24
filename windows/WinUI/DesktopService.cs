using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using NuvioDrop.Windows;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;
using Radio = global::Windows.Devices.Radios.Radio;
using RadioState = global::Windows.Devices.Radios.RadioState;

namespace NuvioDrop.Desktop;

internal sealed class DesktopService
{
    private const string Config = @"Software\NuvioDrop";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly MainWindow shell;
    private readonly FolderSettings folders;
    private readonly PairStore pairs;
    internal readonly RecentStore History;
    private readonly Forms.NotifyIcon tray;
    private readonly SemaphoreSlim connection = new(1,1);
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer timer;
    private readonly OverlayClient overlay = new();
    private Bonjour? dns;
    private DiscoveryResponder? discovery;
    private Radio? radio;
    private bool locked, stopping;
    private int networkIndex, prefix;
    private TransferSession? incoming;
    private OutboundTransfer? outgoing;
    private EdgeDropMonitor? edge;
    private CancellationTokenSource? edgeStop;
    internal Receiver? Receiver { get; private set; }
    internal bool Enabled { get; private set; }
    internal bool Motion { get; private set; }
    internal bool Sound { get; private set; }
    internal bool EdgeSending { get; private set; }
    internal bool EdgeBusy=>edgeStop!=null;
    internal string Status { get; private set; } = "Starting…";
    internal string? FolderPath => folders.Read();
    internal bool Busy => Receiver?.Current is {Done:false} s && !s.Stop.IsCancellationRequested || Receiver?.Outgoing.Current is {Running:true};
    internal bool Startup
    {
        get { using var key = Registry.CurrentUser.OpenSubKey(RunKey); return key?.GetValue("NuvioDrop") != null; }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue("NuvioDrop","\"" + Environment.ProcessPath + "\"");
            else key.DeleteValue("NuvioDrop",false);
        }
    }
    internal DesktopService(MainWindow shell)
    {
        this.shell = shell;
        string state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NuvioDrop");
        folders = new FolderSettings(Path.Combine(state,"settings.json")); pairs = new PairStore(state);
        History=new RecentStore(Path.Combine(state,"recent.json"));
        using (var config = Registry.CurrentUser.OpenSubKey(Config))
        {
            Enabled = (config?.GetValue("ReceiveEnabled") as int? ?? 1) != 0;
            Motion = (config?.GetValue("Motion") as int? ?? 1) != 0;
            Sound = (config?.GetValue("Audio") as int? ?? 1) != 0;
            EdgeSending = (config?.GetValue("EdgeSend") as int? ?? 1) != 0;
            if (config?.GetValue("NearThreshold") is int threshold && threshold is -38 or -45 or -50 or -55) Proximity.Threshold = threshold;
        }
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть NuvioDrop",null,(_,_) => shell.ShowPage("recent"));
        menu.Items.Add("Отправить файлы на телефон…",null,(_,_) => shell.ShowPage("send"));
        var edgeItem=new Forms.ToolStripMenuItem("Отправка у левого края") {Checked=EdgeSending};
        edgeItem.Click+=(_,_)=>{SetPreference("EdgeSend",!EdgeSending);shell.UpdateService();};menu.Items.Add(edgeItem);
        var receive = menu.Items.Add("Включить приём",null,async (_,_) => await SetEnabled(!Enabled));
        menu.Items.Add("Запасной QR-код",null,async (_,_) => await ShowQR());
        var cancel = menu.Items.Add("Отменить передачу",null,(_,_) => {edgeStop?.Cancel(); Receiver?.Current?.Stop.Cancel(); Receiver?.Outgoing.Current?.Stop.Cancel(); });
        menu.Items.Add("Настройки",null,(_,_) => shell.ShowPage("settings"));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход",null,(_,_) => ((App)Microsoft.UI.Xaml.Application.Current).Quit());
        menu.Opening += (_,_) => { receive.Text=Enabled ? "Отключить приём" : "Включить приём"; cancel.Enabled=Busy || EdgeBusy;edgeItem.Checked=EdgeSending; };
        tray = new Forms.NotifyIcon { Text="NuvioDrop", Visible=true, ContextMenuStrip=menu, Icon=CreateIcon() };
        tray.DoubleClick += (_,_) => shell.ShowPage("recent");
        NetworkChange.NetworkAddressChanged += NetworkChanged;
        SystemEvents.SessionSwitch += SessionChanged;
        timer = shell.DispatcherQueue.CreateTimer(); timer.Interval=TimeSpan.FromMilliseconds(100);
        timer.Tick += (_,_) => Tick(); timer.Start();
    }
    internal async Task Start()
    {
        edge=new EdgeDropMonitor(
            paths=>shell.DispatcherQueue.TryEnqueue(()=>_ = SendDropped(paths)),
            error=>shell.DispatcherQueue.TryEnqueue(()=>EdgeMessage(error)));
        await Restart();
    }
    internal async Task SetEnabled(bool enabled)
    {
        Enabled=enabled;
        using(var config=Registry.CurrentUser.CreateSubKey(Config)) config.SetValue("ReceiveEnabled",enabled?1:0);
        await Restart();
    }
    internal void SetPreference(string key,bool value)
    {
        try
        {
            using var config=Registry.CurrentUser.CreateSubKey(Config); config.SetValue(key,value?1:0);
            if(key=="Motion") Motion=value;
            if(key=="Audio") Sound=value;
            if(key=="EdgeSend") {EdgeSending=value;if(!value) {if(edge!=null) edge.Enabled=false;edgeStop?.Cancel();}}
        }
        catch(Exception error) { shell.Message(error.Message); }
    }
    internal void SetFolder(string folder) { if(Busy) throw new IOException("Wait for the current transfer to finish."); folders.Save(folder); }
    private async Task Restart(bool preserveEdge=false)
    {
        await connection.WaitAsync();
        try
        {
            await Disconnect(preserveEdge);
            if(stopping || locked || !Enabled) { Status=locked ? "Computer locked" : "Receiving is off"; return; }
            if(FolderPath==null)
            {
                string path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Downloads","NuvioDrop");
                Directory.CreateDirectory(path); folders.Save(path);
            }
            if(!Directory.Exists(FolderPath)) throw new IOException("The receive folder is unavailable. Choose a folder in Settings.");
            var (ip,index,mask)=Bonjour.Lan();
            var candidate=new Receiver(ip,Approve,s=> {
                s.Saved=path=>History.Record(path,s.Manifest.Sender);
                shell.DispatcherQueue.TryEnqueue(()=>{
                if(locked || s.Stop.IsCancellationRequested) return;
                incoming=s; outgoing=null; shell.TransferStarted(); BeginOverlay(false);
                });
            },pairs);
            try
            {
                var adapter=await global::Windows.Devices.Bluetooth.BluetoothAdapter.GetDefaultAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                candidate.NearbyAvailable=adapter is {IsLowEnergySupported:true,IsCentralRoleSupported:true};
                if(candidate.NearbyAvailable && adapter!=null)
                {
                    try {
                        radio=await adapter.GetRadioAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                        if(radio!=null) { candidate.NearbyAvailable=radio.State==RadioState.On; radio.StateChanged+=RadioChanged; }
                    } catch(Exception) { /* The BLE watcher reports radio availability when a request arrives. */ }
                }
            }
            catch(Exception) { candidate.NearbyAvailable=false; }
            Proximity.Status=candidate.NearbyAvailable ? "Waiting for a nearby phone" : "BLE unavailable · use Wi-Fi and approve on this PC";
            candidate.Near=async (id,ct)=> {
                try { return await Task.Run(()=>Proximity.Wait(id,ct),ct).WaitAsync(TimeSpan.FromSeconds(21),ct); }
                catch(OperationCanceledException) { throw; }
                catch(Exception error) { Proximity.Status="Bluetooth · "+error.Message; return false; }
            };
            candidate.AutoFolder=()=>locked ? null : FolderPath;
            candidate.Compare=(code,token)=>OnUI(()=>PromptWindow.Ask(shell,"Pair with your phone","Confirm only if the same code appears on your iPhone or Android.",code,"Codes match",token));
            try { await candidate.StartAsync(); }
            catch { await candidate.DisposeAsync(); throw; }
            Receiver=candidate; networkIndex=index; prefix=mask;
            candidate.Outgoing.Started+=batch=>shell.DispatcherQueue.TryEnqueue(()=>{
                if(locked || Receiver!=candidate) return;
                outgoing=batch; incoming=null; shell.TransferStarted(); BeginOverlay(true);
            });
            Publish(ip,index);
            discovery=DiscoveryResponder.Start(ip,index,mask,Environment.MachineName,new Uri(candidate.Url).Port,candidate.Pin,()=>candidate.NearbyAvailable);
            Status="Ready to receive";
        }
        catch(Exception error) { Status="Receiver unavailable"; shell.Message(error.Message); tray.ShowBalloonTip(4500,"NuvioDrop",error.Message,Forms.ToolTipIcon.Info); }
        finally { connection.Release(); shell.UpdateService(); }
    }
    private void Publish(IPAddress address,int index)
    {
        dns?.Dispose();
        if(Receiver is { } receiver) dns=new Bonjour(address,index,new Uri(receiver.Url).Port,receiver.Pin,receiver.NearbyAvailable);
    }
    private void RadioChanged(Radio sender,object args) => shell.DispatcherQueue.TryEnqueue(()=>{
        if(sender!=radio || Receiver==null) return;
        Receiver.NearbyAvailable=sender.State==RadioState.On;
        Proximity.Status=Receiver.NearbyAvailable ? "Waiting for a nearby phone" : "Bluetooth is off · receive over Wi-Fi";
        Publish(IPAddress.Parse(new Uri(Receiver.Url).Host),networkIndex);
    });
    private async Task<string?> Approve(Offer offer,CancellationToken cancel)
    {
        string? path=FolderPath;
        if(locked || path==null || cancel.IsCancellationRequested) return null;
        bool approved=await OnUI(()=>PromptWindow.Ask(shell,$"Receive from {offer.Sender}?",$"{offer.Files.Length} files · {offer.Total/1048576d:F1} MB\n{path}",null,"Receive",cancel));
        return approved && !locked ? path : null;
    }
    private Task<bool> OnUI(Func<Task<bool>> show)
    {
        var result=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if(!shell.DispatcherQueue.TryEnqueue(async ()=>{ try { result.TrySetResult(!locked && await show()); } catch(Exception error) { result.TrySetException(error); } })) result.TrySetResult(false);
        return result.Task;
    }
    private void BeginOverlay(bool sending)
    {
        try { overlay.Begin(sending,Motion); if(Sound) System.Media.SystemSounds.Asterisk.Play(); }
        catch(Exception error) { shell.Message("The transfer is running. Animation could not start: "+error.Message); }
    }
    private void Tick()
    {
        if(edge!=null) {edge.Motion=Motion;edge.Enabled=EdgeSending && !locked && !stopping && !Busy && !EdgeBusy && !shell.SendingFiles;}
        if(incoming is { } s)
        {
            bool done=s.Done || s.Stop.IsCancellationRequested;
            overlay.Update(s.Fraction,s.Done ? $"Received {s.Next} files" : done ? $"Stopped · received {s.Next}" : $"From {s.Manifest.Sender} · {Math.Min(s.Next+1,s.Manifest.Files.Length)}/{s.Manifest.Files.Length} · {s.Speed:F1} MB/s",done);
            if(done) { incoming=null; tray.ShowBalloonTip(3000,"NuvioDrop",s.Done ? $"Получено файлов: {s.Next}" : $"Передача остановлена. Сохранено: {s.Next}",Forms.ToolTipIcon.Info); }
        }
        if(outgoing is { } batch)
        {
            bool done=!batch.Running;
            overlay.Update(batch.Fraction,batch.Done ? $"Sent {batch.Next} files" : done ? $"Stopped · sent {batch.Next}" : $"{batch.Name} · {Math.Min(batch.Next+1,batch.Files.Length)}/{batch.Files.Length} · {batch.Speed:F1} MB/s",done);
            if(done) { outgoing=null; tray.ShowBalloonTip(3000,"NuvioDrop",batch.Done ? $"Отправлено файлов: {batch.Next}" : $"Передача остановлена. Отправлено: {batch.Next}",Forms.ToolTipIcon.Info); }
        }
    }
    private async Task SendDropped(string[] paths)
    {
        if(locked || stopping || !EdgeSending) return;
        if(Busy || EdgeBusy || shell.SendingFiles) {EdgeMessage("Wait for the current transfer to finish, then drop the files again.");return;}
        var cancel=new CancellationTokenSource();edgeStop=cancel;
        try
        {
            paths=EdgeDropPolicy.Files(paths);
            if(Receiver==null)
            {
                Enabled=true;
                using(var config=Registry.CurrentUser.CreateSubKey(Config)) config.SetValue("ReceiveEnabled",1);
                await Restart(preserveEdge:true);
            }
            cancel.Token.ThrowIfCancellationRequested();
            if(Receiver==null) {EdgeMessage("The local network is unavailable. Connect this PC and your phone to the same network.");return;}
            await EdgeSendWindow.Send(Receiver,paths,EdgeMessage,cancel.Token);
        }
        catch(OperationCanceledException) { }
        catch(Exception error) {EdgeMessage(error.Message);}
        finally {if(edgeStop==cancel) edgeStop=null;cancel.Dispose();}
    }
    private void EdgeMessage(string text)
    {
        if(stopping || locked) return;
        shell.Message(text);tray.ShowBalloonTip(4500,"NuvioDrop",text,Forms.ToolTipIcon.Info);
    }
    internal void Preview() { if(Busy) return; shell.HideToTray(); try { overlay.Begin(false,Motion,true); } catch(Exception error) { shell.Message(error.Message); } }
    internal async Task ShowQR()
    {
        if(Receiver==null) await SetEnabled(true);
        if(Receiver is { } receiver) PromptWindow.ShowQR(receiver);
    }
    internal async Task Forget() { await connection.WaitAsync(); try { await Disconnect(); pairs.Forget(); } finally { connection.Release(); } await Restart(); }
    private void NetworkChanged(object? sender,EventArgs args) => shell.DispatcherQueue.TryEnqueue(async ()=>{
        if(stopping || !Enabled) return;
        try { var (address,index,mask)=Bonjour.Lan(); if(Receiver!=null && new Uri(Receiver.Url).Host==address.ToString() && networkIndex==index && prefix==mask) return; } catch(Exception) { }
        await Restart();
    });
    private void SessionChanged(object sender,SessionSwitchEventArgs args) => shell.DispatcherQueue.TryEnqueue(async ()=> {
        if(args.Reason==SessionSwitchReason.SessionLock) { locked=true; PromptWindow.CloseAll(); await Restart(); }
        else if(args.Reason==SessionSwitchReason.SessionUnlock) { locked=false; await Restart(); }
    });
    private async Task Disconnect(bool preserveEdge=false)
    {
        if(!preserveEdge) edgeStop?.Cancel();
        PromptWindow.CloseAll();
        if(radio!=null) radio.StateChanged-=RadioChanged;
        radio=null; discovery?.Dispose(); discovery=null; dns?.Dispose(); dns=null;
        var old=Receiver; Receiver=null;
        if(old!=null) await old.DisposeAsync();
        incoming=null; outgoing=null; overlay.Close();
    }
    internal async Task Stop()
    {
        stopping=true; timer.Stop(); NetworkChange.NetworkAddressChanged-=NetworkChanged; SystemEvents.SessionSwitch-=SessionChanged;
        edge?.Dispose();edge=null;
        PromptWindow.CloseAll(); await connection.WaitAsync();
        try { await Disconnect(); } finally { connection.Release(); }
        tray.Visible=false; tray.Icon?.Dispose(); tray.ContextMenuStrip?.Dispose(); tray.Dispose();
    }
    private static Drawing.Icon CreateIcon()
    {
        using var bitmap=new Drawing.Bitmap(32,32); using var g=Drawing.Graphics.FromImage(bitmap);
        g.SmoothingMode=Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var fill=new Drawing.Drawing2D.LinearGradientBrush(new Drawing.Rectangle(0,0,32,32),Drawing.Color.DeepSkyBlue,Drawing.Color.RoyalBlue,70f);
        g.FillEllipse(fill,0,0,32,32);
        using var pen=new Drawing.Pen(Drawing.Color.White,3.5f) { StartCap=Drawing.Drawing2D.LineCap.Round, EndCap=Drawing.Drawing2D.LineCap.Round, LineJoin=Drawing.Drawing2D.LineJoin.Round };
        g.DrawLines(pen,[new(9,23),new(9,9),new(23,23),new(23,9)]);
        nint icon=bitmap.GetHicon();
        try { using var borrowed=Drawing.Icon.FromHandle(icon); return (Drawing.Icon)borrowed.Clone(); }
        finally { DestroyIcon(icon); }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
}
