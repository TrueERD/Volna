using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Volna;

internal static class EntryPoint
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length != 0 && args[0].StartsWith("chrome-extension://", StringComparison.Ordinal))
        {
            if (args[0] != ChromeLink.Origin) return 2;
            return ChromeLink.Relay(Console.OpenStandardInput(), ChromeLink.Pipe);
        }
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}

internal static class ChromeLink
{
    internal const string Origin = "chrome-extension://ijphcihhlnmkonfjfbndhaonjbceboam/";
    internal const string Host = "com.volna.soundcloud";
    private const string Key = @"Software\Google\Chrome\NativeMessagingHosts\" + Host;
    internal static string Pipe => "Volna.SoundCloud." + Process.GetCurrentProcess().SessionId;
    private static string Root => Path.GetDirectoryName(Settings.DefaultPath)!;
    internal static string Folder => Path.Combine(Root, "Chrome");
    private static string Manifest => Path.Combine(Root, Host + ".json");

    public static bool Installed
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(Key);
                return key?.GetValue(null) as string == Manifest && File.Exists(Manifest);
            }
            catch { return false; }
        }
    }

    internal static void Export(string folder, string manifest, string executable)
    {
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "manifest.json", "worker.js", "player.js" })
        {
            using var input = typeof(ChromeLink).Assembly.GetManifestResourceStream("Volna.Chrome." + name)
                ?? throw new InvalidDataException(name);
            using var file = File.Create(Path.Combine(folder, name));
            input.CopyTo(file);
        }
        File.WriteAllText(manifest, JsonSerializer.Serialize(new
        {
            name = Host, description = "Волна · SoundCloud", path = executable,
            type = "stdio", allowed_origins = new[] { Origin }
        }));
    }

    // Only the explicit setup button writes a per-user Chrome host registration.
    public static void Install()
    {
        Export(Folder, Manifest, Environment.ProcessPath!);
        using var key = Registry.CurrentUser.CreateSubKey(Key);
        key.SetValue("", Manifest, RegistryValueKind.String);
    }

    public static void Uninstall()
    {
        if (!Installed) return;
        using var key = Registry.CurrentUser.OpenSubKey(Key, true);
        if (key?.GetValue(null) as string == Manifest) key.DeleteValue("", false);
    }

    private const int MaxFrame = 8192;
    public static int Relay(Stream input, string pipeName)
    {
        // Chrome starts a headless copy of the same EXE. It has no connection to Discord.
        var header = new byte[4];
        try
        {
            while (true)
            {
                input.ReadExactly(header);
                var length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length is <= 0 or > MaxFrame) return 3;
                var frame = new byte[length];
                input.ReadExactly(frame);
                try
                {
                    using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out,
                        PipeOptions.CurrentUserOnly, System.Security.Principal.TokenImpersonationLevel.Identification);
                    pipe.Connect(180);
                    pipe.Write(header);
                    pipe.Write(frame);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
                {
                    // The desktop app can be closed. Never cache or resend an old track.
                }
            }
        }
        catch (EndOfStreamException) { return 0; }
        catch (IOException) { return 1; }
    }

    internal static async Task ListenAsync(string pipeName, Action<Song?> receive, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stop);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                limit.CancelAfter(900);
                var header = new byte[4];
                await server.ReadExactlyAsync(header, limit.Token);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length is <= 0 or > MaxFrame) continue;
                var frame = new byte[length];
                await server.ReadExactlyAsync(frame, limit.Token);
                receive(Decode(frame, DateTimeOffset.UtcNow));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
            catch (IOException) { await Task.Delay(150); }
            catch (UnauthorizedAccessException) { await Task.Delay(1500); }
            catch (JsonException) { }
        }
    }

    private sealed record Player(string? title, string? artist, bool playing, double position,
        double duration, string? art, bool clear = false);

    internal static Song? Decode(byte[] frame, DateTimeOffset now)
    {
        var item = JsonSerializer.Deserialize<Player>(frame);
        if (item == null || item.clear || string.IsNullOrWhiteSpace(item.title) ||
            item.title.Length > 384 || item.artist?.Length > 384) return null;
        var (pos, duration) = Snapshot.Timing(item.position, item.duration, 0, 1, item.playing);
        return new(Source.SoundCloud, Snapshot.Clean(item.title), Snapshot.Clean(item.artist),
            item.playing ? Playback.Playing : Playback.Paused, pos, duration, 1, now,
            ArtworkUrl: Presence.PublicArtwork(item.art));
    }

    // Never label a generic browser session from an unrelated tab as SoundCloud.
    public static Snapshot Combine(Snapshot windows, Song? extension, string selected, DateTimeOffset now,
        bool chromeLinked = false)
    {
        if (selected != "" && selected != Source.SoundCloud) return windows;
        if (extension != null && (now - extension.Measured).TotalSeconds is >= 0 and < 6)
        {
            if (windows.Song is { } local && Source.Label(local.SourceId) == "Google Chrome" &&
                local.Title.Equals(extension.Title, StringComparison.OrdinalIgnoreCase) &&
                (local.Artist == "" || extension.Artist == "" || local.Artist.Equals(extension.Artist, StringComparison.OrdinalIgnoreCase)))
                extension = extension with { Cover = local.Cover };
            return new(windows.Sources, extension);
        }
        if (selected == Source.SoundCloud && (chromeLinked || windows.Song?.IsSoundCloud != true))
            return windows with { Song = null };
        return windows;
    }
}
