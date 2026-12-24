using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.JellyBitrateGuard.Streams;

/// <summary>
/// Estimates how much bitrate a stream will use.
/// </summary>
public static class BitrateEstimator
{
    /// <summary>
    /// Estimates the bitrate of a stream in bits per second.
    /// </summary>
    /// <param name="source">The media source, if known.</param>
    /// <param name="stream">The requested stream.</param>
    /// <param name="unknownBitrate">The value to use when the bitrate cannot be determined.</param>
    /// <returns>The estimate, always above zero.</returns>
    public static long Estimate(MediaSourceInfo? source, StreamParameters stream, long unknownBitrate)
    {
        var total = AverageBitrate(source);
        if (stream.IsStatic)
        {
            return total ?? unknownBitrate;
        }

        var audioStream = source?.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Audio);
        if (stream.IsAudio)
        {
            var ceiling = AudioCeiling(audioStream, total);
            return Math.Min(stream.AudioBitrate ?? stream.MaxStreamingBitrate ?? long.MaxValue, ceiling);
        }

        var audio = Math.Min(stream.AudioBitrate ?? long.MaxValue, AudioCeiling(audioStream, null));
        var videoStream = source?.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        var sourceVideo = Positive(videoStream?.BitRate) ?? Positive(total - (audioStream?.BitRate ?? 0));

        var target = stream.VideoBitrate;
        if (source?.FallbackMaxStreamingBitrate is > 0 and var fallback && target > fallback)
        {
            target = fallback;
        }

        if (sourceVideo is not { } video)
        {
            return target is { } requested ? Math.Min(requested + audio, unknownBitrate) : unknownBitrate;
        }

        var codec = videoStream?.Codec;
        var accepted = stream.VideoCodecs.Count == 0
            || stream.VideoCodecs.Any(c => c.Equals("copy", StringComparison.OrdinalIgnoreCase) || c.Equals(codec, StringComparison.OrdinalIgnoreCase));
        if (stream.MayCopyVideo && accepted && (target is null || target >= video))
        {
            return video + audio;
        }

        return Math.Min(target ?? long.MaxValue, EncodedCeiling(video, codec, stream.VideoCodecs.FirstOrDefault())) + audio;
    }

    /// <summary>
    /// Gets the average bitrate of the original file.
    /// </summary>
    /// <param name="source">The media source.</param>
    /// <returns>The bitrate, or <c>null</c> if unknown.</returns>
    public static long? AverageBitrate(MediaSourceInfo? source)
    {
        if (source is null)
        {
            return null;
        }

        if (source.Bitrate is > 0)
        {
            return source.Bitrate;
        }

        if (source.Size is > 0 && source.RunTimeTicks is > 0)
        {
            return Positive((long)(source.Size.Value * 8d / TimeSpan.FromTicks(source.RunTimeTicks.Value).TotalSeconds));
        }

        return Positive(source.MediaStreams?.Where(s => !s.IsExternal).Sum(s => (long)(s.BitRate ?? 0)));
    }

    // Audio is either copied or encoded with at most 128 kbps per channel, 640 kbps for surround.
    private static long AudioCeiling(MediaStream? audio, long? total)
    {
        var channels = audio?.Channels is > 0 and var count ? count : 2;
        var encoded = channels >= 6 ? 640_000 : channels * 128_000L;
        return Math.Max(encoded, total ?? audio?.BitRate ?? 0);
    }

    // Mirrors how Jellyfin raises the target above the source bitrate: low bitrates are boosted,
    // and so are sources in a more efficient codec than the output.
    private static long EncodedCeiling(long source, string? inputCodec, string? outputCodec)
    {
        var boosted = source switch
        {
            <= 2_000_000 => source * 2.5,
            <= 3_000_000 => source * 2,
            _ => source
        };

        var factor = Math.Max(CodecFactor(outputCodec) / CodecFactor(inputCodec), 1);
        factor = boosted switch
        {
            <= 500_000 => Math.Max(factor, 4),
            <= 1_000_000 => Math.Max(factor, 3),
            <= 2_000_000 => Math.Max(factor, 2.5),
            <= 3_000_000 => Math.Max(factor, 2),
            >= 30_000_000 => 1,
            _ => factor
        };

        return (long)(boosted * factor);
    }

    private static double CodecFactor(string? codec) => codec?.ToLowerInvariant() switch
    {
        "h265" or "hevc" or "vp9" => .6,
        "av1" => .5,
        _ => 1
    };

    private static long? Positive(long? value) => value > 0 ? value : null;
}
