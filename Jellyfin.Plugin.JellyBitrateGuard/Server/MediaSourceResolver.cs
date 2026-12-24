using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyBitrateGuard.Server;

/// <summary>
/// The media behind a stream request.
/// </summary>
/// <param name="Name">The title.</param>
/// <param name="Source">The media source, if it could be determined.</param>
public sealed record ResolvedMedia(string Name, MediaSourceInfo? Source);

/// <summary>
/// Looks up media sources.
/// </summary>
public interface IMediaSourceResolver
{
    /// <summary>
    /// Finds the media behind a stream request.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="mediaSourceId">The media source id, if requested.</param>
    /// <param name="liveStreamId">The live stream id, if requested.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The media, or <c>null</c> if the item does not exist.</returns>
    Task<ResolvedMedia?> ResolveAsync(Guid itemId, string? mediaSourceId, string? liveStreamId, CancellationToken cancellationToken);

    /// <summary>
    /// Closes a live stream that was opened for a refused playback.
    /// </summary>
    /// <param name="liveStreamId">The live stream id.</param>
    /// <returns>A task.</returns>
    Task CloseLiveStreamAsync(string liveStreamId);
}

/// <inheritdoc />
public class MediaSourceResolver : IMediaSourceResolver
{
    private readonly ILibraryManager _library;
    private readonly IMediaSourceManager _sources;
    private readonly ILogger<MediaSourceResolver> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MediaSourceResolver"/> class.
    /// </summary>
    /// <param name="library">The library manager.</param>
    /// <param name="sources">The media source manager.</param>
    /// <param name="logger">The logger.</param>
    public MediaSourceResolver(ILibraryManager library, IMediaSourceManager sources, ILogger<MediaSourceResolver> logger)
    {
        _library = library;
        _sources = sources;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<ResolvedMedia?> ResolveAsync(Guid itemId, string? mediaSourceId, string? liveStreamId, CancellationToken cancellationToken)
    {
        var item = _library.GetItemById(itemId);
        if (item is null)
        {
            return null;
        }

        try
        {
            if (liveStreamId is not null)
            {
                return new ResolvedMedia(item.Name, await _sources.GetLiveStream(liveStreamId, cancellationToken).ConfigureAwait(false));
            }

            var sources = item is IHasMediaSources ? _sources.GetStaticMediaSources(item, false) : [];
            var source = sources.FirstOrDefault(s => string.Equals(s.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase)) ?? sources.FirstOrDefault();
            return new ResolvedMedia(item.Name, source);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the bitrate of {Item}, using the value for unknown streams", item.Name);
            return new ResolvedMedia(item.Name, null);
        }
    }

    /// <inheritdoc />
    public async Task CloseLiveStreamAsync(string liveStreamId)
    {
        try
        {
            await _sources.CloseLiveStream(liveStreamId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not close live stream {Id} after refusing it", liveStreamId);
        }
    }
}
