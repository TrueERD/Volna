using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Volna;

namespace Volna.Tests;

internal static class Program
{
    // Synthetic input used exclusively with a randomly named test pipe.
    internal static readonly string TestId = new('9', 19);
    private static readonly Song Demo = new("chrome.exe", "Полярный свет", "Тихий океан",
        Playback.Playing, 72, 218, 1, DateTimeOffset.UtcNow);
    private const string DemoCover = "https://i1.sndcdn.com/artworks-demoABC123-t500x500.jpg";
    private static readonly Song Cloud = Demo with { SourceId = Source.SoundCloud, ArtworkUrl = DemoCover };
    private static int checks;

    internal static void Check(bool success, string label)
    {
        if (!success) throw new InvalidOperationException("FAIL: " + label);
        Console.WriteLine("OK  " + label);
        checks++;
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--handshake-only"))
            return Task.Run(HandshakeOnly).GetAwaiter().GetResult();
        string config = Path.Combine(Path.GetTempPath(), "volna-test-" + Guid.NewGuid().ToString("N"), "settings.json");
        try
        {
            PlaybackTests();
            ConfigTests(config);
            Task.Run(ChromeTests).GetAwaiter().GetResult();
            if (args.Contains("--expect-empty")) Check(Settings.ProjectId == "", "Build has no project ID");
            if (args.FirstOrDefault(a => a.StartsWith("--expect-id=")) is string expected)
                Check(Settings.ProjectId == expected.Split('=')[1], "Exact project ID read from assembly metadata");
            Task.Run(PipeTests).GetAwaiter().GetResult();
            if (args.Contains("--windows"))
                Task.Run(WindowsTest).GetAwaiter().GetResult();
            UiTests(config, args.Contains("--preview"));
            Console.WriteLine($"{checks} checks passed");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        finally
        {
            if (File.Exists(config)) File.Delete(config);
            if (Directory.Exists(Path.GetDirectoryName(config))) Directory.Delete(Path.GetDirectoryName(config)!);
        }
    }

    // Explicit, standalone integration check. Never calls SET_ACTIVITY or prints a READY payload.
    private static async Task<int> HandshakeOnly()
    {
        if (Settings.ProjectId == "") { Console.WriteLine("No configured project ID."); return 2; }
        try
        {
            using var timeout = new CancellationTokenSource(7000);
            using var pipe = await DiscordPipe.OpenAsync(Settings.ProjectId, "discord-ipc-", timeout.Token);
            if (pipe == null) { Console.WriteLine("Desktop Discord IPC not available."); return 3; }
            Console.WriteLine("Discord IPC READY. No activity sent.");
            return 0;
        }
        catch (Exception e)
        {
            var failure = e.GetBaseException();
            Console.WriteLine(failure is Rejected r ? $"Discord rejected handshake, code {r.Code}." :
                $"Discord handshake failed ({failure.GetType().Name}).");
            return 4;
        }
    }

    private static void PlaybackTests()
    {
        Candidate<int>[] sessions = [new("VLC", Playback.Paused, 1), new("chrome.exe", Playback.Playing, 2),
            new("Music", Playback.Playing, 3)];
        Check(Snapshot.Pick(sessions, "", "VLC")?.Session == 2, "Prefer a playing session to paused focus");
        Check(Snapshot.Pick(sessions, "", "Music")?.Session == 3, "Prefer current playing source");
        Check(Snapshot.Pick(sessions, "VLC", "Music")?.State == Playback.Paused, "Keep pinned player when paused");
        Check(Snapshot.Pick(sessions, "gone", "Music") == null, "Never switch to another app when pinned");
        Check(Source.Label("Chrome") == "Google Chrome" && Source.Label("MSEdge") == "Microsoft Edge", "Browser labels");
        Check(Snapshot.Clean("  A  \n B\t") == "A B", "Metadata whitespace");
        Check(Snapshot.Timing(10, 100, 4, 1.5, true) == (16, 100), "Playback speed and timestamp");
        Check(Snapshot.Timing(10, 100, 5, 1, false) == (10, 100), "No extrapolation when paused");
        Check(Snapshot.Timing(95, 100, 6, 1, true) == (100, 100), "Clamp to duration");
        Check(Snapshot.Timing(25, double.MaxValue, 0, 1, true) == (0, 0), "Ignore invalid duration");
        var sent = Presence.From(Demo)!;
        Check(sent.End - sent.Start == 218 && sent.Start == Demo.Measured.ToUnixTimeSeconds() - 72, "RPC uses Unix seconds");
        Check(sent.Matches(Presence.From(Demo with { Position = 73 })), "Suppress small timeline jitter");
        Check(!sent.Matches(Presence.From(Demo with { Position = 105 })), "Recognize seek");
        Check(Presence.From(Demo with { Duration = 0 })!.Start == null, "Skip timestamps without duration");
        Check(Presence.From(Demo with { Title = " " }) == null, "Skip blank track");
        Check(Presence.From(Demo with { State = Playback.Paused }) == null &&
              Presence.From(Demo with { State = Playback.Stopped }) == null, "Pause and stop remove activity");
        var name = Presence.From(Demo with { Title = string.Concat(Enumerable.Repeat("ёж🎧", 80)) })!.Title;
        Check(Encoding.UTF8.GetByteCount(name) <= 128 && name.EndsWith('…') && !name.Contains('\uFFFD'), "Unicode truncation");
    }

    private static void ConfigTests(string file)
    {
        Check(Settings.Load(file) == new Settings(), "No ID by default");
        Check(!Settings.ValidId("abcd") && !Settings.ValidId("1234") && !Settings.ValidId("18446744073709551616")
            && Settings.ValidId(TestId), "Numeric snowflake validation");
        var saved = new Settings(TestId, "chrome.exe");
        saved.Save(file);
        Check(Settings.Load(file) == saved, "Persist ID and source");
        File.WriteAllText(file, "{");
        Check(Settings.Load(file) == new Settings(), "Damaged settings fallback");
    }

    private static async Task ChromeTests()
    {
        var now = DateTimeOffset.UtcNow;
        var windows = new Snapshot([], Demo);
        var only = Source.SoundCloud;
        Check(ChromeLink.Combine(windows, null, only, now).Song == null, "Strict mode excludes other browser tabs");
        Check(!Demo.IsSoundCloud && !(Demo with { Title = "SoundCloud", SourceId = "game-soundcloud.exe" }).IsSoundCloud,
            "Never infer site from a track or partial application name");
        Check(ChromeLink.Combine(windows, Cloud, only, Cloud.Measured).Song?.IsSoundCloud == true, "Prefer verified SoundCloud");
        Check(ChromeLink.Combine(windows, Cloud, "chrome.exe", now).Song == Demo, "Windows source pin remains explicit");
        Check(ChromeLink.Combine(windows, Cloud, only, Cloud.Measured.AddSeconds(7)).Song == null, "Discard stale Chrome track");
        Check(ChromeLink.Combine(windows, Cloud with { State = Playback.Paused }, only, Cloud.Measured).Song?.CanShare == false,
            "No fallback on SoundCloud pause");
        Check(Presence.From(Demo with { ArtworkUrl = DemoCover })!.ArtworkUrl == null, "No asset on unknown sources");
        Check(Presence.From(Cloud)!.ArtworkUrl == DemoCover && Presence.From(Cloud)!.Name == "SoundCloud", "Validated public cover");
        Check(!Presence.From(Cloud)!.Matches(Presence.From(Cloud with { ArtworkUrl = null })), "Update when artwork arrives");
        Check(!Presence.From(Cloud)!.Matches(Presence.From(Demo)), "Update when provider changes");
        foreach (var url in new[] { DemoCover + "?token=private", DemoCover + "#private", "file:///test.jpg",
                     "https://i1.sndcdn.com.invalid/artworks-demo-t500x500.jpg", "https://i1.sndcdn.com/other/t500x500.jpg",
                     "https://example.invalid/art.jpg", "http://i1.sndcdn.com/artworks-demo-t500x500.jpg" })
            Check(Presence.From(Cloud with { ArtworkUrl = url })!.ArtworkUrl == null, "Block non-public or unsupported URL");

        var dir = Directory.CreateTempSubdirectory("volna-chrome-");
        try
        {
            string path = Path.Combine(dir.FullName, "host.json");
            ChromeLink.Export(dir.FullName, path, "Volna.exe");
            using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir.FullName, "manifest.json")));
            var key = Convert.FromBase64String(manifest.RootElement.GetProperty("key").GetString()!);
            var hex = Convert.ToHexString(SHA256.HashData(key)).ToLowerInvariant()[..32];
            var id = new string(hex.Select(c => (char)('a' + Convert.ToInt32(c.ToString(), 16))).ToArray());
            using var host = JsonDocument.Parse(File.ReadAllBytes(path));
            Check(ChromeLink.Origin == "chrome-extension://" + id + "/" &&
                host.RootElement.GetProperty("allowed_origins")[0].GetString() == ChromeLink.Origin, "Native host only accepts the packaged extension");
            Check(File.Exists(Path.Combine(dir.FullName, "player.js")) && File.Exists(Path.Combine(dir.FullName, "worker.js")),
                "Extension exported from EXE resources");
        }
        finally { dir.Delete(true); }

        string pipe = MockDiscord.Prefix();
        using var limit = new CancellationTokenSource(5000);
        var inbox = Channel.CreateUnbounded<Song?>();
        var listener = ChromeLink.ListenAsync(pipe, song => inbox.Writer.TryWrite(song), limit.Token);
        async Task<Song?> Send(object data)
        {
            byte[] message = JsonSerializer.SerializeToUtf8Bytes(data);
            using var input = new MemoryStream(BitConverter.GetBytes(message.Length).Concat(message).ToArray());
            Check(ChromeLink.Relay(input, pipe) == 0, "Native Messaging framing");
            return await inbox.Reader.ReadAsync(limit.Token);
        }
        var song = await Send(new { title = Demo.Title, artist = Demo.Artist, art = DemoCover, position = 43, duration = 147, playing = true });
        Check(song?.IsSoundCloud == true && song.CanShare && song.Position == 43 && song.Duration == 147 &&
            song.ArtworkUrl == DemoCover && song.Artist == Demo.Artist, "Chrome to Windows pipe");
        Check((await Send(new { title = Demo.Title, playing = false }))?.State == Playback.Paused, "Paused Chrome relay");
        Check(await Send(new { clear = true }) == null, "Clear on tab close");
        limit.Cancel();
        await listener;
    }

    private static async Task WindowsTest()
    {
        using var limit = new CancellationTokenSource(7000);
        var snapshot = await new WindowsMusic().ReadAsync("", limit.Token);
        Check(!snapshot.Failed, "Read real Windows media sessions (read only)");
        if (snapshot.Song is { } song)
        {
            Check(snapshot.Sources.Any(s => song.SourceId == s.Id), "Player listed");
            Check(song.At(DateTimeOffset.UtcNow) >= 0 && song.Position <= song.Duration, "Real playback progress");
            Console.WriteLine($"Metadata available: title={song.Title != ""}, artist={song.Artist != ""}, " +
                $"duration={song.Duration > 0}, cover={song.Cover != null}");
        }
    }

    private static void UiTests(string file, bool preview)
    {
        var app = new Application();
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Volna;component/Theme.xaml", UriKind.Relative) });
        var window = new MainWindow(file, MockDiscord.Prefix(), "");
        Check(window.Sharing.IsChecked == false && window.AppId.Text == "", "GUI starts with sharing off");
        Check(window.ConnectionPanel.Visibility == Visibility.Visible, "First-run setup without ID");
        window.Sharing.IsChecked = true;
        window.Sharing.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(!window.SharingEnabled && window.Sharing.IsChecked == false, "Cannot enable with no ID");
        window.Render(Snapshot.Empty);
        Check(window.SongTitle.Text == "Включи музыку" && window.Players.SelectedIndex == 0, "Empty player hint");
        window.AppId.Text = "not an ID";
        window.Save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(window.Warning.Visibility == Visibility.Visible && !Settings.ValidId(Settings.Load(file).AppId), "GUI blocks invalid input");
        window.AppId.Text = TestId;
        window.Save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(Settings.Load(file).AppId == TestId && window.Sharing.IsChecked == false, "Saving does not publish");
        window.Render(new([new(Demo.SourceId, "Google Chrome")], Demo with { Measured = DateTimeOffset.UtcNow }));
        Check(window.SongTitle.Text == Demo.Title && window.SongArtist.Text == Demo.Artist && window.Players.Items.Count == 3,
            "Track, artist and source preview");
        Check(window.ConnectionPanel.Visibility == Visibility.Collapsed, "Hide editor after save");
        var restored = new MainWindow(file, MockDiscord.Prefix(), "");
        Check(restored.EffectiveId == TestId && !restored.SharingEnabled &&
            restored.ConnectionPanel.Visibility == Visibility.Collapsed, "Next launch skips setup but stays private");
        restored.Options.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        restored.Forget.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(Settings.Load(file).AppId == "" && restored.ConnectionPanel.Visibility == Visibility.Visible, "Forget personal ID");
        if (preview)
        {
            restored.Render(new([new(Demo.SourceId, "Google Chrome")], Demo with { Measured = DateTimeOffset.UtcNow }));
            Capture(restored, "setup.png");
        }
        var builtIn = Settings.ProjectId == "" ? TestId : Settings.ProjectId;
        File.WriteAllText(file, JsonSerializer.Serialize(new { AppId = new string('7', 19), SourceId = "" }));
        var legacy = new MainWindow(file, MockDiscord.Prefix(), builtIn);
        Check(legacy.EffectiveId == builtIn && !legacy.SharingEnabled, "Ignore legacy and test IDs");
        new Settings("", Source.SoundCloud).Save(file);
        var shared = new MainWindow(file, MockDiscord.Prefix(), builtIn);
        Check(shared.EffectiveId == builtIn && !shared.SharingEnabled &&
            shared.ConnectionPanel.Visibility == Visibility.Collapsed, "Built-in ID hides setup, does not publish");
        shared.Render(new([new(Demo.SourceId, "Google Chrome")], Cloud with { Measured = DateTimeOffset.UtcNow }));
        Check(shared.MusicLabel.Text == "Слушает SoundCloud" && shared.Elapsed.Text == "01:12" && shared.Total.Text == "03:38",
            "SoundCloud preview with track time");
        Check(!shared.SharingEnabled && shared.AppId.Text == "", "Track detection keeps sharing off and ID hidden");
        if (preview) Capture(shared, "preview.png");
        shared.Sharing.IsChecked = true;
        shared.Sharing.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(shared.SharingEnabled && shared.StateText.Text == "Подключение…", "Explicit opt-in uses built-in ID");
        shared.Options.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(!shared.SharingEnabled && shared.ConnectionPanel.Visibility == Visibility.Visible, "Settings turns sharing off");
        shared.AppId.Text = new string('8', 19);
        shared.Save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(shared.EffectiveId != builtIn && shared.EffectiveId == Settings.Load(file).AppId, "Manual override");
        var manual = new MainWindow(file, MockDiscord.Prefix(), builtIn);
        Check(manual.EffectiveId == shared.EffectiveId && !manual.SharingEnabled, "Keep explicit override only");
        shared.Options.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        shared.Forget.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(shared.EffectiveId == builtIn && Settings.Load(file).AppId == "" && !shared.SharingEnabled,
            "Restore built-in ID without writing it into user settings");
        window.Render(new([], Demo with { State = Playback.Paused }));
        Check(window.MusicLabel.Text == "На паузе", "Pause label");
        window.Render(Snapshot.Empty);
        Check(window.Player.Text == "" && window.ProgressFill.Width == 0, "Reset preview on stop");
        app.Shutdown();
    }

    private static void Capture(MainWindow window, string name)
    {
        var content = (FrameworkElement)window.Content;
        content.Width = window.Width;
        content.Measure(new Size(window.Width, double.PositiveInfinity));
        content.Arrange(new Rect(0, 0, window.Width, content.DesiredSize.Height));
        content.UpdateLayout();
        window.Render(new([new(Demo.SourceId, "Google Chrome")], Cloud with { Measured = DateTimeOffset.UtcNow }));
        content.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)window.Width, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var ctx = visual.RenderOpen())
        {
            var bounds = new Rect(0, 0, window.Width, content.ActualHeight);
            ctx.DrawRectangle(window.Background, null, bounds);
        }
        bitmap.Render(visual);
        bitmap.Render(content);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(Path.GetTempPath(), "volna-" + name));
        png.Save(stream);
    }

    private static async Task PipeTests()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var states = Channel.CreateUnbounded<Link>();
        async Task Expect(Link expected)
        {
            var actual = await states.Reader.ReadAsync(ct);
            Check(expected == actual, "Connection state " + expected + " (got " + actual + ")");
        }

        string prefix = MockDiscord.Prefix();
        var discord = new DiscordBridge(s => states.Writer.TryWrite(s), prefix);
        var runner = discord.RunAsync();
        discord.Update(TestId, Demo);
        await Expect(Link.Connecting);
        await Expect(Link.Missing);
        discord.Update("", null);
        await Expect(Link.Off);
        using (var server = new MockDiscord(prefix, ct))
        {
            discord.Update(TestId, Cloud);
            await Expect(Link.Connecting);
            await server.Ready();
            var active = await server.ReadActivity();
            Check(active.GetProperty("type").GetInt32() == 2 && active.GetProperty("details").GetString() == Demo.Title &&
                active.GetProperty("state").GetString() == Demo.Artist, "Listening metadata");
            Check(active.GetProperty("timestamps").GetProperty("end").GetInt64() == Presence.From(Demo)!.End, "Progress in frame");
            Check(active.GetProperty("name").GetString() == "SoundCloud" && active.GetProperty("status_display_type").GetInt32() == 0,
                "SoundCloud heading transmitted");
            Check(active.GetProperty("assets").GetProperty("large_image").GetString() == DemoCover &&
                active.GetProperty("assets").GetProperty("large_text").GetString() == Demo.Title, "Public cover transmitted");
            await Expect(Link.Sent);
            discord.Update(TestId, Cloud);
            await Task.Delay(2100, ct);
            discord.Update(TestId, Cloud with { Position = 132 });
            var seek = (await server.ReadActivity()).GetProperty("timestamps");
            Check(seek.GetProperty("start").GetInt64() == Cloud.Measured.ToUnixTimeSeconds() - 132 &&
                seek.GetProperty("end").GetInt64() == Cloud.Measured.ToUnixTimeSeconds() + 86, "Correct both timestamps after seek");
            discord.Update(TestId, Cloud with { State = Playback.Paused });
            Check((await server.ReadActivity()).ValueKind == JsonValueKind.Null, "Clear SoundCloud on pause");
            await Expect(Link.Ready);
            discord.Update(TestId, Demo with { Title = "Второй трек", Duration = 0, Artist = "" });
            var next = await server.ReadActivity();
            await Expect(Link.Sent);
            Check(!next.TryGetProperty("name", out _) && !next.TryGetProperty("assets", out _), "No previous provider or cover on tab switch");
            Check(next.GetProperty("details").GetString() == "Второй трек" && !next.TryGetProperty("timestamps", out _)
                && !next.TryGetProperty("state", out _), "No duplicate, next track without duration or artist");
            discord.Update(TestId, Demo with { State = Playback.Paused });
            Check((await server.ReadActivity()).ValueKind == JsonValueKind.Null, "Clear on pause");
            await Expect(Link.Ready);
            discord.Update(TestId, Demo);
            await server.ReadActivity();
            await Expect(Link.Sent);
            discord.Update(TestId, null);
            Check((await server.ReadActivity()).ValueKind == JsonValueKind.Null, "Clear on player exit");
            await Expect(Link.Ready);
            discord.Update(TestId, Demo);
            await server.ReadActivity();
            await Expect(Link.Sent);
            discord.Update("", null);
            Check((await server.ReadActivity()).ValueKind == JsonValueKind.Null, "Clear on toggle off");
            await Expect(Link.Off);
        }
        using (var server = new MockDiscord(prefix, ct))
        {
            discord.Update(TestId, Demo);
            await Expect(Link.Connecting);
            await server.Reject();
            await Expect(Link.Rejected);
            discord.Update("", null);
            await Expect(Link.Off);
        }
        using (var server = new MockDiscord(prefix, ct))
        {
            discord.Update(TestId, Demo);
            await Expect(Link.Connecting);
            await server.Ready();
            await server.ReadActivity();
            await Expect(Link.Sent);
        }
        await Task.Delay(200, ct);
        using (var server = new MockDiscord(prefix, ct))
        {
            discord.Update(TestId, Demo);
            await Expect(Link.Connecting);
            await server.Ready();
            await server.ReadActivity();
            await Expect(Link.Sent);
            discord.Finish();
            Check((await server.ReadActivity()).ValueKind == JsonValueKind.Null, "Clear on app exit after reconnect");
            await runner.WaitAsync(ct);
        }
    }
}

