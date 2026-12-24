using Jellyfin.Plugin.JellyBitrateGuard.Configuration;
using Jellyfin.Plugin.JellyBitrateGuard.Streams;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace Jellyfin.Plugin.JellyBitrateGuard.Tests;

public class BitrateEstimatorTests
{
    private const long Unknown = 10_000_000;

    [Theory]
    [InlineData("?Static=true", 20_000_000)] // the file's average bitrate
    [InlineData("?VideoCodec=h264&VideoBitrate=4000000&AudioBitrate=128000", 4_128_000)] // transcode to the target
    [InlineData("?VideoCodec=h264&VideoBitrate=139000000&AudioBitrate=384000", 19_384_000)] // remux, not the huge target
    [InlineData("?VideoCodec=hevc&VideoBitrate=139000000&AudioBitrate=256000", 19_256_000)] // transcode, capped at the source
    [InlineData("?VideoCodec=h264&VideoBitrate=139000000&AudioBitrate=999999999", 19_640_000)] // surround audio is capped
    public void EstimatesVideo(string query, long expected)
        => Assert.Equal(expected, BitrateEstimator.Estimate(Movie("h264", 19_000_000), Parse(query), Unknown));

    [Fact]
    public void EfficientSourceMayGrowWhenEncodedToH264()
        => Assert.Equal(10_000_000 + 128_000, BitrateEstimator.Estimate(Movie("hevc", 6_000_000), Parse("?VideoCodec=h264&VideoBitrate=139000000&AudioBitrate=128000"), Unknown));

    [Fact]
    public void BurnedInSubtitlesPreventACopy()
        => Assert.Equal(10_128_000, BitrateEstimator.Estimate(Movie("hevc", 6_000_000), Parse("?VideoCodec=h264,hevc&VideoBitrate=139000000&AudioBitrate=128000&SubtitleStreamIndex=3&SubtitleMethod=Encode"), Unknown));

    [Theory]
    [InlineData("?Static=true", Unknown)]
    [InlineData("?VideoCodec=h264&VideoBitrate=3000000&AudioBitrate=128000", 3_128_000)]
    [InlineData("?VideoCodec=h264&VideoBitrate=139000000&AudioBitrate=128000", Unknown)]
    public void UsesTheConfiguredValueForUnknownSources(string query, long expected)
        => Assert.Equal(expected, BitrateEstimator.Estimate(new MediaSourceInfo { MediaStreams = [] }, Parse(query), Unknown));

    [Fact]
    public void FallsBackToSizeAndRuntime()
        => Assert.Equal(8_000_000, BitrateEstimator.AverageBitrate(new MediaSourceInfo { Size = 60_000_000, RunTimeTicks = TimeSpan.FromMinutes(1).Ticks, MediaStreams = [] }));

    [Fact]
    public void UniversalAudioIsCappedAtTheSource()
    {
        var song = new MediaSourceInfo { Bitrate = 900_000, MediaStreams = [new MediaStream { Type = MediaStreamType.Audio, Channels = 2, BitRate = 900_000 }] };
        Assert.Equal(900_000, BitrateEstimator.Estimate(song, Parse("?MaxStreamingBitrate=140000000", true), Unknown));
        Assert.Equal(192_000, BitrateEstimator.Estimate(song, Parse("?MaxStreamingBitrate=192000", true), Unknown));
    }

    [Fact]
    public void ReadsPackedLegacyParameters()
    {
        var stream = Parse("?params=;dev;src;false;h264;aac;1;;4000000;128000;;;;;;;;;;;play");
        Assert.Equal("dev", stream.DeviceId);
        Assert.Equal("src", stream.MediaSourceId);
        Assert.Equal("play", stream.PlaySessionId);
        Assert.Equal(4_000_000, stream.VideoBitrate);
        Assert.Equal(128_000, stream.AudioBitrate);
        Assert.False(stream.IsStatic);
    }

    [Theory]
    [InlineData(double.NaN, 0)]
    [InlineData(-5, 0)]
    [InlineData(0, 0)]
    [InlineData(12.5, 12_500_000)]
    public void InvalidLimitsTurnTheLimitOff(double mbps, long expected)
        => Assert.Equal(expected, new PluginConfiguration { LimitMbps = mbps }.LimitBps);

    private static MediaSourceInfo Movie(string codec, int videoBitrate) => new()
    {
        Bitrate = videoBitrate + 1_000_000,
        MediaStreams =
        [
            new MediaStream { Type = MediaStreamType.Video, Codec = codec, BitRate = videoBitrate },
            new MediaStream { Type = MediaStreamType.Audio, Codec = "ac3", Channels = 6, BitRate = 384_000 }
        ]
    };

    private static StreamParameters Parse(string query, bool isAudio = false)
    {
        var values = QueryHelpers.ParseQuery(query);
        return StreamParameters.Parse(name => values.TryGetValue(name, out var value) ? value : StringValues.Empty, isAudio);
    }
}
