namespace Jellyfin.Plugin.JellyBitrateGuard.Streams;

/// <summary>
/// Identifies one stream of one device.
/// </summary>
/// <param name="Device">The device that owns the slot.</param>
/// <param name="Key">Identifies the exact stream, including the requested quality.</param>
/// <param name="PlaySessionId">The play session, if the client sent one.</param>
/// <param name="ItemIds">The normalized item and media source ids.</param>
/// <param name="Label">What the settings page shows for this stream.</param>
public sealed record StreamIdentity(
    string Device,
    string Key,
    string? PlaySessionId,
    IReadOnlyCollection<string> ItemIds,
    string Label);

/// <summary>
/// The outcome of asking for a slot.
/// </summary>
/// <param name="Lease">The open request, or <c>null</c> when the stream was refused.</param>
/// <param name="UsedByOthers">The bitrate held by all other devices.</param>
public readonly record struct Admission(StreamLease? Lease, long UsedByOthers);

/// <summary>
/// One slot as shown on the settings page.
/// </summary>
/// <param name="Device">The device.</param>
/// <param name="Label">The client and title.</param>
/// <param name="Bitrate">The bitrate counted for the slot.</param>
/// <param name="IdleSeconds">Seconds since the last sign of life.</param>
public sealed record SlotInfo(string Device, string Label, long Bitrate, int IdleSeconds);

/// <summary>
/// Keeps track of the shared bitrate budget. All decisions happen under one lock, so two
/// simultaneous starts can never both take the last slot.
/// </summary>
/// <remarks>
/// A device holds one slot, which counts as the highest bitrate among its active streams.
/// Once admitted, a stream stays admitted until it stops or goes silent, even when the limit
/// is lowered or the same device opens something else.
/// </remarks>
public sealed class StreamLedger
{
    /// <summary>
    /// How long a stream that is probably over may stay silent before it is dropped.
    /// </summary>
    internal static readonly TimeSpan ShortLease = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a stream may stay silent while its device reports playing something else.
    /// </summary>
    internal static readonly TimeSpan ReplacedGrace = TimeSpan.FromSeconds(60);

