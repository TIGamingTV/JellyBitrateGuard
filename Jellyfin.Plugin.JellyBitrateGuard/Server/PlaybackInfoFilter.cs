using Jellyfin.Plugin.JellyBitrateGuard.Configuration;
using Jellyfin.Plugin.JellyBitrateGuard.Streams;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Jellyfin.Plugin.JellyBitrateGuard.Server;

/// <summary>
/// Removes versions that do not fit from playback info responses, so apps can show a proper
/// error before they start. This does not reserve anything.
/// </summary>
public class PlaybackInfoFilter : IAsyncActionFilter
{
    private readonly StreamLedger _ledger;
    private readonly ClientResolver _clients;
    private readonly IMediaSourceResolver _media;
    private readonly Func<PluginConfiguration> _config;
    private readonly ILogger<PlaybackInfoFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackInfoFilter"/> class.
    /// </summary>
    /// <param name="ledger">The ledger.</param>
    /// <param name="clients">The client resolver.</param>
    /// <param name="media">The media source resolver.</param>
    /// <param name="config">Returns the current settings.</param>
    /// <param name="logger">The logger.</param>
    public PlaybackInfoFilter(
        StreamLedger ledger,
        ClientResolver clients,
        IMediaSourceResolver media,
        Func<PluginConfiguration> config,
        ILogger<PlaybackInfoFilter> logger)
    {
        _ledger = ledger;
        _clients = clients;
        _media = media;
        _config = config;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.ActionDescriptor is not ControllerActionDescriptor
            {
                ControllerName: "MediaInfo",
                ActionName: "GetPlaybackInfo" or "GetPostedPlaybackInfo"
            })
        {
            await next().ConfigureAwait(false);
            return;
        }

        var requestedLiveStream = RequestedLiveStream(context.ActionArguments);
        var executed = await next().ConfigureAwait(false);
        var config = _config();
        if (config.LimitBps <= 0
            || executed.Result is not ObjectResult { Value: PlaybackInfoResponse { ErrorCode: null, MediaSources.Count: > 0 } info }
            || _clients.IsExempt(context.HttpContext, config))
        {
            return;
        }

        var device = _clients.GetDevice(context.HttpContext, null);
        var fitting = new List<MediaSourceInfo>();
        foreach (var source in info.MediaSources)
        {
            var bitrate = BitrateEstimator.Estimate(source, Parameters(source), config.UnknownBitrateBps);
            if (_ledger.WouldFit(device, bitrate, config.LimitBps))
            {
                fitting.Add(source);
                continue;
            }

            _logger.LogInformation(
                "Version {Name} does not fit for {Client}: needs {Bitrate} Mbps",
                source.Name,
                ClientResolver.GetClientName(context.HttpContext),
                StreamGateFilter.Mbps(bitrate));

            // Asking for playback info may already have opened a tuner, which nobody would close.
            if (!string.IsNullOrEmpty(source.LiveStreamId) && !string.Equals(source.LiveStreamId, requestedLiveStream, StringComparison.Ordinal))
            {
                await _media.CloseLiveStreamAsync(source.LiveStreamId).ConfigureAwait(false);
            }
        }

        if (fitting.Count == info.MediaSources.Count)
        {
            return;
        }

        info.MediaSources = fitting;
        if (fitting.Count == 0)
        {
            info.ErrorCode = PlaybackErrorCode.RateLimitExceeded;
        }
    }

    private static StreamParameters Parameters(MediaSourceInfo source)
    {
        if (source.SupportsDirectPlay || source.SupportsDirectStream || string.IsNullOrEmpty(source.TranscodingUrl))
        {
            return new StreamParameters { IsStatic = true };
        }

        var url = source.TranscodingUrl;
        var start = url.IndexOf('?', StringComparison.Ordinal);
        var query = QueryHelpers.ParseQuery(start < 0 ? string.Empty : url[start..]);
        return StreamParameters.Parse(
            name => query.TryGetValue(name, out var value) ? value : StringValues.Empty,
            url.Contains("/audio/", StringComparison.OrdinalIgnoreCase));
    }

    // The request type is not part of the public Jellyfin packages.
    private static string? RequestedLiveStream(IDictionary<string, object?> arguments)
    {
        if (arguments.TryGetValue("liveStreamId", out var id) && id is string text && text.Length > 0)
        {
            return text;
        }

        return arguments.TryGetValue("playbackInfoDto", out var body)
            ? body?.GetType().GetProperty("LiveStreamId")?.GetValue(body) as string
            : null;
    }
}
