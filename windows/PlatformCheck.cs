using System;
using System.Runtime.InteropServices;

namespace NuvioDrop.Windows;

internal static class PlatformCheck
{
    public static bool HasDnsSd()
    {
        if (!NativeLibrary.TryLoad(System.IO.Path.Combine(Environment.SystemDirectory, "dnsapi.dll"), out var lib))
            return false;
        try
        {
            foreach (var name in new[] { "DnsServiceBrowse", "DnsServiceResolve", "DnsServiceRegister", "DnsServiceDeRegister" })
                if (!NativeLibrary.TryGetExport(lib, name, out _)) return false;
            return true;
        }
        finally { NativeLibrary.Free(lib); }
    }
}
