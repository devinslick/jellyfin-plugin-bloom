using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Bloom.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Bloom.Services;

/// <summary>
/// How a stream travels, as far as Bloom can tell: read from the client's name for what a friend's side asks for,
/// and from Jellyfin for what one of our users plays.
/// </summary>
public enum StreamRoute
{
    /// <summary>A player on the friend's side reads the file itself.</summary>
    Player,

    /// <summary>The friend's Jellyfin reads it (its ffmpeg, to relay or transcode it).</summary>
    Server,

    /// <summary>Bloom's own relay, for a download.</summary>
    Download,

    /// <summary>One of our users plays a friend's item, and the client reads from the friend itself.</summary>
    DirectPlay,

    /// <summary>One of our users plays a friend's item, and our server remuxes the friend's file.</summary>
    DirectStream,

    /// <summary>One of our users plays a friend's item, and our server transcodes the friend's file.</summary>
    Transcode,

    /// <summary>Jellyfin did not say.</summary>
    Unknown
}

/// <summary>
/// What is streamed between this server and its friends, now and a moment ago. Jellyfin's dashboard cannot show a
/// friend watching one of our movies: their server (or their player) reads <c>/Bloom/Peer/Stream</c> with a token,
/// which is not a Jellyfin session. So Bloom keeps track itself. A stream is one item read by one friend: the
/// requests that follow each other closely belong to it (a seek opens a new one), and it ends when nothing is read
/// for a while. Kept in memory: a live view, not a history.
/// </summary>
public sealed class StreamActivity
{
    /// <summary>
    /// A friend's stream ends this long after its last request: a paused player keeps its connection open, a closed
    /// one is gone for good. This also gives the dashboard a moment to show a movie that was read to the end.
    /// </summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Our users' playback ends this long after Jellyfin last reported it (progress comes about every 10 s).</summary>
    public static readonly TimeSpan PlaybackTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Most streams followed at once: beyond that, the one idle longest is no longer followed.</summary>
    public const int MaxActive = 64;

    /// <summary>Most ended streams kept for the page.</summary>
    public const int MaxRecent = 50;

    /// <summary>Longest client name kept (User-Agent headers can run long).</summary>
    private const int MaxClientLength = 120;

    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _now;
    private readonly ILogger<StreamActivity> _logger;
    private readonly Dictionary<string, TrackedStream> _active = new(StringComparer.Ordinal);
    private readonly List<TrackedStream> _recent = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamActivity"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    public StreamActivity(ILogger<StreamActivity> logger)
        : this(logger, static () => DateTimeOffset.UtcNow)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamActivity"/> class with a given clock (tests).
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="now">Current time.</param>
    internal StreamActivity(ILogger<StreamActivity> logger, Func<DateTimeOffset> now)
    {
        _logger = logger;
        _now = now;
    }

    /// <summary>
    /// Reads the route of what a friend's side asks for from the client's name. A heuristic: ffmpeg (the friend's
    /// Jellyfin) says <c>Lavf/…</c> and Bloom's relay <c>Jellyfin-Bloom/…</c>; anything else is taken for a player.
    /// </summary>
    /// <param name="userAgent">User-Agent header, or null.</param>
    /// <returns>The route.</returns>
    public static StreamRoute RouteOf(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
        {
            return StreamRoute.Player;
        }

        var name = userAgent.TrimStart();
        if (name.StartsWith("Lavf/", StringComparison.OrdinalIgnoreCase))
        {
            return StreamRoute.Server;
        }

        return name.StartsWith("Jellyfin-Bloom/", StringComparison.OrdinalIgnoreCase) ? StreamRoute.Download : StreamRoute.Player;
    }

    /// <summary>
    /// The name shown for a client: its User-Agent, cut if long.
    /// </summary>
    /// <param name="userAgent">User-Agent header, or null.</param>
    /// <returns>The name, or null.</returns>
    public static string? ClientName(string? userAgent)
    {
        var name = userAgent?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        return name.Length > MaxClientLength ? name[..MaxClientLength] + "…" : name;
    }

