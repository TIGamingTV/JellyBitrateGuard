using Jellyfin.Plugin.JellyBitrateGuard.Configuration;
using Jellyfin.Plugin.JellyBitrateGuard.Network;
using Jellyfin.Plugin.JellyBitrateGuard.Streams;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.JellyBitrateGuard.Server;

/// <summary>
/// Hooks the plugin into the server.
/// </summary>
public class ServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        // Read the settings on every use, so changes apply without a restart.
        Func<PluginConfiguration> config = () => Plugin.Instance?.Configuration ?? new PluginConfiguration();
        serviceCollection.AddSingleton(config);
        serviceCollection.AddSingleton<ClientResolver>();
        serviceCollection.AddSingleton<IMediaSourceResolver, MediaSourceResolver>();
        serviceCollection.AddSingleton<UploadSpeedTest>();
        AddGuard(serviceCollection, TimeProvider.System, () => config().IdleTimeout);
        serviceCollection.AddHostedService<PlaybackReports>();
    }

    internal static void AddGuard(IServiceCollection services, TimeProvider time, Func<TimeSpan> idleTimeout)
    {
        services.AddSingleton(new StreamLedger(time, idleTimeout));
        services.AddSingleton<StreamGateFilter>();
        services.AddSingleton<PlaybackInfoFilter>();
        services.Configure<MvcOptions>(options =>
        {
            options.Filters.AddService<StreamGateFilter>();
            options.Filters.AddService<PlaybackInfoFilter>();
        });
    }
}
