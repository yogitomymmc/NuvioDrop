using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using NuvioDrop.Windows;

namespace NuvioDrop.Desktop;

internal static class EdgeDropPolicy
{
    internal static string[] Files(string[] paths)
    {
        var files=new List<string>();
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(string value in paths)
        {
            if(string.IsNullOrWhiteSpace(value)) throw new IOException("The dropped file has no local path.");
            string path=Path.GetFullPath(value);
            if(Directory.Exists(path)) throw new IOException("Drop files rather than folders. You can send a folder as a ZIP archive.");
            if(!File.Exists(path)) throw new IOException("A dropped file is unavailable. Download cloud files first and try again.");
            if(seen.Add(path)) files.Add(path);
            if(files.Count>500) throw new IOException("Send up to 500 files at a time.");
        }
        if(files.Count==0) throw new IOException("Drop one or more local files to send.");
        return files.ToArray();
    }

    internal static bool AtEdge(Point cursor,Rectangle screen,int margin) =>
        cursor.X>=screen.Left && cursor.X<screen.Left+margin && cursor.Y>=screen.Top && cursor.Y<screen.Bottom;

    internal static bool Dragged(Point origin,Point current,Size minimum) =>
        Math.Abs((long)origin.X-current.X)>=minimum.Width || Math.Abs((long)origin.Y-current.Y)>=minimum.Height;

    internal static ReadyPhone? AutoPhone(ReadyPhone[] phones,ref bool requiresChoice)
    {
        if(phones.Length>1) requiresChoice=true;
        return !requiresChoice && phones.Length==1?phones[0]:null;
    }
}
