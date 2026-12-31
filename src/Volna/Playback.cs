using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace Volna;

internal sealed record Settings(string AppId = "", string SourceId = "", bool UseCustomId = false)
{
    public static string ProjectId { get; } = ReadProjectId();

    private static string ReadProjectId()
    {
        var id = typeof(Settings).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "Volna.DiscordApplicationId")?.Value;
        return ValidId(id) ? id! : "";
    }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Volna", "settings.json");

    public static bool ValidId(string? s) => s is { Length: >= 17 and <= 20 } && s[0] != '0'
        && ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    public static Settings Load(string path)
    {
        try
        {
            var value = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path));
            if (value is not null)
                return new(ValidId(value.AppId) ? value.AppId : "", value.SourceId ?? "",
                    value.UseCustomId && ValidId(value.AppId));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    public void Save(string path)
    {
        if (AppId != "" && !ValidId(AppId)) throw new ArgumentException("Application ID");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this));
        File.Move(path + ".tmp", path, true);
    }
}

internal record Source(string Id, string Name)
{
    public const string SoundCloud = "volna:soundcloud";
    public static bool IsSoundCloud(string id) => id.ToLowerInvariant() is
        SoundCloud or "soundcloud.exe" or "soundcloud" or "soundcloud.com";

    public override string ToString() => Name;
    public static string Label(string id)
    {
        string key = id.ToLowerInvariant();
        if (IsSoundCloud(id)) return "SoundCloud";
        if (key.Contains("msedge") || key.Contains("microsoftedge")) return "Microsoft Edge";
        if (key.Contains("chrome")) return "Google Chrome";
        if (key.Contains("firefox")) return "Firefox";
        if (key.Contains("yandex") && key.Contains("music")) return "Яндекс Музыка";
        if (key.Contains("yandex")) return "Яндекс Браузер";
        if (key.Contains("zunemusic") || key.Contains("wmplayer")) return "Медиаплеер Windows";
        if (key.Contains("vlc")) return "VLC";
        if (key.Contains("spotify")) return "Spotify";
        if (key.Contains("opera")) return "Opera";
        if (key.Contains("brave")) return "Brave";
        if (key.Contains("telegram")) return "Telegram";
        if (key.Contains("aimp")) return "AIMP";
        var name = id.Split('\\', '/').Last().Split('!')[0].Split('_')[0];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name.Length == 0 ? "Медиаплеер" : name;
    }
}

internal enum Playback { Playing, Paused, Stopped }
internal record Candidate<T>(string Id, Playback State, T Session);
internal record Song(string SourceId, string Title, string Artist, Playback State,
    double Position, double Duration, double Speed, DateTimeOffset Measured, BitmapSource? Cover = null,
    string? ArtworkUrl = null, bool SoundCloudSite = false)
{
    public bool IsSoundCloud => SoundCloudSite || Source.IsSoundCloud(SourceId);
    public bool CanShare => State == Playback.Playing && !string.IsNullOrWhiteSpace(Title);
    public double At(DateTimeOffset now) => Math.Clamp(Position +
        (State == Playback.Playing ? Math.Max(0, (now - Measured).TotalSeconds) * Speed : 0), 0, Duration);
}

internal record Snapshot(Source[] Sources, Song? Song, bool Failed = false)
{
    public static readonly Snapshot Empty = new([], null);
    public static Candidate<T>? Pick<T>(IEnumerable<Candidate<T>> sessions, string selectedId, string? currentId) =>
        sessions.Where(s => selectedId == "" || s.Id == selectedId)
            .OrderBy(s => s.State).ThenByDescending(s => s.Id == currentId).FirstOrDefault();

    public static (double position, double duration) Timing(double position, double duration,
        double age, double speed, bool playing)
    {
        if (duration <= 0 || duration > 7 * 86400 || !double.IsFinite(duration) || !double.IsFinite(position))
            return (0, 0);
        if (playing && age > 0 && age < duration + 5) position += age * speed;
        return (Math.Clamp(position, 0, duration), duration);
    }

    public static string Clean(string? input) => string.Join(" ",
        (input ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

internal record Presence(string Title, string Artist, long? Start, long? End, string? Name, string? ArtworkUrl)
{
    public static string? PublicArtwork(string? url) => url is { Length: > 0 and <= 240 } &&
        Regex.IsMatch(url, @"\Ahttps://i[1-4]\.sndcdn\.com/artworks-[A-Za-z0-9_-]{3,160}-(?:t[0-9]{2,4}x[0-9]{2,4}|original|large|crop|small|badge|tiny|mini|medium)\.(?:jpg|jpeg|png|webp)\z",
            RegexOptions.CultureInvariant) ? url : null;

    // Do not split emoji or combined characters near the RPC field limit.
    private static string Limit(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) <= 128) return text;
        var elements = StringInfo.GetTextElementEnumerator(text);
        int bytes = 0;
        var result = new StringBuilder();
        while (elements.MoveNext())
        {
            var part = elements.GetTextElement();
            bytes += Encoding.UTF8.GetByteCount(part);
            if (bytes > 125) break;
            result.Append(part);
        }
        return result.Append('…').ToString();
    }

    public static Presence? From(Song? song)
    {
        if (song is not { CanShare: true }) return null;
        long? start = null, end = null;
        if (song.Duration > 0 && song.Position < song.Duration && song.Speed is >= 0.1 and <= 10)
        {
            start = song.Measured.AddSeconds(-song.Position / song.Speed).ToUnixTimeSeconds();
            end = song.Measured.AddSeconds((song.Duration - song.Position) / song.Speed).ToUnixTimeSeconds();
            if (end <= start) end = start + 1;
        }
        return new(Limit(song.Title), Limit(song.Artist), start, end,
            song.IsSoundCloud ? "SoundCloud" : null, song.IsSoundCloud ? PublicArtwork(song.ArtworkUrl) : null);
    }

    public bool Matches(Presence? other) => other != null && Title == other.Title && Artist == other.Artist
        && Name == other.Name && ArtworkUrl == other.ArtworkUrl && Near(Start, other.Start) && Near(End, other.End);
    private static bool Near(long? a, long? b) => a == b || (a.HasValue && b.HasValue && Math.Abs(a.Value - b.Value) <= 1);
}
