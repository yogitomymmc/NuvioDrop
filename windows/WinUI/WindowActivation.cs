using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace NuvioDrop.Desktop;

internal static class WindowActivation
{
    private static string Name {
        get {
            using var identity=WindowsIdentity.GetCurrent();
            using var process=Process.GetCurrentProcess();
            return "NuvioDrop.Window." + identity.User?.Value + "." + process.SessionId;
        }
    }

    internal static Task<bool> ShowExisting() => Send(Name);
    private static async Task<bool> Send(string name)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".",name,PipeDirection.Out,PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(2000);
            await pipe.WriteAsync("show\n"u8.ToArray());
            await pipe.FlushAsync();
            return true;
        }
        catch(Exception error) when(error is IOException or TimeoutException or UnauthorizedAccessException) { return false; }
    }

    internal static Task Listen(MainWindow shell,CancellationToken cancel) =>
        Listen(Name,()=>shell.DispatcherQueue.TryEnqueue(()=>shell.ShowPage("recent")),cancel);

    private static async Task Listen(string name,Action show,CancellationToken cancel)
    {
        while(!cancel.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(name,PipeDirection.In,1,PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(cancel);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                using var reader = new StreamReader(pipe);
                if(await reader.ReadLineAsync(timeout.Token) == "show")
                    show();
            }
            catch(OperationCanceledException) { if(cancel.IsCancellationRequested) return; }
            catch(IOException) { await Task.Delay(250,cancel).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
        }
    }

    internal static async Task<bool> Check()
    {
        string name=Name+".Check."+Guid.NewGuid().ToString("N");
        using var stop=new CancellationTokenSource();
        var received=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listen=Listen(name,()=>received.TrySetResult(),stop.Token);
        try {
            if(!await Send(name)) return false;
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return true;
        }
        finally {stop.Cancel();await listen;}
    }
}
