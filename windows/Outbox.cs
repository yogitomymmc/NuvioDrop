using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace NuvioDrop.Windows;

internal sealed record ReadyPhone(string Id, string Name, long Until);
internal sealed record OutboundFile(string Path, DateTime Modified, Item Item);

internal sealed class OutboundTransfer(string phone, OutboundFile[] files)
{
    internal readonly string Id = Guid.NewGuid().ToString("N");
    internal readonly OutboundFile[] Files = files;
    internal readonly string Name = phone;
    internal readonly CancellationTokenSource Stop = new(TimeSpan.FromHours(6));
    internal readonly CancellationTokenSource Idle = new(TimeSpan.FromMinutes(2));
    internal readonly Stopwatch Clock = new();
    internal readonly long Total = files.Sum(file => file.Item.Size);
    internal int Next, ReadIndex = -1;
    internal long Bytes, ConfirmedBytes;
    internal bool Reading;
    internal bool Done => Volatile.Read(ref Next) == Files.Length;
    internal bool Running => !Done && !Stop.IsCancellationRequested && !Idle.IsCancellationRequested;
    internal bool Accepted => Clock.IsRunning;
    internal double Fraction => Done ? 1 : Math.Min(.999, Interlocked.Read(ref Bytes) / (double)Math.Max(1, Total));
    internal double Speed => Interlocked.Read(ref Bytes) / 1048576d / Math.Max(.1, Clock.Elapsed.TotalSeconds - 4.8);
}

