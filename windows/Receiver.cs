using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace NuvioDrop.Windows;

internal sealed class Receiver : IAsyncDisposable
{
    readonly WebApplication web;
    readonly X509Certificate2 certificate;
    readonly Func<Offer,CancellationToken,Task<string?>> confirm;
    readonly Action<TransferSession> started;
    internal readonly string Key=TransferSession.Secret();
    internal string Pin=>certificate.GetCertHashString(HashAlgorithmName.SHA256);
    internal string Url=>web.Urls.Single();
    internal volatile TransferSession? Current;
    internal readonly Outbox Outgoing;
    readonly SemaphoreSlim pending=new(1,1);
    readonly PairStore? store;
    internal Func<string,CancellationToken,Task<bool>>? Compare;
    long nextPair;
    internal Func<Guid,CancellationToken,Task<bool>> Near=Proximity.Wait;
    internal volatile bool NearbyAvailable=true;
    internal Func<string?>? AutoFolder;
    internal Receiver(IPAddress address,Func<Offer,CancellationToken,Task<string?>> approve,Action<TransferSession> start,PairStore? pairs=null)
    {
        confirm=approve; started=start; store=pairs;
        using var rsa=RSA.Create(2048);
        var req=new CertificateRequest("CN=NuvioDrop",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var san=new SubjectAlternativeNameBuilder(); san.AddIpAddress(address);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") },false));
        using var cert=req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),DateTimeOffset.UtcNow.AddDays(180));
        certificate=store?.Identity(address,cert) ?? X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx),null);
        var builder=WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath=AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>{
            k.AddServerHeader=false;
            k.Limits.MaxConcurrentConnections=12;
            k.Limits.MaxRequestBodySize=1048576;
            k.Listen(address,0,l=>l.UseHttps(certificate));
        });
        web=builder.Build();
        web.Use(async (context,next)=>{
            var remote=context.Connection.RemoteIpAddress;
            if(remote==null || !(IPAddress.IsLoopback(address) ? IPAddress.IsLoopback(remote) : Local(remote))) {
                context.Response.StatusCode=403;
                return;
            }
            await next(context);
        });
        web.MapPost("/pair",(Func<HttpContext,Task<IResult>>)Pair);
        web.MapPost("/offer", (Func<HttpContext,Task<IResult>>)Accept);
        web.MapPut("/files/{index:int}", (HttpContext ctx,int index)=>Upload(ctx,index));
        web.MapDelete("/session",(HttpContext ctx)=>{
            var s=Current;
            if(s==null || !Authorized(ctx,s.Token)) return Results.Unauthorized();
            s.Stop.Cancel(); return Results.Ok();
        });
        web.MapGet("/status",(HttpContext ctx)=>{
            var s=Current;
            if(s==null || s.Stop.IsCancellationRequested || !Authorized(ctx,s.Token)) return Results.Unauthorized();
            return Results.Ok(new { saved=s.Next, progress=s.Fraction });
        });
        Outgoing = new Outbox(web, store, () => inboundPending || Current is { Done: false } active &&
            !active.Stop.IsCancellationRequested);
    }
    static bool Local(IPAddress ip)
    {
        var b=ip.MapToIPv4().GetAddressBytes();
        return b[0]==10 || b[0]==192 && b[1]==168 || b[0]==172 && b[1]>=16 && b[1]<=31;
    }
    internal Task StartAsync()=>web.StartAsync();
    static bool Authorized(HttpContext ctx,string key) =>
        ctx.Request.Headers.Authorization.ToString()=="Bearer "+key;
    record PairRequest(string Verifier);
    async Task<IResult> Pair(HttpContext ctx)
    {
        if(store==null || Compare==null || !ctx.Request.HasJsonContentType())return Results.BadRequest();
        if(!await pending.WaitAsync(0))return Results.Conflict();
        try {
            if(Current is { Done:false } old && !old.Stop.IsCancellationRequested)return Results.Conflict();
            if(Environment.TickCount64<nextPair)return Results.StatusCode(429);
            var body=await ctx.Request.ReadFromJsonAsync<PairRequest>(ctx.RequestAborted);
            if(body?.Verifier is not {Length:64} v || !v.All(Uri.IsHexDigit))return Results.BadRequest();
            nextPair=Environment.TickCount64+4000;
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted,web.Lifetime.ApplicationStopping);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            if(!await Compare(PairStore.Code(Pin,v),timeout.Token) || timeout.IsCancellationRequested)
                return Results.StatusCode(403);
            store.Remember(v);
            return Results.Ok();
        }catch(JsonException){return Results.BadRequest();}
        catch(OperationCanceledException){return Results.StatusCode(408);}
        finally {pending.Release();}
    }
    private volatile bool inboundPending;
    async Task<IResult> Accept(HttpContext ctx)
    {
        string auth=ctx.Request.Headers.Authorization.ToString();
        bool paired=auth.StartsWith("Bearer ",StringComparison.Ordinal) && store?.Matches(auth[7..])==true;
        if(!paired && !Authorized(ctx,Key))
            return Results.Unauthorized();
        if(!await pending.WaitAsync(0)) return Results.Conflict();
        inboundPending = true;
        try
        {
            if(Outgoing.Current?.Running == true || Current is { Done:false } old && !old.Stop.IsCancellationRequested)
                return Results.Conflict();
            if(!ctx.Request.HasJsonContentType()) return Results.BadRequest();
            var offer=await ctx.Request.ReadFromJsonAsync<Offer>(ctx.RequestAborted);
            if(offer==null || !offer.Valid()) return Results.BadRequest();
            if(!offer.Manual && !paired) return Results.StatusCode(412);
            using var limit=CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted,web.Lifetime.ApplicationStopping);
            limit.CancelAfter(TimeSpan.FromSeconds(80));
            string? folder;
            if(!offer.Manual){
                if(!NearbyAvailable) return Results.StatusCode(503);
                try { if(!await Near(offer.Beacon,limit.Token)) return Results.StatusCode(403); }
                catch(OperationCanceledException){ throw; }
                catch(Exception){ return Results.StatusCode(403); }
                if(store?.Matches(auth[7..])!=true) return Results.Unauthorized();
                folder=AutoFolder?.Invoke();
                if(folder==null) return Results.StatusCode(507);
            } else {
                if(paired && store?.Matches(auth[7..])!=true) return Results.Unauthorized();
                folder=await confirm(offer,limit.Token);
            }
            if(folder==null || limit.IsCancellationRequested) return Results.StatusCode(403);
            if(!Directory.Exists(folder) || new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace<offer.Total)
                return Results.StatusCode(507);
            var active=new TransferSession(offer,folder);
            Current=active;
            started(active);
            return Results.Ok(new { token=active.Token });
        }
        catch(JsonException){ return Results.BadRequest(); }
        catch(OperationCanceledException){return Results.StatusCode(408);}
        catch(IOException){return Results.StatusCode(507);}
        finally { inboundPending = false; pending.Release(); }
    }
    async Task<IResult> Upload(HttpContext ctx,int index)
    {
        var s=Current;
        if(s==null || s.Stop.IsCancellationRequested || !Authorized(ctx,s.Token)) return Results.Unauthorized();
        if(Interlocked.Exchange(ref s.Busy,1)!=0) return Results.Conflict();
        try
        {
            if(s.Done || s.Next!=index) return Results.Conflict();
            long expected=s.Manifest.Files[index].Size;
            if(ctx.Request.ContentLength!=expected) return Results.BadRequest();
            var limit=ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if(limit!=null && !limit.IsReadOnly) limit.MaxRequestBodySize=expected;
            if(!await s.SaveAsync(ctx.Request.Body,ctx.RequestAborted)){
                s.Stop.Cancel(); return Results.UnprocessableEntity();
            }
            return Results.Ok(new { saved=s.Next });
        }
        catch(OperationCanceledException){s.Stop.Cancel();return Results.StatusCode(409);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){
            s.Stop.Cancel(); return Results.StatusCode(507);
        }
        finally { Volatile.Write(ref s.Busy,0); }
    }
    public async ValueTask DisposeAsync()
    {
        Current?.Stop.Cancel();
        Outgoing.Dispose();
        await web.DisposeAsync();
        certificate.Dispose();
    }
}
