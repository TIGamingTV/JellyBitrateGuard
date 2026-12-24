using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Plugin.JellyBitrateGuard.Configuration;
using Jellyfin.Plugin.JellyBitrateGuard.Server;
using Jellyfin.Plugin.JellyBitrateGuard.Streams;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Jellyfin.Plugin.JellyBitrateGuard.Tests;

/// <summary>
/// Runs the real filters against controllers with the same names and routes as Jellyfin's.
/// Every test file has 6 Mbps; the limit is 10 Mbps.
/// </summary>
public sealed class SimulatedServerTests : IAsyncLifetime
{
    private static readonly Guid Movie = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();
    private readonly PluginConfiguration _config = new() { LimitMbps = 10 };
    private readonly ISessionManager _sessions = Substitute.For<ISessionManager>();
    private readonly IMediaSourceResolver _media = Substitute.For<IMediaSourceResolver>();
    private readonly INetworkManager _network = Substitute.For<INetworkManager>();
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _media.ResolveAsync(default, default, default, default)
            .ReturnsForAnyArgs(new ResolvedMedia("Movie", new MediaSourceInfo { Bitrate = 6_000_000, MediaStreams = [] }));
        _network.IsInLocalNetwork(Arg.Any<IPAddress>()).Returns(true);
        var host = Substitute.For<IServerApplicationHost>();
        host.SystemId.Returns("server-id");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddControllers().AddApplicationPart(typeof(SimulatedServerTests).Assembly);
        builder.Services.AddSingleton<Func<PluginConfiguration>>(() => _config);
        builder.Services.AddSingleton(_media);
        builder.Services.AddSingleton(_network);
        builder.Services.AddSingleton(host);
        builder.Services.AddSingleton(_sessions);
        builder.Services.AddSingleton<ClientResolver>();
        ServiceRegistrator.AddGuard(builder.Services, new FakeTimeProvider(), () => TimeSpan.FromMinutes(5));
        builder.Services.AddHostedService<PlaybackReports>();
        _app = builder.Build();
        _app.Use((context, next) =>
        {
            if (context.Request.Headers["Device"].FirstOrDefault() is { } device)
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-DeviceId", device)], "test"));
            }

            if (context.Request.Headers["Resolved-Viewer"].FirstOrDefault() is { } viewer)
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(viewer);
            }

