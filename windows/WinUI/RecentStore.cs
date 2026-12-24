using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace NuvioDrop.Desktop;

internal sealed record RecentEntry(string Path,DateTimeOffset Saved,string Sender);

internal sealed class RecentStore(string file)
{
    private readonly object gate=new();
    internal RecentEntry[] Read()
    {
        lock(gate)
        {
            if(!File.Exists(file)) return [];
            try { return JsonSerializer.Deserialize<RecentEntry[]>(File.ReadAllText(file)) ?? []; }
            catch(JsonException) { return []; }
        }
    }
    internal void Record(string path,string sender)
    {
        lock(gate)
        {
            var entries=Read().Where(e=>!string.Equals(e.Path,path,StringComparison.OrdinalIgnoreCase)).Prepend(new RecentEntry(path,DateTimeOffset.Now,sender)).Take(500).ToArray();
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            string temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
            try { File.WriteAllText(temp,JsonSerializer.Serialize(entries));File.Move(temp,file,true); }
            finally { File.Delete(temp); }
        }
    }
}
