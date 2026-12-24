using System;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;

namespace NuvioDrop.Windows;

internal static class Proximity
{
    internal static volatile int Threshold=-45;
    internal static volatile string Status="Ожидание запроса с телефона";

    internal static bool ContainsWireUuid(ReadOnlySpan<byte> uuids,ReadOnlySpan<byte> advertised)
    {
        for(int i=0;i+16<=uuids.Length;i+=16)
            if(uuids.Slice(i,16).SequenceEqual(advertised))return true;
        return false;
    }

    static bool HasBeacon(BluetoothLEAdvertisement packet,Guid beacon,byte[] advertised)
    {
        if(packet.ServiceUuids.Contains(beacon))return true;
        // A 128-bit service UUID is little-endian in the complete or incomplete AD list.
        foreach(var section in packet.DataSections){
            if(section.DataType is not (0x06 or 0x07) || section.Data.Length<16)continue;
            using var reader=DataReader.FromBuffer(section.Data);
            var data=new byte[section.Data.Length];
            reader.ReadBytes(data);
            if(ContainsWireUuid(data,advertised))return true;
        }
        return false;
    }

    internal sealed class NearSignal(int threshold=-45)
    {
        int bits;
        long last;
        ulong source;
        bool started;
        internal bool Add(ulong address,int strength,long now)
        {
            if(strength is < -127 or >= 0)return false;
            if(!started || address!=source || now-last>2500){
                bits=0; source=address; started=true;
            }else if(now-last<90)return false;
            last=now;
            // Last sample and at least two of the previous three must be close.
            bits=((bits<<1) | (strength>=threshold ? 1:0)) & 15;
            return bits is 7 or 11 or 13 or 15;
        }
    }

    internal static async Task<bool> Wait(Guid beacon,CancellationToken cancel)
    {
        var match=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher=new BluetoothLEAdvertisementWatcher { ScanningMode=BluetoothLEScanningMode.Active };
        var threshold=Threshold;
        var signal=new NearSignal(threshold);
        int peak=-128;
        var advertised=beacon.ToByteArray(bigEndian:true);
        Array.Reverse(advertised);
        Status="Запрос получен. Ищу сигнал телефона…";
        watcher.Received+=(_,e)=>{
            if(!HasBeacon(e.Advertisement,beacon,advertised)) return;
            lock(signal) {
                if(match.Task.IsCompleted)return;
                int value=e.RawSignalStrengthInDBm;
                if(value is < -127 or >= 0)return;
                peak=Math.Max(peak,value);
                Status=$"Телефон {value} дБм · требуется {threshold} дБм";
                if(signal.Add(e.BluetoothAddress,value,Environment.TickCount64)){
                    Status=$"Телефон рядом · {value} дБм";
                    match.TrySetResult(true);
                }
            }
        };
        watcher.Stopped+=(_,e)=>{
            lock(signal) {
                if(match.TrySetResult(false))Status=e.Error==global::Windows.Devices.Bluetooth.BluetoothError.DisabledByUser
                    ? "Windows отключила сканирование BLE. Проверьте Bluetooth и его разрешения."
                    : $"Сканирование BLE остановлено · {e.Error}";
            }
        };
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(18));
        using var registration=timeout.Token.Register(()=>{
            lock(signal){
                if(!match.TrySetResult(false))return;
                Status=cancel.IsCancellationRequested ? "Запрос отменён" :
                    peak==-128 ? "Нет сигнала телефона. Проверьте Bluetooth и поднесите телефон к антенне ПК" :
                    $"Нестабильный сигнал · пик {peak}, порог {threshold} дБм";
            }
        });
        try {
            cancel.ThrowIfCancellationRequested();
            watcher.Start();
            return await match.Task.ConfigureAwait(false);
        } finally {
            lock(signal)match.TrySetResult(false);
            watcher.Stop();
        }
    }
}