            return next();
        });
        _app.MapControllers();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    [Fact]
    public async Task SecondStreamThatDoesNotFitGets429()
    {
        Assert.Equal(HttpStatusCode.OK, await Play("a", Movie));
        var refused = await Send("b", $"/Videos/{Movie}/stream?static=true");
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.NotNull(refused.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.OK, await Play("a", Movie));
    }

    [Fact]
    public async Task OnlyOneOfManySimultaneousStartsWins()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Play("device" + i, Movie)));
        Assert.Single(results, HttpStatusCode.OK);
        Assert.Equal(39, results.Count(r => r == HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task StopReportFreesTheSlot()
    {
        await Play("a", Movie);
        RaiseStop("a", Movie);
        Assert.Equal(HttpStatusCode.OK, await Play("b", Movie));
    }

    [Fact]
    public async Task LateStopForThePreviousItemKeepsTheSlot()
    {
        await Play("a", Movie);
        await Play("a", Other);
        RaiseStop("a", Movie);
        Assert.Equal(HttpStatusCode.TooManyRequests, await Play("b", Movie));
    }

    [Fact]
    public async Task HeadRequestsAndOtherEndpointsDoNotReserve()
    {
        using var head = new HttpRequestMessage(HttpMethod.Head, $"/Videos/{Movie}/stream?static=true");
        head.Headers.Add("Device", "a");
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(head)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send("a", "/Videos/other")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await Play("b", Movie));
    }

    [Fact]
    public async Task FailedStartDoesNotHoldTheSlot()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await Send("a", $"/Videos/{Movie}/stream?static=true&fail=true")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await Play("b", Movie));
    }

    [Fact]
    public async Task ApiKeyClientsDoNotShareTheServersSlot()
    {
        Assert.Equal(HttpStatusCode.OK, (await Send("server-id", $"/Videos/{Movie}/stream?static=true&deviceId=x")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send("server-id", $"/Videos/{Movie}/stream?static=true&deviceId=y")).StatusCode);
    }

    [Fact]
    public async Task LocalDevicesCountUnlessTheSettingIsOn()
    {
        await Play("a", Movie);
        Assert.Equal(HttpStatusCode.TooManyRequests, await Play("b", Movie));
        _config.IgnoreLocalNetwork = true;
        Assert.Equal(HttpStatusCode.OK, await Play("b", Movie));
    }

    [Fact]
    public async Task ViewersBehindAnUnknownProxyAreNeverTreatedAsLocal()
    {
        _config.IgnoreLocalNetwork = true;
        Assert.Equal(HttpStatusCode.OK, (await Send("a", $"/Videos/{Movie}/stream?static=true", "203.0.113.5")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send("b", $"/Videos/{Movie}/stream?static=true", "203.0.113.6")).StatusCode);
    }

    [Theory]
    [InlineData("192.168.1.20", true)]
    [InlineData("203.0.113.5", false)]
    public async Task ViewersBehindAKnownProxyAreJudgedByTheirOwnAddress(string viewer, bool ignored)
    {
        _config.IgnoreLocalNetwork = true;
        _config.LimitMbps = 1;
        _network.IsInLocalNetwork(Arg.Any<IPAddress>()).Returns(call => call.Arg<IPAddress>().ToString().StartsWith("192.168.", StringComparison.Ordinal));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/Videos/{Movie}/stream?static=true");
        request.Headers.Add("Resolved-Viewer", viewer);
        request.Headers.Add("X-Original-For", "10.0.0.2:443");
        request.Headers.Add("X-Real-IP", viewer);
        request.Headers.Add("Forwarded", "for=" + viewer);
        var response = await _client.SendAsync(request);
        Assert.Equal(ignored ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [Fact]
    public async Task PlaybackInfoKeepsOnlyVersionsThatFit()
    {
        await Play("a", Movie);
        var info = await PlaybackInfo("b");
        Assert.Equal(["small"], info.GetProperty("mediaSources").EnumerateArray().Select(s => s.GetProperty("id").GetString()));
        Assert.Equal(JsonValueKind.Null, info.GetProperty("errorCode").ValueKind);
    }

    [Fact]
    public async Task PlaybackInfoReportsRateLimitAndClosesTheTuner()
    {
        _config.LimitMbps = 1;
        var info = await PlaybackInfo("b");
        Assert.Equal(0, info.GetProperty("mediaSources").GetArrayLength());
        Assert.Equal((int)PlaybackErrorCode.RateLimitExceeded, info.GetProperty("errorCode").GetInt32());
        await _media.Received(1).CloseLiveStreamAsync("opened-tuner");
    }

    [Fact]
    public async Task PlaybackInfoLeavesATunerOpenThatWasAlreadyInUse()
    {
        _config.LimitMbps = 1;
        await PlaybackInfo("b", "?liveStreamId=opened-tuner");
        await _media.DidNotReceiveWithAnyArgs().CloseLiveStreamAsync(default!);
    }

    [Fact]
    public async Task NothingIsRefusedWhileTheLimitIsOff()
    {
        _config.LimitMbps = 0;
        Assert.Equal(HttpStatusCode.OK, await Play("a", Movie));
        Assert.Equal(HttpStatusCode.OK, await Play("b", Movie));
        Assert.Equal(2, (await PlaybackInfo("c")).GetProperty("mediaSources").GetArrayLength());
    }

    private async Task<HttpStatusCode> Play(string device, Guid item)
        => (await Send(device, $"/Videos/{item}/stream?static=true")).StatusCode;

    private async Task<HttpResponseMessage> Send(string device, string url, string? forwardedFor = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Device", device);
        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
        }

        return await _client.SendAsync(request);
    }

    private async Task<JsonElement> PlaybackInfo(string device, string query = "")
        => await (await Send(device, $"/Items/{Movie}/PlaybackInfo{query}")).Content.ReadFromJsonAsync<JsonElement>();

    private void RaiseStop(string device, Guid item)
        => _sessions.PlaybackStopped += Raise.EventWith(new PlaybackStopEventArgs { DeviceId = device, MediaSourceId = item.ToString("N") });
}

[ApiController]
[Route("Videos")]
public class VideosController : ControllerBase
{
    [HttpGet("{itemId}/stream")]
    [HttpHead("{itemId}/stream")]
    public ActionResult GetVideoStream([FromRoute] Guid itemId, [FromQuery] bool fail) => fail ? NotFound() : Content("video " + itemId);

    [HttpGet("other")]
    public ActionResult GetOther() => Ok();
}

[ApiController]
[Route("")]
public class MediaInfoController : ControllerBase
{
    [HttpGet("Items/{itemId}/PlaybackInfo")]
    public ActionResult<PlaybackInfoResponse> GetPlaybackInfo([FromRoute] Guid itemId, [FromQuery] string? liveStreamId) => new PlaybackInfoResponse
    {
        PlaySessionId = itemId + liveStreamId,
        MediaSources =
        [
            new MediaSourceInfo { Id = "big", Bitrate = 6_000_000, LiveStreamId = "opened-tuner", MediaStreams = [] },
            new MediaSourceInfo { Id = "small", Bitrate = 3_000_000, MediaStreams = [] }
        ]
    };
}
