using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Win32;
using System.Threading;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using Radio = global::Windows.Devices.Radios.Radio;
using RadioState = global::Windows.Devices.Radios.RadioState;

namespace NuvioDrop.Windows;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--overlay-host"])
        {
            ShutdownMode=ShutdownMode.OnExplicitShutdown;
            OverlayHost.Run(this);
            return;
        }
        if (e.Args is ["--transfer-test"])
        {
            Shutdown(System.Threading.Tasks.Task.Run(ReceiverTest.Run).GetAwaiter().GetResult());
            return;
        }
        if (e.Args is ["--ble-test"])
        {
            Dispatcher.BeginInvoke(new Action(async ()=>{
                try {
                    using var limit=new CancellationTokenSource(2500);
                    var ok=await Proximity.Wait(Guid.NewGuid(),limit.Token);
                    Console.WriteLine(Proximity.Status);
                    Shutdown(!ok && limit.IsCancellationRequested ? 0 : 11);
                }catch(Exception ex){Console.WriteLine(ex.Message);Shutdown(12);}
            }));
            return;
        }
        if (e.Args is ["--adapter-check"])
        {
            Dispatcher.BeginInvoke(new Action(async ()=>{
                try {
                    var bt=await global::Windows.Devices.Bluetooth.BluetoothAdapter.GetDefaultAsync();
                    var radio=bt==null ? null : await bt.GetRadioAsync();
                    Console.WriteLine(bt==null ? "No default adapter" :
                        $"BLE central: {bt.IsCentralRoleSupported}, BLE: {bt.IsLowEnergySupported}, radio: {radio?.State}");
                    Shutdown(bt?.IsLowEnergySupported==true ? 0 : 1);
                }catch(Exception ex){Console.WriteLine(ex.Message);Shutdown(2);}
            }));
            return;
        }
        if (e.Args is ["--self-test"])
        {
            Shutdown(SelfCheck.Run());
            return;
        }
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        single = new Mutex(false, @"Local\NuvioDrop.Windows.Tray", out var first);
        if (!first) { Shutdown(); return; }
        var menu = new Forms.ContextMenuStrip();
        var enable=menu.Items.Add("Включить приём",null,async (_,_)=> await Connect(false));
        var send=menu.Items.Add("Отправить файлы на телефон…",null,async (_,_)=> await OpenSending());
        menu.Items.Add("Запасной QR-код",null,async (_,_)=> await Connect(true));
        menu.Items.Add("Забыть сопряжённые телефоны",null,async (_,_)=>{
            if(MessageBox.Show("Остановить приём и удалить все сопряжения?","NuvioDrop",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
            await Disable();
            pairs.Forget();
        });
        var cancel=menu.Items.Add("Отменить передачу",null,(_,_)=>{
            if(receiver?.Outgoing.Current is { Running:true } outgoing) outgoing.Stop.Cancel();
            else receiver?.Current?.Stop.Cancel();
        });
        var disable=menu.Items.Add("Отключить приём",null,async (_,_)=>await Disable());
        menu.Items.Add("Настройки", null, (_, _) => Settings());
        var prefs=new Forms.ToolStripMenuItem("Параметры");
        menu.Items.Add(prefs);
        Option(prefs,"Звук", "Audio", true, enabled=>sound=enabled);
        Option(prefs,"Анимация при получении", "Motion", true, enabled=>motion=enabled);
        var ble=new Forms.ToolStripMenuItem("Чувствительность BLE");
        prefs.DropDownItems.Add(ble);
        const string keyPath=@"Software\NuvioDrop";
        using(var config=Registry.CurrentUser.OpenSubKey(keyPath)){
            if(config?.GetValue("NearThreshold") is int saved && saved is -38 or -45 or -50 or -55)
                Proximity.Threshold=saved;
        }
        foreach(var (value,label) in new[]{(-38,"Вплотную"),(-45,"Рядом"),(-50,"Повышенная"),(-55,"Максимальная")}){
            var choice=new Forms.ToolStripMenuItem($"{label} ({value} дБм)");
            choice.Click+=(_,_)=>{
                try{
                    using var config=Registry.CurrentUser.CreateSubKey(keyPath);
                    config.SetValue("NearThreshold",value);
                    Proximity.Threshold=value;
                }catch(Exception ex){MessageBox.Show(ex.Message,"NuvioDrop");}
            };
            ble.DropDownOpening+=(_,_)=>choice.Checked=Proximity.Threshold==value;
            ble.DropDownItems.Add(choice);
        }
        var state=menu.Items.Add("BLE");
        state.Enabled=false;
        menu.Items.Add("Настройки Bluetooth в Windows",null,(_,_)=>{
            try{
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:bluetooth"){UseShellExecute=true});
            }catch(Exception ex){MessageBox.Show(ex.Message,"NuvioDrop");}
        });
        const string startupPath=@"Software\Microsoft\Windows\CurrentVersion\Run";
        var auto=new Forms.ToolStripMenuItem("Запуск при входе в Windows");
        auto.Checked=Registry.CurrentUser.OpenSubKey(startupPath)?.GetValue("NuvioDrop")!=null;
        auto.Click+=(_,_)=>{
            try {
                using var key=Registry.CurrentUser.CreateSubKey(startupPath);
                if(auto.Checked) key.DeleteValue("NuvioDrop",false);
                else key.SetValue("NuvioDrop","\""+Path.Combine(AppContext.BaseDirectory,"NuvioDrop.Windows.exe")+"\"");
                auto.Checked=!auto.Checked;
            }catch(Exception ex){ MessageBox.Show(ex.Message,"NuvioDrop"); }
        };
        prefs.DropDownItems.Add(auto);
        menu.Items.Add("Демо передачи", null, (_, _) => StartDemo());
        var stop = menu.Items.Add("Остановить демо", null, (_, _) => overlay?.Close());
        menu.Opening += (_, _) => {
            state.Text=receiver==null ? "Приём выключен" : "BLE · "+Proximity.Status;
            enable.Enabled = receiver==null;
            stop.Enabled = overlay != null && !overlay.Live;
            disable.Enabled = receiver != null;
            send.Enabled = receiver?.Outgoing.Current is not { Accepted:true, Running:true };
            cancel.Enabled = receiver?.Outgoing.Current is { Running:true } ||
                receiver?.Current is { Done:false } current && !current.Stop.IsCancellationRequested;
        };
        SystemEvents.SessionSwitch += SessionChanged;
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged+=AddressChanged;
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => Shutdown());
        tray = new Forms.NotifyIcon {
            Text = "NuvioDrop", ContextMenuStrip = menu, Icon = TrayIcon(), Visible = true
        };
        tray.DoubleClick += (_, _) => Settings();
        if (e.Args is ["--tray-test"])
        {
            Dispatcher.BeginInvoke(new Action(() => {
                var ok = tray.Visible && Windows.Count == 0;
                Shutdown(ok ? 0 : 10);
            }));
        }
    }

    private readonly PairStore pairs=new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NuvioDrop"));
    private Receiver? receiver;
    private SendWindow? sending;
    private Bonjour? dns;
    private DiscoveryResponder? discovery;
    private Radio? bluetoothRadio;
    private int receiverInterface, receiverPrefixLength;
    private Window? qr;
    private bool connecting, locked;
    private readonly FolderSettings folders = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NuvioDrop","settings.json"));

    private void AddressChanged(object? sender,EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(async ()=>{
            if(receiver==null)return;
            try {
                var (address,index,prefix)=Bonjour.Lan();
                if(address.ToString()==new Uri(receiver.Url).Host && index==receiverInterface && prefix==receiverPrefixLength)return;
            }
            catch(Exception) { }
            await Disable();
            tray?.ShowBalloonTip(3500,"NuvioDrop","Адрес ПК изменился. Для нового подключения включите приём в трее.",Forms.ToolTipIcon.Info);
        }));
    }

    private void SessionChanged(object sender, SessionSwitchEventArgs args)
    {
        Dispatcher.BeginInvoke(new Action(async () => {
            if(args.Reason==SessionSwitchReason.SessionLock){ locked=true; await Disable(); }
            if(args.Reason==SessionSwitchReason.SessionUnlock) locked=false;
        }));
    }
    private async Task Disable()
    {
        sending?.Close();
        qr?.Close();
        if(bluetoothRadio!=null)bluetoothRadio.StateChanged-=BluetoothStateChanged;
        bluetoothRadio=null;
        discovery?.Dispose();discovery=null;
        dns?.Dispose();dns=null;
        var old=receiver;receiver=null;
        if(old!=null) await old.DisposeAsync();
    }

    private async Task OpenSending()
    {
        if (receiver == null) await Connect(false);
        if (receiver == null || locked) return;
        if (sending == null)
        {
            sending = new SendWindow(receiver.Outgoing);
            sending.Closed += (_, _) => sending = null;
        }
        sending.Show();
        sending.Activate();
    }

    private void BluetoothStateChanged(Radio sender,object args)
    {
        Dispatcher.BeginInvoke(new Action(()=>{
            if(sender!=bluetoothRadio || receiver==null)return;
            bool enabled=sender.State==RadioState.On;
            if(receiver.NearbyAvailable==enabled)return;
            receiver.NearbyAvailable=enabled;
            Proximity.Status=enabled ? "Ожидание запроса с телефона" : "Bluetooth выключен · приём по Wi-Fi";
            var endpoint=new Uri(receiver.Url);
            dns?.Dispose();
            dns=new Bonjour(IPAddress.Parse(endpoint.Host),receiverInterface,endpoint.Port,receiver.Pin,enabled);
        }));
    }

    private async Task Connect(bool showQR)
    {
        if(connecting || locked)return;
        if(qr!=null){qr.Activate();return;}
        connecting=true;
        try {
            if(!Directory.Exists(folders.Read())){
                var dialog=new OpenFolderDialog { Title="Куда сохранять файлы?" };
                if(dialog.ShowDialog()!=true)return;
                folders.Save(dialog.FolderName);
                settings?.Close();
            }
            if(receiver==null){
                var (ip,index,prefix)=Bonjour.Lan();
                var candidate=new Receiver(ip,Approve,s=>Dispatcher.BeginInvoke(new Action(()=>{
                    if(locked || s.Stop.IsCancellationRequested)return;
                    overlay?.Close();qr?.Close();settings?.Hide();
                    overlay=new TransferDemo(s,motion);
                    overlay.Closed+=(_,_)=>overlay=null;
                    overlay.Show();
                    if(sound) System.Media.SystemSounds.Asterisk.Play();
                })),pairs);
                Proximity.Status="Ожидание запроса с телефона";
                Radio? radio=null;
                try {
                    var adapter=await global::Windows.Devices.Bluetooth.BluetoothAdapter.GetDefaultAsync()
                        .AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                    candidate.NearbyAvailable=adapter is {IsLowEnergySupported:true, IsCentralRoleSupported:true};
                    if(candidate.NearbyAvailable && adapter!=null) {
                        try {
                            radio=await adapter.GetRadioAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                            if(radio!=null)candidate.NearbyAvailable=radio.State==RadioState.On;
                        } catch(Exception) { /* The BLE watcher can still report radio errors at runtime. */ }
                    }
                } catch(Exception) { candidate.NearbyAvailable=false; }
                if(!candidate.NearbyAvailable)Proximity.Status=radio==null ? "Приём по Wi-Fi · сканер BLE недоступен"
                    : "Bluetooth выключен · приём по Wi-Fi";
                candidate.Near=async (id,ct)=>{
                    bool near;
                    try { near=await Task.Run(()=>Proximity.Wait(id,ct),ct).WaitAsync(TimeSpan.FromSeconds(21),ct); }
                    catch(OperationCanceledException){throw;}
                    catch(Exception ex){Proximity.Status="Ошибка Bluetooth · "+ex.GetType().Name;near=false;}
                    if(!near && !ct.IsCancellationRequested){
                        var reason=Proximity.Status;
                        _ = Dispatcher.BeginInvoke(new Action(()=>{
                            if(!locked && receiver==candidate)
                                tray?.ShowBalloonTip(4500,"NuvioDrop · Поблизости",reason,Forms.ToolTipIcon.Info);
                        }));
                    }
                    return near;
                };
                candidate.AutoFolder=()=>Dispatcher.Invoke(()=>locked ? null : folders.Read());
                candidate.Compare=(code,token)=>Dispatcher.InvokeAsync(()=>locked ? Task.FromResult(false) : Pairing.Compare(code,token)).Task.Unwrap();
                try { await candidate.StartAsync(); }
                catch { await candidate.DisposeAsync(); throw; }
                if(locked){await candidate.DisposeAsync();return;}
                receiver=candidate;
                candidate.Outgoing.Started += batch => Dispatcher.BeginInvoke(new Action(() => {
                    if (locked || receiver != candidate || !batch.Running) return;
                    sending?.TransferStarted(batch);
                    overlay?.Close();
                    overlay = new TransferDemo(motion: motion, outgoing: batch);
                    overlay.Closed += (_, _) => overlay = null;
                    overlay.Show();
                }));
                receiverInterface=index;
                receiverPrefixLength=prefix;
                bluetoothRadio=radio;
                if(radio!=null) {
                    candidate.NearbyAvailable=radio.State==RadioState.On;
                    radio.StateChanged+=BluetoothStateChanged;
                }
                int port=new Uri(candidate.Url).Port;
                dns=new Bonjour(ip,index,port,candidate.Pin,candidate.NearbyAvailable);
                discovery=DiscoveryResponder.Start(ip,index,prefix,Environment.MachineName,port,candidate.Pin,
                    ()=>candidate.NearbyAvailable);
            }
            if(!showQR){
                tray?.ShowBalloonTip(3000,"NuvioDrop","Приём включён. На Android или iPhone нажмите Send to PC и выберите "+Environment.MachineName+".",Forms.ToolTipIcon.Info);
                return;
            }
            qr=Pairing.QR(receiver);
            qr.Closed+=(_,_)=>qr=null;
            qr.Show();
        } catch(Exception ex){MessageBox.Show(ex.Message,"NuvioDrop");}
        finally {connecting=false;}
    }
    private async Task<string?> Approve(Offer offer,CancellationToken cancel)
    {
        return await Dispatcher.InvokeAsync(async ()=>{
            if(locked || cancel.IsCancellationRequested || folders.Read() is not string path)return null;
            qr?.Close();
            return await Pairing.Ask(offer,path,cancel);
        }).Task.Unwrap();
    }
    private bool sound=true,motion=true;
    static void Option(Forms.ToolStripMenuItem parent,string label,string key,bool initial,Action<bool> apply)
    {
        const string path=@"Software\NuvioDrop";
        using var read=Registry.CurrentUser.OpenSubKey(path);
        var item=new Forms.ToolStripMenuItem(label){Checked=(read?.GetValue(key) as int? ?? (initial?1:0))!=0};
        apply(item.Checked);
        item.Click+=(_,_)=>{
            try{
                using var store=Registry.CurrentUser.CreateSubKey(path);
                store.SetValue(key,item.Checked?0:1);
                item.Checked=!item.Checked;
                apply(item.Checked);
            }catch(Exception ex){MessageBox.Show(ex.Message,"NuvioDrop");}
        };
        parent.DropDownItems.Add(item);
    }
    private Mutex? single;
    private Forms.NotifyIcon? tray;
    private MainWindow? settings;
    private TransferDemo? overlay;

    private void Settings()
    {
        if (settings == null)
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                    "NuvioDrop", "settings.json");
            settings = new MainWindow(folders);
            settings.Closed += (_, _) => settings = null;
            settings.StateChanged += (_, _) => {
                if (settings?.WindowState == WindowState.Minimized) settings.Hide();
            };
        }
        if (settings.WindowState == WindowState.Minimized) settings.WindowState = WindowState.Normal;
        settings.Show();
        settings.Activate();
    }

    internal void StartDemo()
    {
        if (overlay != null) return;
        settings?.Hide();
        overlay = new TransferDemo();
        overlay.Closed += (_, _) => overlay = null;
        overlay.Show();
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    private static Drawing.Icon TrayIcon()
    {
        using var bitmap = new Drawing.Bitmap(32,32);
        using var g = Drawing.Graphics.FromImage(bitmap);
        g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var fill = new Drawing.Drawing2D.LinearGradientBrush(new Drawing.Rectangle(0,0,32,32),
            Drawing.Color.DeepSkyBlue, Drawing.Color.RoyalBlue, 70f);
        g.FillEllipse(fill, 0, 0, 32, 32);
        using var pen = new Drawing.Pen(Drawing.Color.White, 3.6f) {
            StartCap = Drawing.Drawing2D.LineCap.Round, EndCap = Drawing.Drawing2D.LineCap.Round,
            LineJoin = Drawing.Drawing2D.LineJoin.Round
        };
        g.DrawLines(pen, new Drawing.Point[] { new(9,23),new(9,9),new(23,23),new(23,9) });
        var h = bitmap.GetHicon();
        try { using var borrowed = Drawing.Icon.FromHandle(h); return (Drawing.Icon)borrowed.Clone(); }
        finally { DestroyIcon(h); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        sending?.Close();
        SystemEvents.SessionSwitch -= SessionChanged;
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged-=AddressChanged;
        if(bluetoothRadio!=null)bluetoothRadio.StateChanged-=BluetoothStateChanged;
        discovery?.Dispose();
        dns?.Dispose();
        if(receiver!=null)receiver.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
        if (tray != null)
        {
            tray.Visible = false;
            tray.ContextMenuStrip?.Dispose();
            tray.Icon?.Dispose();
            tray.Dispose();
        }
        single?.Dispose();
        base.OnExit(e);
    }
}
