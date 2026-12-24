using Jellyfin.Plugin.JellyBitrateGuard.Configuration;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.JellyBitrateGuard.Server;

/// <summary>
/// Works out which device a request belongs to and whether it counts towards the limit.
/// </summary>
public class ClientResolver
{
    private readonly INetworkManager _network;
    private readonly IServerApplicationHost _host;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClientResolver"/> class.
    /// </summary>
    /// <param name="network">The network manager.</param>
    /// <param name="host">The server.</param>
    public ClientResolver(INetworkManager network, IServerApplicationHost host)
    {
        _network = network;
        _host = host;
    }

    /// <summary>
    /// Gets a value indicating whether requests arrived through a proxy that Jellyfin does not trust.
    /// </summary>
    public bool SawUnknownProxy { get; private set; }

    /// <summary>
    /// Gets the device a request belongs to.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="requestedDeviceId">The device id from the URL, if any.</param>
    /// <returns>The device key. For signed-in clients it equals the device id of their session.</returns>
    public string GetDevice(HttpContext context, string? requestedDeviceId)
    {
        var signedIn = Claim(context, "Jellyfin-DeviceId");

        // Requests with an API key and no device get the id of the server itself. Using that would
        // put unrelated clients into one slot.
        if (signedIn is not null && !string.Equals(signedIn, _host.SystemId, StringComparison.OrdinalIgnoreCase))
        {
            return signedIn;
        }

        return requestedDeviceId ?? "ip:" + context.GetNormalizedRemoteIP();
    }

    /// <summary>
    /// Gets a short description of the client.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <returns>The description.</returns>
    public static string GetClientName(HttpContext context)
    {
        var parts = new[] { Claim(context, System.Security.Claims.ClaimTypes.Name), Claim(context, "Jellyfin-Client"), Claim(context, "Jellyfin-Device") };
        var name = string.Join(" / ", parts.Where(p => p is not null));
        return name.Length > 0 ? name : "Unknown client";
    }

    /// <summary>
    /// Checks whether a request is exempt because it comes from the local network.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="config">The settings.</param>
    /// <returns>Whether the request is not counted.</returns>
    public bool IsExempt(HttpContext context, PluginConfiguration config)
    {
        // Once a known proxy is resolved, X-Forwarded-For is replaced by X-Original-For. Otherwise
        // the address is that of the proxy and says nothing about where the viewer is.
        var headers = context.Request.Headers;
        var viaUnknownProxy = headers.ContainsKey("X-Forwarded-For")
            || (!headers.ContainsKey("X-Original-For") && (headers.ContainsKey("Forwarded") || headers.ContainsKey("X-Real-IP")));
        if (viaUnknownProxy)
        {
            SawUnknownProxy = true;
            return false;
        }

        return config.IgnoreLocalNetwork && _network.IsInLocalNetwork(context.GetNormalizedRemoteIP());
    }

    private static string? Claim(HttpContext context, string type)
        => context.User.FindFirst(type)?.Value is { Length: > 0 } value ? value : null;
}
