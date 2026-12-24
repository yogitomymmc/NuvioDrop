using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace NuvioDrop.Windows;

internal static class ReceiverTest
{
    internal static async Task<int> Run()
    {
        var temp=Directory.CreateTempSubdirectory("NuvioTest-");
        try {
            var pairs=new PairStore(Path.Combine(temp.FullName,"trust"));
            var oldDevice=TransferSession.Secret();
            bool yes=false;
            int prompts=0;
            var history=new System.Collections.Concurrent.ConcurrentQueue<string>();
            await using var receiver=new Receiver(IPAddress.Loopback,(_,_)=>{prompts++;return Task.FromResult(yes?temp.FullName:null);},s=>s.Saved=history.Enqueue,pairs);
            pairs.Remember(PairStore.Hash(oldDevice));
            await receiver.StartAsync();
            using var client=new HttpClient(new HttpClientHandler {
                ServerCertificateCustomValidationCallback=(_,cert,_,_)=>cert?.GetCertHashString(HashAlgorithmName.SHA256)==receiver.Pin
            }){BaseAddress=new Uri(receiver.Url)};
            var data=Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIW2P4//8/AwAI/AL+KDvurgAAAABJRU5ErkJggg==");
            var item=new Item("png",data.Length,Convert.ToHexString(SHA256.HashData(data)));
            var offer=new Offer(Guid.NewGuid(),true,new[]{item,item});
            var device=TransferSession.Secret();
            var verifier=PairStore.Hash(device);
            string expected=PairStore.Code(receiver.Pin,verifier);
            receiver.Compare=(code,_)=>Task.FromResult(code==expected);
            var pair=await client.PostAsJsonAsync("/pair",new { verifier });
            pair.EnsureSuccessStatusCode();
            if(!pairs.Matches(device) || !pairs.Matches(oldDevice))return 31;
            var restored=new PairStore(Path.Combine(temp.FullName,"trust"));
            await using(var again=new Receiver(IPAddress.Loopback,(_,_)=>Task.FromResult<string?>(null),_=>{},restored)){
                if(again.Pin!=receiver.Pin || !restored.Matches(device))return 32;
            }
            Console.WriteLine("OK code pairing and persistence.");
            void Auth(string key)=>client.DefaultRequestHeaders.Authorization=new("Bearer",key);
            async Task<int> Put(int i,byte[] content)=>(int)(await client.PutAsync("/files/"+i,new ByteArrayContent(content))).StatusCode;
            async Task Begin(){
                Auth(device);
                var r=await client.PostAsJsonAsync("/offer",offer);
                r.EnsureSuccessStatusCode();
                Auth((await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!);
            }
            Auth(receiver.Key);
            if((int)(await client.PostAsJsonAsync("/offer",offer)).StatusCode!=403 || temp.GetFiles().Length!=0)return 21;
            yes=true;
            await Begin();
            if(await Put(0,data)!=200 || await Put(1,data)!=200 || temp.GetFiles("*.png").Length!=2)return 22;
            if(history.Count!=2 || history.Distinct().Count()!=2 || history.Any(path=>!File.Exists(path)))return 51;
            foreach(var file in temp.GetFiles())
                if(!File.ReadAllBytes(file.FullName).AsSpan().SequenceEqual(data))return 23;
            await Begin();
            byte[] changed=(byte[])data.Clone(); changed[^1]^=1;
            if(await Put(0,changed)!=422 || temp.GetFiles().Length!=2)return 24;
            if(history.Count!=2)return 52;
            Console.WriteLine("OK history records only saved files, including collision names, and excludes checksum failures.");
            await Begin();
            await client.DeleteAsync("/session");
            if(!receiver.Current!.Stop.IsCancellationRequested || temp.GetFiles("*.part").Length!=0)return 25;
            var big=new byte[32*1024*1024];data.CopyTo(big,0);
            offer=new Offer(Guid.NewGuid(),true,new[]{new Item("png",big.Length,Convert.ToHexString(SHA256.HashData(big)))});
            await Begin();
            if(await Put(0,big)!=200 || !receiver.Current!.Done)return 26;
            // Header fixtures exercise type dispatch, not media decoding.
            foreach (var ext in new[]{"jpg","jpeg","png","heic","mov","mp4"}) {
                var fixture=ext switch {
                    "png"=>data, "jpeg" or "jpg"=>new byte[]{255,216,255,217},
                    _=>System.Text.Encoding.ASCII.GetBytes("\0\0\0\u0010ftyp"+(ext=="mov"?"qt  ":ext=="heic"?"heic":"mp42")+"\0\0\0\0")
                };
                offer=new Offer(Guid.NewGuid(),true,new[]{new Item(ext,fixture.Length,Convert.ToHexString(SHA256.HashData(fixture)))});
                await Begin();
                if(await Put(0,fixture)!=200)return 27;
            }
            // The test substitutes radio measurements, but uses the actual HTTPS offer path.
            var signal=new Proximity.NearSignal();
            if(signal.Add(1,-38,0) || signal.Add(1,-37,10) || signal.Add(1,-36,500) ||
               signal.Add(1,-49,1000) || !signal.Add(1,-45,2700))return 34;
            if(signal.Add(2,-28,3000) || signal.Add(2,-30,3400) || signal.Add(2,-29,6000) ||
               signal.Add(2,-30,6400) || signal.Add(2,-60,6600) || signal.Add(2,-60,6800) ||
               signal.Add(2,-30,7100) || signal.Add(2,127,7200))return 44;
            var strict=new Proximity.NearSignal(-38);
            for(int j=0;j<20;j++)if(strict.Add(1,-39,j*200))return 45;
            if(strict.Add(1,-38,4000) || strict.Add(1,-38,4200) || !strict.Add(1,-38,4400))return 46;
            byte[] advertised=Convert.FromHexString("F0DEBC9A78563412F0DEBC9A78563412");
            if(!Proximity.ContainsWireUuid(new byte[16].Concat(advertised).ToArray(),advertised) ||
                Proximity.ContainsWireUuid(advertised.AsSpan(1),advertised))return 47;
            yes=false;
            receiver.AutoFolder=()=>temp.FullName;
            bool nearby=false;
            receiver.Near=(id,ct)=>Task.FromResult(nearby && id==offer.Beacon);
            async Task<bool> Denied(string key){
                Auth(key);
                return (int)(await client.PostAsJsonAsync("/offer",offer)).StatusCode==403;
            }
            if(!await Denied(device))return 35;
            offer=offer with { Manual=false,Files=new[]{item} };
            if(!await Denied(device))return 36;
            nearby=true;
            int manualPrompts=prompts;
            Auth(receiver.Key);
            if((int)(await client.PostAsJsonAsync("/offer",offer)).StatusCode!=412 || prompts!=manualPrompts)return 37;
            receiver.AutoFolder=null;
            Auth(device);
            if((int)(await client.PostAsJsonAsync("/offer",offer)).StatusCode!=507 || prompts!=manualPrompts)return 48;
            receiver.AutoFolder=()=>temp.FullName;
            await Begin();
            if(await Put(0,data)!=200 || prompts!=manualPrompts)return 38;
            Console.WriteLine("OK paired near auto, distant denial, Wi-Fi and QR prompt, RSSI filter.");
            yes=true;
            static byte[] Header(string text,int length=64,int offset=0){
                var bytes=new byte[length];
                System.Text.Encoding.ASCII.GetBytes(text).CopyTo(bytes,offset);
                return bytes;
            }
            using var zip=new MemoryStream();
            using(var za=new System.IO.Compression.ZipArchive(zip,System.IO.Compression.ZipArchiveMode.Create,true)){
                using var entry=za.CreateEntry("hello.txt").Open(); entry.Write("hello"u8);
            }
            using var tar=new MemoryStream();
            using(var tw=new System.Formats.Tar.TarWriter(tar,true)){
                tw.WriteEntry(new System.Formats.Tar.UstarTarEntry(System.Formats.Tar.TarEntryType.RegularFile,"hello.txt")
                    {DataStream=new MemoryStream("hello"u8.ToArray())});
            }
            var fixtures=new (string,byte[])[]{
                ("zip",zip.ToArray()),("tar",tar.ToArray()),("iso",Header("CD001",65536,32769)),
                ("xip",Header("xar!")),("7z",new byte[]{55,122,188,175,39,28}.Concat(new byte[26]).ToArray()),
                ("rar",Header("Rar!\x1a\x07\0")),("pdf",Header("%PDF-1.7")),("gif",Header("GIF89a")),
                ("gz",new byte[]{31,139,8}.Concat(new byte[16]).ToArray()),("tgz",new byte[]{31,139,8}.Concat(new byte[16]).ToArray()),
                ("xz",new byte[]{253,55,122,88,90,0}),("bz2",Header("BZh9")),("webp",Header("RIFF1234WEBP")),
                ("avi",Header("RIFF1234AVI ")),("wav",Header("RIFF1234WAVE")),("flac",Header("fLaC")),
                ("mkv",new byte[]{26,69,223,163}.Concat("matroska"u8.ToArray()).ToArray()),
                ("webm",new byte[]{26,69,223,163}.Concat("webm"u8.ToArray()).ToArray()),("zip",zip.ToArray())
            };
            foreach(var bad in new[]{"../bad.zip","CON.zip","D:\\bad.zip","folder/file.zip","bad.exe","a:stream.zip"}){
                if(!FileFormats.FileName(item with {Ext="zip",Name=bad}).StartsWith("NuvioDrop_"))return 39;
            }
            offer=new Offer(Guid.NewGuid(),true,fixtures.Select(x=>new Item(x.Item1,x.Item2.Length,
                Convert.ToHexString(SHA256.HashData(x.Item2)),"Файл."+x.Item1)).ToArray());
            await Begin();
            for(int j=0;j<fixtures.Length;j++){
                var (ext,bytes)=fixtures[j];
                if(await Put(j,bytes)!=200 || !File.ReadAllBytes(Path.Combine(temp.FullName,"Файл."+ext)).AsSpan().SequenceEqual(bytes))return 40;
            }
            if(temp.GetFiles("*.zip").Length!=2)return 41;
            foreach(string ext in new[]{"iso","zip","tar","xip","7z"}){
                offer=new Offer(Guid.NewGuid(),true,new[]{item with {Ext=ext}});
                await Begin();
                if(await Put(0,data)!=422 || temp.GetFiles("*.part").Length!=0)return 42;
            }
            if((offer with {Files=new[]{item with {Ext="../bad"}}}).Valid())return 43;
            var document=zip.ToArray();
            var sha=Convert.ToHexString(SHA256.HashData(document));
            offer=new Offer(Guid.NewGuid(),true,new[]{new Item("docx",document.Length,sha,"Договор.DOCX"),
                new Item("",document.Length,sha,"README")},"android");
            await Begin();
            if(await Put(0,document)!=200 || await Put(1,document)!=200 ||
               receiver.Current!.Manifest.Sender!="Android" ||
               !File.ReadAllBytes(Path.Combine(temp.FullName,"Договор.DOCX")).AsSpan().SequenceEqual(document) ||
               !File.ReadAllBytes(Path.Combine(temp.FullName,"README")).AsSpan().SequenceEqual(document))return 49;
            Console.WriteLine("OK generic documents, extensionless files, safe names, collisions and known headers.");
            await CheckOutgoing(client, receiver, device, oldDevice, temp.FullName, document);
            pairs.Forget();
            if(restored.Matches(device))return 33;
            if(Pairing.Code(receiver).PixelWidth<128)return 28;
            Console.WriteLine("OK: QR rendering and six original extension branches.");
            Console.WriteLine("OK HTTPS: decline, two files, byte equality, checksum failure, cancellation, 32 MiB upload.");
            return 0;
        }catch(Exception e){Console.Error.WriteLine(e);return 20;}
        finally { temp.Delete(true); }
    }

    private static async Task CheckOutgoing(HttpClient client, Receiver receiver, string phone, string other,
        string folder, byte[] document)
    {
        async Task<HttpResponseMessage> Call(string key, HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Authorization = new("Bearer", key);
            if (body != null) request.Content = JsonContent.Create(body);
            return await client.SendAsync(request);
        }
        const string ready = "/pull/open";
        var profile = new { name = "Test Android", platform = "android" };
        void Check(bool success, string text)
        {
            if (!success) throw new InvalidOperationException("Reverse transfer: " + text);
        }
        using var qr = await Call(receiver.Key, HttpMethod.Post, ready, profile);
        Check(qr.StatusCode == HttpStatusCode.Unauthorized, "temporary QR key could open the outbox");
        using var phoneReady = await Call(phone, HttpMethod.Post, ready, profile);
        phoneReady.EnsureSuccessStatusCode();
        string empty = Path.Combine(folder, "empty");
        File.WriteAllBytes(empty, []);
        var files = await Outbox.Prepare([Path.Combine(folder, "Договор.DOCX"), empty], default);
        receiver.Outgoing.Offer(receiver.Outgoing.Phones().Single(), files);
        using var polled = await Call(phone, HttpMethod.Post, ready, profile);
        var json = await polled.Content.ReadFromJsonAsync<JsonElement>();
        var offer = json.GetProperty("offer");
        string path = "/pull/" + offer.GetProperty("id").GetString();
        Check(offer.GetProperty("files")[0].GetProperty("name").GetString() == "Договор.DOCX", "filename missing");
        using var premature = await Call(phone, HttpMethod.Get, path + "/0");
        Check(premature.StatusCode == HttpStatusCode.Conflict, "a file was served before approval");
        using var outsider = await Call(other, HttpMethod.Post, path + "/accept");
        Check(outsider.StatusCode == HttpStatusCode.NotFound, "another paired phone can accept the offer");
        using var accepted = await Call(phone, HttpMethod.Post, path + "/accept");
        accepted.EnsureSuccessStatusCode();
        using var earlyReceipt = await Call(phone, HttpMethod.Post, path + "/0/saved");
        Check(earlyReceipt.StatusCode == HttpStatusCode.Conflict, "a file was marked saved before downloading");
        using var first = await Call(phone, HttpMethod.Get, path + "/0");
        first.EnsureSuccessStatusCode();
        Check((await first.Content.ReadAsByteArrayAsync()).SequenceEqual(document), "DOCX bytes differ");
        using var receipt = await Call(phone, HttpMethod.Post, path + "/0/saved");
        receipt.EnsureSuccessStatusCode();
        using var retry = await Call(phone, HttpMethod.Post, path + "/0/saved");
        retry.EnsureSuccessStatusCode();
        using var second = await Call(phone, HttpMethod.Get, path + "/1");
        second.EnsureSuccessStatusCode();
        Check((await second.Content.ReadAsByteArrayAsync()).Length == 0, "empty file was not preserved");
        using var done = await Call(phone, HttpMethod.Post, path + "/1/saved");
        done.EnsureSuccessStatusCode();
        Check(receiver.Outgoing.Current?.Done == true, "desktop did not receive both receipts");
        receiver.Outgoing.Offer(receiver.Outgoing.Phones().Single(), files);
        var active = receiver.Outgoing.Current!;
        string again = "/pull/" + active.Id;
        using var cancel = await Call(phone, HttpMethod.Delete, again);
        cancel.EnsureSuccessStatusCode();
        Check(!active.Running, "cancellation did not stop the offer");
        Console.WriteLine("OK outbound HTTPS: encrypted paired-only delivery, approval, DOCX and empty file, repeated receipt, cancel.");
    }
}
