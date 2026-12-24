using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.JellyBitrateGuard.Configuration;

/// <summary>
/// Plugin settings. The raw values come from the settings page; use the derived members in code.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the total limit in Mbps. 0 turns the limit off.
    /// </summary>
    public double LimitMbps { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether devices on the local network are ignored.
    /// </summary>
    public bool IgnoreLocalNetwork { get; set; }

    /// <summary>
    /// Gets or sets the bitrate counted for streams whose bitrate is unknown, in Mbps.
    /// </summary>
    public double UnknownBitrateMbps { get; set; } = 10;

    /// <summary>
    /// Gets or sets the number of seconds after which a silent client loses its slot.
    /// </summary>
    public int IdleTimeoutSeconds { get; set; } = 300;

    internal long LimitBps => ToBps(LimitMbps, 0);

    internal long UnknownBitrateBps => ToBps(UnknownBitrateMbps, 10_000_000);

    internal TimeSpan IdleTimeout => TimeSpan.FromSeconds(Math.Clamp(IdleTimeoutSeconds, 60, 3600));

    private static long ToBps(double mbps, long fallback)
        => double.IsFinite(mbps) && mbps > 0 ? (long)(Math.Min(mbps, 1_000_000) * 1_000_000) : fallback;
}
