using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Bloom.Crypto;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using MediaBrowser.Controller.Entities.Movies;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

public class StreamActivityTests
{
    private const int FileLength = 3000;

    private static readonly PeerRecord Alice = new() { Id = "alice", Name = "Alice", StreamSecret = StreamTokens.NewSecret() };

    private readonly DateTimeOffset _t0 = new(2026, 12, 30, 20, 0, 0, TimeSpan.Zero);

    private DateTimeOffset _now;

    private StreamActivity NewActivity()
    {
        _now = _t0;
        return new StreamActivity(NullLogger<StreamActivity>.Instance, () => _now);
    }

    private static Movie NewMovie(string name = "Le Grand Test") => new() { Id = Guid.NewGuid(), Name = name };

    private void Advance(TimeSpan by) => _now += by;

    /// <summary>What the controller does for one request: reads <paramref name="count"/> bytes through the counting stream, then reports the end.</summary>
    private static int Read(StreamActivity activity, StreamActivity.TrackedStream stream, int count, long? contentLength = FileLength)
    {
        var counting = new StreamActivity.CountingReadStream(new MemoryStream(new byte[FileLength], false), activity, stream, () => contentLength);
        var buffer = new byte[512];
        var read = 0;
        while (read < count)
        {
            var n = counting.Read(buffer, 0, Math.Min(buffer.Length, count - read));
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        var promised = counting.PromisedBytes;
        var total = counting.ReadBytes;
        counting.Dispose();
        activity.RequestEnded(stream, total, promised);
        return read;
    }

    [Fact]
    public void AFriendReadingOneItemIsOneStreamThatEndsWhenItStopsReading()
    {
        var activity = NewActivity();
        var stream = activity.InboundStarted(Alice, NewMovie(), "Lavf/61.7.100", "10.0.0.2");

        Assert.Equal(FileLength, Read(activity, stream, FileLength));

        var one = Assert.Single(activity.Current().Active);
        Assert.Same(stream, one);
        Assert.True(one.Inbound);
        Assert.Equal(FileLength, one.Bytes);
        Assert.Equal(1, one.Requests);
        Assert.Equal(0, one.InFlight);
        Assert.Equal(StreamRoute.Server, one.Route);
        Assert.Equal("Lavf/61.7.100", one.Client);
        Assert.Equal("10.0.0.2", one.Address);
        Assert.Equal("Alice", one.Peer);
        Assert.Equal("Le Grand Test", one.Item);

        Advance(TimeSpan.FromSeconds(29));
        Assert.Single(activity.Current().Active);

        Advance(TimeSpan.FromSeconds(2));
        var (active, recent) = activity.Current();
        Assert.Empty(active);
        var finished = Assert.Single(recent);
        Assert.Same(stream, finished);
        Assert.Equal("Finished", finished.Reason);
        Assert.Equal(_t0.AddSeconds(31), finished.EndedAt);
        // Its length is measured to its last request, not to the idle window after it (what the log line says).
        Assert.Equal(_t0, finished.LastActivity);
    }

    [Fact]
    public void SeeksBelongToTheSameStreamAndOneClosedEarlyEndsItAsStopped()
    {
        var activity = NewActivity();
        var movie = NewMovie();
        var first = activity.InboundStarted(Alice, movie, "Infuse/8.7", null);
        Read(activity, first, FileLength);
        Advance(TimeSpan.FromSeconds(5));

        var seek = activity.InboundStarted(Alice, movie, "Infuse/8.7", null);
        Assert.Same(first, seek);
        Read(activity, seek, 1000);
        Advance(StreamActivity.IdleTimeout + TimeSpan.FromSeconds(1));

        var (_, ended) = activity.Current();
        var s = Assert.Single(ended);
        Assert.Equal(2, s.Requests);
        Assert.Equal(FileLength + 1000, s.Bytes);
        Assert.Equal(StreamRoute.Player, s.Route);
        Assert.Equal("Stopped", s.Reason);
        Assert.Equal(_t0.AddSeconds(5).Add(StreamActivity.IdleTimeout + TimeSpan.FromSeconds(1)), s.EndedAt);
    }

    [Fact]
    public void ARequestThatReadNothingIsForgotten()
    {
        var activity = NewActivity();
        var stream = activity.InboundStarted(Alice, NewMovie(), "Python-urllib/3.13", null);

        activity.RequestEnded(stream, 0, 0);
        Advance(StreamActivity.IdleTimeout + TimeSpan.FromSeconds(1));

        var (active, recent) = activity.Current();
        Assert.Empty(active);
        Assert.Empty(recent);
    }

    [Fact]
    public async Task AStreamStaysWhileARequestIsInFlightHoweverLong()
    {
        var activity = NewActivity();
        var stream = activity.InboundStarted(Alice, NewMovie(), "Lavf/61.7.100", null);
        var buffer = new byte[1000];
        var counting = new StreamActivity.CountingReadStream(new MemoryStream(new byte[FileLength], false), activity, stream, () => FileLength);
        Assert.Equal(1000, counting.Read(buffer, 0, 1000));

        Advance(TimeSpan.FromHours(2));
        Assert.Equal(1000, await counting.ReadAsync(buffer.AsMemory(0, 1000)));
        Advance(TimeSpan.FromMinutes(1));

        Assert.Same(stream, Assert.Single(activity.Current().Active));
        Assert.Equal(2000, stream.Bytes);
        Assert.Equal(_t0, stream.Started);
        Assert.Equal(_t0.AddHours(2).ToUnixTimeMilliseconds(), Volatile.Read(ref stream.LastByteMs));

        activity.RequestEnded(stream, counting.ReadBytes, counting.PromisedBytes);
        Advance(StreamActivity.IdleTimeout + TimeSpan.FromSeconds(1));
        Assert.Equal("Stopped", Assert.Single(activity.Current().Recent).Reason);
    }

    [Fact]
    public void TheClientNameTellsTheFriendsServerFromAPlayerFromADownload()
    {
        Assert.Equal(StreamRoute.Server, StreamActivity.RouteOf("Lavf/61.7.100"));
        Assert.Equal(StreamRoute.Server, StreamActivity.RouteOf("  lavf/58.76.100"));
        Assert.Equal(StreamRoute.Download, StreamActivity.RouteOf("Jellyfin-Bloom/0.4.10"));
        Assert.Equal(StreamRoute.Player, StreamActivity.RouteOf("Infuse-Direct/8.7"));
        Assert.Equal(StreamRoute.Player, StreamActivity.RouteOf(null));
        Assert.Equal(StreamRoute.Player, StreamActivity.RouteOf("   "));
        Assert.Null(StreamActivity.ClientName("  "));
        Assert.Equal("Infuse", StreamActivity.ClientName(" Infuse "));
        Assert.Equal(121, StreamActivity.ClientName(new string('a', 500))!.Length);
    }

    [Fact]
    public void TheFirstRequestDecidesTheRouteAndTheClient()
    {
        var activity = NewActivity();
        var movie = NewMovie();
        Read(activity, activity.InboundStarted(Alice, movie, "Lavf/61.7.100", "10.0.0.2"), 100);
        Advance(TimeSpan.FromSeconds(1));
        Read(activity, activity.InboundStarted(Alice, movie, "Python-urllib/3.13", "10.0.0.9"), 100);

        var s = Assert.Single(activity.Current().Active);
        Assert.Equal(StreamRoute.Server, s.Route);
        Assert.Equal("Lavf/61.7.100", s.Client);
        Assert.Equal("10.0.0.2", s.Address);
    }

    [Fact]
    public void TwoFriendsReadingTheSameItemAreTwoStreams()
    {
        var activity = NewActivity();
        var bob = new PeerRecord { Id = "bob", Name = "Bob", StreamSecret = StreamTokens.NewSecret() };
        var movie = NewMovie();
        Read(activity, activity.InboundStarted(Alice, movie, "Lavf/1", null), 100);
        Read(activity, activity.InboundStarted(bob, movie, "Lavf/1", null), 100);

        var active = activity.Current().Active;
        Assert.Equal(2, active.Count);
        Assert.Equal(["Alice", "Bob"], active.Select(s => s.Peer).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TooManyStreamsNoLongerFollowTheOneIdleLongest()
    {
        var activity = NewActivity();
        Read(activity, activity.InboundStarted(Alice, NewMovie("First"), "Lavf/1", null), 100);
        // A stream of its own per movie, each a little later: none ends on its own while the list fills (idle: 30 s).
        for (var i = 1; i < StreamActivity.MaxActive; i++)
        {
            Advance(TimeSpan.FromMilliseconds(400));
            Read(activity, activity.InboundStarted(Alice, NewMovie("Movie " + i), "Lavf/1", null), 100);
        }

        Assert.Equal(StreamActivity.MaxActive, activity.Current().Active.Count);

        Read(activity, activity.InboundStarted(Alice, NewMovie("Last"), "Lavf/1", null), 100);

        var (active, recent) = activity.Current();
        Assert.Equal(StreamActivity.MaxActive, active.Count);
        Assert.Contains(active, s => s.Item == "Last");
        var dropped = Assert.Single(recent);
        Assert.Equal("First", dropped.Item);
        Assert.Equal("Dropped", dropped.Reason);
    }

    [Fact]
    public void OnlyTheNewestEndedStreamsAreRemembered()
    {
        var activity = NewActivity();
        for (var i = 0; i < StreamActivity.MaxRecent + 5; i++)
        {
            Read(activity, activity.InboundStarted(Alice, NewMovie("Movie " + i), "Lavf/1", null), 100);
            Advance(StreamActivity.IdleTimeout + TimeSpan.FromSeconds(1));
        }

        var recent = activity.Current().Recent;
        Assert.Equal(StreamActivity.MaxRecent, recent.Count);
        Assert.Equal("Movie 54", recent[0].Item);
        Assert.Equal("Movie 5", recent[^1].Item);
    }

    [Fact]
    public void OurUsersPlaybacksStartProgressAndStop()
    {
        var activity = NewActivity();
        var movie = NewMovie();

        // A stop without a start (Bloom was not loaded when it began) is nothing to show.
        activity.Playback("play-1", start: false, stop: true, toEnd: false, "Bob", movie, Alice, "Jellyfin Web · Firefox", "192.168.1.10", StreamRoute.Transcode);
        Assert.Empty(activity.Current().Active);

        activity.Playback("play-1", start: true, stop: false, toEnd: false, "Bob", movie, Alice, "Jellyfin Web · Firefox", "192.168.1.10", StreamRoute.Transcode);
        var stream = Assert.Single(activity.Current().Active);
        Assert.False(stream.Inbound);
        Assert.Equal("Bob", stream.User);
        Assert.Equal("Alice", stream.Peer);
        Assert.Equal("Le Grand Test", stream.Item);
        Assert.Equal(StreamRoute.Transcode, stream.Route);
        Assert.Equal("Jellyfin Web · Firefox", stream.Client);
        Assert.Equal("192.168.1.10", stream.Address);
        Assert.Equal(0, stream.Requests);

        // Jellyfin tells a start twice (the session, then the user's data): the same playback, not a second stream.
        activity.Playback("play-1", start: true, stop: false, toEnd: false, "Bob", movie, Alice, null, null, StreamRoute.Transcode);
        Assert.Same(stream, Assert.Single(activity.Current().Active));

        Advance(TimeSpan.FromMinutes(4));
        activity.Playback("play-1", start: false, stop: false, toEnd: false, "Bob", movie, Alice, null, null, StreamRoute.Transcode);
        Advance(TimeSpan.FromMinutes(4));
        Assert.Same(stream, Assert.Single(activity.Current().Active));

        activity.Playback("play-1", start: false, stop: true, toEnd: true, "Bob", movie, Alice, null, null, StreamRoute.Transcode);
        var (active, recent) = activity.Current();
        Assert.Empty(active);
        var ended = Assert.Single(recent);
        Assert.Equal("Finished", ended.Reason);
        Assert.Equal(_t0.AddMinutes(8), ended.EndedAt);

        // Nothing after it ended.
        activity.Playback("play-1", start: false, stop: false, toEnd: false, "Bob", movie, Alice, null, null, StreamRoute.Transcode);
        Assert.Empty(activity.Current().Active);
    }

    [Fact]
    public void APlaybackJellyfinStopsReportingEndsOnItsOwn()
    {
        var activity = NewActivity();
        activity.Playback("play-2", start: true, stop: false, toEnd: false, "Bob", NewMovie(), Alice, null, null, StreamRoute.DirectPlay);
        Advance(StreamActivity.PlaybackTimeout - TimeSpan.FromSeconds(1));
        Assert.Single(activity.Current().Active);
        Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("Stopped", Assert.Single(activity.Current().Recent).Reason);
    }

    [Fact]
    public async Task TheCountingStreamCountsAsyncReadsAndLetsJellyfinSeekIt()
    {
        var activity = NewActivity();
        var stream = activity.InboundStarted(Alice, NewMovie(), "Lavf/1", null);
        var memory = new MemoryStream(new byte[FileLength], false);
        await using var counting = new StreamActivity.CountingReadStream(memory, activity, stream, () => 1000L);
        Assert.Equal(FileLength, counting.Length);
        Assert.True(counting.CanRead);
        Assert.True(counting.CanSeek);
        Assert.False(counting.CanWrite);

        Assert.Equal(2000, counting.Seek(2000, SeekOrigin.Begin));
        Assert.Equal(2000, counting.Position);
        var buffer = new byte[500];
        Assert.Equal(500, await counting.ReadAsync(buffer.AsMemory(0, 500)));
        Assert.Equal(500, await counting.ReadAsync(buffer, 0, 500));
        Assert.Equal(0, await counting.ReadAsync(buffer));
        Assert.Equal(FileLength, counting.Position);

        Assert.Equal(1000, counting.ReadBytes);
        Assert.Equal(1000, counting.PromisedBytes);
        Assert.Equal(1000, stream.Bytes);
        Assert.Equal(_t0.ToUnixTimeMilliseconds(), Volatile.Read(ref stream.LastByteMs));
        Assert.Throws<NotSupportedException>(() => counting.Write(buffer, 0, 1));
        Assert.Throws<NotSupportedException>(() => counting.SetLength(1));

        await counting.DisposeAsync();
        Assert.False(memory.CanRead);
    }

    [Fact]
    public void WithoutAContentLengthTheRestOfTheFileIsWhatWasPromised()
    {
        var activity = NewActivity();
        var stream = activity.InboundStarted(Alice, NewMovie(), "Lavf/1", null);
        var counting = new StreamActivity.CountingReadStream(new MemoryStream(new byte[FileLength], false), activity, stream, () => null);
        Assert.Equal(0, counting.PromisedBytes);

        counting.Seek(1000, SeekOrigin.Begin);
        Assert.Equal(100, counting.Read(new byte[100], 0, 100));
        Assert.Equal(FileLength - 1000, counting.PromisedBytes);
    }
}
