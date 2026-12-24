using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using Forms=System.Windows.Forms;

namespace NuvioDrop.Desktop;

// A hidden STA OLE drop target. No global input hook or permanent edge window.
internal sealed class EdgeDropMonitor : IDisposable
{
    private readonly Thread thread;
    private readonly Action<string[]> dropped;
    private readonly Action<string> failed;
    private readonly bool verifyVisible;
    private volatile bool enabled,disposed,ready,faulted;
    internal bool Ready=>ready;
    private DropForm? form;
    internal bool Enabled { set=>enabled=value && !faulted; }
    internal bool Motion { get=>motion; set=>motion=value; }
    private volatile bool motion=true;

    internal EdgeDropMonitor(Action<string[]> dropped,Action<string> failed,bool verifyVisible=false)
    {
        this.dropped=dropped;this.failed=failed;this.verifyVisible=verifyVisible;
        thread=new Thread(Run){Name="NuvioDrop edge drop",IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }
    private void Run()
    {
        try
        {
            using var context=new Forms.ApplicationContext();
            using var target=new DropForm(this);
            form=target;
            _=target.Handle; // Register the OLE drop target on this STA.
            target.ValidateSurface(verifyVisible);
            ready=true;
            if(disposed) return;
            target.FormClosed+=(_,_)=>context.ExitThread();
            target.Start();
            Forms.Application.Run(context);
        }
        catch(Exception error) {faulted=true;if(!disposed) failed("Screen-edge sending is unavailable: "+error.Message); }
        finally {form=null;}
    }
    public void Dispose()
    {
        disposed=true;enabled=false;
        var target=form;
        if(target is {IsDisposed:false,IsHandleCreated:true})
            try {target.BeginInvoke((Action)target.Close);} catch(InvalidOperationException) { }
    }

    private sealed class DropForm : Forms.Form
    {
        private readonly EdgeDropMonitor owner;
        private readonly Forms.Timer poll=new(){Interval=50};
        private readonly EdgeLayeredSurface surface=new();
        private bool held,eligible,suppressed,hover,exiting;
        private Point origin;
        private long released,lastFrame;
        private float reveal=1,active,center;
        private int count=-1;

        internal DropForm(EdgeDropMonitor owner)
        {
            this.owner=owner;
            FormBorderStyle=Forms.FormBorderStyle.None;
            ShowInTaskbar=false;TopMost=true;AllowDrop=true;
            StartPosition=Forms.FormStartPosition.Manual;
            AutoScaleMode=Forms.AutoScaleMode.None;
            Text="NuvioDrop · Drop to send";
            DragEnter+=DragOverFiles;DragOver+=DragOverFiles;
            DragLeave+=(_,_)=>{hover=false;};
            DragDrop+=DropFiles;
            poll.Tick+=(_,_)=>Tick();
        }
        protected override bool ShowWithoutActivation=>true;
        protected override Forms.CreateParams CreateParams
        {
            get {var value=base.CreateParams;value.ExStyle|=0x08080080;return value;} // NOACTIVATE | TOOLWINDOW | LAYERED
        }
        internal void Start()=>poll.Start();
        internal void ValidateSurface(bool visible)
        {
            if(visible) Location=new Point(-32000,-32000);
            using var frame=EdgeDropVisual.Render(new Size(322,420),1,210,1,1,3);
            surface.Present(Handle,Location,frame);
            if(visible) {Show();ShowWindow(Handle,4);surface.Present(Handle,Location,frame);Hide();}
        }
        private void Tick()
        {
            if(owner.disposed) {Close();return;}
            Animate();
            bool down=(GetAsyncKeyState(1)&0x8000)!=0;
            if(!owner.enabled || (GetAsyncKeyState(0x1B)&0x8000)!=0)
            {HideZone();suppressed=down;held=down;return;}
            if(!GetCursorPos(out var native)) return;
            var cursor=new Point(native.X,native.Y);
            if(!down)
            {
                if(held) released=Environment.TickCount64;
                held=false;eligible=false;suppressed=false;
                // OLE delivers Drop on release. Leave a message-loop turn for it.
                if(Environment.TickCount64-released>180) HideZone(true);
                return;
            }
            if(!held)
            {
                held=true;origin=cursor;
                eligible=FromExplorer(native);
            }
            poll.Interval=16;
            if(!eligible || suppressed || MovingWindow()) {HideZone(true);return;}
            var screen=Forms.Screen.FromPoint(cursor);
            int margin=Math.Max(24,DeviceDpi/4);
            if(!Visible && cursor.Y>=screen.WorkingArea.Top && cursor.Y<screen.WorkingArea.Bottom && EdgeDropPolicy.AtEdge(cursor,screen.Bounds,margin) && EdgeDropPolicy.Dragged(origin,cursor,Forms.SystemInformation.DragSize))
            {
                Location=new Point(screen.Bounds.Left,screen.WorkingArea.Top);
                Size=new Size((int)Math.Ceiling(EdgeDropVisual.OuterWidth*DeviceDpi/96f),screen.WorkingArea.Height);
                center=(cursor.Y-Top)/(DeviceDpi/96f);
                lastFrame=Environment.TickCount64;reveal=owner.Motion?0:1;active=0;count=-1;
                exiting=hover=false;PaintFrame();if(owner.faulted) return;Show();poll.Interval=16;
            }
            if(Visible)
            {
                float scale=DeviceDpi/96f;
                var card=EdgeDropVisual.Card(Height/scale,center);card.Inflate(18,18);
                bool atCard=card.Contains((cursor.X-Left)/scale,(cursor.Y-Top)/scale);
                if(cursor.X<Left || cursor.X>Right || cursor.Y<Top || cursor.Y>=Bottom || cursor.X>Left+10*scale && !atCard) {HideZone(true);return;}
                if(exiting) {exiting=false;lastFrame=Environment.TickCount64;}
            }
        }
        private void Animate()
        {
            if(!Visible) return;
            float delta=Math.Clamp((Environment.TickCount64-lastFrame)/190f,0,1);lastFrame=Environment.TickCount64;
            float next=owner.Motion?Math.Clamp(reveal+(exiting?-delta:delta),0,1):exiting?0:1;
            float highlight=owner.Motion?Math.Clamp(active+(hover?delta:-delta),0,1):hover?1:0;
            if(next!=reveal || highlight!=active) {reveal=next;active=highlight;PaintFrame();}
            if(exiting && reveal<=0) HideZone();
        }
        private void HideZone(bool animate=false)
        {
            hover=false;
            if(animate && owner.Motion && Visible) {exiting=true;poll.Interval=16;return;}
            if(Visible) Hide();exiting=false;poll.Interval=50;
        }
        private void PaintFrame()
        {
            try
            {
                using var frame=EdgeDropVisual.Render(Size,DeviceDpi/96f,center,reveal,active,count);
                surface.Present(Handle,Location,frame);
            }
            catch(System.ComponentModel.Win32Exception error)
            {owner.faulted=true;owner.enabled=false;HideZone();owner.failed("Could not display the drop zone: "+error.Message);}
        }
        private void DragOverFiles(object? sender,Forms.DragEventArgs args)
        {
            bool valid;
            try {valid=owner.enabled && args.Data?.GetDataPresent(Forms.DataFormats.FileDrop,false)==true && (args.AllowedEffect&Forms.DragDropEffects.Copy)!=0;}
            catch(ExternalException) {valid=false;}
            args.Effect=valid?Forms.DragDropEffects.Copy:Forms.DragDropEffects.None;
            if(!valid) {suppressed=true;HideZone();return;}
            if(count<0)
            {
                try {if(args.Data?.GetData(Forms.DataFormats.FileDrop,false) is string[] paths) count=paths.Length;}
                catch(ExternalException) {count=0;}
                PaintFrame();
            }
            hover=true;exiting=false;
        }
        private void DropFiles(object? sender,Forms.DragEventArgs args)
        {
            args.Effect=Forms.DragDropEffects.None;
            suppressed=true;HideZone();
            if(!owner.enabled || args.Data==null || (args.AllowedEffect&Forms.DragDropEffects.Copy)==0) return;
            try
            {
                if(args.Data.GetData(Forms.DataFormats.FileDrop,false) is not string[] values) return;
                string[] paths=EdgeDropPolicy.Files(values);
                args.Effect=Forms.DragDropEffects.Copy; // Source files stay in place.
                owner.dropped(paths);
            }
            catch(Exception error) when(error is System.IO.IOException or UnauthorizedAccessException or ArgumentException or ExternalException)
            {owner.failed(error.Message);}
        }
        protected override void OnPaint(Forms.PaintEventArgs args) { }
        protected override void OnPaintBackground(Forms.PaintEventArgs args) { }
        protected override void Dispose(bool disposing) {if(disposing) {poll.Dispose();surface.Dispose();}base.Dispose(disposing);}
    }

    private static bool FromExplorer(NativePoint cursor)
    {
        nint window=WindowFromPoint(cursor);
        if(window==0) return false;
        GetWindowThreadProcessId(window,out uint process);
        try {using var app=Process.GetProcessById((int)process);return app.ProcessName.Equals("explorer",StringComparison.OrdinalIgnoreCase);}
        catch(ArgumentException) {return false;}
        catch(InvalidOperationException) {return false;}
        catch(System.ComponentModel.Win32Exception) {return false;}
    }
    private static bool MovingWindow()
    {
        var info=new GuiThreadInfo{Size=(uint)Marshal.SizeOf<GuiThreadInfo>()};
        return GetGUIThreadInfo(0,ref info) && (info.Flags&0x1E)!=0;
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint {internal int X,Y;}
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo
    {internal uint Size,Flags;internal nint Active,Focus,Capture,MenuOwner,MoveSize,Caret;internal int Left,Top,Right,Bottom;}
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window,out uint process);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread,ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window,int command);
}