    private readonly Lock _lock = new();
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan> _idleTimeout;
    private readonly Dictionary<string, Dictionary<string, Entry>> _devices = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Device, string Key), DateTimeOffset> _recentlyStopped = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamLedger"/> class.
    /// </summary>
    /// <param name="time">The clock.</param>
    /// <param name="idleTimeout">Returns the current idle timeout.</param>
    public StreamLedger(TimeProvider time, Func<TimeSpan> idleTimeout)
    {
        _time = time;
        _idleTimeout = idleTimeout;
    }

    /// <summary>
    /// Continues a stream that already has a slot.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <returns>The open request, or <c>null</c> if the stream is not known.</returns>
    public StreamLease? TryContinue(StreamIdentity stream)
    {
        lock (_lock)
        {
            Purge();
            return Find(stream) is { } entry ? Open(entry, false) : null;
        }
    }

    /// <summary>
    /// Continues a stream, or starts it if its full bitrate fits in what is left.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <param name="bitrate">The bitrate to reserve.</param>
    /// <param name="limit">The total limit, or 0 for no limit.</param>
    /// <returns>The decision.</returns>
    public Admission Admit(StreamIdentity stream, long bitrate, long limit)
    {
        lock (_lock)
        {
            Purge();
            var others = UsedByOthers(stream.Device);
            if (Find(stream) is { } known)
            {
                return new Admission(Open(known, false), others);
            }

            if (!Fits(others, bitrate, limit))
            {
                return new Admission(null, others);
            }

            if (!_devices.TryGetValue(stream.Device, out var entries))
            {
                _devices[stream.Device] = entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
            }

            // The client switched quality: the encoding it stopped is replaced by this stream.
            foreach (var old in entries.Values.Where(e => e.Ending && e.OpenRequests == 0).ToList())
            {
                entries.Remove(old.Stream.Key);
            }

            var entry = new Entry(stream, bitrate)
            {
                // A leftover request just after a stop must not hold the slot for the full timeout.
                Ending = _recentlyStopped.ContainsKey((stream.Device, stream.Key))
            };
            entries[stream.Key] = entry;
            return new Admission(Open(entry, true), others);
        }
    }

    /// <summary>
    /// Checks whether a stream would fit, without reserving anything.
    /// </summary>
    /// <param name="device">The asking device. Its own slot does not count against it.</param>
    /// <param name="bitrate">The bitrate.</param>
    /// <param name="limit">The total limit, or 0 for no limit.</param>
    /// <returns>Whether it fits.</returns>
    public bool WouldFit(string device, long bitrate, long limit)
    {
        lock (_lock)
        {
            Purge();
            return Fits(UsedByOthers(device), bitrate, limit);
        }
    }

    /// <summary>
    /// Handles a playback report from a client, which keeps the slot, for example while paused.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="playSessionId">The play session, if reported.</param>
    /// <param name="itemIds">The reported item and media source ids.</param>
    public void Report(string device, string? playSessionId, IReadOnlyCollection<string> itemIds)
    {
        lock (_lock)
        {
            Purge();
            if (!_devices.TryGetValue(device, out var entries))
            {
                return;
            }

            var now = _time.GetUtcNow();
            var matched = entries.Values.Where(e => SameSession(e, playSessionId) || SameItem(e, itemIds)).ToList();
            foreach (var entry in matched)
            {
                entry.LastActivity = now;
                if (SameSession(entry, playSessionId) || entry.Stream.PlaySessionId is null || playSessionId is null)
                {
                    entry.Ending = false;
                    entry.EndWithRequest = false;
                }
            }

            if (matched.Count == 0)
            {
                return;
            }

            foreach (var old in entries.Values.Except(matched).ToList())
            {
                if (old.OpenRequests == 0 && now - old.LastActivity > ReplacedGrace)
                {
                    Remove(old);
                }
            }
        }
    }

    /// <summary>
    /// Keeps the streams of a play session alive.
    /// </summary>
    /// <param name="playSessionId">The play session.</param>
    public void Ping(string playSessionId)
    {
        lock (_lock)
        {
            Purge();
            foreach (var entry in All().Where(e => SameSession(e, playSessionId)))
            {
                entry.LastActivity = _time.GetUtcNow();
            }
        }
    }

    /// <summary>
    /// Handles a stop. Only the stopped stream is freed, so a late report for the previous
    /// item cannot free the slot of the next one.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <param name="playSessionId">The play session, if reported.</param>
    /// <param name="itemIds">The reported item and media source ids.</param>
    public void Stop(string device, string? playSessionId, IReadOnlyCollection<string> itemIds)
    {
        lock (_lock)
        {
            Purge();
            if (!_devices.TryGetValue(device, out var entries))
            {
                return;
            }

            foreach (var entry in entries.Values.ToList())
            {
                if (SameSession(entry, playSessionId))
                {
                    RemoveStopped(entry);
                }
                else if (!SameItem(entry, itemIds) && (playSessionId is not null || itemIds.Count > 0))
                {
                    continue;
                }
                else if (playSessionId is not null && entry.Stream.PlaySessionId is not null)
                {
                    // Same title, other session: either a restart or a session id the server made up.
                    // Let it prove that it is still alive.
                    entry.Ending = true;
                    entry.LastActivity = _time.GetUtcNow();
                }
                else if (playSessionId is null && entry.OpenRequests > 0)
                {
                    // Also sent by the server itself for clients that do not report progress,
                    // which may well still be streaming.
                    entry.EndWithRequest = true;
                }
                else
                {
                    RemoveStopped(entry);
                }
            }
        }
    }

    /// <summary>
    /// Handles a client ending a transcode, which happens on stop and on a quality change.
    /// </summary>
    /// <param name="playSessionId">The play session.</param>
    public void EncodingStopped(string playSessionId)
    {
        lock (_lock)
        {
            Purge();
            foreach (var entry in All().Where(e => SameSession(e, playSessionId)))
            {
                entry.Ending = true;
                entry.LastActivity = _time.GetUtcNow();
            }
        }
    }

    /// <summary>
    /// Lists the slots in use.
    /// </summary>
    /// <returns>The slots.</returns>
    public IReadOnlyList<SlotInfo> Snapshot()
    {
        lock (_lock)
        {
            Purge();
            var now = _time.GetUtcNow();
            return _devices
                .Select(d =>
                {
                    var latest = d.Value.Values.MaxBy(e => e.LastActivity)!;
                    var idle = d.Value.Values.Any(e => e.OpenRequests > 0) ? TimeSpan.Zero : now - latest.LastActivity;
                    return new SlotInfo(d.Key, latest.Stream.Label, Weight(d.Value), (int)idle.TotalSeconds);
                })
                .OrderByDescending(s => s.Bitrate)
                .ToList();
        }
    }

    internal void Close(Entry entry, bool release)
    {
        lock (_lock)
        {
            entry.OpenRequests--;
            entry.LastActivity = _time.GetUtcNow();
            if (entry.OpenRequests == 0 && (release || entry.EndWithRequest))
            {
                Remove(entry);
            }
        }
    }

    private static bool Fits(long others, long bitrate, long limit) => limit <= 0 || others + bitrate <= limit;

    private static bool SameSession(Entry entry, string? playSessionId)
        => playSessionId is not null && string.Equals(entry.Stream.PlaySessionId, playSessionId, StringComparison.OrdinalIgnoreCase);

    private static bool SameItem(Entry entry, IReadOnlyCollection<string> itemIds)
        => entry.Stream.ItemIds.Any(id => itemIds.Contains(id, StringComparer.OrdinalIgnoreCase));

    private static long Weight(Dictionary<string, Entry> entries) => entries.Values.Max(e => e.Bitrate);

    private IEnumerable<Entry> All() => _devices.Values.SelectMany(d => d.Values);

    private long UsedByOthers(string device)
        => _devices.Where(d => !string.Equals(d.Key, device, StringComparison.Ordinal)).Sum(d => Weight(d.Value));

    private Entry? Find(StreamIdentity stream)
        => _devices.TryGetValue(stream.Device, out var entries) ? entries.GetValueOrDefault(stream.Key) : null;

    private StreamLease Open(Entry entry, bool isNew)
    {
        entry.OpenRequests++;
        entry.EndWithRequest = false;
        entry.LastActivity = _time.GetUtcNow();
        return new StreamLease(this, entry, isNew);
    }

    private void Remove(Entry entry)
    {
        // The entry may already be gone, or replaced by a newer one with the same key.
        if (Find(entry.Stream) != entry)
        {
            return;
        }

        var entries = _devices[entry.Stream.Device];
        entries.Remove(entry.Stream.Key);
        if (entries.Count == 0)
        {
            _devices.Remove(entry.Stream.Device);
        }
    }

    private void RemoveStopped(Entry entry)
    {
        Remove(entry);
        _recentlyStopped[(entry.Stream.Device, entry.Stream.Key)] = _time.GetUtcNow();
    }

    private void Purge()
    {
        var now = _time.GetUtcNow();
        var idle = _idleTimeout();
        foreach (var entry in All().Where(e => e.OpenRequests == 0).ToList())
        {
            if (now - entry.LastActivity > (entry.Ending ? ShortLease : idle))
            {
                Remove(entry);
            }
        }

        foreach (var (key, _) in _recentlyStopped.Where(s => now - s.Value > ShortLease).ToList())
        {
            _recentlyStopped.Remove(key);
        }
    }

    internal sealed class Entry(StreamIdentity stream, long bitrate)
    {
        public StreamIdentity Stream { get; } = stream;

        public long Bitrate { get; } = bitrate;

        public DateTimeOffset LastActivity { get; set; }

        public int OpenRequests { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the stream is probably over and gets the short timeout.
        /// </summary>
        public bool Ending { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the slot is freed when the last open request ends.
        /// </summary>
        public bool EndWithRequest { get; set; }
    }
}

/// <summary>
/// An open request of an admitted stream. While it is open, the slot cannot time out.
/// </summary>
public sealed class StreamLease
{
    private readonly StreamLedger _ledger;
    private readonly StreamLedger.Entry _entry;
    private int _closed;

    internal StreamLease(StreamLedger ledger, StreamLedger.Entry entry, bool isNew)
    {
        _ledger = ledger;
        _entry = entry;
        IsNew = isNew;
    }

    /// <summary>
    /// Gets a value indicating whether this request took the slot.
    /// </summary>
    public bool IsNew { get; }

    /// <summary>
    /// Ends the request.
    /// </summary>
    /// <param name="failed">Whether nothing was streamed. A slot taken by this request is then freed.</param>
    public void Close(bool failed)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _ledger.Close(_entry, failed && IsNew);
        }
    }
}
