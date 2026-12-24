using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace NuvioDrop.Windows;

internal sealed class Bonjour : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct Request {
        public uint Version,Index;
        public IntPtr Instance,Callback,Context,Credentials;
        public int Unicast;
    }
    delegate void Completion(uint status,IntPtr context,IntPtr instance);
    [DllImport("dnsapi.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
    static extern IntPtr DnsServiceConstructInstance(string name,string host,ref uint ip,IntPtr v6,
        ushort port,ushort priority,ushort weight,uint count,[In,MarshalAs(UnmanagedType.LPArray,ArraySubType=UnmanagedType.LPWStr)] string[] keys,
        [In,MarshalAs(UnmanagedType.LPArray,ArraySubType=UnmanagedType.LPWStr)] string[] values);
    [DllImport("dnsapi.dll")] static extern uint DnsServiceRegister(ref Request r,IntPtr cancel);
    [DllImport("dnsapi.dll")] static extern uint DnsServiceDeRegister(ref Request r,IntPtr cancel);
    [DllImport("dnsapi.dll")] static extern void DnsServiceFreeInstance(IntPtr p);
    const uint RequestPending=9506;
    static readonly Completion Completed=(status,_,instance)=>{
        if(status!=0)Trace.TraceWarning($"NuvioDrop Bonjour operation failed: {status}");
        if(instance!=IntPtr.Zero)DnsServiceFreeInstance(instance);
    };
    Request registration;
    internal Bonjour(IPAddress address,int index,int port,string pin,bool nearby)
    {
        uint ip=BitConverter.ToUInt32(address.GetAddressBytes());
        var name=Environment.MachineName;
        registration=new Request {
            Version=1,Index=(uint)index,Callback=Marshal.GetFunctionPointerForDelegate(Completed),
            Instance=DnsServiceConstructInstance(name+"._nuviodrop._tcp.local",name+".local",ref ip,
                IntPtr.Zero,(ushort)port,0,0,5,new[]{"ip","port","pin","nearby","platform"},
                new[]{address.ToString(),port.ToString(),pin,nearby?"1":"0","windows"})
        };
        if(registration.Instance==IntPtr.Zero){
            Trace.TraceWarning("NuvioDrop could not construct the Bonjour service record.");
            return;
        }
        uint status=DnsServiceRegister(ref registration,IntPtr.Zero);
        if(status!=RequestPending){
            Trace.TraceWarning($"NuvioDrop Bonjour registration failed: {status}");
            DnsServiceFreeInstance(registration.Instance);
            registration.Instance=IntPtr.Zero;
        }
    }
    public void Dispose()
    {
        if(registration.Instance==IntPtr.Zero)return;
        DnsServiceDeRegister(ref registration,IntPtr.Zero);
        DnsServiceFreeInstance(registration.Instance);
        registration.Instance=IntPtr.Zero;
    }
    internal static (IPAddress Address,int Index,int PrefixLength) Lan()
    {
        var options=NetworkInterface.GetAllNetworkInterfaces()
            .Where(n=>n.OperationalStatus==OperationalStatus.Up && n.NetworkInterfaceType is
                NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet)
            .OrderByDescending(n=>n.NetworkInterfaceType==NetworkInterfaceType.Wireless80211)
            .ThenByDescending(n=>n.GetIPProperties().GatewayAddresses.Count>0);
        foreach(var nic in options)
        {
            var properties=nic.GetIPProperties();
            foreach(var unicast in properties.UnicastAddresses)
            {
                var ip=unicast.Address;
                if(ip.AddressFamily!=AddressFamily.InterNetwork)continue;
                var b=ip.GetAddressBytes();
                if(b[0]==10 || b[0]==192 && b[1]==168 || b[0]==172 && b[1]>=16 && b[1]<=31)
                    return (ip,properties.GetIPv4Properties().Index,unicast.PrefixLength);
            }
        }
        throw new InvalidOperationException("Подключите ПК к локальной сети Wi-Fi или Ethernet.");
    }
}
