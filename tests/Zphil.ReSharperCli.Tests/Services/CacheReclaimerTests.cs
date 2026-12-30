using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Services;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Services;

/// <summary>
///     Pins what lets <see cref="CacheReclaimer" /> delete directories nobody named: it acts only on the proof,
///     only under the path's lease, only on what a recorded path attributes, and it leaves a record behind
///     whenever it could not finish.
/// </summary>
/// <remarks>
///     Which evidence makes a checkout gone is <see cref="GoneCheckoutProof" />'s own tests' subject. The declines
///     here are the ones that show the sweep hands the proof this marker's own facts, each asserted with the
///     verdict it logged, so a cache left alone for some other reason does not pass.
/// </remarks>
public sealed class CacheReclaimerTests : IDisposable
{
    /// <summary>Long enough that only a hang reaches it.</summary>
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

    private readonly string _cacheHome;
    private readonly FakeEnvironment _environment = new();
    private readonly ILoggerFactory _loggerFactory;
    private readonly CapturingLoggerProvider _logs = new();
    private readonly CacheReclaimer _reclaimer;
    private readonly JbRunLock _runLock;
    private readonly JbRunYield _runYield;

    public CacheReclaimerTests()
    {
        _cacheHome = _environment.CreateTempDirectory();
        _loggerFactory = Logs.Capturing(_logs);
        _runLock = JbRunners.Lock(TimeSpan.FromSeconds(1), _loggerFactory);
        _runYield = JbRunners.Yield(_loggerFactory);
        _reclaimer = JbRunners.Reclaimer(_runLock, _runYield, _loggerFactory);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _loggerFactory.Dispose();
        _environment.Dispose();
    }

    [Fact]
    public async Task SweepAsync_AgedCacheOfACheckoutThatIsGone_DropsEveryGenerationAndRecordOfItAndNothingElse()
    {
        // Arrange — the cache a deleted worktree left: its generation, the fork a concurrent jb made of it, and
        // every sidecar this server writes for a path. Beside it, a live checkout of the same solution file
        // name, whose generation differs from the gone one's only in the hash.
        CacheHomes.GoneCheckoutCache gone = PlantGone();
        string fork = CacheHomes.PlantFork(_cacheHome, gone.Generation);
        JbCostRecord.Stamp(gone.SolutionPath, _cacheHome, "inspectcode", JbCostBand.Cold, TimeSpan.FromSeconds(300), NullLogger.Instance);
        JbColdTombstone.Write(gone.SolutionPath, _cacheHome, NullLogger.Instance);

        string liveSolution = _environment.CreateCheckout("App.sln");
        string live = CacheHomes.PlantWarmDonor(_cacheHome, liveSolution);
        CacheHomes.BackDateWarmMarker(_cacheHome, liveSolution, GoneCheckoutProof.Grace + TimeSpan.FromHours(1));

        // Act
        await _reclaimer.SweepAsync(_cacheHome, Ct);

        // Assert
        Directory.Exists(gone.Generation).ShouldBeFalse();
        Directory.Exists(fork).ShouldBeFalse();
        File.Exists(JbWarmMarker.PathFor(gone.SolutionPath, _cacheHome)).ShouldBeFalse();
        File.Exists(JbCostRecord.PathFor(gone.SolutionPath, _cacheHome)).ShouldBeFalse();
        File.Exists(JbColdTombstone.PathFor(gone.SolutionPath, _cacheHome)).ShouldBeFalse();

        Directory.Exists(live).ShouldBeTrue();
    }

    [Fact]
    public async Task SweepAsync_GenerationNoRunEverStamped_IsLeftForACallerThatCanNameItsPath()
    {
        // A generation of the same solution file name with no marker at all, beside the one the
        // sweep reclaims: a run killed at the cap, or a jb started outside this server. Nothing records whose
        // it is, so only a caller naming its path can drop it.
        PlantGone();
        string unstamped = CacheHomes.PlantGenerationFor(_cacheHome, _environment.CreateSolutionPath("App.sln"));

        await _reclaimer.SweepAsync(_cacheHome, Ct);

        Directory.Exists(unstamped).ShouldBeTrue();
    }

