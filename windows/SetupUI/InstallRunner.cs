using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;

namespace NuvioDrop.Setup;

internal sealed record InstallResult(bool Success,bool Cancelled,bool Restart,string Log,int ExitCode);

internal static class InstallRunner
{
    internal static bool IsTest => Metadata("InstallerTest").Equals("true",StringComparison.OrdinalIgnoreCase);
    private static string Metadata(string key) => Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a=>a.Key==key)?.Value ?? "";

    internal static async Task<InstallResult> Run(string destination,bool desktop,IProgress<int> progress,CancellationToken cancel)
    {
        string temporary=Directory.CreateTempSubdirectory("NuvioDropSetup-").FullName;
        string exe=Path.Combine(temporary,"Engine.exe");
        string progressFile=Path.Combine(temporary,"progress.txt"), cancelFile=Path.Combine(temporary,"cancel.flag");
        string logs=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NuvioDrop","Logs");
        Directory.CreateDirectory(logs);
        string log=Path.Combine(logs,"Setup-"+DateTime.Now.ToString("yyyyMMdd-HHmmss-fff",CultureInfo.InvariantCulture)+".log");
        try
        {
            using var input=Assembly.GetExecutingAssembly().GetManifestResourceStream("NuvioDrop.Setup.Engine.exe") ?? throw new IOException("В установщике отсутствуют файлы программы.");
            await using(var output=new FileStream(exe,FileMode.CreateNew,FileAccess.Write,FileShare.None,131072,true))
            {
                await input.CopyToAsync(output,131072,cancel);
                await output.FlushAsync(cancel);
            }
            cancel.ThrowIfCancellationRequested();
            using(var file=File.OpenRead(exe))
            {
                string hash=Convert.ToHexString(await SHA256.HashDataAsync(file,cancel));
                if(!hash.Equals(Metadata("BackendSHA256"),StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Не удалось проверить файлы установки. Скачай установщик ещё раз.");
            }
            cancel.ThrowIfCancellationRequested();
            var start=new ProcessStartInfo(exe) {UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden};
            foreach(string argument in new[]{"/VERYSILENT","/SUPPRESSMSGBOXES","/NORESTART","/SP-","/RESTARTEXITCODE=3010","/LANG=russian",
                "/DIR="+destination,"/MERGETASKS="+(desktop?"desktopicon":"!desktopicon"),"/LOG="+log,"/NUVIOPROGRESS="+progressFile,"/NUVIOCANCEL="+cancelFile}) start.ArgumentList.Add(argument);
            using var registration=cancel.Register(()=>{try{File.WriteAllText(cancelFile,"cancel");}catch(IOException) { }});
            using var process=Process.Start(start) ?? throw new IOException("Не удалось запустить установку.");
            int previous=-1;
            while(!process.HasExited)
            {
                try
                {
                    using var file=new FileStream(progressFile,FileMode.Open,FileAccess.Read,FileShare.ReadWrite | FileShare.Delete);
                    using var reader=new StreamReader(file);
                    string value=await reader.ReadToEndAsync();
                    if(int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out int percent) && percent is >=0 and <=100 && percent!=previous)
                    { previous=percent;progress.Report(percent); }
                }
                catch(IOException) { }
                await Task.Delay(100);
            }
            await process.WaitForExitAsync();
            int code=process.ExitCode;
            bool success=code is 0 or 3010;
            if(success) progress.Report(100);
            return new InstallResult(success,!success && cancel.IsCancellationRequested,code==3010,log,code);
        }
        catch(OperationCanceledException) { return new InstallResult(false,true,false,log,2); }
        finally
        {
            // Only the randomly created directory owned by this invocation is removed.
            string parent=Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            var owned=new DirectoryInfo(temporary);
            if(owned.Parent?.FullName.TrimEnd(Path.DirectorySeparatorChar).Equals(parent,StringComparison.OrdinalIgnoreCase)==true && owned.Name.StartsWith("NuvioDropSetup-",StringComparison.Ordinal))
            {
                for(int attempt=0;attempt<5;attempt++)
                {
                    try {if(owned.Exists) owned.Delete(true);break;}
                    catch(IOException) {await Task.Delay(150);}
                    catch(UnauthorizedAccessException) {break;}
                }
            }
        }
    }
}