    /// <summary>
    /// A friend's server or player asks for one of our items (<c>/Bloom/Peer/Stream</c>): follows it as one stream
    /// with the requests that came before for the same item. Call <see cref="RequestEnded"/> when the answer is over.
    /// </summary>
    /// <param name="peer">The friend.</param>
    /// <param name="item">The movie or episode read.</param>
    /// <param name="userAgent">The request's User-Agent.</param>
    /// <param name="address">Where the request came from.</param>
    /// <returns>The stream, to report its end.</returns>
    internal TrackedStream InboundStarted(PeerRecord peer, Video item, string? userAgent, string? address)
    {
        lock (_gate)
        {
            var now = _now();
            Sweep(now);
            var key = "in|" + peer.Id + "|" + item.Id.ToString("N");
            if (!_active.TryGetValue(key, out var stream))
            {
                MakeRoom(now);
                stream = new TrackedStream
                {
                    Key = key,
                    Inbound = true,
                    PeerId = peer.Id,
                    Peer = peer.ShownName(),
                    ItemId = item.Id,
                    Item = NameOf(item),
                    Started = now
                };
                _active.Add(key, stream);
            }

            // The first request tells: a player that fetches the file, or a server that relays it.
            stream.Route ??= RouteOf(userAgent);
            stream.Client ??= ClientName(userAgent);
            stream.Address ??= address;
            stream.Requests++;
            stream.InFlight++;
            stream.LastActivity = now;
            return stream;
        }
    }

    /// <summary>
    /// The answer to a request is over: sent, or the client closed the connection.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <param name="read">Bytes read for this request.</param>
    /// <param name="promised">What this request was to send (its Content-Length), or 0 when nothing was read.</param>
    internal void RequestEnded(TrackedStream stream, long read, long promised)
    {
        lock (_gate)
        {
            if (stream.Ended)
            {
                // No longer followed (too many streams): nothing to count.
                return;
            }

            stream.InFlight--;
            stream.LastActivity = _now();
            if (read > 0)
            {
                // Less than promised: the player stopped, skipped or paused long enough to close the connection.
                stream.Interrupted = promised > 0 && read < promised;
            }
        }
    }

    /// <summary>
    /// Jellyfin reports that one of our users plays a friend's item: start, progress or stop.
    /// </summary>
    /// <param name="playId">Jellyfin's id for this playback (its play session, or the session itself).</param>
    /// <param name="start">Whether playback just started.</param>
    /// <param name="stop">Whether playback just stopped.</param>
    /// <param name="toEnd">Whether it stopped because the item was watched to the end.</param>
    /// <param name="user">Who plays.</param>
    /// <param name="item">The friend's movie or episode, as it is in our libraries.</param>
    /// <param name="peer">The friend it comes from.</param>
    /// <param name="client">App and device.</param>
    /// <param name="address">Where the user is.</param>
    /// <param name="route">How the file reaches the user.</param>
    internal void Playback(string playId, bool start, bool stop, bool toEnd, string? user, Video item, PeerRecord peer, string? client, string? address, StreamRoute route)
    {
        TrackedStream stream;
        lock (_gate)
        {
            var now = _now();
            Sweep(now);
            var key = "out|" + playId;
            if (_active.TryGetValue(key, out stream!))
            {
                stream.LastActivity = now;
                if (!stop)
                {
                    return;
                }

                Close(stream, now, toEnd ? "Finished" : "Stopped");
                return;
            }

            if (!start)
            {
                return;
            }

            MakeRoom(now);
            stream = new TrackedStream
            {
                Key = key,
                Inbound = false,
                PeerId = peer.Id,
                Peer = peer.ShownName(),
                ItemId = item.Id,
                Item = NameOf(item),
                User = user,
                Client = client,
                Address = address,
                Route = route,
                Started = now,
                LastActivity = now
            };
            _active.Add(key, stream);
        }

        // Jellyfin said it: no bytes to wait for, unlike a friend's requests.
        _logger.LogInformation("Bloom: {User} is playing {Item} from {Peer} ({Route})", user ?? "?", stream.Item, stream.Peer, stream.Route);
    }

    /// <summary>
    /// What the page shows: what plays now, and what ended.
    /// </summary>
    /// <returns>Active and recent streams, newest first.</returns>
    internal object Snapshot()
    {
        var (active, recent) = Current();
        return new
        {
            Active = active.Select(View).ToList(),
            Recent = recent.Select(View).ToList()
        };
    }

