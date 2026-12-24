using System;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Text;

namespace NuvioDrop.Windows;

internal static class FileFormats
{
    internal static bool Supported(string? ext) => ext is {Length: <=32} &&
        ext.All(c=>c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');

    internal static string Suffix(string ext) => ext.Length==0 ? "" : "."+ext;

    internal static string FileName(Item item)
    {
        string suffix=Suffix(item.Ext);
        string fallback=$"NuvioDrop_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}{suffix}";
        if(string.IsNullOrWhiteSpace(item.Name) || item.Name.IndexOfAny(Path.GetInvalidFileNameChars())>=0 ||
           item.Name.Any(c=>char.GetUnicodeCategory(c)==UnicodeCategory.Format)) return fallback;
        int dot=item.Name.LastIndexOf('.');
        var actual=dot>0 ? item.Name[dot..] : "";
        if(!string.Equals(actual,suffix,StringComparison.OrdinalIgnoreCase)) return fallback;
        var stem=(dot>0 ? item.Name[..dot] : item.Name).Trim(' ').TrimEnd('.');
        if(stem.Length is 0 or > 160) return fallback;
        var first=stem.Split('.')[0].TrimEnd().ToUpperInvariant();
        if(first is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
           (first.Length==4 && (first.StartsWith("COM") || first.StartsWith("LPT")) &&
            "0123456789¹²³".Contains(first[3]))) return fallback;
        return stem+actual;
    }

    // Only inspect headers. Never extract, mount or launch received content.
    internal static bool? ExtraSignature(ReadOnlySpan<byte> h,string ext) => ext switch {
        "iso" => IsDisc(h),
        "zip" => h.Length>=22 && (h.StartsWith("PK\x03\x04"u8) || h.StartsWith("PK\x05\x06"u8)),
        "xip" => h.Length>=28 && h.StartsWith("xar!"u8),
        "7z" => h.Length>=32 && h.StartsWith(new byte[]{55,122,188,175,39,28}),
        "tar" => IsTar(h),
        "rar" => h.StartsWith("Rar!\x1a\x07\0"u8) || h.StartsWith("Rar!\x1a\x07\x01\0"u8),
        "gz" or "tgz" => h.Length>=18 && h.StartsWith(new byte[]{31,139,8}),
        "xz" => h.StartsWith(new byte[]{253,55,122,88,90,0}),
        "bz2" => h.StartsWith("BZh"u8) && h.Length>3 && h[3] is >=49 and <=57,
        "pdf" => h.StartsWith("%PDF-"u8),
        "gif" => h.StartsWith("GIF87a"u8) || h.StartsWith("GIF89a"u8),
        "webp" or "avi" or "wav" => h.Length>=12 && h.StartsWith("RIFF"u8) &&
            Encoding.ASCII.GetString(h.Slice(8,4))==(ext=="avi" ? "AVI " : ext=="wav" ? "WAVE" : "WEBP"),
        "mkv" or "webm" => h.StartsWith(new byte[]{26,69,223,163}) &&
            (ext=="mkv" ? h.IndexOf("matroska"u8)>=0 : h.IndexOf("webm"u8)>=0),
        "flac" => h.StartsWith("fLaC"u8),
        _ => null
    };

    static bool IsDisc(ReadOnlySpan<byte> h)
    {
        for(int pos=32769;pos+5<=h.Length;pos+=2048){
            var id=h.Slice(pos,5);
            if(id.SequenceEqual("CD001"u8) || id.SequenceEqual("BEA01"u8) ||
               id.SequenceEqual("NSR02"u8) || id.SequenceEqual("NSR03"u8))return true;
        }
        return false;
    }

    static bool IsTar(ReadOnlySpan<byte> h)
    {
        if(h.Length<512)return false;
        int expected=0, sum=0;
        for(int j=0;j<512;j++){
            if(j is >=148 and <156){
                sum+=32;
                if(h[j] is 0 or 32)continue;
                if(h[j] is <48 or >55)return false;
                expected=expected*8+h[j]-48;
            }else sum+=h[j];
        }
        return sum==expected;
    }
}
