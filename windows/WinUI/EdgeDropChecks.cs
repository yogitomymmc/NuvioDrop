using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NuvioDrop.Windows;

namespace NuvioDrop.Desktop;

internal static class EdgeDropChecks
{
    internal static async Task<int> Run()
    {
        var temporary=Directory.CreateTempSubdirectory("NuvioEdgeCheck-");
        try
        {
            void Check(bool value,string label) {if(!value) throw new IOException(label);}
            void Rejected(string[] paths) {try {EdgeDropPolicy.Files(paths);} catch(IOException) {return;}throw new IOException("Invalid drop was accepted.");}
            var source=Path.Combine(temporary.FullName,"sample.docx");
            byte[] data=Enumerable.Range(0,4096).Select(i=>(byte)(i%251)).ToArray();
            await File.WriteAllBytesAsync(source,data);
            Check(EdgeDropPolicy.Files([source,Path.Combine(temporary.FullName,".","sample.docx")]).Length==1,"Duplicate drop.");
            Rejected([]);Rejected([temporary.FullName]);Rejected([Path.Combine(temporary.FullName,"missing.txt")]);
            var many=Enumerable.Range(0,501).Select(i=>Path.Combine(temporary.FullName,$"{i}.zip")).ToArray();
            foreach(var path in many) await File.WriteAllTextAsync(path,"");
            Check(EdgeDropPolicy.Files(many[..500]).Length==500,"500-file boundary.");Rejected(many);
            Check(EdgeDropPolicy.AtEdge(new Point(-1920,200),new Rectangle(-1920,0,1920,1080),8),"Negative monitor coordinates.");
            Check(!EdgeDropPolicy.AtEdge(new Point(-1910,200),new Rectangle(-1920,0,1920,1080),8),"Edge activation width.");
            Check(!EdgeDropPolicy.Dragged(new Point(3,3),new Point(4,4),new Size(4,4)),"A click must not activate dragging.");
            bool choice=false;
            var a=new ReadyPhone("a","Phone A",long.MaxValue);var b=new ReadyPhone("b","Phone B",long.MaxValue);
            Check(EdgeDropPolicy.AutoPhone([a,b],ref choice)==null && EdgeDropPolicy.AutoPhone([a],ref choice)==null,"Multiple recipients must retain explicit choice.");
            choice=false;Check(EdgeDropPolicy.AutoPhone([a],ref choice)==a,"One ready recipient should be automatic.");

            using(var normal=EdgeDropVisual.Render(new Size(322,470),1,235,1,1,3))
            {
                Check(normal.GetPixel(321,4).A==0,"Desktop outside the card must be transparent to pointer input.");
                Check(normal.GetPixel(0,4).A>0 && normal.GetPixel(40,235).A>240,"Edge and card must remain valid drop targets.");
            }
            using(var scaled=EdgeDropVisual.Render(new Size(644,940),2,235,1,1,3))
                Check(scaled.GetPixel(642,8).A==0 && scaled.GetPixel(80,470).A>240,"High-DPI drop surface.");

            string? hostError=null;
            using(var host=new EdgeDropMonitor(_=>{},error=>hostError=error,verifyVisible:true))
            {
                for(int i=0;i<30 && !host.Ready && hostError==null;i++) await Task.Delay(100);
                Check(host.Ready && hostError==null,hostError ?? "Native OLE target initialization.");
            }
            var pairs=new PairStore(Path.Combine(temporary.FullName,"trust"));
            string key=TransferSession.Secret();
            await using var receiver=new Receiver(IPAddress.Loopback,(_,_)=>Task.FromResult<string?>(null),_=>{},pairs);
            pairs.Remember(PairStore.Hash(key));
            await receiver.StartAsync();
            using var client=new HttpClient(new HttpClientHandler{ServerCertificateCustomValidationCallback=(_,cert,_,_)=>cert?.GetCertHashString(HashAlgorithmName.SHA256)==receiver.Pin}){BaseAddress=new Uri(receiver.Url)};
            client.DefaultRequestHeaders.Authorization=new("Bearer",key);
            async Task Register() {using var answer=await client.PostAsJsonAsync("/pull/open",new{Name="Test phone",Platform="android"});answer.EnsureSuccessStatusCode();}
            string? problem=null;
            using(var noPhone=new CancellationTokenSource(450))
                await EdgeSendWindow.Send(receiver,[source],error=>problem=error,noPhone.Token).WaitAsync(TimeSpan.FromSeconds(5));
            Check(receiver.Outgoing.Current==null && problem==null,"Cancel while waiting for a phone.");
            await Register();
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ui=EdgeSendWindow.Send(receiver,[source],error=>problem=error,deadline.Token);
            string? id=null;
            for(int i=0;i<80 && id==null;i++)
            {
                using var answer=await client.PostAsJsonAsync("/pull/open",new{Name="Test phone",Platform="android"});answer.EnsureSuccessStatusCode();
                var json=await answer.Content.ReadFromJsonAsync<JsonElement>();
                if(json.GetProperty("offer").ValueKind!=JsonValueKind.Null) id=json.GetProperty("offer").GetProperty("id").GetString();
                else await Task.Delay(100);
            }
            Check(id!=null,"The edge UI did not offer to the ready phone.");
            using(var accept=await client.PostAsync($"/pull/{id}/accept",null)) accept.EnsureSuccessStatusCode();
            byte[] received=await client.GetByteArrayAsync($"/pull/{id}/0");
            Check(received.SequenceEqual(data),"The edge transfer changed bytes.");
            using(var saved=await client.PostAsync($"/pull/{id}/0/saved",null)) saved.EnsureSuccessStatusCode();
            await ui.WaitAsync(TimeSpan.FromSeconds(5));
            Check(receiver.Outgoing.Current?.Done==true && problem==null,"The edge transfer did not complete.");
            Check((await File.ReadAllBytesAsync(source)).SequenceEqual(data),"The original file was changed.");
            string second=TransferSession.Secret();pairs.Remember(PairStore.Hash(second));
            client.DefaultRequestHeaders.Authorization=new("Bearer",second);await Register();
            var previous=receiver.Outgoing.Current;
            using(var multiple=new CancellationTokenSource(700))
                await EdgeSendWindow.Send(receiver,[source],error=>problem=error,multiple.Token).WaitAsync(TimeSpan.FromSeconds(5));
            Check(receiver.Outgoing.Current==previous,"The edge UI selected a recipient without a choice.");
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"edge-test-result.txt"),"PASS transparent hit surface at 100% and 200% DPI, native layered OLE target, local drop validation, cancellation, recipient choice, actual HTTPS send and original preservation.");
            return 0;
        }
        catch(Exception error)
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"edge-test-result.txt"),error.ToString());return 1;
        }
        finally {temporary.Delete(true);}
    }
}
