using Jellyfin.Plugin.JellyBitrateGuard.Streams;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.JellyBitrateGuard.Server;

/// <summary>
/// Feeds playback reports into the ledger: progress keeps a slot, a stop frees it.
/// </summary>
public class PlaybackReports : IHostedService
{
    private readonly ISessionManager _sessions;
    private readonly StreamLedger _ledger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackReports"/> class.
    /// </summary>
    /// <param name="sessions">The session manager.</param>
    /// <param name="ledger">The ledger.</param>
    public PlaybackReports(ISessionManager sessions, StreamLedger ledger)
    {
        _sessions = sessions;
        _ledger = ledger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart += OnProgress;
        _sessions.PlaybackProgress += OnProgress;
        _sessions.PlaybackStopped += OnStopped;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart -= OnProgress;
        _sessions.PlaybackProgress -= OnProgress;
        _sessions.PlaybackStopped -= OnStopped;
        return Task.CompletedTask;
    }

    internal static string? Normalize(string? id)
        => string.IsNullOrEmpty(id) ? null : Guid.TryParse(id, out var guid) ? guid.ToString("N") : id;

    private static List<string> Ids(PlaybackProgressEventArgs e)
    {
        var ids = new List<string>();
        if (e.Item is not null)
        {
            ids.Add(e.Item.Id.ToString("N"));
        }

        if (Normalize(e.MediaSourceId) is { } sourceId)
        {
            ids.Add(sourceId);
        }

        return ids;
    }

    private static string? Session(PlaybackProgressEventArgs e) => string.IsNullOrEmpty(e.PlaySessionId) ? null : e.PlaySessionId;

    private void OnProgress(object? sender, PlaybackProgressEventArgs e)
    {
        // The server repeats the last report by itself, even when the client is long gone.
        if (!e.IsAutomated && !string.IsNullOrEmpty(e.DeviceId))
        {
            _ledger.Report(e.DeviceId, Session(e), Ids(e));
        }
    }

    private void OnStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.DeviceId))
        {
            _ledger.Stop(e.DeviceId, Session(e), Ids(e));
        }
    }
}
