using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyBitrateGuard.Network;

/// <summary>
/// Measures how fast the server can upload to the internet, which is what limits streams to remote viewers.
/// </summary>
public class UploadSpeedTest
{
    /// <summary>
    /// The public endpoint that receives and discards the test data.
    /// </summary>
    public static readonly Uri DefaultTarget = new("https://speed.cloudflare.com/__up");

    private readonly IHttpClientFactory _http;
    private readonly ILogger<UploadSpeedTest> _logger;
    private readonly SemaphoreSlim _running = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="UploadSpeedTest"/> class.
    /// </summary>
    /// <param name="http">The HTTP client factory.</param>
    /// <param name="logger">The logger.</param>
    public UploadSpeedTest(IHttpClientFactory http, ILogger<UploadSpeedTest> logger)
    {
        _http = http;
        _logger = logger;
    }

    internal Uri Target { get; init; } = DefaultTarget;

    // Parallel connections fill links that a single TCP connection cannot, for example with high latency.
    internal int Connections { get; init; } = 4;

    // Skipped at the start, while TCP speeds up and send buffers fill without data leaving the server.
    internal TimeSpan Warmup { get; init; } = TimeSpan.FromSeconds(3);

    internal TimeSpan Measurement { get; init; } = TimeSpan.FromSeconds(8);

    internal long RequestBytes { get; init; } = 25_000_000;

    /// <summary>
    /// Gets the total time a test takes.
    /// </summary>
    public TimeSpan Duration => Warmup + Measurement;

    /// <summary>
    /// Runs the test.
    /// </summary>
    /// <param name="cancellationToken">Stops the test.</param>
    /// <returns>The upload speed in bits per second, or null when a test is already running.</returns>
    /// <exception cref="SpeedTestException">The test endpoint could not be reached or refused the data.</exception>
    public async Task<long?> RunAsync(CancellationToken cancellationToken)
    {
        if (!await _running.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var bitrate = await MeasureAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Upload speed test measured {Mbps:0.##} Mbps", bitrate / 1_000_000.0);
            return bitrate;
        }
        finally
        {
            _running.Release();
        }
    }

    private async Task<long> MeasureAsync(CancellationToken cancellationToken)
    {
        var client = _http.CreateClient(NamedClient.Default);
        var counter = new ByteCounter();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var uploads = Task.WhenAll(Enumerable.Range(0, Connections).Select(_ => UploadUntilStopped(client, counter, stop)));

        long bytes;
        TimeSpan elapsed;
        try
        {
            // Returns early only when every upload has failed.
            await Task.WhenAny(uploads, Task.Delay(Warmup, cancellationToken)).ConfigureAwait(false);
            var startBytes = counter.Total;
            var clock = Stopwatch.StartNew();
            await Task.WhenAny(uploads, Task.Delay(Measurement, cancellationToken)).ConfigureAwait(false);
            bytes = counter.Total - startBytes;
            elapsed = clock.Elapsed;
        }
        finally
        {
            // Errors are read from the task below.
            await stop.CancelAsync().ConfigureAwait(false);
            await uploads.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (uploads.Exception?.InnerExceptions.FirstOrDefault(e => e is not OperationCanceledException) is { } error)
        {
            throw new SpeedTestException($"The upload to {Target.Host} failed: {error.Message}", error);
        }

        if (bytes <= 0 || elapsed <= TimeSpan.Zero)
        {
            throw new SpeedTestException($"No data could be sent to {Target.Host}.", null);
        }

        return (long)(bytes * 8 / elapsed.TotalSeconds);
    }

    private async Task UploadUntilStopped(HttpClient client, ByteCounter counter, CancellationTokenSource stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, Target)
                {
                    // One connection per upload. With HTTP/2 they would share one.
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                    Content = new UploadContent(RequestBytes, counter),
                };
                using var response = await client.SendAsync(request, stop.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"HTTP status {(int)response.StatusCode}", null, response.StatusCode);
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            // One failed connection would make the result too low, so the whole test fails.
            await stop.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class ByteCounter
    {
        private long _total;

        public long Total => Interlocked.Read(ref _total);

        public void Add(long bytes) => Interlocked.Add(ref _total, bytes);
    }

    /// <summary>
    /// Random data, so that nothing on the way can compress it, counted as it is handed to the network.
    /// </summary>
    private sealed class UploadContent : HttpContent
    {
        private static readonly byte[] Chunk = RandomNumberGenerator.GetBytes(64 * 1024);
        private readonly long _length;
        private readonly ByteCounter _counter;

        public UploadContent(long length, ByteCounter counter)
        {
            _length = length;
            _counter = counter;
            Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            for (var left = _length; left > 0;)
            {
                var size = (int)Math.Min(left, Chunk.Length);
                await stream.WriteAsync(Chunk.AsMemory(0, size), cancellationToken).ConfigureAwait(false);
                _counter.Add(size);
                left -= size;
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }
    }
}

/// <summary>
/// The upload speed could not be measured.
/// </summary>
public class SpeedTestException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SpeedTestException"/> class.
    /// </summary>
    /// <param name="message">What went wrong.</param>
    /// <param name="innerException">The cause.</param>
    public SpeedTestException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
