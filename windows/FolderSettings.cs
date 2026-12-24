using System;
using System.IO;
using System.Text.Json;

namespace NuvioDrop.Windows;

internal sealed class FolderSettings(string file)
{
    private record Settings(string Folder);

    public string? Read()
    {
        if (!File.Exists(file)) return null;
        var path = JsonSerializer.Deserialize<Settings>(File.ReadAllText(file))?.Folder;
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidDataException("Проверьте путь в настройках.");
        return path;
    }

    public void Save(string folder)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            throw new DirectoryNotFoundException("Папка недоступна.");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new Settings(folder)));
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }
}