    [Fact]
    public async Task SweepAsync_SolutionFileGoneFromADirectoryStillThere_LeavesTheCacheAlone()
    {
        // A missing solution file gets a marker past the screen and as far as the lease. What stops
        // the delete is the whole proof, evaluated once the lease is held.
        CacheHomes.GoneCheckoutCache moved = PlantGone();
        Directory.CreateDirectory(Path.GetDirectoryName(moved.SolutionPath)!);

        await _reclaimer.SweepAsync(_cacheHome, Ct);

        ShouldHaveBeenLeftAlone(moved, GoneCheckoutVerdict.SolutionDirectoryPresent);
    }

    [Fact]
    public async Task SweepAsync_MarkerStampedWithinTheGrace_LeavesTheCacheAlone()
    {
        // Gone by every reading of the filesystem, and used an hour short of the grace ago.
        CacheHomes.GoneCheckoutCache recent = PlantGone();
        CacheHomes.BackDateWarmMarker(_cacheHome, recent.SolutionPath, GoneCheckoutProof.Grace - TimeSpan.FromHours(1));

        await _reclaimer.SweepAsync(_cacheHome, Ct);

        ShouldHaveBeenLeftAlone(recent, GoneCheckoutVerdict.MarkerWithinGrace);
    }

    [Fact]
    public async Task SweepAsync_MarkerFiledUnderAnotherPathsKey_LeavesTheCacheAlone()
    {
        // The gone checkout's marker content, sitting in the marker file of some other path. The
        // lease and the sidecars are addressed by the key in the file name, so a path that key does not come
        // from is not one the sweep may act on.
        CacheHomes.GoneCheckoutCache gone = PlantGone();
        string misfiled = JbWarmMarker.PathFor(_environment.CreateSolutionPath("App.sln"), _cacheHome);
        File.Move(JbWarmMarker.PathFor(gone.SolutionPath, _cacheHome), misfiled);

        await _reclaimer.SweepAsync(_cacheHome, Ct);

        Directory.Exists(gone.Generation).ShouldBeTrue();
        ShouldHaveSingleVerdict().ShouldBe(GoneCheckoutVerdict.KeyMismatch);
    }

    [Fact]
    public async Task SweepAsync_MarkerRecordingNoPath_LeavesTheCacheAlone()
    {
        // A marker from a build of this server that recorded no path, over a checkout that is gone.
        // Nothing attributes the generation, so nothing can prove whose it is.
        string solutionPath = Path.Combine(_environment.CreateTempDirectory(), "gone", "App.sln");
        string generation = CacheHomes.PlantWarmDonorFromAnEarlierBuild(_cacheHome, solutionPath);
        CacheHomes.BackDateWarmMarker(_cacheHome, solutionPath, GoneCheckoutProof.Grace + TimeSpan.FromHours(1));

        await _reclaimer.SweepAsync(_cacheHome, Ct);

        Directory.Exists(generation).ShouldBeTrue();
        ShouldHaveSingleVerdict().ShouldBe(GoneCheckoutVerdict.NoPathRecorded);
    }

    [Fact]
    public async Task SweepAsync_GenerationHeldByARunInAnotherProcess_SkipsIt()
    {
        // The path's lock file held, as a jb run in another server process holds it. A sweep that
        // deleted here would take the cache out from under that run.
        CacheHomes.GoneCheckoutCache gone = PlantGone();
        await using FileStream otherProcess = CacheHomes.HoldLockFile(_cacheHome, gone.SolutionPath);

        await _reclaimer.SweepAsync(_cacheHome, Ct).WaitAsync(Generous, Ct);

        Directory.Exists(gone.Generation).ShouldBeTrue();
    }

    [Fact]
    public async Task SweepAsync_WhileACallTheUserIsWaitingOnIsInFlight_DoesNotStart()
    {
        CacheHomes.GoneCheckoutCache gone = PlantGone();
        using IDisposable foreground = _runYield.EnterForeground();

        await _reclaimer.SweepAsync(_cacheHome, Ct);

        Directory.Exists(gone.Generation).ShouldBeTrue();
    }

