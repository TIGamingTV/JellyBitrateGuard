using System.Globalization;
using Jellyfin.Plugin.JellyBitrateGuard.Configuration;
using Jellyfin.Plugin.JellyBitrateGuard.Streams;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyBitrateGuard.Server;

/// <summary>
/// Guards the video and audio endpoints. The first request of a stream takes the slot; if the
/// stream does not fit, the server answers 429.
/// </summary>
public class StreamGateFilter : IAsyncResourceFilter
{
    private readonly StreamLedger _ledger;
    private readonly ClientResolver _clients;
    private readonly IMediaSourceResolver _media;
    private readonly Func<PluginConfiguration> _config;
    private readonly ILogger<StreamGateFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamGateFilter"/> class.
    /// </summary>
    /// <param name="ledger">The ledger.</param>
    /// <param name="clients">The client resolver.</param>
    /// <param name="media">The media source resolver.</param>
    /// <param name="config">Returns the current settings.</param>
    /// <param name="logger">The logger.</param>
    public StreamGateFilter(
        StreamLedger ledger,
        ClientResolver clients,
        IMediaSourceResolver media,
        Func<PluginConfiguration> config,
        ILogger<StreamGateFilter> logger)
    {
        _ledger = ledger;
        _clients = clients;
        _media = media;
        _config = config;
        _logger = logger;
    }

    private enum Endpoint
    {
        Other,
        Video,
        Audio,
        UniversalAudio,
        EncodingStopped,
        Ping
    }

    /// <inheritdoc />
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var endpoint = Classify(context.ActionDescriptor as ControllerActionDescriptor);
        var request = context.HttpContext.Request;
        if (endpoint is Endpoint.EncodingStopped or Endpoint.Ping)
        {
            await next().ConfigureAwait(false);
            if (request.Query["playSessionId"].FirstOrDefault() is { Length: > 0 } session)
            {
                if (endpoint == Endpoint.Ping)
                {
                    _ledger.Ping(session);
                }
                else
                {
                    _ledger.EncodingStopped(session);
                }
            }

            return;
        }

        var config = _config();
        if (endpoint == Endpoint.Other
            || HttpMethods.IsHead(request.Method)
            || !Guid.TryParse(context.RouteData.Values["itemId"]?.ToString(), out var itemId)
            || _clients.IsExempt(context.HttpContext, config))
        {
            await next().ConfigureAwait(false);
            return;
        }

        var stream = StreamParameters.Parse(name => request.Query[name], endpoint != Endpoint.Video, endpoint == Endpoint.UniversalAudio);
        var identity = Identify(context.HttpContext, itemId, stream);
        var lease = _ledger.TryContinue(identity);
        if (lease is null)
        {
            var media = await _media.ResolveAsync(itemId, stream.MediaSourceId, stream.LiveStreamId, context.HttpContext.RequestAborted).ConfigureAwait(false);
            if (media is null)
            {
                // Unknown item: let Jellyfin answer with its own error.
                await next().ConfigureAwait(false);
                return;
            }

            var bitrate = BitrateEstimator.Estimate(media.Source, stream, config.UnknownBitrateBps);
            identity = identity with { Label = $"{identity.Label}: {media.Name}" };
            var admission = _ledger.Admit(identity, bitrate, config.LimitBps);
            if (admission.Lease is null)
            {
                _logger.LogInformation(
                    "Refused {Stream}: needs {Bitrate} Mbps, but {Used} of {Limit} Mbps are in use",
                    identity.Label,
                    Mbps(bitrate),
                    Mbps(admission.UsedByOthers),
                    Mbps(config.LimitBps));
                context.HttpContext.Response.Headers.RetryAfter = "30";
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                context.Result = new ContentResult
                {
                    StatusCode = StatusCodes.Status429TooManyRequests,
                    ContentType = "text/plain",
                    Content = "The server's streaming bandwidth is in use. Try again when another stream has ended."
                };
                return;
            }

            lease = admission.Lease;
        }

        var failed = true;
        try
        {
            var executed = await next().ConfigureAwait(false);
            var response = context.HttpContext.Response;
            failed = (executed.Exception is not null && !response.HasStarted) || response.StatusCode >= 400;
        }
        finally
        {
            lease.Close(failed);
        }
    }

    internal static string Mbps(long bitrate) => (bitrate / 1_000_000d).ToString("0.##", CultureInfo.InvariantCulture);

    private static Endpoint Classify(ControllerActionDescriptor? action) => (action?.ControllerName, action?.ActionName) switch
    {
        ("Videos", "GetVideoStream" or "GetVideoStreamByContainer") => Endpoint.Video,
        ("DynamicHls", "GetLiveHlsStream" or "GetMasterHlsVideoPlaylist" or "GetVariantHlsVideoPlaylist" or "GetHlsVideoSegment") => Endpoint.Video,
        ("Audio", "GetAudioStream" or "GetAudioStreamByContainer") => Endpoint.Audio,
        ("DynamicHls", "GetMasterHlsAudioPlaylist" or "GetVariantHlsAudioPlaylist" or "GetHlsAudioSegment") => Endpoint.Audio,
        ("UniversalAudio", "GetUniversalAudioStream") => Endpoint.UniversalAudio,
        ("HlsSegment", "StopEncodingProcess") => Endpoint.EncodingStopped,
        ("Playstate", "PingPlaybackSession") => Endpoint.Ping,
        _ => Endpoint.Other
    };

    private StreamIdentity Identify(HttpContext context, Guid itemId, StreamParameters stream)
    {
        var ids = new List<string> { itemId.ToString("N") };
        if (PlaybackReports.Normalize(stream.MediaSourceId) is { } sourceId)
        {
            ids.Add(sourceId);
        }

        var key = string.Join(
            '|',
            ids[0],
            ids.ElementAtOrDefault(1),
            stream.PlaySessionId,
            stream.LiveStreamId,
            stream.IsStatic,
            stream.VideoBitrate,
            stream.AudioBitrate,
            stream.MaxStreamingBitrate);
        return new StreamIdentity(_clients.GetDevice(context, stream.DeviceId), key, stream.PlaySessionId, ids, ClientResolver.GetClientName(context));
    }
}