    /// <summary>
    /// The streams as they are followed (tests): what plays now, newest first, then what ended, newest first.
    /// </summary>
    /// <returns>Active and recent streams.</returns>
    internal (List<TrackedStream> Active, List<TrackedStream> Recent) Current()
    {
        lock (_gate)
        {
            Sweep(_now());
            return (_active.Values.OrderByDescending(s => s.Started).ToList(), _recent.AsEnumerable().Reverse().ToList());
        }
    }

    /// <summary>
    /// The first bytes of a stream go out: it is real, say it (once).
    /// </summary>
    /// <param name="stream">The stream.</param>
    private void FirstByte(TrackedStream stream)
    {
        if (Volatile.Read(ref stream.Announced) != 0)
        {
            return;
        }

        lock (_gate)
        {
            if (stream.Announced != 0 || stream.Ended)
            {
                return;
            }

            stream.Announced = 1;
        }

        _logger.LogInformation("Bloom: {Peer} is streaming {Item} ({Route}, {Address})", stream.Peer, stream.Item, stream.Route, stream.Address ?? "local");
    }

    /// <summary>
    /// Ends the streams nothing was read from for a while.
    /// </summary>
    /// <param name="now">Current time.</param>
    private void Sweep(DateTimeOffset now)
    {
        foreach (var stream in _active.Values.Where(s => s.InFlight == 0 && now - s.LastActivity > (s.Inbound ? IdleTimeout : PlaybackTimeout)).ToList())
        {
            Close(stream, now, stream.Inbound ? (stream.Bytes > 0 ? (stream.Interrupted ? "Stopped" : "Finished") : null) : "Stopped");
        }
    }

    /// <summary>
    /// Makes room for one more stream: the one idle longest is no longer followed.
    /// </summary>
    /// <param name="now">Current time.</param>
    private void MakeRoom(DateTimeOffset now)
    {
        while (_active.Count >= MaxActive)
        {
            var oldest = _active.Values.OrderBy(s => s.InFlight > 0).ThenBy(s => s.LastActivity).First();
            _logger.LogWarning("Bloom: too many streams to follow, no longer following {Peer} reading {Item}", oldest.Peer, oldest.Item);
            Close(oldest, now, "Dropped");
        }
    }

    /// <summary>
    /// Ends a stream. One nothing was read from is forgotten: nothing happened that anyone would want to see.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <param name="now">Current time.</param>
    /// <param name="reason">How it ended (<see cref="TrackedStream.Reason"/>), or null to forget it.</param>
    private void Close(TrackedStream stream, DateTimeOffset now, string? reason)
    {
        _active.Remove(stream.Key);
        if (reason is null)
        {
            return;
        }

        stream.Ended = true;
        stream.EndedAt = now;
        stream.InFlight = 0;
        stream.Reason = reason;
        _recent.Add(stream);
        while (_recent.Count > MaxRecent)
        {
            _recent.RemoveAt(0);
        }

        if (reason == "Dropped")
        {
            // Said already, as a warning: the reading may well go on.
            return;
        }

        // How long it lasted: to the last request (or Jellyfin's last report), not to the moment the stream was
        // let go after the idle window.
        var minutes = Math.Max(0, (stream.LastActivity - stream.Started).TotalMinutes);
        if (stream.Inbound)
        {
            _logger.LogInformation(
                "Bloom: {Peer} {Verb} streaming {Item} ({Route}): {Minutes:0} min, {Megabytes:0} MB, {Requests} request(s)",
                stream.Peer,
                reason == "Finished" ? "finished" : "stopped",
                stream.Item,
                stream.Route,
                minutes,
                Interlocked.Read(ref stream.Bytes) / 1048576.0,
                stream.Requests);
        }
        else
        {
            _logger.LogInformation("Bloom: {User} {Verb} playing {Item} from {Peer} ({Route}) after {Minutes:0} min", stream.User ?? "?", reason == "Finished" ? "finished" : "stopped", stream.Item, stream.Peer, stream.Route, minutes);
        }
    }

