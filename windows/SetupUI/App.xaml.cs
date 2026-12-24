using System.IO;
using System.Windows;

namespace NuvioDrop.Setup;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += (_,e) => {
            try {
                string path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NuvioDrop","Logs");
                Directory.CreateDirectory(path);
                File.WriteAllText(Path.Combine(path,"Setup-error.log"),e.Exception.ToString());
            } catch(IOException) { }
        };
    }
}
