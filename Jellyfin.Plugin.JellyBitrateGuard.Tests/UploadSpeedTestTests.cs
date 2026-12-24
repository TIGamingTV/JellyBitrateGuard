using System.Diagnostics;
using System.Net;
using Jellyfin.Plugin.JellyBitrateGuard.Network;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Jellyfin.Plugin.JellyBitrateGuard.Tests;

public class UploadSpeedTestTests
{
    [Fact]
    public async Task MeasuresTheRateTheLinkAccepts()
    {
        var link = new Uplink(bytesPerSecond: 2_500_000);
        var bitrate = await Create(link).RunAsync(CancellationToken.None);

        // 20 Mbps, with room for slow test machines.
        Assert.InRange(bitrate!.Value, 16_000_000, 24_000_000);
        Assert.All(link.Versions, v => Assert.Equal(HttpVersion.Version11, v));
        Assert.True(link.Versions.Count >= 3, "Every connection uploads");
    }

    [Fact]
    public async Task FailsWhenTheEndpointRefusesTheData()
    {
        var test = Create(new Uplink(bytesPerSecond: 0, status: HttpStatusCode.TooManyRequests));
        var clock = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<SpeedTestException>(() => test.RunAsync(CancellationToken.None));
        Assert.Contains("429", error.Message, StringComparison.Ordinal);
        Assert.True(clock.Elapsed < test.Duration, "Does not wait for the full test");
    }

    [Fact]
    public async Task FailsWhenTheEndpointCannotBeReached()
    {
        var test = Create(new Uplink(bytesPerSecond: 0, unreachable: true));
        await Assert.ThrowsAsync<SpeedTestException>(() => test.RunAsync(CancellationToken.None));
    }

    [Fact]
    public async Task OnlyOneTestRunsAtATime()
    {
        var test = Create(new Uplink(bytesPerSecond: 1_000_000));
        var first = test.RunAsync(CancellationToken.None);
        Assert.Null(await test.RunAsync(CancellationToken.None));
        Assert.NotNull(await first);
        Assert.NotNull(await test.RunAsync(CancellationToken.None));
    }

    [Fact]
    public async Task StopsWhenTheCallerGivesUp()
    {
        var test = Create(new Uplink(bytesPerSecond: 1_000_000));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => test.RunAsync(cancel.Token));
        Assert.NotNull(await test.RunAsync(CancellationToken.None));
    }

    private static UploadSpeedTest Create(Uplink link)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(link));
        return new UploadSpeedTest(factory, NullLogger<UploadSpeedTest>.Instance)
        {
            Target = new Uri("https://speed.test/up"),
            Warmup = TimeSpan.FromMilliseconds(300),
            Measurement = TimeSpan.FromSeconds(1.5),
            RequestBytes = 1_000_000,
        };
    }

    /// <summary>
    /// A shared upload link with a fixed speed. Each request reads its body through it.
    /// </summary>
    private sealed class Uplink : HttpMessageHandler
    {
        private readonly long _bytesPerSecond;
        private readonly HttpStatusCode _status;
        private readonly bool _unreachable;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Lock _lock = new();
        private long _accepted;

        public Uplink(long bytesPerSecond, HttpStatusCode status = HttpStatusCode.OK, bool unreachable = false)
        {
            _bytesPerSecond = bytesPerSecond;
            _status = status;
            _unreachable = unreachable;
        }

        public List<Version> Versions { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                Versions.Add(request.Version);
            }

            if (_unreachable)
            {
                throw new HttpRequestException("Name or service not known");
            }

            if (_status == HttpStatusCode.OK)
            {
                await request.Content!.CopyToAsync(new LinkStream(this), cancellationToken);
            }

            return new HttpResponseMessage(_status);
        }

        private async Task Send(int bytes, CancellationToken cancellationToken)
        {
            TimeSpan due;
            lock (_lock)
            {
                _accepted += bytes;
                due = TimeSpan.FromSeconds((double)_accepted / _bytesPerSecond);
            }

            var wait = due - _clock.Elapsed;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, cancellationToken);
            }
        }

        private sealed class LinkStream(Uplink link) : Stream
        {
            public override bool CanRead => false;

            public override bool CanSeek => false;

            public override bool CanWrite => true;

            public override long Length => throw new NotSupportedException();

            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
                => await link.Send(buffer.Length, cancellationToken);

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => link.Send(count, cancellationToken);

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
