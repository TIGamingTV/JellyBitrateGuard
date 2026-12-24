using Jellyfin.Plugin.JellyBitrateGuard.Streams;
using Microsoft.Extensions.Time.Testing;

namespace Jellyfin.Plugin.JellyBitrateGuard.Tests;

public class StreamLedgerTests
{
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(5);
    private readonly FakeTimeProvider _time = new();
    private readonly StreamLedger _ledger;

    public StreamLedgerTests() => _ledger = new StreamLedger(_time, () => Idle);

    private long Used => _ledger.Snapshot().Sum(s => s.Bitrate);

    [Fact]
    public void AcceptsUntilTheLimitIsUsedUp()
    {
        Assert.True(Start("a", "1", 6));
        Assert.True(Start("b", "2", 4));
        Assert.False(Start("c", "3", 1));
        Assert.Equal(10, Used);
    }

    [Fact]
    public void ZeroMeansNoLimitButStillCounts()
    {
        Assert.True(Start("a", "1", 1000, limit: 0));
        Assert.True(Start("b", "2", 1000, limit: 0));
        Assert.Equal(2000, Used);
    }

    [Fact]
    public void SimultaneousStartsNeverExceedTheLimit()
    {
        var admitted = 0;
        Parallel.For(0, 500, i =>
        {
            if (Start("device" + i, "s" + i, 3))
            {
                Interlocked.Increment(ref admitted);
            }
        });
        Assert.Equal(3, admitted);
        Assert.Equal(9, Used);
    }

    [Fact]
    public void RunningStreamContinuesWhenTheLimitIsLowered()
    {
        Assert.True(Start("a", "1", 8));
        Assert.True(Start("a", "1", 8, limit: 2));
    }

    [Fact]
    public void OwnSlotDoesNotBlockTheNextItem()
    {
        Assert.True(Start("a", "1", 8));
        Assert.True(_ledger.WouldFit("a", 9, 10));
        Assert.True(Start("a", "2", 9));
        Assert.Equal(9, Used);
    }

    [Fact]
    public void LateStopDoesNotFreeTheNextItem()
    {
        Start("a", "1", 8);
        Start("a", "2", 5);
        _ledger.Stop("a", "1", ["item1"]);
        Assert.Equal(5, Used);
    }

    [Fact]
    public void TwoTabsShareOneSlotAndNeitherIsCutOff()
    {
        Start("a", "1", 8);
        Start("a", "2", 2);
        Assert.Equal(8, Used);
        Assert.True(Start("b", "3", 2));
        Assert.True(Start("a", "1", 8));
        Assert.True(Start("a", "2", 2));
    }

    [Fact]
    public void StopFreesTheSlotAtOnce()
    {
        Start("a", "1", 10);
        _ledger.Stop("a", "1", ["item1"]);
        Assert.True(Start("b", "2", 10));
    }

    [Fact]
    public void StopMatchesTheItemWhenTheUrlHadNoSession()
    {
        Close(_ledger.Admit(Stream("a", null, "item1"), 10, 10));
        _ledger.Stop("a", "reported-later", ["item1"]);
        Assert.Equal(0, Used);
    }

    [Fact]
    public void LeftoverRequestAfterAStopOnlyHoldsTheSlotBriefly()
    {
        Start("a", "1", 10);
        _ledger.Stop("a", "1", ["item1"]);
        Start("a", "1", 10);
        _time.Advance(StreamLedger.ShortLease + TimeSpan.FromSeconds(1));
        Assert.Equal(0, Used);
    }

    [Fact]
    public void RestartAfterAStopKeepsTheSlotOnceReported()
    {
        Start("a", "1", 10);
        _ledger.Stop("a", "1", ["item1"]);
        Start("a", "1", 10);
        _ledger.Report("a", "1", ["item1"]);
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(10, Used);
    }

    [Fact]
    public void SilentClientIsFreedAfterTheTimeout()
    {
        Start("a", "1", 10);
        _time.Advance(Idle - TimeSpan.FromSeconds(1));
        Assert.False(Start("b", "2", 10));
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(Start("b", "2", 10));
    }

    [Fact]
    public void OpenRequestKeepsTheSlot()
    {
        var lease = _ledger.Admit(Stream("a", "1"), 10, 10).Lease!;
        _time.Advance(Idle * 10);
        Assert.Equal(10, Used);
        lease.Close(false);
        _time.Advance(Idle * 2);
        Assert.Equal(0, Used);
    }

    [Fact]
    public void ProgressReportsKeepAPausedStream()
    {
        Start("a", "1", 10);
        for (var i = 0; i < 10; i++)
        {
            _time.Advance(Idle / 2);
            _ledger.Report("a", "1", ["item1"]);
        }

        Assert.Equal(10, Used);
    }

    [Fact]
    public void PingKeepsAPausedTranscode()
    {
        Start("a", "1", 10);
        _time.Advance(Idle / 2);
        _ledger.Ping("1");
        _time.Advance(Idle * 0.75);
        Assert.Equal(10, Used);
    }

    [Fact]
    public void ReplacedStreamWithoutAStopIsDroppedOnceTheNextOneReports()
    {
        Start("a", "1", 9);
        Start("a", "2", 2);
        _time.Advance(StreamLedger.ReplacedGrace + TimeSpan.FromSeconds(1));
        _ledger.Report("a", "2", ["item2"]);
        Assert.Equal(2, Used);
    }

    [Fact]
    public void LowerQualityReplacesTheStoppedEncoding()
    {
        Start("a", "1", 9);
        _ledger.EncodingStopped("1");
        Assert.Equal(9, Used);
        Start("a", "2", 3);
        Assert.Equal(3, Used);
    }

    [Fact]
    public void ServerSideStopDoesNotFreeAStreamThatIsStillSending()
    {
        var lease = _ledger.Admit(Stream("a", "1"), 10, 10).Lease!;
        _ledger.Stop("a", null, ["item1"]);
        Assert.Equal(10, Used);
        lease.Close(false);
        Assert.Equal(0, Used);
    }

    [Fact]
    public void FailedFirstRequestGivesTheSlotBack()
    {
        _ledger.Admit(Stream("a", "1"), 10, 10).Lease!.Close(true);
        Assert.Equal(0, Used);
    }

    [Fact]
    public void FailedLaterRequestKeepsTheSlot()
    {
        Start("a", "1", 10);
        _ledger.TryContinue(Stream("a", "1"))!.Close(true);
        Assert.Equal(10, Used);
    }

    [Fact]
    public void ClosingAnOldRequestDoesNotTouchARestartedStream()
    {
        var old = _ledger.Admit(Stream("a", "1"), 10, 10).Lease!;
        _ledger.Stop("a", "1", ["item1"]);
        var current = _ledger.Admit(Stream("a", "1"), 10, 10).Lease!;
        old.Close(true);
        Assert.Equal(10, Used);
        current.Close(false);
    }

    private static StreamIdentity Stream(string device, string? session, string? item = null)
        => new(device, $"{item ?? "item" + session}|{session}", session, [item ?? "item" + session], device);

    private static bool Close(Admission admission)
    {
        admission.Lease?.Close(false);
        return admission.Lease is not null;
    }

    private bool Start(string device, string session, long bitrate, long limit = 10)
        => Close(_ledger.Admit(Stream(device, session), bitrate, limit));
}