    private static object View(TrackedStream s)
    {
        var lastByte = Interlocked.Read(ref s.LastByteMs);
        return new
        {
            s.Inbound,
            s.PeerId,
            Peer = s.Peer,
            ItemId = s.ItemId,
            Item = s.Item,
            s.User,
            Route = (s.Route ?? StreamRoute.Player).ToString(),
            Client = s.Client,
            Address = s.Address,
            Started = s.Started,
            LastActivity = s.LastActivity,
            LastByte = lastByte == 0 ? (DateTimeOffset?)null : DateTimeOffset.FromUnixTimeMilliseconds(lastByte),
            Bytes = Interlocked.Read(ref s.Bytes),
            s.Requests,
            Reading = s.InFlight > 0,
            Ended = s.EndedAt,
            s.Reason
        };
    }

    /// <summary>The name of a movie or episode as shown on the page and in the log.</summary>
    private static string NameOf(Video item)
        => item is Episode { SeriesName: { Length: > 0 } series } episode
            ? series + " S" + (episode.ParentIndexNumber ?? 0).ToString("00") + "E" + (episode.IndexNumber ?? 0).ToString("00")
            : item.Name;

    /// <summary>Current time, in Unix milliseconds (what the byte counter keeps).</summary>
    internal long NowMs() => _now().ToUnixTimeMilliseconds();

    /// <summary>A stream followed by <see cref="StreamActivity"/>. Changed under its lock; the counters, as the file is read.</summary>
    internal sealed class TrackedStream
    {
        public string Key { get; init; } = string.Empty;

        public bool Inbound { get; init; }

        public string PeerId { get; init; } = string.Empty;

        public string Peer { get; init; } = string.Empty;

        public Guid ItemId { get; init; }

        public string Item { get; init; } = string.Empty;

        public string? User { get; init; }

        public StreamRoute? Route { get; set; }

        public string? Client { get; set; }

        public string? Address { get; set; }

        public DateTimeOffset Started { get; init; }

        public DateTimeOffset LastActivity { get; set; }

        public long Bytes;

        public long LastByteMs;

        public int Announced;

        public int Requests { get; set; }

        public int InFlight { get; set; }

        /// <summary>The last request ended before it sent everything it promised (the client closed).</summary>
        public bool Interrupted { get; set; }

        public bool Ended { get; set; }

        public DateTimeOffset? EndedAt { get; set; }

        /// <summary>Finished (read to the end), Stopped (the client closed), Dropped (no longer followed).</summary>
        public string? Reason { get; set; }
    }

    /// <summary>
    /// Wraps the file a friend's side reads so <see cref="StreamActivity"/> knows how much went out and when. Jellyfin
    /// seeks it to the start of the range asked for and copies what it needs: counting the reads counts what was sent.
    /// </summary>
    internal sealed class CountingReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly StreamActivity _activity;
        private readonly TrackedStream _stream;
        private readonly Func<long?> _promised;
        private readonly long _length;
        private long _read;
        private long _start = -1;

        public CountingReadStream(Stream inner, StreamActivity activity, TrackedStream stream, Func<long?> promised)
        {
            _inner = inner;
            _activity = activity;
            _stream = stream;
            _promised = promised;
            _length = inner.Length;
        }

        /// <summary>Gets the bytes read for this request so far.</summary>
        public long ReadBytes => Volatile.Read(ref _read);

        /// <summary>
        /// Gets what this request was to send: the response's Content-Length, or else the rest of the file from the
        /// first byte read; 0 when nothing was read.
        /// </summary>
        public long PromisedBytes
        {
            get
            {
                var promised = _promised();
                if (promised is { } length)
                {
                    return length;
                }

                return _start < 0 ? 0 : _length - _start;
            }
        }

        public override bool CanRead => true;

        public override bool CanSeek => _inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => _length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _inner.Read(buffer, offset, count);
            Count(n);
            return n;
        }

        public override int Read(Span<byte> buffer)
        {
            var n = _inner.Read(buffer);
            Count(n);
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Count(n);
            return n;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var n = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            Count(n);
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }

        private void Count(int n)
        {
            if (n <= 0)
            {
                return;
            }

            if (_start < 0)
            {
                _start = _inner.Position - n;
            }

            Interlocked.Add(ref _read, n);
            Interlocked.Add(ref _stream.Bytes, n);
            Interlocked.Exchange(ref _stream.LastByteMs, _activity.NowMs());
            _activity.FirstByte(_stream);
        }
    }
}