internal sealed class Outbox : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, ReadyPhone> phones = new();
    private readonly PairStore? pairs;
    private readonly Func<bool> receiving;
    private OutboundTransfer? current;
    private string? target;
    private bool closed;
    internal event Action<OutboundTransfer>? Started;

    internal Outbox(WebApplication web, PairStore? pairs, Func<bool> receiving)
    {
        this.pairs = pairs;
        this.receiving = receiving;
        web.MapPost("/pull/open", (Func<HttpContext, Task<IResult>>)Open);
        web.MapDelete("/pull/open", (HttpContext ctx) => WithPhone(ctx, Leave));
        web.MapPost("/pull/{id}/accept", (HttpContext ctx, string id) => WithTransfer(ctx, id, Accept));
        web.MapDelete("/pull/{id}", (HttpContext ctx, string id) => WithTransfer(ctx, id, Cancel));
        web.MapPost("/pull/{id}/{index:int}/saved",
            (HttpContext ctx, string id, int index) => WithTransfer(ctx, id, s => Saved(s, index)));
        web.MapGet("/pull/{id}/{index:int}", (HttpContext ctx, string id, int index) => Download(ctx, id, index));
    }

    internal OutboundTransfer? Current { get { lock (gate) return current; } }

    internal ReadyPhone[] Phones()
    {
        lock (gate)
        {
            long now = Environment.TickCount64;
            foreach (var id in phones.Where(entry => entry.Value.Until <= now).Select(entry => entry.Key).ToArray())
                phones.Remove(id);
            return phones.Values.OrderBy(phone => phone.Name).ToArray();
        }
    }

    internal static async Task<OutboundFile[]> Prepare(string[] paths, CancellationToken token)
    {
        if (paths.Length is < 1 or > 500) throw new IOException("Выберите от 1 до 500 файлов.");
        var files = new List<OutboundFile>(paths.Length);
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            await using var input = File.OpenRead(path);
            string name = Path.GetFileName(path);
            if (name.Length > 255 || input.Length > 64L << 30)
                throw new IOException($"Файл не подходит для отправки: {name}");
            long size = input.Length;
            DateTime stamp = File.GetLastWriteTimeUtc(input.SafeFileHandle);
            var hash = await SHA256.HashDataAsync(input, token);
            if (input.Position != size || File.GetLastWriteTimeUtc(input.SafeFileHandle) != stamp)
                throw new IOException($"Файл изменился во время подготовки: {name}");
            string ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
            files.Add(new OutboundFile(path, stamp, new Item(ext, size, Convert.ToHexString(hash), name)));
        }
        return files.ToArray();
    }

    internal void Offer(ReadyPhone phone, OutboundFile[] files)
    {
        lock (gate)
        {
            if (closed || receiving() || current?.Running == true) throw new IOException("NuvioDrop уже передаёт файлы.");
            if (!phones.TryGetValue(phone.Id, out var ready) || ready.Until <= Environment.TickCount64)
                throw new IOException("Откройте приём на телефоне и попробуйте снова.");
            target = phone.Id;
            current = new OutboundTransfer(ready.Name, files);
        }
    }

    private string? Phone(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        string header = ctx.Request.Headers.Authorization.ToString();
        if (header.Length != 71 || !header.StartsWith("Bearer ", StringComparison.Ordinal)) return null;
        string key = header[7..];
        return pairs?.Matches(key) == true ? PairStore.Hash(key) : null;
    }

    private sealed record Registration(string? Name, string? Platform);
    private async Task<IResult> Open(HttpContext ctx)
    {
        string? who = Phone(ctx);
        if (who == null) return Results.Unauthorized();
        if (!ctx.Request.HasJsonContentType() || ctx.Request.ContentLength is 0 or > 1024)
            return Results.BadRequest();
        var limit = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 1024;
        try
        {
            var registration = await ctx.Request.ReadFromJsonAsync<Registration>(ctx.RequestAborted);
            if (registration?.Platform is not ("android" or "ios") || registration.Name is not { Length: >0 and <=64 } name ||
                name.Any(char.IsControl) || string.IsNullOrWhiteSpace(name)) return Results.BadRequest();
            lock (gate)
            {
                if (closed) return Results.StatusCode(503);
                Phones();
                if (!phones.ContainsKey(who) && phones.Count >= 16) return Results.Conflict();
                phones[who] = new ReadyPhone(who, name, Environment.TickCount64 + 12_000);
                if (target == who && current is { Accepted: false, Running: true } s)
                    return Results.Ok(new { offer = new { s.Id, files = s.Files.Select(file => file.Item).ToArray() } });
                return Results.Ok(new { offer = (object?)null });
            }
        }
        catch (Exception error) when (error is JsonException or BadHttpRequestException) { return Results.BadRequest(); }
    }

    private IResult WithPhone(HttpContext ctx, Func<string, IResult> action)
    {
        var who = Phone(ctx);
        if (who == null) return Results.Unauthorized();
        lock (gate) return closed ? Results.StatusCode(503) : action(who);
    }

    private IResult WithTransfer(HttpContext ctx, string id, Func<OutboundTransfer, IResult> action) =>
        WithPhone(ctx, who => target == who && current is { } transfer && transfer.Id == id
            ? action(transfer) : Results.NotFound());

    private IResult Leave(string who)
    {
        phones.Remove(who);
        if (target == who && current is { Running: true } transfer) transfer.Stop.Cancel();
        return Results.Ok();
    }

    private IResult Accept(OutboundTransfer transfer)
    {
        if (!transfer.Running || receiving()) return Results.Conflict();
        if (!transfer.Accepted)
        {
            transfer.Clock.Start();
            transfer.Idle.CancelAfter(TimeSpan.FromMinutes(2));
            Started?.Invoke(transfer);
        }
        return Results.Ok();
    }

    private static IResult Cancel(OutboundTransfer transfer)
    {
        if (!transfer.Done) transfer.Stop.Cancel();
        return Results.Ok();
    }

    private static IResult Saved(OutboundTransfer transfer, int index)
    {
        if (!transfer.Accepted || index < 0 || index >= transfer.Files.Length) return Results.Conflict();
        if (index < transfer.Next) return Results.Ok(new { saved = transfer.Next });
        if (!transfer.Running || index != transfer.Next || transfer.ReadIndex != index) return Results.Conflict();
        transfer.ConfirmedBytes += transfer.Files[index].Item.Size;
        Interlocked.Exchange(ref transfer.Bytes, transfer.ConfirmedBytes);
        transfer.Next++;
        if (transfer.Done)
        {
            transfer.Idle.CancelAfter(Timeout.Infinite);
            transfer.Stop.CancelAfter(Timeout.Infinite);
        }
        else transfer.Idle.CancelAfter(TimeSpan.FromMinutes(2));
        return Results.Ok(new { saved = transfer.Next });
    }

    private async Task Download(HttpContext ctx, string id, int index)
    {
        string? who = Phone(ctx);
        if (who == null) { ctx.Response.StatusCode = 401; return; }
        OutboundTransfer transfer;
        long baseline;
        lock (gate)
        {
            if (closed || target != who || current is not { } batch || batch.Id != id)
            {
                ctx.Response.StatusCode = 404;
                return;
            }
            if (!batch.Running || !batch.Accepted || batch.Reading || batch.Next != index)
            {
                ctx.Response.StatusCode = 409;
                return;
            }
            transfer = batch;
            baseline = batch.ConfirmedBytes;
            transfer.Reading = true;
            transfer.ReadIndex = -1;
        }
        var file = transfer.Files[index];
        using var joined = CancellationTokenSource.CreateLinkedTokenSource(
            ctx.RequestAborted, transfer.Stop.Token, transfer.Idle.Token);
        var token = joined.Token;
        try
        {
            await using var source = File.OpenRead(file.Path);
            if (source.Length != file.Item.Size || File.GetLastWriteTimeUtc(source.SafeFileHandle) != file.Modified)
            {
                ctx.Response.StatusCode = 409;
                transfer.Stop.Cancel();
                return;
            }
            ctx.Response.ContentType = "application/octet-stream";
            ctx.Response.ContentLength = file.Item.Size;
            long count = 0;
            byte[] buffer = new byte[131072];
            while (count < file.Item.Size)
            {
                int n = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, file.Item.Size - count)), token);
                if (n == 0) throw new IOException("Файл изменился во время передачи.");
                if (count + n == file.Item.Size) lock (gate) transfer.ReadIndex = index;
                await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, n), token);
                count += n;
                lock (gate) if (transfer.Next == index)
                {
                    Interlocked.Exchange(ref transfer.Bytes, baseline + count);
                    transfer.Idle.CancelAfter(TimeSpan.FromMinutes(2));
                }
            }
            if (count == 0) lock (gate) transfer.ReadIndex = index;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            if (!ctx.Response.HasStarted) { ctx.Response.ContentLength = null; ctx.Response.StatusCode = 409; }
            else ctx.Abort();
            lock (gate) if (transfer.Next == index) transfer.ReadIndex = -1;
        }
        finally { lock (gate) transfer.Reading = false; }
    }

    public void Dispose()
    {
        lock (gate)
        {
            closed = true;
            current?.Stop.Cancel();
            current?.Idle.CancelAfter(Timeout.Infinite);
            phones.Clear();
        }
    }
}
