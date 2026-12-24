using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace NuvioDrop.Desktop;

// Rendering has no network access or file permissions beyond this private input.
// The WinUI process owns discovery, approval, transfers and all user actions.
internal sealed class OverlayClient
{
    private Process? process;
    internal void Begin(bool outgoing,bool motion,bool demo=false)
    {
        Close();
        string exe=Path.Combine(AppContext.BaseDirectory,"Animation","NuvioDrop.Windows.exe");
        if(!File.Exists(exe)) throw new FileNotFoundException("Re-extract the full NuvioDrop archive.",exe);
        process=Process.Start(new ProcessStartInfo(exe) {Arguments="--overlay-host",UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true});
        Send(new {type="start",outgoing,motion,demo});
    }
    internal void Update(double fraction,string text,bool done) => Send(new {type="progress",fraction,text,done});
    private void Send(object message)
    {
        try { if(process is {HasExited:false}) { process.StandardInput.WriteLine(JsonSerializer.Serialize(message)); process.StandardInput.Flush(); } }
        catch(Exception error) when(error is IOException or InvalidOperationException) { Close(); }
    }
    internal void Close()
    {
        try { if(process is {HasExited:false}) process.StandardInput.Close(); } catch(IOException) { }
        process?.Dispose(); process=null;
    }
}
