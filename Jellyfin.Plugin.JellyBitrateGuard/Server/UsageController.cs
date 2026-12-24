using System.Net.Mime;
using Jellyfin.Plugin.JellyBitrateGuard.Configuration;
using Jellyfin.Plugin.JellyBitrateGuard.Streams;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyBitrateGuard.Server;

/// <summary>
/// Live usage for the settings page.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("JellyBitrateGuard")]
[Produces(MediaTypeNames.Application.Json)]
public class UsageController : ControllerBase
{
    private readonly StreamLedger _ledger;
    private readonly ClientResolver _clients;
    private readonly IServerConfigurationManager _server;
    private readonly Func<PluginConfiguration> _config;

    /// <summary>
    /// Initializes a new instance of the <see cref="UsageController"/> class.
    /// </summary>
    /// <param name="ledger">The ledger.</param>
    /// <param name="clients">The client resolver.</param>
    /// <param name="server">The server configuration.</param>
    /// <param name="config">Returns the current settings.</param>
    public UsageController(StreamLedger ledger, ClientResolver clients, IServerConfigurationManager server, Func<PluginConfiguration> config)
    {
        _ledger = ledger;
        _clients = clients;
        _server = server;
        _config = config;
    }

    /// <summary>
    /// Gets the slots in use.
    /// </summary>
    /// <response code="200">Usage returned.</response>
    /// <returns>The usage.</returns>
    [HttpGet("Usage")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<UsageDto> GetUsage()
    {
        var slots = _ledger.Snapshot();
        return new UsageDto(
            _config().LimitBps,
            slots.Sum(s => s.Bitrate),
            slots.Select(s => new SlotDto(s.Label, s.Bitrate, s.IdleSeconds)).ToList(),
            _server.GetNetworkConfiguration().KnownProxies.Length > 0,
            _clients.SawUnknownProxy);
    }
}

/// <summary>
/// The live usage.
/// </summary>
/// <param name="Limit">The limit in bits per second, 0 when off.</param>
/// <param name="Used">The bitrate in use.</param>
/// <param name="Streams">The slots.</param>
/// <param name="HasKnownProxies">Whether Jellyfin has known proxies configured.</param>
/// <param name="SawUnknownProxy">Whether requests came through a proxy Jellyfin does not know.</param>
public sealed record UsageDto(long Limit, long Used, IReadOnlyList<SlotDto> Streams, bool HasKnownProxies, bool SawUnknownProxy);

/// <summary>
/// One slot.
/// </summary>
/// <param name="Name">The client and title.</param>
/// <param name="Bitrate">The bitrate counted.</param>
/// <param name="IdleSeconds">Seconds since the last sign of life.</param>
public sealed record SlotDto(string Name, long Bitrate, int IdleSeconds);
