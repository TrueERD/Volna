using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Volna;

internal sealed class Rejected(int code) : Exception
{
    public int Code => code;
}

// The pipe is local to the Discord desktop app. No login, network API or access token.
internal sealed class DiscordPipe : IDisposable
{
    private readonly NamedPipeClientStream stream;
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly CancellationTokenSource stop = new();
    private readonly Channel<(string? Event, string? Nonce)> replies =
        Channel.CreateBounded<(string?, string?)>(32);
    private readonly Task reader;
    public bool Closed => reader.IsCompleted;

    private DiscordPipe(NamedPipeClientStream pipe)
    {
        stream = pipe;
        reader = ReadLoopAsync(stop.Token);
    }

    public static async Task<DiscordPipe?> OpenAsync(string id, string prefix, CancellationToken token)
    {
        for (int i = 0; i < 10; i++)
        {
            token.ThrowIfCancellationRequested();
            var stream = new NamedPipeClientStream(".", prefix + i, PipeDirection.InOut, PipeOptions.Asynchronous);
            try { await stream.ConnectAsync(55, token); }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                stream.Dispose();
                continue;
            }
            catch { stream.Dispose(); throw; }
            var connection = new DiscordPipe(stream);
            try
            {
                await connection.SendAsync(0, JsonSerializer.SerializeToUtf8Bytes(new { v = 1, client_id = id }), token);
                await connection.ConfirmAsync(null, token);
                return connection;
            }
            catch { connection.Dispose(); throw; }
        }
        return null;
    }

    public async Task SetAsync(Presence? presence, CancellationToken token)
    {
        Dictionary<string, object>? activity = null;
        if (presence != null)
        {
            activity = new()
            {
                ["type"] = 2, // Listening
                ["details"] = presence.Title,
                ["status_display_type"] = presence.Name == null ? 2 : 0
            };
            if (presence.Name != null) activity["name"] = presence.Name;
            if (presence.ArtworkUrl != null)
                activity["assets"] = new { large_image = presence.ArtworkUrl, large_text = presence.Title };
            if (presence.Artist != "") activity["state"] = presence.Artist;
            if (presence.Start != null && presence.End != null)
                activity["timestamps"] = new { start = presence.Start, end = presence.End };
        }
        string nonce = Guid.NewGuid().ToString();
        var command = new { cmd = "SET_ACTIVITY", args = new { pid = Environment.ProcessId, activity }, nonce };
        await SendAsync(1, JsonSerializer.SerializeToUtf8Bytes(command), token);
        await ConfirmAsync(nonce, token);
    }

    private async Task ConfirmAsync(string? nonce, CancellationToken token)
    {
        while (true)
        {
            var reply = await replies.Reader.ReadAsync(token);
            if (nonce == null ? reply.Event == "READY" : reply.Nonce == nonce) return;
        }
    }

    private async Task SendAsync(int op, byte[] payload, CancellationToken token)
    {
        byte[] frame = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, op);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), payload.Length);
        payload.CopyTo(frame, 8);
        await writer.WaitAsync(token);
        try { await stream.WriteAsync(frame, token); }
        finally { writer.Release(); }
    }

    private async Task ReadLoopAsync(CancellationToken token)
    {
        try
        {
            byte[] header = new byte[8];
            while (true)
            {
                await stream.ReadExactlyAsync(header, token);
                int op = BinaryPrimitives.ReadInt32LittleEndian(header);
                int size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
                if (size is < 0 or > 1024 * 1024) throw new InvalidDataException();
                byte[] body = new byte[size];
                await stream.ReadExactlyAsync(body, token);
                if (op == 3) { await SendAsync(4, body, token); continue; }
                if (op == 4) continue;
                if (op is not (1 or 2) || size == 0) throw new IOException();
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var evt = root.TryGetProperty("evt", out var e) ? e.GetString() : null;
                if (op == 2 || evt == "ERROR")
                {
                    var error = root.TryGetProperty("data", out var data) ? data : root;
                    int code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out int v) ? v : 0;
                    throw new Rejected(code);
                }
                var nonce = root.TryGetProperty("nonce", out var n) ? n.GetString() : null;
                if ((evt == "READY" || nonce != null) && !replies.Writer.TryWrite((evt, nonce)))
                    throw new InvalidDataException();
            }
        }
        catch (Exception ex) { replies.Writer.TryComplete(ex); }
    }

    public void Dispose()
    {
        stop.Cancel();
        stream.Dispose();
        stop.Dispose();
    }
}

internal enum Link { Off, Connecting, Missing, Ready, Sent, Rejected, Error }

// A single worker owns the pipe. Newer playback snapshots replace queued ones during connection attempts.
internal sealed class DiscordBridge(Action<Link> report, string prefix = "discord-ipc-")
{
    private readonly Channel<(string id, Presence? activity)> changes =
        Channel.CreateBounded<(string, Presence?)>(new BoundedChannelOptions(1)
        { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private DiscordPipe? pipe;
    private string currentId = "";
    private Presence? last;
    private long retryAt, sendAt;
    private Link status = Link.Off;
    private void SetStatus(Link value)
    {
        if (value == status) return;
        status = value;
        report(value);
    }

    public void Update(string enabledId, Song? song) =>
        changes.Writer.TryWrite((enabledId, Presence.From(song)));

    public void Finish()
    {
        Update("", null);
        changes.Writer.TryComplete();
    }

    public async Task RunAsync()
    {
        try
        {
            await foreach (var request in changes.Reader.ReadAllAsync())
                await SyncAsync(request.id, request.activity);
        }
        finally { await DisconnectAsync(); }
    }

    private async Task SyncAsync(string id, Presence? desired)
    {
        if (!Settings.ValidId(id)) id = "";
        if (id != currentId)
        {
            await DisconnectAsync();
            currentId = id;
            retryAt = sendAt = 0;
        }
        if (id == "") { SetStatus(Link.Off); return; }
        if (Environment.TickCount64 < retryAt) return;
        try
        {
            if (pipe?.Closed == true) await DisconnectAsync();
            if (pipe == null)
            {
                if (status != Link.Missing) SetStatus(Link.Connecting);
                using var connect = new CancellationTokenSource(3000);
                pipe = await DiscordPipe.OpenAsync(id, prefix, connect.Token);
                if (pipe == null) { Delay(Link.Missing, 4000); return; }
                if (changes.Reader.TryPeek(out _)) return;
            }
            if (desired == null ? last != null : !desired.Matches(last))
            {
                if (desired != null && Environment.TickCount64 < sendAt) return;
                using var timeout = new CancellationTokenSource(2200);
                await pipe.SetAsync(desired, timeout.Token);
                last = desired;
                sendAt = desired == null ? 0 : Environment.TickCount64 + 2000;
            }
            SetStatus(last == null ? Link.Ready : Link.Sent);
        }
        catch (Exception e)
        {
            await DisconnectAsync();
            bool rejected = e is Rejected || e.InnerException is Rejected;
            Delay(rejected ? Link.Rejected : Link.Error, rejected ? 15000 : 4000);
        }
    }

    private void Delay(Link reason, int ms)
    {
        retryAt = Environment.TickCount64 + ms;
        SetStatus(reason);
    }

    private async Task DisconnectAsync()
    {
        if (pipe != null)
        {
            if (last != null && !pipe.Closed)
            {
                using var timeout = new CancellationTokenSource(750);
                try { await pipe.SetAsync(null, timeout.Token); }
                catch { /* Closing the pipe also releases the process activity. */ }
            }
            pipe.Dispose();
            pipe = null;
        }
        last = null;
        sendAt = 0;
    }
}