internal sealed class MockDiscord(string prefix, CancellationToken token) : IDisposable
{
    public static string Prefix() => "volna-test-" + Guid.NewGuid().ToString("N") + "-";
    private readonly NamedPipeServerStream pipe = new(prefix + 1, PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task<JsonElement> Read(int expected)
    {
        byte[] head = new byte[8];
        await pipe.ReadExactlyAsync(head, token);
        if (BinaryPrimitives.ReadInt32LittleEndian(head) != expected) throw new InvalidDataException("opcode");
        byte[] body = new byte[BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4))];
        await pipe.ReadExactlyAsync(body, token);
        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    private async Task Send(int op, object value)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        byte[] head = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(head, op);
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(4), bytes.Length);
        await pipe.WriteAsync(head.AsMemory(0, 3), token);
        await pipe.WriteAsync(head.AsMemory(3), token);
        await pipe.WriteAsync(bytes, token);
    }

    public async Task Ready()
    {
        await pipe.WaitForConnectionAsync(token);
        var handshake = await Read(0);
        Program.Check(handshake.GetProperty("v").GetInt32() == 1 && handshake.GetProperty("client_id").GetString() == Program.TestId, "Handshake");
        await Send(3, new { ping = 7 });
        Program.Check((await Read(4)).GetProperty("ping").GetInt32() == 7, "PING and PONG");
        await Send(1, new { cmd = "DISPATCH", evt = "READY" });
    }

    public async Task Reject()
    {
        await pipe.WaitForConnectionAsync(token);
        await Read(0);
        await Send(2, new { code = 4000, message = "invalid client id" });
    }

    public async Task<JsonElement> ReadActivity()
    {
        var frame = await Read(1);
        var args = frame.GetProperty("args");
        if (frame.GetProperty("cmd").GetString() != "SET_ACTIVITY" || args.GetProperty("pid").GetInt32() != Environment.ProcessId)
            throw new InvalidDataException("SET_ACTIVITY");
        await Send(1, new { cmd = "SET_ACTIVITY", nonce = frame.GetProperty("nonce").GetString() });
        return args.GetProperty("activity");
    }

    public void Dispose() => pipe.Dispose();
}
