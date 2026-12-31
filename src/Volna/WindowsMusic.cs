using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Windows.Media.Control;
using Windows.Storage.Streams;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using Status = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;
using Manager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;

namespace Volna;

// Called sequentially off the UI thread. Only read metadata from the selected player.
internal sealed class WindowsMusic
{
    private Manager? manager;
    private (string, string, string, string)? artworkKey;
    private BitmapImage? artwork;
    private long retryArtworkAt;

    public async Task<Snapshot> ReadAsync(string selectedId, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        var token = limit.Token;
        try
        {
            manager ??= await Manager.RequestAsync().AsTask(token).WaitAsync(token);
            var activeId = manager.GetCurrentSession()?.SourceAppUserModelId;
            var sessions = manager.GetSessions().Select(Describe).OfType<Candidate<Session>>().ToArray();
            var sources = sessions.Select(c => c.Id).Distinct().Select(id => new Source(id, Source.Label(id)))
                .OrderBy(s => s.Name).ToArray();
            var picked = Snapshot.Pick(sessions, selectedId, activeId);
            if (picked == null || picked.State == Playback.Stopped)
            {
                artworkKey = null;
                artwork = null;
                return new(sources, null);
            }

            var session = picked.Session;
            var media = await session.TryGetMediaPropertiesAsync().AsTask(token).WaitAsync(token);
            if (media == null) return new(sources, null);
            string title = Snapshot.Clean(media.Title);
            string artist = Snapshot.Clean(media.Artist);
            if (artist == "") artist = Snapshot.Clean(media.AlbumArtist);
            var key = (picked.Id, title, artist, media.AlbumTitle ?? "");
            if (artworkKey != key || (artwork == null && Environment.TickCount64 >= retryArtworkAt))
            {
                artwork = await CoverAsync(media.Thumbnail, token);
                artworkKey = key;
                retryArtworkAt = Environment.TickCount64 + 5000;
            }
            var info = session.GetPlaybackInfo();
            var state = State(info.PlaybackStatus);
            if (state == Playback.Stopped) return new(sources, null);
            var speed = info.PlaybackRate is double rate and >= 0.1 and <= 10 ? rate : 1;
            double pos = 0, duration = 0;
            var now = DateTimeOffset.UtcNow;
            try
            {
                var time = session.GetTimelineProperties();
                (pos, duration) = Snapshot.Timing(time.Position.TotalSeconds - time.StartTime.TotalSeconds,
                    time.EndTime.TotalSeconds - time.StartTime.TotalSeconds,
                    (now - time.LastUpdatedTime).TotalSeconds, speed, state == Playback.Playing);
            }
            catch { /* Players without a timeline still have valid metadata. */ }
            // Only trust an explicit site attribution. A Chrome session or title alone identifies no site.
            var site = Snapshot.Clean(media.Subtitle).ToLowerInvariant();
            bool browser = Source.Label(picked.Id) is "Google Chrome" or "Microsoft Edge" or "Firefox"
                or "Opera" or "Brave" or "Яндекс Браузер";
            bool soundCloud = browser && site is ("soundcloud.com" or "https://soundcloud.com" or "www.soundcloud.com");
            return new(sources, new(picked.Id, title, artist, state, pos, duration, speed, now, artwork,
                SoundCloudSite: soundCloud));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch
        {
            manager = null;
            return new([], null, true);
        }
    }

    private static Candidate<Session>? Describe(Session session)
    {
        try { return new(session.SourceAppUserModelId, State(session.GetPlaybackInfo().PlaybackStatus), session); }
        catch { return null; } // A player can exit during enumeration.
    }

    private static Playback State(Status s) => s switch
    {
        Status.Playing => Playback.Playing,
        Status.Paused => Playback.Paused,
        _ => Playback.Stopped
    };

    private static async Task<BitmapImage?> CoverAsync(IRandomAccessStreamReference? thumb, CancellationToken token)
    {
        if (thumb == null) return null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(900);
            using var input = await thumb.OpenReadAsync().AsTask(timeout.Token).WaitAsync(timeout.Token);
            if (input.Size is 0 or > 8 * 1024 * 1024) return null;
            using var stream = input.AsStreamForRead();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, timeout.Token);
            buffer.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 320;
            bitmap.StreamSource = buffer;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch { return null; }
    }
}
