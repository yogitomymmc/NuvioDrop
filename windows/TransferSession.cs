using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
using System.Buffers.Binary;

namespace NuvioDrop.Windows;

internal sealed record Item(string Ext, long Size, string Hash, string? Name=null);
internal sealed record Offer(Guid Beacon, bool Manual, Item[] Files,string? Platform=null)
{
    internal string Sender => Platform switch { "android"=>"Android", "ios"=>"iPhone", _=>"телефона" };
    internal long Total => Files.Sum(f=>f.Size);
    internal bool Valid() => Beacon != Guid.Empty && Files is { Length: >0 and <=500 } &&
        Files.All(f=> f is not null && FileFormats.Supported(f.Ext) && (f.Name == null || f.Name.Length <= 255)
            && f.Size is >0 and <= 68719476736 && f.Hash is { Length:64 } && f.Hash.All(Uri.IsHexDigit));
}

internal sealed class TransferSession
{
    internal static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    internal readonly string Token=Secret();
    internal readonly Offer Manifest;
    internal readonly string Folder;
    internal readonly CancellationTokenSource Stop=new(TimeSpan.FromHours(6));
    readonly CancellationTokenSource idle=new(TimeSpan.FromMinutes(2));
    internal readonly Stopwatch Clock=Stopwatch.StartNew();
    internal volatile int Next;
    internal Action<string>? Saved;
    internal int Busy;
    long received;
    internal double Fraction => Done ? 1 : Math.Min(.999,Interlocked.Read(ref received)/(double)Manifest.Total);
    internal double Speed => Interlocked.Read(ref received)/1048576d/Math.Max(0.1,Clock.Elapsed.TotalSeconds-4.8);
    internal bool Done => Next==Manifest.Files.Length;
    internal TransferSession(Offer offer,string folder)
    {
        Manifest=offer; Folder=folder;
        idle.Token.Register(Stop.Cancel);
        Stop.Token.Register(()=>idle.CancelAfter(Timeout.Infinite));
    }

    internal async Task<bool> SaveAsync(Stream input, CancellationToken aborted)
    {
        var item=Manifest.Files[Next];
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(Stop.Token,aborted);
        var ct=linked.Token;
        var path=Path.Combine(Folder,".nuvio-"+Guid.NewGuid().ToString("N")+".part");
        try
        {
            using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] header=new byte[item.Ext=="iso" ? 65536 : 512], block=new byte[131072];
            long count=0;
            await using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
            {
                while(count<item.Size)
                {
                    int n=await input.ReadAsync(block.AsMemory(0,(int)Math.Min(block.Length,item.Size-count)),ct);
                    if(n==0) return false;
                    if(count<header.Length) Array.Copy(block,0,header,count,Math.Min(n,header.Length-count));
                    sha.AppendData(block,0,n);
                    await output.WriteAsync(block.AsMemory(0,n),ct);
                    count+=n;
                    Interlocked.Add(ref received,n);
                    idle.CancelAfter(TimeSpan.FromMinutes(2));
                }
                if(!Signature(header,item) || !CryptographicOperations.FixedTimeEquals(
                    sha.GetHashAndReset(),Convert.FromHexString(item.Hash))) return false;
                await output.FlushAsync(ct);
                output.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            string name=FileFormats.FileName(item);
            string destination=Path.Combine(Folder,name);
            try { File.Move(path,destination,false); }
            catch(IOException) when(File.Exists(destination) || Directory.Exists(destination)) {
                string suffix=FileFormats.Suffix(item.Ext);
                string unique=$"{name[..(name.Length-suffix.Length)]}_{Guid.NewGuid():N}{suffix}";
                destination=Path.Combine(Folder,unique);
                File.Move(path,destination,false);
            }
            Next++;
            try { Saved?.Invoke(destination); }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException) { Trace.TraceWarning("NuvioDrop history: "+error.Message); }
            if(Done) idle.CancelAfter(Timeout.Infinite);
            return true;
        }
        finally { File.Delete(path); }
    }

    static bool Signature(byte[] h,Item item)
    {
        if(FileFormats.ExtraSignature(h.AsSpan(0,(int)Math.Min(item.Size,h.Length)),item.Ext) is bool result) return result;
        if(item.Ext is "jpg" or "jpeg") return item.Size>=4 && h[0]==255 && h[1]==216 && h[2]==255;
        if(item.Ext=="png") return item.Size>=24 && h.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10})
            && h.AsSpan(12,4).SequenceEqual("IHDR"u8);
        // Other formats are saved intact without parsing or opening them.
        if(item.Ext is not ("heic" or "mov" or "mp4")) return true;
        if(item.Size<16 || !h.AsSpan(4,4).SequenceEqual("ftyp"u8)) return false;
        int length=BinaryPrimitives.ReadInt32BigEndian(h);
        if(length<16 || length>item.Size) return false;
        for(int i=8;i+4<=Math.Min(length,h.Length);i+=4)
        {
            if(i==12) continue;
            var brand=Encoding.ASCII.GetString(h,i,4);
            if(item.Ext=="heic" && brand is "heic" or "heix" or "hevc" or "hevx") return true;
            if(item.Ext=="mov" && brand=="qt  ") return true;
            if(item.Ext=="mp4" && brand is "isom" or "iso2" or "iso4" or "iso5" or "iso6" or "mp41" or "mp42" or "avc1" or "M4V ") return true;
        }
        return false;
    }
}
