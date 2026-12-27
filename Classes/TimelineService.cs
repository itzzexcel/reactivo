using System.Net.WebSockets;
using System.Text.Json;

namespace reactivo.Classes;

/// <summary>
/// Serves ws://localhost:5343/timeline. The plugin asks for short stretches of a track just ahead of the playback
/// position; only those are downloaded and analysed. Encrypted streams are not supported: the plugin does not
/// request them and keeps using the live capture instead.
/// </summary>
public sealed class TimelineService
{
    public const int ApiVersion = 3;

    private const int MaxRequestBytes = 4 * 1024 * 1024;
    private const int MaxUrls = 4000;
    private const double MaxStretchSeconds = 60;
    // The playing track and the upcoming one
    private const int MaxOpenTracks = 2;

    // Redirects stay off so an allowed host cannot forward the request somewhere else
    private static readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    /// <summary>A track kept open between requests, so the next stretch continues where the last one stopped.</summary>
    private sealed class OpenTrack
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private TimelineTrack? _track;
        private bool _closed;

        public async Task<byte[]> AnalyzeAsync(Func<TimelineTrack> open, double from, double seconds, CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try
            {
                if (_closed) throw new OperationCanceledException();
                return await Task.Run(() => (_track ??= open()).Analyze(from, seconds, ct), ct);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task CloseAsync()
        {
            await _gate.WaitAsync();
            _closed = true;
            _track?.Dispose();
            _track = null;
            _gate.Release();
        }
    }

    private sealed class Session
    {
        public readonly SemaphoreSlim SendLock = new(1, 1);
        private readonly List<(string Id, OpenTrack Track)> _open = new();
        private readonly CancellationTokenSource?[] _lanes = new CancellationTokenSource?[2];

        /// <summary>One request per lane: a newer one (a seek, a skip) replaces what is still being worked on.</summary>
        public CancellationToken StartRequest(bool preload, CancellationToken ct)
        {
            ref CancellationTokenSource? lane = ref _lanes[preload ? 1 : 0];
            lane?.Cancel();
            lane = CancellationTokenSource.CreateLinkedTokenSource(ct);
            return lane.Token;
        }

        public OpenTrack GetTrack(string trackId)
        {
            int index = _open.FindIndex(t => t.Id == trackId);
            (string, OpenTrack Track) entry = index >= 0 ? _open[index] : (trackId, new OpenTrack());
            if (index >= 0) _open.RemoveAt(index);
            _open.Add(entry);
            if (_open.Count > MaxOpenTracks)
            {
                _ = _open[0].Track.CloseAsync();
                _open.RemoveAt(0);
            }
            return entry.Track;
        }

        public Task CloseAsync() => Task.WhenAll(_open.Select(t => t.Track.CloseAsync()));
    }

    public async Task RunSessionAsync(WebSocket socket, CancellationToken ct)
    {
        var session = new Session();
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = new List<Task>();
        try
        {
            await SendJsonAsync(socket, session.SendLock, new { type = "hello", apiVersion = ApiVersion }, ct);

            var chunk = new byte[16 * 1024];
            using var request = new MemoryStream();
            while (socket.State == WebSocketState.Open)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(chunk), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", ct);
                    break;
                }

                if (request.Length + result.Count > MaxRequestBytes)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "Request too large", ct);
                    break;
                }
                request.Write(chunk, 0, result.Count);
                if (!result.EndOfMessage) continue;

                byte[] message = request.ToArray();
                request.SetLength(0);
                if (result.MessageType != WebSocketMessageType.Text) continue;

                pending.RemoveAll(t => t.IsCompleted);
                pending.Add(HandleRequestAsync(socket, session, message, sessionCts.Token));
            }
        }
        catch (WebSocketException ex)
        {
            ConsoleManager.LogEvent($"Timeline client disconnected: {ex.Message}");
        }
        catch (OperationCanceledException) { }
        finally
        {
            sessionCts.Cancel();
            await Task.WhenAll(pending);
            await session.CloseAsync();
        }
    }

    // Everything up to the first await runs on the receive loop, so session state needs no locking
    private static async Task HandleRequestAsync(WebSocket socket, Session session, byte[] message, CancellationToken ct)
    {
        string trackId = "";
        try
        {
            using JsonDocument doc = JsonDocument.Parse(message);
            JsonElement root = doc.RootElement;
            if (root.GetProperty("type").GetString() != "analyze") return;

            trackId = root.GetProperty("trackId").GetString() ?? "";
            if (trackId.Length is 0 or > 64) throw new InvalidDataException("Invalid track id.");
            bool preload = root.TryGetProperty("preload", out JsonElement p) && p.ValueKind == JsonValueKind.True;
            double from = root.GetProperty("from").GetDouble();
            double seconds = Math.Clamp(root.GetProperty("seconds").GetDouble(), 0, MaxStretchSeconds);
            double duration = root.GetProperty("duration").GetDouble();
            Uri[] urls = root.GetProperty("urls").EnumerateArray().Select(u => ParseStreamUrl(u.GetString())).ToArray();
            if (urls.Length is 0 or > MaxUrls) throw new InvalidDataException("Invalid stream URL count.");

            CancellationToken requestCt = session.StartRequest(preload, ct);
            byte[] stretch = await session.GetTrack(trackId)
                .AnalyzeAsync(() => new TimelineTrack(trackId, new TrackAudio(_http, urls, duration)), from, seconds, requestCt);
            await SendAsync(socket, session.SendLock, stretch, WebSocketMessageType.Binary, ct);
        }
        catch (OperationCanceledException ex) when (ex.InnerException is not TimeoutException) { }
        catch (Exception ex)
        {
            ConsoleManager.LogError($"Timeline for '{trackId}' failed: {ex.Message}");
            try
            {
                await SendJsonAsync(socket, session.SendLock, new { type = "timeline_error", trackId }, ct);
            }
            catch { }
        }
    }

    // Any local page can reach this socket, so only TIDAL's own CDN may be fetched
    internal static Uri ParseStreamUrl(string? raw)
    {
        if (Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            uri.IsDefaultPort &&
            uri.IdnHost.EndsWith(".tidal.com", StringComparison.OrdinalIgnoreCase))
        {
            return uri;
        }
        throw new InvalidDataException("Stream URL is not a TIDAL address.");
    }

    private static Task SendJsonAsync(WebSocket socket, SemaphoreSlim sendLock, object payload, CancellationToken ct) =>
        SendAsync(socket, sendLock, JsonSerializer.SerializeToUtf8Bytes(payload), WebSocketMessageType.Text, ct);

    private static async Task SendAsync(WebSocket socket, SemaphoreSlim sendLock, byte[] data, WebSocketMessageType type, CancellationToken ct)
    {
        await sendLock.WaitAsync(ct);
        try
        {
            if (socket.State != WebSocketState.Open) return;
            await socket.SendAsync(new ArraySegment<byte>(data), type, true, ct);
        }
        finally
        {
            sendLock.Release();
        }
    }
}
