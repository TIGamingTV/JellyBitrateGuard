using System.Globalization;
using Microsoft.Extensions.Primitives;

namespace Jellyfin.Plugin.JellyBitrateGuard.Streams;

/// <summary>
/// The parts of a stream URL that matter for the limit. Used for real requests and for the
/// transcoding URLs in a playback info response, so both count the same bitrate.
/// </summary>
public sealed record StreamParameters
{
    /// <summary>Gets a value indicating whether this is an audio stream.</summary>
    public bool IsAudio { get; init; }

    /// <summary>Gets a value indicating whether the server picks direct play or transcoding itself.</summary>
    public bool IsUniversal { get; init; }

    /// <summary>Gets a value indicating whether the original file is sent.</summary>
    public bool IsStatic { get; init; }

    /// <summary>Gets the device id.</summary>
    public string? DeviceId { get; init; }

    /// <summary>Gets the media source id.</summary>
    public string? MediaSourceId { get; init; }

    /// <summary>Gets the play session id.</summary>
    public string? PlaySessionId { get; init; }

    /// <summary>Gets the live stream id.</summary>
    public string? LiveStreamId { get; init; }

    /// <summary>Gets the target video bitrate.</summary>
    public long? VideoBitrate { get; init; }

    /// <summary>Gets the target audio bitrate.</summary>
    public long? AudioBitrate { get; init; }

    /// <summary>Gets the total bitrate the client allows.</summary>
    public long? MaxStreamingBitrate { get; init; }

    /// <summary>Gets the accepted video codecs, best first.</summary>
    public IReadOnlyList<string> VideoCodecs { get; init; } = [];

    /// <summary>Gets a value indicating whether the video may be copied without encoding.</summary>
    public bool MayCopyVideo { get; init; } = true;

    /// <summary>
    /// Reads the parameters from a query.
    /// </summary>
    /// <param name="get">Returns a query value. Must ignore case.</param>
    /// <param name="isAudio">Whether this is an audio stream.</param>
    /// <param name="isUniversal">Whether this is the universal audio endpoint.</param>
    /// <returns>The parameters.</returns>
    public static StreamParameters Parse(Func<string, StringValues> get, bool isAudio, bool isUniversal = false)
    {
        // Jellyfin still accepts all values packed into "params", which then win over the others.
        var packed = Text(get("params"))?.Split(';') ?? [];

        string? Value(string name, int index)
            => index < packed.Length && !string.IsNullOrWhiteSpace(packed[index]) ? packed[index] : Text(get(name));

        var reasons = Text(get("transcodeReasons")) ?? string.Empty;
        var burnsSubtitles = Number(Value("subtitleStreamIndex", 7)) >= 0
            && string.Equals(Value("subtitleMethod", 25) ?? "Encode", "Encode", StringComparison.OrdinalIgnoreCase);

        return new StreamParameters
        {
            IsAudio = isAudio,
            IsUniversal = isUniversal,
            IsStatic = IsTrue(Value("static", 3)),
            DeviceId = Value("deviceId", 1),
            MediaSourceId = Value("mediaSourceId", 2),
            PlaySessionId = Value("playSessionId", 20),
            LiveStreamId = Value("liveStreamId", 22),
            VideoBitrate = Positive(Value("videoBitRate", 8)),
            AudioBitrate = Positive(Value("audioBitRate", 9)),
            MaxStreamingBitrate = Positive(Text(get("maxStreamingBitrate"))),
            VideoCodecs = (Value("videoCodec", 4) ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            MayCopyVideo = !burnsSubtitles
                && !IsFalse(Text(get("allowVideoStreamCopy")))
                && !IsFalse(Text(get("enableAutoStreamCopy")))
                && !reasons.Contains("Video", StringComparison.OrdinalIgnoreCase)
                && !reasons.Contains("ContainerBitrateExceedsLimit", StringComparison.OrdinalIgnoreCase)
        };
    }

    private static string? Text(StringValues values)
    {
        // Jellyfin binds the first value when a parameter is repeated.
        var value = values.Count > 0 ? values[0] : null;
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static long? Number(string? value)
        => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static long? Positive(string? value) => Number(value) is > 0 and var number ? number : null;

    private static bool IsTrue(string? value) => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private static bool IsFalse(string? value) => string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
}