    [Fact]
    public async Task SweepAsync_BesideAnotherSpeculativeClaim_ReclaimsWithoutCancellingIt()
    {
        // A sweep is speculative work and never a foreground caller: entering as one would stand
        // down this server's pre-warm for a delete nobody asked for.
        CacheHomes.GoneCheckoutCache gone = PlantGone();
        using JbRunYield.SpeculativeRun other = _runYield.TryEnterSpeculative(Ct).ShouldNotBeNull();

        await _reclaimer.SweepAsync(_cacheHome, Ct);

        other.Token.IsCancellationRequested.ShouldBeFalse();
        Directory.Exists(gone.Generation).ShouldBeFalse();
    }

    [Fact]
    public async Task SweepAsync_GenerationThatWillNotDelete_KeepsANamelessMarkerThatALaterSweepFinishesFrom()
    {
        CacheHomes.GoneCheckoutCache gone = PlantGone();
        string markerPath = JbWarmMarker.PathFor(gone.SolutionPath, _cacheHome);

        // One sweep with the generation undeletable, as a jb this server does not know about leaves it.
        using (CacheHomes.BlockDeletionOf(gone.Generation))
        {
            await _reclaimer.SweepAsync(_cacheHome, Ct);
        }

        // The marker is how a sweep finds this path at all, so it is still there, and it names no
        // generation, so the directory that outlived the delete is offered to no cold checkout as a donor.
        Directory.Exists(gone.Generation).ShouldBeTrue();
        File.Exists(markerPath).ShouldBeTrue();
        NamedGeneration(gone.SolutionPath).ShouldBeNull();

        // The next session's sweep, with the holder gone.
        await _reclaimer.SweepAsync(_cacheHome, Ct);

        // Finished from the nameless marker, which kept the write time its last run gave it: a
        // marker dated by the withdrawal would sit out the grace again.
        Directory.Exists(gone.Generation).ShouldBeFalse();
        File.Exists(markerPath).ShouldBeFalse();
    }

