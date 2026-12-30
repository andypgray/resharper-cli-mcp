using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Services;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Services;

/// <summary>
///     Pins the properties that make it safe for <see cref="CacheResetService" /> to delete directories a
///     caller never named, on the strength of a derivation from <c>jb</c>'s undocumented naming.
/// </summary>
public sealed class CacheResetServiceTests : IDisposable
{
    /// <summary>The one beat an uncontended reset can fit.</summary>
    private const string Starting = "cache reset on App.sln: starting";

    /// <summary>Short enough that a test sees several beats, long enough not to be flaky under load.</summary>
    private static readonly TimeSpan Brisk = TimeSpan.FromMilliseconds(40);

    /// <summary>Long enough that only a hang reaches it.</summary>
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

    private readonly string _cacheHome;
    private readonly ResolvedConfig _config;
    private readonly FakeEnvironment _environment = new();
    private readonly CacheResetService _service = JbRunners.StandaloneReset(TimeSpan.FromSeconds(1));

    public CacheResetServiceTests()
    {
        _cacheHome = _environment.CreateTempDirectory();
        string solutionPath = _environment.PlantSolution("App.sln");
        _config = Configs.Bare(solutionPath, _cacheHome);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Fact]
    public async Task RunAsync_SolutionWithAForkedGeneration_DropsBothAndLeavesNeighboursAlone()
    {
        // The generation in use plus the cold ".01" fork a concurrent jb left behind, beside a
        // sibling solution whose name shares the prefix and an unrelated one.
        string ours = CacheHomes.PlantGenerationFor(_cacheHome, _config.SolutionPath);
        string fork = CacheHomes.PlantFork(_cacheHome, ours);
        CacheHomes.PlantGeneration(_cacheHome, "_App.Core.400500600.00");
        CacheHomes.PlantGeneration(_cacheHome, "_Other.99.00");

        CacheResetOutcome outcome = await _service.RunAsync(_config, Ct);

        outcome.Dropped.ShouldBe([Path.GetFileName(ours), Path.GetFileName(fork)]);
        outcome.LeftAlone.ShouldBeEmpty();
        outcome.Failures.ShouldBeEmpty();
        Directory.Exists(ours).ShouldBeFalse();
        Directory.Exists(fork).ShouldBeFalse();
        Directory.Exists(Path.Combine(_cacheHome, "_App.Core.400500600.00")).ShouldBeTrue();
        Directory.Exists(Path.Combine(_cacheHome, "_Other.99.00")).ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_AnotherCheckoutsGenerationBesideOurs_DropsOnlyOursAndSaysSo()
    {
        // Two checkouts of one repository sharing a cache home: same solution file name, different
        // paths, so jb hashed them apart. Reproducing that hash is what makes this an ordinary answer rather
        // than an ambiguity to refuse on.
        string ours = CacheHomes.PlantGenerationFor(_cacheHome, _config.SolutionPath);
        string theirs = CacheHomes.PlantGenerationFor(_cacheHome, _environment.CreateSolutionPath("App.sln"));

        CacheResetOutcome outcome = await _service.RunAsync(_config, Ct);

        // And the other checkout's cache is still there, which is the point of naming it rather than
        // deleting it.
        outcome.Dropped.ShouldBe([Path.GetFileName(ours)]);
        Names(outcome.LeftAlone).ShouldBe([Path.GetFileName(theirs)]);
        Directory.Exists(theirs).ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_OnlyAnotherCheckoutsGenerations_DeletesNothingRatherThanPickingOne()
    {
        // This solution has never been analysed, and the generations sharing its file name belong
        // to someone else. A hash that matches nothing must delete nothing: there is no closest match here,
        // only a wrong one.
        string theirs = CacheHomes.PlantGenerationFor(_cacheHome, _environment.CreateSolutionPath("App.sln"));

        CacheResetOutcome outcome = await _service.RunAsync(_config, Ct);

        outcome.Dropped.ShouldBeEmpty();
        outcome.Failures.ShouldBeEmpty();
        Names(outcome.LeftAlone).ShouldBe([Path.GetFileName(theirs)]);
        Directory.Exists(theirs).ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_DroppingAGeneration_ClearsTheWarmMarkerThatDescribedIt()
    {
        // The marker says "a jb run against this generation succeeded recently", which is what stops
        // the next session pre-warming. Leaving it behind would make the next session's first real call pay
        // the cold run this reset just guaranteed — and would leave this solution advertised as a donor for a
        // cache that no longer exists.
        CacheHomes.PlantWarmDonor(_cacheHome, _config.SolutionPath);
        JbWarmMarker.IsFreshWithin(_config.SolutionPath, _cacheHome, TimeSpan.FromHours(1), NullLogger.Instance).ShouldBeTrue();

        await _service.RunAsync(_config, Ct);

        JbWarmMarker.IsFreshWithin(_config.SolutionPath, _cacheHome, TimeSpan.FromHours(1), NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public async Task RunAsync_DroppingAGeneration_ClearsTheRecordedCostsWithTheMarker()
    {
        // The durations on record describe the lineage this reset is ending. A seeded figure belongs
        // to a cache copied from a sibling, which the reset has just deleted, so leaving it behind would have
        // the next call quote the seeding premium at a caller about to build the cache from nothing.
        CacheHomes.PlantWarmDonor(_cacheHome, _config.SolutionPath);
        JbCostRecord.Stamp(_config.SolutionPath, _cacheHome, "inspectcode", JbCostBand.Seeded, TimeSpan.FromSeconds(456), NullLogger.Instance);
        JbCostRecord.TryRead(_config.SolutionPath, _cacheHome, "inspectcode", JbCostBand.Seeded, NullLogger.Instance).ShouldBe(TimeSpan.FromSeconds(456));

        await _service.RunAsync(_config, Ct);

        JbCostRecord.TryRead(_config.SolutionPath, _cacheHome, "inspectcode", JbCostBand.Seeded, NullLogger.Instance).ShouldBeNull();
    }

    [Fact]
    public async Task RunAsync_EvenWithNothingToDrop_RecordsThatTheNextRunIsMeantToBeCold()
    {
        // An already-reset solution. "Nothing was deleted" is not the same as "no reset happened":
        // the caller asked for cold, and the record is what stops a later run seeding this cache from a
        // sibling checkout instead of rebuilding it.

        CacheResetOutcome outcome = await _service.RunAsync(_config, Ct);

        outcome.Dropped.ShouldBeEmpty();
        JbColdTombstone.Exists(_config.SolutionPath, _cacheHome, NullLogger.Instance).ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_SolutionFileGone_DropsItsGenerationsAndRecordsNoReset()
    {
        // A worktree that has been removed, whose cache generation outlived it. Nothing else can
        // name that generation: it is addressed by the hash of a path with no file on it, and the ownership
        // proof never read the file in the first place.
        ResolvedConfig removed = RemovedCheckout();
        string theirs = CacheHomes.PlantGenerationFor(_cacheHome, removed.SolutionPath);

        CacheResetOutcome outcome = await _service.RunAsync(removed, Ct);

        // Dropped, and no tombstone: there is no next run against that path to keep cold, and one
        // left there would outlive the checkout and deny the seeding to whatever is created there later.
        outcome.Dropped.ShouldBe([Path.GetFileName(theirs)]);
        outcome.SolutionFileExists.ShouldBeFalse();
        Directory.Exists(theirs).ShouldBeFalse();
        JbColdTombstone.Exists(removed.SolutionPath, _cacheHome, NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public async Task RunAsync_SolutionFileGone_ClearsATombstoneAnEarlierResetLeft()
    {
        // The ordinary sequence: a real reset of a live checkout, then the checkout deleted, then
        // the reclaim. The tombstone the first call wrote is a promise about a run that is never going to
        // happen, and leaving it would hold back the seeding of a worktree re-created at that path.
        ResolvedConfig removed = RemovedCheckout();
        JbColdTombstone.Write(removed.SolutionPath, _cacheHome, NullLogger.Instance);
        JbColdTombstone.Exists(removed.SolutionPath, _cacheHome, NullLogger.Instance).ShouldBeTrue();

        await _service.RunAsync(removed, Ct);

        JbColdTombstone.Exists(removed.SolutionPath, _cacheHome, NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public async Task RunAsync_SolutionFileGone_LeavesTheLiveCheckoutsGenerationAlone()
    {
        // The reason a reclaim is worth having and the reason it has to stay narrow: the deleted
        // worktree's cache sits in the same cache home as the checkout still being worked in, under a
        // directory name that differs only in the hash.
        ResolvedConfig removed = RemovedCheckout();
        string theirs = CacheHomes.PlantGenerationFor(_cacheHome, removed.SolutionPath);
        string live = CacheHomes.PlantGenerationFor(_cacheHome, _config.SolutionPath);

        CacheResetOutcome outcome = await _service.RunAsync(removed, Ct);

        outcome.Dropped.ShouldBe([Path.GetFileName(theirs)]);
        Names(outcome.LeftAlone).ShouldBe([Path.GetFileName(live)]);
        Directory.Exists(live).ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_SolutionFileGoneAndNothingCached_ReportsNothingToDrop()
    {
        // A path guessed at, or one whose cache a previous reclaim already took. The tool is
        // idempotent either way, and a hash matching nothing drops nothing.
        ResolvedConfig removed = RemovedCheckout();

        CacheResetOutcome outcome = await _service.RunAsync(removed, Ct);

        outcome.Dropped.ShouldBeEmpty();
        outcome.SolutionFileExists.ShouldBeFalse();
        JbColdTombstone.Exists(removed.SolutionPath, _cacheHome, NullLogger.Instance).ShouldBeFalse();
    }

    [Theory]
    // The other checkout someone is still working in. Naming it is what stops the left-alone list reading as
    // directories the tool could not account for.
    [InlineData(new[] { "App.sln" }, nameof(LeftAloneAttribution.CheckoutPresent))]
    // The whole point of recording the path: this generation is reclaimable, and no directory name can say so,
    // because the hash jb names it by is one-way.
    [InlineData(new string[0], nameof(LeftAloneAttribution.CheckoutGone))]
    public async Task RunAsync_NeighbourWarmedForARecordedPath_SaysWhetherThatCheckoutStillExists(
        string[] theirCheckoutHolds, string expectedAttribution)
    {
        string theirSolution = _environment.CreateSolutionPath("App.sln");
        string theirDirectory = Path.GetDirectoryName(theirSolution)!;
        foreach (string file in theirCheckoutHolds) SolutionFiles.Plant(theirDirectory, file);
        string theirs = CacheHomes.PlantWarmDonor(_cacheHome, theirSolution);

        CacheResetOutcome outcome = await _service.RunAsync(_config, Ct);

        LeftAloneGeneration reported = outcome.LeftAlone.ShouldHaveSingleItem();
        reported.Name.ShouldBe(Path.GetFileName(theirs));
        reported.Attribution.ShouldBe(Enum.Parse<LeftAloneAttribution>(expectedAttribution));
        reported.LastWarmedFor.ShouldBe(theirSolution);
    }

    [Fact]
    public async Task RunAsync_NeighbourWithNoMarker_ReportsNoRunOnRecord()
    {
        // A run killed at the cap, or a jb started outside this server's queue. There is a
        // directory and no record of who made it, which is a fact about this server rather than a guess to
        // dress up as one.
        string theirs = CacheHomes.PlantGenerationFor(_cacheHome, _environment.CreateSolutionPath("App.sln"));

        CacheResetOutcome outcome = await _service.RunAsync(_config, Ct);

        LeftAloneGeneration reported = outcome.LeftAlone.ShouldHaveSingleItem();
        reported.Name.ShouldBe(Path.GetFileName(theirs));
        reported.Attribution.ShouldBe(LeftAloneAttribution.NoRunOnRecord);
        reported.LastWarmedFor.ShouldBeNull();
    }

    [Fact]
    public async Task RunAsync_NeighbourStampedByAnEarlierBuild_ReportsThatNoPathWasRecorded()
    {
        // Kept apart from "no run on record" because the two call for different things: this one
        // fixes itself on the next clean run.
        string theirSolution = _environment.CreateSolutionPath("App.sln");
        string theirs = CacheHomes.PlantWarmDonorFromAnEarlierBuild(_cacheHome, theirSolution);

        CacheResetOutcome outcome = await _service.RunAsync(_config, Ct);

        LeftAloneGeneration reported = outcome.LeftAlone.ShouldHaveSingleItem();
        reported.Name.ShouldBe(Path.GetFileName(theirs));
        reported.Attribution.ShouldBe(LeftAloneAttribution.PathNotRecorded);
        reported.LastWarmedFor.ShouldBeNull();
    }

    [Fact]
    public async Task RunAsync_NothingCachedForThisSolution_ReportsNothingRatherThanFailing()
    {
        // An already-reset solution, or one that has never been analysed. The tool is idempotent, so
        // the second call in a row is a normal thing to do.
        CacheHomes.PlantGeneration(_cacheHome, "_Other.99.00");

        CacheResetOutcome outcome = await _service.RunAsync(_config, Ct);

        outcome.Dropped.ShouldBeEmpty();
        outcome.LeftAlone.ShouldBeEmpty();
        outcome.Failures.ShouldBeEmpty();
        Directory.Exists(Path.Combine(_cacheHome, "_Other.99.00")).ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_GenerationThatWillNotDelete_ReportsItRatherThanFailingTheCall()
    {
        // The generation made undeletable, which is what a jb this server does not know about looks
        // like from here. A partly-deleted cache jb rebuilds is a better outcome than a call that throws
        // having already removed most of one, so the failure is reported and the tool stays idempotent. The
        // retries make these deletes slow, and the brisk interval is what makes that testable: the deletes are
        // outside the reporter's scope, so however long they take, nothing beats over them.
        string ours = CacheHomes.PlantGenerationFor(_cacheHome, _config.SolutionPath);
        using IDisposable held = CacheHomes.BlockDeletionOf(ours);
        GenerationProbe beats = new(ours);
        CacheResetService service = JbRunners.StandaloneReset(TimeSpan.FromSeconds(1), heartbeat: Brisk);

        CacheResetOutcome outcome = await service.RunAsync(_config, Ct, beats.Record);

        // Named, carrying the filesystem's own reason; fitting it onto the report's one line is the
        // formatter's job.
        outcome.Dropped.ShouldBeEmpty();
        CacheResetFailure failure = outcome.Failures.ShouldHaveSingleItem();
        failure.Name.ShouldBe(Path.GetFileName(ours));
        failure.Reason.ShouldNotBeEmpty();

        // However many beats the acquire admits, which a loaded machine stretches, every one of them landed
        // before the deletes began.
        beats.Items.ShouldAllBe(beat => beat.Line == Starting);
        beats.Items.ShouldAllBe(beat => beat.GenerationIntact);
    }

    [Fact]
    public async Task RunAsync_CancelledBetweenDeleteAttempts_LeavesTheSurvivingGenerationNamedByNoMarker()
    {
        // A cancellation in the delay between delete attempts ends the call with a generation partly
        // removed. A marker still naming it would offer the remains to the next checkout as a seeding donor,
        // and a marker left nameless would still stop the next session's pre-warm.
        string ours = CacheHomes.PlantWarmDonor(_cacheHome, _config.SolutionPath);
        string fork = CacheHomes.PlantFork(_cacheHome, ours);
        using IDisposable heldOurs = CacheHomes.BlockDeletionOf(ours);
        using IDisposable heldFork = CacheHomes.BlockDeletionOf(fork);
        string[] sentinels = [PlantSentinel(ours), PlantSentinel(fork)];
        string markerPath = JbWarmMarker.PathFor(_config.SolutionPath, _cacheHome);
        using var cancelling = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        Task<CacheResetOutcome> reset = _service.RunAsync(_config, cancelling.Token);
        await ShouldStartDeletingAsync(sentinels);
        await cancelling.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => reset);

        Directory.Exists(ours).ShouldBeTrue();
        File.Exists(markerPath).ShouldBeFalse();
        JbColdTombstone.Exists(_config.SolutionPath, _cacheHome, NullLogger.Instance).ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_MarkerHeldOpenWithoutSharingDelete_HasItsGenerationNameWithdrawn()
    {
        // A reader holding the marker open stops it being deleted and still lets it be rewritten, so
        // its generation name is withdrawn rather than left to offer a partly deleted generation as a donor.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to delete a file another handle opened without sharing deletion.");
        string ours = CacheHomes.PlantWarmDonor(_cacheHome, _config.SolutionPath);
        using IDisposable heldOurs = CacheHomes.BlockDeletionOf(ours);
        string markerPath = JbWarmMarker.PathFor(_config.SolutionPath, _cacheHome);

        CacheResetOutcome outcome;
        using (new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            outcome = await _service.RunAsync(_config, Ct);
        }

        outcome.Failures.ShouldHaveSingleItem().Name.ShouldBe(Path.GetFileName(ours));
        File.Exists(markerPath).ShouldBeTrue();
        JbWarmMarker.TryReadMarker(markerPath, _cacheHome, NullLogger.Instance).GenerationName.ShouldBeNull();
        Directory.Exists(ours).ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_MarkerReleasedWhileTheDeletesRun_IsClearedOnceTheyEnd()
    {
        // A nameless marker still reads as a recent run and stops the next session's pre-warm, so a
        // marker its holder lets go of during the deletes is deleted after them.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to delete a file another handle opened without sharing deletion.");
        string ours = CacheHomes.PlantWarmDonor(_cacheHome, _config.SolutionPath);
        string fork = CacheHomes.PlantFork(_cacheHome, ours);
        using IDisposable heldOurs = CacheHomes.BlockDeletionOf(ours);
        using IDisposable heldFork = CacheHomes.BlockDeletionOf(fork);
        string[] sentinels = [PlantSentinel(ours), PlantSentinel(fork)];
        string markerPath = JbWarmMarker.PathFor(_config.SolutionPath, _cacheHome);
        FileStream markerHolder = new(markerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        Task<CacheResetOutcome> reset;
        try
        {
            reset = _service.RunAsync(_config, Ct);
            await ShouldStartDeletingAsync(sentinels);
        }
        finally
        {
            await markerHolder.DisposeAsync();
        }

        await reset;

        File.Exists(markerPath).ShouldBeFalse();
    }

    [Fact]
    public async Task RunAsync_MarkerThatCanBeNeitherDeletedNorRewritten_LeavesEveryGenerationWhole()
    {
        // With the marker still naming the generation, a delete that stopped part way would leave the
        // remains on offer as a donor, so no delete starts and the report says why.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to delete a file another handle opened without sharing deletion.");
        string ours = CacheHomes.PlantWarmDonor(_cacheHome, _config.SolutionPath);
        string markerPath = JbWarmMarker.PathFor(_config.SolutionPath, _cacheHome);

        CacheResetOutcome outcome;
        using (new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            outcome = await _service.RunAsync(_config, Ct);
        }

        outcome.Dropped.ShouldBeEmpty();
        CacheResetFailure failure = outcome.Failures.ShouldHaveSingleItem();
        failure.Name.ShouldBe(Path.GetFileName(ours));
        failure.Reason.ShouldBe("its warm marker could be neither deleted nor rewritten, so the generation was left whole");
        File.ReadAllText(Path.Combine(ours, "Db", "CURRENT")).ShouldBe("cache");
        JbWarmMarker.TryReadMarker(markerPath, _cacheHome, NullLogger.Instance).GenerationName.ShouldBe(Path.GetFileName(ours));
    }

    [Fact]
    public async Task RunAsync_ReadOnlyMarkerNobodyHoldsOpen_LeavesTheGenerationWholeWithoutBlamingAnotherProcess()
    {
        // A marker can refuse both the delete and the rewrite with no other process involved, so the
        // reason names what failed and no cause it cannot know.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to delete a read-only file.");
        string ours = CacheHomes.PlantWarmDonor(_cacheHome, _config.SolutionPath);
        string markerPath = JbWarmMarker.PathFor(_config.SolutionPath, _cacheHome);

        CacheResetOutcome outcome;
        try
        {
            File.SetAttributes(markerPath, FileAttributes.ReadOnly);

            outcome = await _service.RunAsync(_config, Ct);
        }
        finally
        {
            File.SetAttributes(markerPath, FileAttributes.Normal);
        }

        Directory.Exists(ours).ShouldBeTrue();
        CacheResetFailure failure = outcome.Failures.ShouldHaveSingleItem();
        failure.Reason.ShouldBe("its warm marker could be neither deleted nor rewritten, so the generation was left whole");
    }

    [Fact]
    public async Task RunAsync_AJbRunHoldsTheCacheGeneration_WaitsAndThenRefusesWithoutDeleting()
    {
        // The whole reason this is a server-side tool rather than advice to delete a glob. The
        // short-wait service is what lets the test hit the cap.
        string ours = CacheHomes.PlantGenerationFor(_cacheHome, _config.SolutionPath);
        await using FileStream held = CacheHomes.HoldLockFile(_cacheHome, _config.SolutionPath);
        CacheResetService service = JbRunners.StandaloneReset(TimeSpan.FromMilliseconds(250));

        var exception = await Should.ThrowAsync<UserErrorException>(() => service.RunAsync(_config, Ct));

        // It queued on the run rather than deleting the cache underneath it, and gave up intact.
        exception.Message.ShouldStartWith($"Gave up waiting for the ReSharper cache for \"{_config.SolutionPath}\"");
        Directory.Exists(ours).ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_QueuedBehindAnotherRun_ReportsTheWaitUntilTheLockFrees()
    {
        // The silence this exists to break. A reset takes the same lock a jb run does, so it can
        // sit here for the whole wait budget, and it has no process of its own whose output could stand in
        // for a report.
        CacheHomes.PlantGenerationFor(_cacheHome, _config.SolutionPath);
        FileStream held = CacheHomes.HoldLockFile(_cacheHome, _config.SolutionPath);
        RecordingSink<string> lines = new(Generous);
        CacheResetService service = JbRunners.StandaloneReset(Generous, heartbeat: Brisk);

        // The wait has to outlast JbRunLock.NotableWait before a beat stops reading "starting", so
        // this waits that threshold out rather than shortening it to suit itself.
        Task<CacheResetOutcome> reset = service.RunAsync(_config, Ct, lines.Record);
        try
        {
            await lines.FirstAsync(line => line.Contains("waiting for another run"), "a beat naming the queue wait", Ct);
        }
        finally
        {
            // Released before the reset is awaited, because the reset is queued on this lock and cannot
            // finish until the file is let go; and in a finally, so a failed wait does not leave it parked
            // behind a handle nothing releases.
            await held.DisposeAsync();
        }

        CacheResetOutcome outcome = await reset;

        lines.Items[0].ShouldBe(Starting);
        lines.Items.ShouldContain(line => line.StartsWith(
            "cache reset on App.sln: waiting for another run on this solution's ReSharper cache — ",
            StringComparison.Ordinal));
        outcome.Dropped.ShouldHaveSingleItem();

        // And no cap anywhere in them: a reset spends none of the run budget, so a message charging its wait
        // against that cap would send a caller to raise the one number that was never the problem.
        lines.Items.ShouldAllBe(line => !line.Contains("cap"));
    }

    [Fact]
    public async Task RunAsync_RefusedAfterTheFullWait_StopsBeatingBeforeTheErrorSurfaces()
    {
        // The wait runs out and the call fails. A beat landing after that reports against a
        // request already answered, where the MCP session discards the send task and the fault surfaces only
        // as an unobserved exception; scoping the reporter to the acquire is what rules it out.
        await using FileStream held = CacheHomes.HoldLockFile(_cacheHome, _config.SolutionPath);
        RecordingSink<string> lines = new(Generous);
        CacheResetService service = JbRunners.StandaloneReset(TimeSpan.FromMilliseconds(250), heartbeat: Brisk);

        // With no wait for a first beat: that beat is queued on the thread pool, and a pool starved past the
        // cap lets the refusal dispose the reporter before it runs, which drops it. That the reporter starts at
        // all is the queued-behind-another-run test's claim; this one claims only the silence after the refusal.
        Task<CacheResetOutcome> refused = service.RunAsync(_config, Ct, lines.Record);
        await Should.ThrowAsync<UserErrorException>(() => refused);
        IReadOnlyList<string> atFailure = lines.Items;

        // Many would-be beats fit in this delay at the interval above, and none of them land. That holds
        // with no beat recorded too: a reporter left running beats once the pool frees, which this delay sees
        // unless the starvation outlasts it.
        await Task.Delay(Brisk * 10, Ct);
        lines.Items.ShouldBe(atFailure);
    }

    [Fact]
    public async Task RunAsync_UncontendedCall_SaysOnlyStarting()
    {
        // Nobody holds the lock, so whatever beats land must not blame another session for a wait
        // that never happened.
        string ours = CacheHomes.PlantGenerationFor(_cacheHome, _config.SolutionPath);
        GenerationProbe beats = new(ours);
        CacheResetService service = JbRunners.StandaloneReset(TimeSpan.FromSeconds(1), heartbeat: Brisk);

        // Then several intervals more, in which a reporter left running would beat again.
        CacheResetOutcome outcome = await service.RunAsync(_config, Ct, beats.Record);
        await Task.Delay(Brisk * 5, Ct);

        // The reset did its work, said nothing but "starting", and stopped saying it before the delete.
        outcome.Dropped.ShouldHaveSingleItem();
        beats.Items.ShouldAllBe(beat => beat.Line == Starting);
        beats.Items.ShouldAllBe(beat => beat.GenerationIntact);
    }

    /// <summary>
    ///     A reset spawns no <c>jb</c>, so no run line can stand in for it, and it is the reason the next call
    ///     runs cold: a log without it shows that call taking minutes against a cache home that a moment
    ///     earlier looked populated, for no visible reason.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhateverItDropped_RecordsTheOutcomeAtInformation()
    {
        // One generation of this solution's own, and one belonging to another checkout, so the line
        // has both halves of the split to report.
        CapturingLoggerProvider logs = new();
        string ours = CacheHomes.PlantGenerationFor(_cacheHome, _config.SolutionPath);
        CacheHomes.PlantGenerationFor(_cacheHome, _environment.CreateSolutionPath("App.sln"));

        CacheResetService service = JbRunners.StandaloneReset(TimeSpan.FromSeconds(1), Logs.Capturing(logs));

        await service.RunAsync(_config, Ct);

        LogEntry reported = logs.ShouldHaveSingleLineWith("Dropped");
        reported.Level.ShouldBe(LogLevel.Information);
        reported.Property("SolutionPath").ShouldBe(_config.SolutionPath);
        reported.Property("Dropped").ShouldBe(new List<string> { Path.GetFileName(ours) });
        reported.Property("LeftAloneCount").ShouldBe(1);
        reported.Property("FailureCount").ShouldBe(0);
        reported.Property("SolutionFileExists").ShouldBe(true);
        reported.Property("Consequence").ShouldBe("the next run against it is cold on purpose");
    }

    [Fact]
    public async Task RunAsync_GenerationThatWillNotDelete_LogsNoColdNextRun()
    {
        // A generation left on disk is one jb may reopen, so a line promising a cold run would send a
        // reader of the log looking for a rebuild that need not have happened.
        CapturingLoggerProvider logs = new();
        string ours = CacheHomes.PlantGenerationFor(_cacheHome, _config.SolutionPath);
        using IDisposable held = CacheHomes.BlockDeletionOf(ours);
        CacheResetService service = JbRunners.StandaloneReset(TimeSpan.FromSeconds(1), Logs.Capturing(logs));

        await service.RunAsync(_config, Ct);

        LogEntry reported = logs.ShouldHaveSingleLineWith("Dropped");
        reported.Property("FailureCount").ShouldBe(1);
        reported.Property("Consequence")
            .ShouldBe("a generation that could not be deleted may still be on disk, so the next run against it may reopen that one");
    }

    [Fact]
    public async Task RunAsync_ReclaimingARemovedCheckout_SaysSoOnTheSameLine()
    {
        // Read back later, a reclaim and an ordinary reset are the same delete against different
        // futures: one explains why the next call is slow, the other says there is no next call.
        CapturingLoggerProvider logs = new();
        ResolvedConfig removed = RemovedCheckout();
        CacheHomes.PlantGenerationFor(_cacheHome, removed.SolutionPath);

        CacheResetService service = JbRunners.StandaloneReset(TimeSpan.FromSeconds(1), Logs.Capturing(logs));

        await service.RunAsync(removed, Ct);

        LogEntry reported = logs.ShouldHaveSingleLineWith("Dropped");
        reported.Property("SolutionFileExists").ShouldBe(false);
        reported.Property("Consequence")
            .ShouldBe("the solution file does not exist, so this reclaimed the cache of a removed checkout");
    }

    [Theory]
    // The only generation will not go, so nothing was reclaimed.
    [InlineData(false)]
    // The fork went and the primary generation did not, so part of it was.
    [InlineData(true)]
    public async Task RunAsync_RemovedCheckoutsGenerationWillNotDelete_LogsThatItMayStillBeOnDisk(bool withAForkThatGoes)
    {
        // A line saying the cache was reclaimed would tell a reader hunting for disk space that it is back.
        CapturingLoggerProvider logs = new();
        ResolvedConfig removed = RemovedCheckout();
        string theirs = CacheHomes.PlantGenerationFor(_cacheHome, removed.SolutionPath);
        if (withAForkThatGoes) CacheHomes.PlantFork(_cacheHome, theirs);
        using IDisposable held = CacheHomes.BlockDeletionOf(theirs);
        CacheResetService service = JbRunners.StandaloneReset(TimeSpan.FromSeconds(1), Logs.Capturing(logs));

        await service.RunAsync(removed, Ct);

        LogEntry reported = logs.ShouldHaveSingleLineWith("Dropped");
        reported.Property("DroppedCount").ShouldBe(withAForkThatGoes ? 1 : 0);
        reported.Property("FailureCount").ShouldBe(1);
        reported.Property("Consequence")
            .ShouldBe("the solution file does not exist, and a generation that could not be deleted may still be on disk");
    }

    [Theory]
    [InlineData(true, "a generation that could not be deleted may still be on disk, so the next run against it may reopen that one")]
    [InlineData(false, "the solution file does not exist, and a generation that could not be deleted may still be on disk")]
    public async Task RunAsync_GenerationGoneBeforeItsDelete_LogsAFailureWithoutSayingItIsOnDisk(
        bool solutionFileExists,
        string expected)
    {
        // Something else takes the directory away once the reset has listed it. Every attempt then fails for want
        // of a directory, so a failed delete does not show that there is anything left.
        CapturingLoggerProvider logs = new();
        ResolvedConfig config = solutionFileExists ? _config : RemovedCheckout();
        string generation = CacheHomes.PlantGenerationFor(_cacheHome, config.SolutionPath);
        string elsewhere = Path.Combine(_environment.CreateTempDirectory(), "gone");

        // The reset clears the cost record between listing the generations and deleting the first. A directory in
        // the record's place makes that log a line, and the move runs inside the call that logs it.
        Directory.CreateDirectory(JbCostRecord.PathFor(config.SolutionPath, _cacheHome));
        using ILoggerFactory loggers = LoggerFactory.Create(builder =>
        {
            builder.CaptureInto(logs);
            builder.AddProvider(new LineTrigger("Could not clear the recorded jb run costs", () => Directory.Move(generation, elsewhere)));
        });
        CacheResetService service = JbRunners.StandaloneReset(TimeSpan.FromSeconds(1), loggers);

        CacheResetOutcome outcome = await service.RunAsync(config, Ct);

        string directoryMissing = Should.Throw<DirectoryNotFoundException>(() => Directory.Delete(generation, true)).Message;
        outcome.Failures.ShouldBe([new CacheResetFailure(Path.GetFileName(generation), directoryMissing)]);
        logs.ShouldHaveSingleLineWith("Dropped").Property("Consequence").ShouldBe(expected);
    }

    [Fact]
    public async Task RunAsync_RemovedCheckoutWithNothingCached_LogsThatThereWasNothingToReclaim()
    {
        // A path guessed at, or one already reclaimed.
        CapturingLoggerProvider logs = new();
        CacheResetService service = JbRunners.StandaloneReset(TimeSpan.FromSeconds(1), Logs.Capturing(logs));

        await service.RunAsync(RemovedCheckout(), Ct);

        logs.ShouldHaveSingleLineWith("Dropped").Property("Consequence")
            .ShouldBe("the solution file does not exist, and no generation of its own was there to reclaim");
    }

    private static IReadOnlyList<string> Names(IEnumerable<LeftAloneGeneration> generations)
    {
        return generations.Select(generation => generation.Name).ToList();
    }

    /// <summary>
    ///     Plants a file beside the generation's <c>Db</c> directory rather than inside it, so a recursive delete
    ///     removes the file on its first attempt even when <see cref="CacheHomes.BlockDeletionOf" /> keeps the rest
    ///     of the generation in place.
    /// </summary>
    private static string PlantSentinel(string generation)
    {
        string sentinel = Path.Combine(generation, "sentinel");
        File.WriteAllText(sentinel, string.Empty);
        return sentinel;
    }

    /// <summary>Waits until the reset has made its first delete attempt, seen as a sentinel removed.</summary>
    private static async Task ShouldStartDeletingAsync(IReadOnlyList<string> sentinels)
    {
        var waited = Stopwatch.StartNew();
        while (sentinels.All(File.Exists) && waited.Elapsed < Generous) await Task.Delay(TimeSpan.FromMilliseconds(5), Ct);

        sentinels.All(File.Exists).ShouldBeFalse("the reset made no delete attempt within the patience");
    }

    /// <summary>
    ///     Returns the config a reclaim is called with: a solution path with no file on it, whose cache
    ///     generation outlived the worktree, clone or copy deleted from it.
    /// </summary>
    private ResolvedConfig RemovedCheckout()
    {
        return Configs.Bare(_environment.CreateSolutionPath("App.sln"), _cacheHome);
    }

    /// <summary>One progress line, and whether the generation was still untouched when it arrived.</summary>
    private sealed record Beat(string Line, bool GenerationIntact);

    /// <summary>
    ///     Records each progress line with whether the reset had started deleting <c>generation</c> by then,
    ///     which a beat count can only approximate: a loaded machine stretches the acquire over several beats.
    /// </summary>
    private sealed class GenerationProbe : RecordingSink<Beat>
    {
        private readonly string _sentinel;

        public GenerationProbe(string generation) : base(Generous)
        {
            _sentinel = PlantSentinel(generation);
        }

        public void Record(string line)
        {
            Record(new Beat(line, File.Exists(_sentinel)));
        }
    }
}