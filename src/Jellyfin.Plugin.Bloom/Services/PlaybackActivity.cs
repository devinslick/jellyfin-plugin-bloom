using System;
using System.Linq;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Bloom.Services;

/// <summary>
/// One of our users plays a friend's movie or episode. Jellyfin's dashboard shows that one like any playback, but not
/// which friend it comes from, nor whether our server relays it: Bloom adds it to its activity.
/// </summary>
public sealed class PlaybackActivity : IEventConsumer<PlaybackStartEventArgs>, IEventConsumer<PlaybackProgressEventArgs>, IEventConsumer<PlaybackStopEventArgs>
{
    private readonly StreamActivity _activity;
    private readonly CatalogService _catalog;
    private readonly FederationStore _store;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<PlaybackActivity> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackActivity"/> class.
    /// </summary>
    /// <param name="activity">Activity.</param>
    /// <param name="catalog">Catalog.</param>
    /// <param name="store">Store.</param>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="logger">Logger.</param>
    public PlaybackActivity(StreamActivity activity, CatalogService catalog, FederationStore store, ILibraryManager libraryManager, ILogger<PlaybackActivity> logger)
    {
        _activity = activity;
        _catalog = catalog;
        _store = store;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task OnEvent(PlaybackStartEventArgs eventArgs)
    {
        Handle(eventArgs, start: true, stop: false, toEnd: false);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task OnEvent(PlaybackProgressEventArgs eventArgs)
    {
        Handle(eventArgs, start: false, stop: false, toEnd: false);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task OnEvent(PlaybackStopEventArgs eventArgs)
    {
        Handle(eventArgs, start: false, stop: true, toEnd: eventArgs.PlayedToCompletion);
        return Task.CompletedTask;
    }

    private void Handle(PlaybackProgressEventArgs e, bool start, bool stop, bool toEnd)
    {
        try
        {
            // Not a person playing (a plugin marking something as watched, for instance).
            if (e.IsAutomated || e.Item is not Video video)
            {
                return;
            }

            // A friend's version of one of our movies: the source the user picked is the friend's .strm, not the movie.
            var path = video.Path;
            if (Guid.TryParse(e.MediaSourceId, out var sourceId) && _libraryManager.GetItemById(sourceId) is { Path: { } sourcePath })
            {
                path = sourcePath;
            }

            if (_catalog.PeerIdOf(path) is not { } peerId || _store.FindPeer(peerId) is not { } peer)
            {
                return;
            }

            var session = e.Session;
            var id = e.PlaySessionId ?? session?.Id;
            if (string.IsNullOrEmpty(id))
            {
                return;
            }

            var user = session?.UserName ?? e.Users?.FirstOrDefault()?.Username;
            var client = string.Join(" · ", new[] { e.ClientName ?? session?.Client, e.DeviceName ?? session?.DeviceName }.Where(part => !string.IsNullOrWhiteSpace(part)));
            var route = session?.PlayState?.PlayMethod switch
            {
                PlayMethod.DirectPlay => StreamRoute.DirectPlay,
                PlayMethod.DirectStream => StreamRoute.DirectStream,
                PlayMethod.Transcode => StreamRoute.Transcode,
                _ => StreamRoute.Unknown
            };
            _activity.Playback(id, start, stop, toEnd, user, video, peer, client, session?.RemoteEndPoint, route);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never hold up Jellyfin's own handling of a playback.
            _logger.LogError(ex, "Bloom: could not follow a playback");
        }
    }
}