    [Fact]
    public async Task SweepAsync_TombstoneThatWillNotClear_KeepsTheMarkerUntilItDoes()
    {
        // Every generation deletes, and the tombstone is held open by a handle that does not share
        // deletion. Clearing the marker here would leave a tombstone no sweep can find again, at a path where
        // it would deny the seeding to the next checkout created there.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to delete a file another handle holds open.");
        CacheHomes.GoneCheckoutCache gone = PlantGone();
        JbColdTombstone.Write(gone.SolutionPath, _cacheHome, NullLogger.Instance);
        string tombstonePath = JbColdTombstone.PathFor(gone.SolutionPath, _cacheHome);
        string markerPath = JbWarmMarker.PathFor(gone.SolutionPath, _cacheHome);

        using (new FileStream(tombstonePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await _reclaimer.SweepAsync(_cacheHome, Ct);
        }

        Directory.Exists(gone.Generation).ShouldBeFalse();
        File.Exists(tombstonePath).ShouldBeTrue();
        File.Exists(markerPath).ShouldBeTrue();

        // The next session's sweep.
        await _reclaimer.SweepAsync(_cacheHome, Ct);

        File.Exists(tombstonePath).ShouldBeFalse();
        File.Exists(markerPath).ShouldBeFalse();
    }

    [Fact]
    public async Task SweepAsync_CostRecordThatWillNotClear_KeepsTheMarkerUntilItDoes()
    {
        // Every generation deletes and the cost record is all that is left of the path, held open by a
        // handle that does not share deletion. The marker is how a sweep finds the path, so one cleared here
        // would leave a record no sweep can find again.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to delete a file another handle holds open.");
        CacheHomes.GoneCheckoutCache gone = PlantGone();
        JbCostRecord.Stamp(gone.SolutionPath, _cacheHome, "inspectcode", JbCostBand.Cold, TimeSpan.FromSeconds(300), NullLogger.Instance);
        string costRecordPath = JbCostRecord.PathFor(gone.SolutionPath, _cacheHome);
        string markerPath = JbWarmMarker.PathFor(gone.SolutionPath, _cacheHome);

        using (new FileStream(costRecordPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await _reclaimer.SweepAsync(_cacheHome, Ct);
        }

        Directory.Exists(gone.Generation).ShouldBeFalse("the first sweep did not delete the generation, so it never tried the sidecars");
        File.Exists(costRecordPath).ShouldBeTrue("the cost record was not held, so nothing was left to keep the marker for");
        File.Exists(markerPath).ShouldBeTrue("the marker was cleared over a cost record that stayed");

        // The next session's sweep.
        await _reclaimer.SweepAsync(_cacheHome, Ct);

        File.Exists(costRecordPath).ShouldBeFalse("the sweep with nothing holding the cost record left it");
        File.Exists(markerPath).ShouldBeFalse("the sweep that cleared the cost record left the marker");
    }

    [Fact]
    public async Task SweepAsync_MarkerThatWillNotDelete_IsReportedAsUnfinishedAndClearedByALaterSweep()
    {
        // The marker can be read and rewritten and not deleted, so every generation and the other
        // records go and the marker stays. A report of nothing left would be false, and the next session's
        // sweep is what clears it.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to delete a file another handle opened without sharing deletion.");
        CacheHomes.GoneCheckoutCache gone = PlantGone();
        string markerPath = JbWarmMarker.PathFor(gone.SolutionPath, _cacheHome);

        using (new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            await _reclaimer.SweepAsync(_cacheHome, Ct);
        }

        Directory.Exists(gone.Generation).ShouldBeFalse();
        File.Exists(markerPath).ShouldBeTrue();
        _logs.ShouldHaveSingleLineWith("Reclaimed").Property("Completion").ShouldBe("the next session's sweep finishes it");

        // The next session's sweep, with the holder gone.
        await _reclaimer.SweepAsync(_cacheHome, Ct);

        File.Exists(markerPath).ShouldBeFalse();
    }

    [Fact]
    public async Task SweepAsync_MarkerWhoseNameCannotBeWithdrawn_DeletesNothing()
    {
        // The marker can be read and not written. A delete that went ahead and failed part way would
        // leave a part-deleted directory still named as a warm donor.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses a write to a file another handle opened without sharing writes.");
        CacheHomes.GoneCheckoutCache gone = PlantGone();
        string markerPath = JbWarmMarker.PathFor(gone.SolutionPath, _cacheHome);

        using (new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await _reclaimer.SweepAsync(_cacheHome, Ct);
        }

        Directory.Exists(gone.Generation).ShouldBeTrue();
    }

    [Fact]
    public async Task SweepAsync_StoodDownPartWayThroughACheckout_StopsBeforeTheNextGenerationAndLeavesItToALaterSweep()
    {
        // A checkout with a fork, whose first generation will not delete yet. The delete's retry is
        // the only await in a sweep, so the task comes back with the sweep inside it and the fork still ahead.
        CacheHomes.GoneCheckoutCache gone = PlantGone();
        string fork = CacheHomes.PlantFork(_cacheHome, gone.Generation);
        string markerPath = JbWarmMarker.PathFor(gone.SolutionPath, _cacheHome);
        IDisposable blocked = CacheHomes.BlockDeletionOf(gone.Generation);
        IDisposable? foreground = null;
        try
        {
            // A call the user is waiting on arrives while the first generation is being deleted, and
            // the holder then lets go, so the delete under way finishes on its retry.
            Task sweep = _reclaimer.SweepAsync(_cacheHome, Ct);
            foreground = _runYield.EnterForeground();
            blocked.Dispose();
            await sweep.WaitAsync(Generous, Ct);

            // The fork was never tried: nothing stops it deleting. The marker outlives the generation
            // that did go, because the fork is still there for a later sweep to find through it, and the lease
            // is free again.
            Directory.Exists(fork).ShouldBeTrue();
            File.Exists(markerPath).ShouldBeTrue();
            _runLock.TryAcquire(gone.SolutionPath, _cacheHome).ShouldNotBeNull().Dispose();
        }
        finally
        {
            foreground?.Dispose();
            blocked.Dispose();
        }

        // The next session's sweep, with nobody waiting.
        await _reclaimer.SweepAsync(_cacheHome, Ct);

        Directory.Exists(fork).ShouldBeFalse();
        File.Exists(markerPath).ShouldBeFalse();
    }

    [Fact]
    public async Task SweepAsync_GenerationsAlreadyDeletedByHand_ClearsTheRecordsBelowInformation()
    {
        // Someone removed the directories from the cache home and left this server's records of
        // them: there is nothing to reclaim, only files to tidy, which is not worth a line at Information.
        CacheHomes.GoneCheckoutCache gone = PlantGone();
        Directory.Delete(gone.Generation, true);

        await _reclaimer.SweepAsync(_cacheHome, Ct);

        File.Exists(JbWarmMarker.PathFor(gone.SolutionPath, _cacheHome)).ShouldBeFalse();
        _logs.ShouldHaveSingleLineWith("OwnedCount").Level.ShouldBe(LogLevel.Debug);
    }

    [Fact]
    public async Task SweepAsync_Reclaiming_RecordsThePathWhatItDroppedAndWhatWouldNotDelete()
    {
        // One generation that deletes and a fork that will not, so the line has both halves to
        // report. A reclaim runs no jb and answers no tool call, so this line is the only account of why a
        // directory left the cache home.
        CacheHomes.GoneCheckoutCache gone = PlantGone();
        string fork = CacheHomes.PlantFork(_cacheHome, gone.Generation);

        using (CacheHomes.BlockDeletionOf(fork))
        {
            await _reclaimer.SweepAsync(_cacheHome, Ct);
        }

        LogEntry reclaimed = _logs.ShouldHaveSingleLineWith("Reclaimed");
        reclaimed.Level.ShouldBe(LogLevel.Information);
        reclaimed.Property("ReclaimedPath").ShouldBe(gone.SolutionPath);
        reclaimed.Property("Reclaimed").ShouldBe(new List<string> { Path.GetFileName(gone.Generation) });
        reclaimed.Property("ReclaimedCount").ShouldBe(1);
        reclaimed.Property("FailureCount").ShouldBe(1);
        reclaimed.Property("Failures").ShouldBeOfType<List<string>>().ShouldHaveSingleItem().ShouldStartWith($"{Path.GetFileName(fork)}: ");
    }

    [Fact]
    public async Task SweepAsync_CacheHomeNoPathApiAccepts_DoesNothingRatherThanThrowing()
    {
        // Speculative work reports through no call, so there is nowhere for a throw to go.
        await _reclaimer.SweepAsync(CacheHomes.UnaddressableCacheHome(_cacheHome), Ct);

        _logs.Warnings.ShouldBeEmpty();
    }

    /// <summary>Plants the cache of a checkout that is gone, which a sweep left to itself reclaims.</summary>
    private CacheHomes.GoneCheckoutCache PlantGone()
    {
        return CacheHomes.PlantCacheOfAGoneCheckout(_cacheHome, _environment);
    }

    /// <summary>
    ///     Returns the generation name <paramref name="solutionPath" />'s warm marker records, or
    ///     <see langword="null" /> when it names none.
    /// </summary>
    private string? NamedGeneration(string solutionPath)
    {
        string markerPath = JbWarmMarker.PathFor(solutionPath, _cacheHome);
        return JbWarmMarker.TryReadMarker(markerPath, _cacheHome, NullLogger.Instance).GenerationName;
    }

    /// <summary>
    ///     Asserts that <paramref name="cache" /> is as it was planted, generation on disk and still named by
    ///     its marker, and that the sweep left it for <paramref name="verdict" />.
    /// </summary>
    private void ShouldHaveBeenLeftAlone(CacheHomes.GoneCheckoutCache cache, GoneCheckoutVerdict verdict)
    {
        Directory.Exists(cache.Generation).ShouldBeTrue();
        NamedGeneration(cache.SolutionPath).ShouldBe(Path.GetFileName(cache.Generation));
        ShouldHaveSingleVerdict().ShouldBe(verdict);
    }

    /// <summary>Asserts that the sweep judged exactly one marker and left it alone, and returns why.</summary>
    private object? ShouldHaveSingleVerdict()
    {
        return _logs.ShouldHaveSingleLineWith("Verdict").Property("Verdict");
    }
}