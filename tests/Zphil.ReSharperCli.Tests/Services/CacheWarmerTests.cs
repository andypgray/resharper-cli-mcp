using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Infrastructure;
using Zphil.ReSharperCli.Services;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Services;

/// <summary>
///     Pins what the speculative pre-warm must never do, and that it may run again once a pass has settled,
///     which is the recurrence a call that hit the run cap depends on. Each refusal is an ordinary
///     <see cref="WarmUpOutcome" />, so it is asserted directly rather than read out of log lines.
/// </summary>
public sealed class CacheWarmerTests : IDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

    private readonly string _cacheHome;
    private readonly FakeEnvironment _environment = new();
    private readonly ILoggerFactory _loggerFactory;
    private readonly CapturingLoggerProvider _logs = new();
    private readonly JbProbe _probe = new();
    private readonly string _solutionPath;

    public CacheWarmerTests()
    {
        _solutionPath = _environment.PlantSolution("App.sln");

        _cacheHome = _environment.CreateTempDirectory();
        _environment.SetVariable("JB_CACHE_HOME", _cacheHome);

        _loggerFactory = Logs.Capturing(_logs);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _probe.ReleaseAll();
        _loggerFactory.Dispose();
        _environment.Dispose();
    }

    [Fact]
    public async Task Start_ColdCache_RunsAFullSolutionInspectionAndRecordsItAsWarm()
    {
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        // A full solution run, because --include does not shrink jb's work, so there is no cheaper
        // shape a warm-up could take.
        warmer.Outcome.ShouldBe(WarmUpOutcome.Warmed);
        IReadOnlyList<string> arguments = _probe.Runs.ShouldHaveSingleItem();
        arguments[0].ShouldBe("inspectcode");
        arguments.ShouldContain(_solutionPath);
        arguments.ShouldNotContain(argument => argument.StartsWith("--include", StringComparison.Ordinal));

        // ...and the debounce closes the loop, so the next session start finds this generation warm.
        JbWarmMarker.IsFreshWithin(_solutionPath, _cacheHome, CacheWarmer.RecentlyWarmWindow, NullLogger.Instance).ShouldBeTrue();
        _logs.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task Start_TurnedOff_DoesNotSoMuchAsLookForJb()
    {
        // The pre-warm switch must be checked before resolving the target, so turning it off
        // prevents the jb discovery probe from spawning a process.
        _environment.SetVariable(CacheWarmer.EnableVariable, "off");
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        warmer.Outcome.ShouldBe(WarmUpOutcome.Disabled);
        _probe.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task Start_NoSolutionToDiscover_ReportsNoTargetSilently()
    {
        // A server started in a directory holding no solution, which is the ordinary case for a
        // user-scope server in a repo that is not a .NET one. Nothing to warm, and nobody to tell.
        _environment.CurrentDirectory = _environment.CreateTempDirectory();
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        warmer.Outcome.ShouldBe(WarmUpOutcome.NoTarget);
        _probe.Runs.ShouldBeEmpty();
        _logs.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task Start_JbNotInstalled_ReportsNoTargetSilently()
    {
        _probe.JbMissing = true;
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        // An uninstalled toolchain is the user's business when they call a tool, not a background
        // task's business to complain about.
        warmer.Outcome.ShouldBe(WarmUpOutcome.NoTarget);
        _probe.Runs.ShouldBeEmpty();
        _logs.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task Start_MarkerStampedRecentlyByThisBuildUnderNamingDrift_SkipsWithoutRunningJb()
    {
        // A marker stamped moments ago that names no generation, which is every marker a run
        // writes once jb's directory naming has drifted from what this server computes. It still records the
        // build, so the window holds: without it, every drifted marker would read as another build's, and the
        // pass would analyse the solution at every session start.
        JbWarmMarker.Stamp(_solutionPath, _cacheHome, NullLogger.Instance, JbStubs.Version);
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        warmer.Outcome.ShouldBe(WarmUpOutcome.AlreadyWarm);
        _probe.Runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task Start_MarkerStampedRecentlyByAnotherBuildUnderNamingDrift_WarmsAnyway()
    {
        // Drift does not exempt a marker from the build check: the pre-update build stamped it, and
        // jb rebuilds what that build wrote whether or not this server can name the directory.
        JbWarmMarker.Stamp(_solutionPath, _cacheHome, NullLogger.Instance, "2026.0.9");
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        warmer.Outcome.ShouldBe(WarmUpOutcome.Warmed);
        _probe.Runs.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Start_EmptyMarkerFromAnEarlierServerStampedRecently_WarmsOnce()
    {
        // What a server from before builds were recorded left behind, drifted or not. It names no
        // build, so it reads as another build's: one pass that may be redundant, after which the marker this
        // pass stamps names the build and the window holds again.
        CacheHomes.PlantEmptyWarmMarker(_cacheHome, _solutionPath);
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);
        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        warmer.Outcome.ShouldBe(WarmUpOutcome.AlreadyWarm);
        _probe.Runs.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Start_FreshMarkerWhoseContentCannotBeRead_WarmsAnyway()
    {
        // The marker's time reads fresh while its content cannot be read, here because another
        // handle holds it exclusively. An unreadable marker may permit a redundant pass but must never
        // suppress one, so the build it cannot name reads as another build's.
        CacheHomes.PlantWarmDonor(_cacheHome, _solutionPath, JbStubs.Version);
        using CacheWarmer warmer = BuildWarmer();

        using (new FileStream(JbWarmMarker.PathFor(_solutionPath, _cacheHome), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            warmer.Start();
            await warmer.Finished.WaitAsync(Generous, Ct);
        }

        warmer.Outcome.ShouldBe(WarmUpOutcome.Warmed);
        _probe.Runs.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Start_MarkerNamingACollectedGenerationBesideAnotherOwnedOne_JudgesTheBuildAsTheStateLineDoes()
    {
        // jb collected the generation the marker names and another of this solution's remains. The
        // state line judges the remaining one by the marker's build, so the debounce has to as well: a stale
        // line over a skipped pass hands the rebuild to the first call.
        string collected = CacheHomes.PlantWarmDonor(_cacheHome, _solutionPath, "2026.0.9");
        CacheHomes.PlantFork(_cacheHome, collected);
        Directory.Delete(collected, true);
        using CacheWarmer warmer = BuildWarmer();

        // Read before the pass, which restamps the marker.
        JbCacheState state = JbCacheState.Read(_solutionPath, _cacheHome, false, JbStubs.Version, "inspectcode", NullLogger.Instance);
        state.Summary.ShouldStartWith("stale");

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        warmer.Outcome.ShouldBe(WarmUpOutcome.Warmed);
        _probe.Runs.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Start_MarkerStampedRecentlyByThisBuild_SkipsWithoutRunningJb()
    {
        // The jb this pass would run warmed this generation moments ago: a call in this session,
        // or another session entirely.
        CacheHomes.PlantWarmDonor(_cacheHome, _solutionPath, JbStubs.Version);
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        warmer.Outcome.ShouldBe(WarmUpOutcome.AlreadyWarm);
        _probe.Runs.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("2026.0.9")]
    [InlineData(null)]
    public async Task Start_MarkerStampedRecentlyByAnotherBuild_WarmsAnyway(string? markerJbVersion)
    {
        // What a jb update leaves behind: a marker minutes old over a cache another build wrote,
        // which jb rebuilds in place, so a skip would hand the rebuild to the first call. The null row is a
        // marker from before the build was recorded, which reads as another build's for the same reason.
        CacheHomes.PlantWarmDonor(_cacheHome, _solutionPath, markerJbVersion);
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        warmer.Outcome.ShouldBe(WarmUpOutcome.Warmed);
        _probe.Runs.ShouldHaveSingleItem();
        _logs.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task Start_JbUpdatedInPlaceUnderALiveServer_WarmsWithTheNewBuild()
    {
        // One server across an in-place update, which rewrites the shim and leaves the new build
        // behind it. A first pass warms and stamps the old build.
        string shim = JbInstalls.PlantGlobalToolShim(_environment.HomeDirectory);
        using CacheWarmer warmer = BuildWarmer();
        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);
        warmer.Outcome.ShouldBe(WarmUpOutcome.Warmed);

        JbInstalls.UpdateInPlace(shim);
        _probe.Version = "2026.2.0";

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        // Both halves are needed. A server that kept its first probe would read its own fresh marker
        // as this build's, and a debounce asking only the age would skip it either way; the pass runs, and
        // stamps the new build.
        warmer.Outcome.ShouldBe(WarmUpOutcome.Warmed);
        _probe.Runs.Count.ShouldBe(2);
        JbWarmMarker.TryReadJbVersion(JbWarmMarker.PathFor(_solutionPath, _cacheHome), NullLogger.Instance).ShouldBe("2026.2.0");
    }

    [Fact]
    public async Task Start_MarkerOlderThanTheWindow_WarmsAnyway()
    {
        // A marker this build stamped, so its age alone decides. It is aged against the shipped window
        // itself, which pins the real threshold rather than an injectable stand-in for it.
        JbWarmMarker.Stamp(_solutionPath, _cacheHome, NullLogger.Instance, JbStubs.Version);
        CacheHomes.BackDateWarmMarker(_cacheHome, _solutionPath, CacheWarmer.RecentlyWarmWindow + TimeSpan.FromMinutes(1));
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        warmer.Outcome.ShouldBe(WarmUpOutcome.Warmed);
        _probe.Runs.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Start_CacheGenerationHeldByAnotherProcess_SkipsWithoutRunningJb()
    {
        // Running while another process holds the generation would fork a cold cache generation,
        // which is the whole failure the run lock exists to prevent.
        await using FileStream otherProcess = CacheHomes.HoldLockFile(_cacheHome, _solutionPath);
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        // And it gave up rather than queueing, which is what the bounded wait above proves. This is
        // the whole of what Skipped claims: no jb was spawned, and the empty run list is the proof.
        warmer.Outcome.ShouldBe(WarmUpOutcome.Skipped);
        _probe.Runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task Start_WhileAPassIsInFlight_DoesNotStartASecond()
    {
        // A pass held mid-run. A client that re-sends `initialized`, or any second trigger, must not
        // cost a second full solution analysis on top of the one already going.
        _probe.BlockUntilCancelled = true;
        using CacheWarmer warmer = BuildWarmer();
        warmer.Start();
        await _probe.Started.WaitAsync(Generous, Ct);

        warmer.Start();

        // The first pass is still running, and there is still only one.
        _probe.Runs.ShouldHaveSingleItem();

        // A second pass would never reach the probe: it skips at the run slot the first one holds, and says so
        // in an outcome line of its own. One pass, so one outcome: the parked one, stood down by the drain.
        await warmer.StopAsync(Ct).WaitAsync(Generous, Ct);
        ShouldHaveSingleOutcomeLine().Property("Outcome").ShouldBe(WarmUpOutcome.Cancelled);
    }

    [Fact]
    public async Task Start_AfterAPassHasSettled_IsAllowedButTheDebounceStillGovernsIt()
    {
        // One pass, run to completion, which stamps the warm marker.
        using CacheWarmer warmer = BuildWarmer();
        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);
        warmer.Outcome.ShouldBe(WarmUpOutcome.Warmed);

        // Re-arming is allowed: a once-per-process latch would switch the pre-warm off when a call that
        // has hit the cap needs it.
        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        // Both halves in one test: the second pass ran, and it decided for *itself* not to spend a
        // jb. The debounce is what stops the repeat work, not an inability to start.
        warmer.Outcome.ShouldBe(WarmUpOutcome.AlreadyWarm);
        _probe.Runs.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Start_AfterStopAsync_NeverRunsAtAll()
    {
        // The host has stopped, so a pass starting now would spawn a jb with no drain left to wait
        // for it.
        using CacheWarmer warmer = BuildWarmer();
        await warmer.StopAsync(Ct).WaitAsync(Generous, Ct);

        warmer.Start();

        // A negative, so it is given time to be wrong in. Calls rather than Runs: a pass that got
        // as far as looking for jb has already started, whatever it decided afterwards.
        await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
        _probe.Calls.ShouldBe(0);
        warmer.Outcome.ShouldBe(WarmUpOutcome.NotRun);
    }

    [Fact]
    public async Task ForegroundRunHittingTheCap_ReArmsAPassForTheSolutionThatTimedOut()
    {
        // End to end, through the warmer and the runner it is wired to: only a run driven through
        // that runner re-arms that warmer. The subscription only exists once the hosted service has started,
        // which is why this test calls StartAsync.
        WarmerGraph graph = BuildGraph();
        using CacheWarmer warmer = graph.Warmer;
        await warmer.StartAsync(Ct);

        ResolvedConfig config = Configs.Bare(_solutionPath, _cacheHome);
        _probe.Fault = new ProcessTimeoutException("'jb' timed out.");
        _probe.FaultUntilRun = 1;

        // A call the user made, killed at the cap.
        await Should.ThrowAsync<UserErrorException>(() => graph.Runner.RunAsync(config, ["inspectcode", _solutionPath], Ct));

        await warmer.Finished.WaitAsync(Generous, Ct);
        warmer.Outcome.ShouldBe(WarmUpOutcome.Warmed);
        _probe.Runs.Count.ShouldBe(2);
        _probe.Runs[^1].ShouldContain(_solutionPath);

        // ...and it paid no discovery to find it: two runs and no third process means no version probe, so
        // the config rode the signal rather than being resolved again.
        _probe.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task Start_RacingStopAsync_NeverStartsAPassAfterTheDrainHasReturned()
    {
        // The interleaving the lock exists for, repeated enough to catch it. Unguarded, Start can
        // claim the slot while StopAsync reads the *previous* pass's already-settled task, drains instantly
        // and returns, leaving Start to run a pass after shutdown. Each attempt settles one pass on a warmer of
        // its own first, so a previous pass's settled task is there to be misread, and Start has to replace it.
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            using CacheWarmer warmer = BuildWarmer();
            warmer.Start();
            await warmer.Finished.WaitAsync(Generous, Ct);

            // All awaited below before the using disposes, so the capture outlives nothing.
            // ReSharper disable AccessToDisposedClosure
            Task starting = Task.Run(() => warmer.Start(), Ct);
            Task stopping = warmer.StopAsync(Ct);

            // Read at the instant the drain returns: whichever side won, no pass may still be running then.
            Task<bool> settledWhenDrained = stopping.ContinueWith(
                _ => warmer.Finished.IsCompleted, Ct, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            // ReSharper restore AccessToDisposedClosure
            await Task.WhenAll(starting, stopping).WaitAsync(Generous, Ct);

            (await settledWhenDrained).ShouldBeTrue($"the drain returned with a pass still running on attempt {attempt}");
        }
    }

    [Fact]
    public async Task Start_JbExitsNonZero_ReportsFailedWithoutStampingOrWarning()
    {
        // A jb that failed warmed nothing, so the next session must still try.
        _probe.ExitCode = 3;
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        // A failed background run is an outcome, not an incident: the session pays the cold cost it
        // would have paid anyway, and warnings stay for the unexpected.
        warmer.Outcome.ShouldBe(WarmUpOutcome.Failed);
        JbWarmMarker.IsFreshWithin(_solutionPath, _cacheHome, CacheWarmer.RecentlyWarmWindow, NullLogger.Instance).ShouldBeFalse();
        _logs.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task Start_JbKilledAtTheRunCap_ReportsCappedWithoutStampingOrWarning()
    {
        // On a large cold solution this is the *normal* shape of a pass, not an incident: the cap
        // exists to stop a call the user is waiting on hanging, and nobody is waiting on this one.
        _probe.Fault = new ProcessTimeoutException("'jb' timed out.");
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        // Its own word, distinct from both a failure and a skip. The run line above it says the cap
        // killed a jb after N ms, and a summary reading "Skipped" beside that is a contradiction; nothing is
        // stamped either way, so the next call still finds this generation unvouched-for.
        warmer.Outcome.ShouldBe(WarmUpOutcome.Capped);
        JbWarmMarker.IsFreshWithin(_solutionPath, _cacheHome, CacheWarmer.RecentlyWarmWindow, NullLogger.Instance).ShouldBeFalse();
        _logs.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task Start_ThroughASolutionFilterOverAColdCache_ReportsAPartialPassRatherThanAWarmedCache()
    {
        // JB_SOLUTION_PATH names a filter, so jb exits cleanly having loaded some of the projects. The next
        // call reads this cache as part-built, and a summary reading "Warmed" would contradict it.
        string filter = SolutionFiles.PlantFilter(_environment.CreateTempDirectory(), _solutionPath);
        _environment.SetVariable("JB_SOLUTION_PATH", filter);
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        _probe.Runs.ShouldHaveSingleItem().ShouldContain(filter);
        warmer.Outcome.ShouldBe(WarmUpOutcome.Partial);
        JbCacheState state = JbCacheState.Read(_solutionPath, _cacheHome, false, JbStubs.Version, null, NullLogger.Instance);
        state.Kind.ShouldBe(JbCacheKind.PartBuilt);
        _logs.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task Start_AToolCallReclaimingTheGeneration_ReportsCancelledRatherThanSkipped()
    {
        // A pass held mid-analysis. Only a foreground call through the runner the warmer is wired
        // to reaches that pass's claim, which is why the graph hands the runner back.
        _probe.BlockUntilCancelled = true;
        WarmerGraph graph = BuildGraph();
        using CacheWarmer warmer = graph.Warmer;
        warmer.Start();
        await _probe.Started.WaitAsync(Generous, Ct);

        // A call the user made, which takes the cache generation back on entry.
        using var callerGivesUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task<ProcessResult> foreground = graph.Runner.RunAsync(
            Configs.Bare(_solutionPath, _cacheHome), ["inspectcode", _solutionPath], callerGivesUp.Token);
        await warmer.Finished.WaitAsync(Generous, Ct);

        // A running jb was stopped from outside, which is what Cancelled means; the shutdown path
        // reaches the same word for the same reason. Reporting a skip here would deny minutes of analysis
        // that the run line above it has already recorded as cancelled.
        warmer.Outcome.ShouldBe(WarmUpOutcome.Cancelled);

        // The foreground call parks on the probe in its turn, so it is cancelled rather than left running.
        await callerGivesUp.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => foreground.WaitAsync(Generous, Ct));
    }

    [Fact]
    public async Task Start_UnexpectedFailure_SettlesAndLogsExactlyOneWarning()
    {
        // Nothing a pre-warm can foresee, so this one *is* log-worthy.
        _probe.Fault = new InvalidOperationException("something nobody predicted");
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        // It still settles: a fire-and-forget task that faulted silently would leave Finished
        // hanging and take host shutdown's drain with it.
        warmer.Outcome.ShouldBe(WarmUpOutcome.Failed);
        _logs.Warnings.ShouldHaveSingleItem().Exception.ShouldBe(_probe.Fault);
    }

    [Fact]
    public async Task StopAsync_WithARunInFlight_CancelsItAndReturnsWithinTheDrain()
    {
        // A jb mid-analysis when the client disconnects. Cancelling without waiting would leave it
        // alive holding ReSharper's own cache-generation lock, which outlives the run lock's file and so is the
        // one orphan the run lock cannot protect the next session from.
        _probe.BlockUntilCancelled = true;
        using CacheWarmer warmer = BuildWarmer();
        warmer.Start();
        await _probe.Started.WaitAsync(Generous, Ct);

        await warmer.StopAsync(Ct).WaitAsync(Generous, Ct);

        warmer.Outcome.ShouldBe(WarmUpOutcome.Cancelled);
        warmer.Finished.IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task StopAsync_WithNothingEverStarted_ReturnsImmediately()
    {
        // A session that connected but never sent `initialized`, or a host stopped before any
        // client arrived. Waiting out the drain here would add its whole timeout to every such shutdown, so
        // the bound below is shorter than that timeout.
        using CacheWarmer warmer = BuildWarmer();

        await warmer.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        warmer.Outcome.ShouldBe(WarmUpOutcome.NotRun);
    }

    [Fact]
    public async Task Start_FirstPass_ReclaimsTheCachesOfGoneCheckoutsBeforeItWarms()
    {
        // The reclaim is a step of the pass and comes first: a warm-up runs for minutes and commonly
        // ends stood down for the session's first call, after which nothing speculative may start.
        CacheHomes.GoneCheckoutCache gone = CacheHomes.PlantCacheOfAGoneCheckout(_cacheHome, _environment, "Other.sln");
        bool? thereWhenJbRan = null;
        _probe.OnRun = () => thereWhenJbRan = Directory.Exists(gone.Generation);
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        // Gone by the end, and already gone when jb started.
        Directory.Exists(gone.Generation).ShouldBeFalse();
        thereWhenJbRan.ShouldBe(false);
    }

    [Fact]
    public async Task Start_ReArmedPass_DoesNotSweepAgain()
    {
        // One pass settled, and then a cache a sweep would reclaim. A re-arm follows a call that hit
        // the cap, and that idle window belongs to the warm-up.
        using CacheWarmer warmer = BuildWarmer();
        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);
        CacheHomes.GoneCheckoutCache gone = CacheHomes.PlantCacheOfAGoneCheckout(_cacheHome, _environment, "Other.sln");

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        Directory.Exists(gone.Generation).ShouldBeTrue();
    }

    [Fact]
    public async Task Start_PreWarmTurnedOff_StillReclaims()
    {
        // Two switches for two steps: turning the analysis off says nothing about disk left behind
        // by deleted checkouts.
        _environment.SetVariable(CacheWarmer.EnableVariable, "off");
        CacheHomes.GoneCheckoutCache gone = CacheHomes.PlantCacheOfAGoneCheckout(_cacheHome, _environment, "Other.sln");
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        warmer.Outcome.ShouldBe(WarmUpOutcome.Disabled);
        Directory.Exists(gone.Generation).ShouldBeFalse();
    }

    [Fact]
    public async Task Start_ReclaimTurnedOff_LeavesGoneCheckoutsAloneAndStillWarms()
    {
        _environment.SetVariable(CacheReclaimer.EnableVariable, "off");
        CacheHomes.GoneCheckoutCache gone = CacheHomes.PlantCacheOfAGoneCheckout(_cacheHome, _environment, "Other.sln");
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        warmer.Outcome.ShouldBe(WarmUpOutcome.Warmed);
        Directory.Exists(gone.Generation).ShouldBeTrue();
    }

    [Fact]
    public async Task Start_NoSolutionToDiscover_StillReclaims()
    {
        // A server started outside any .NET repository has nothing to warm and the same cache home
        // as every other session, so the sweep does not wait for a session that happens to have a solution.
        _environment.CurrentDirectory = _environment.CreateTempDirectory();
        CacheHomes.GoneCheckoutCache gone = CacheHomes.PlantCacheOfAGoneCheckout(_cacheHome, _environment, "Other.sln");
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        warmer.Outcome.ShouldBe(WarmUpOutcome.NoTarget);
        Directory.Exists(gone.Generation).ShouldBeFalse();
    }

    [Fact]
    public async Task Start_ReclaimStepFaults_LeavesTheWarmUpOutcomeAlone()
    {
        // A cache home no path API accepts, which the reclaim step meets before anything else does.
        // With the pre-warm off, the outcome owed is Disabled; a fault escaping the step would report Failed.
        _environment.SetVariable(CacheWarmer.EnableVariable, "off");
        _environment.SetVariable("JB_CACHE_HOME", CacheHomes.UnaddressableCacheHome(_cacheHome));
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        // The surprise is logged once, by the step that met it.
        warmer.Outcome.ShouldBe(WarmUpOutcome.Disabled);
        _logs.Warnings.ShouldHaveSingleItem().Exception.ShouldBeOfType<ArgumentException>();
    }

    [Fact]
    public async Task Start_NoCacheHomeToResolve_SkipsTheReclaimAtDebug()
    {
        // The pre-warm is off so that the pass is the reclaim step alone.
        _environment.SetVariable(CacheWarmer.EnableVariable, "off");
        _environment.SetVariable("JB_CACHE_HOME", null);
        _environment.HomeDirectory = string.Empty;
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        LogEntry skipped = _logs.ShouldHaveSingleLineWith("CacheHome");
        skipped.Category.ShouldBe(typeof(CacheWarmer).FullName);
        skipped.Level.ShouldBe(LogLevel.Debug);
        skipped.Property("CacheHome").ShouldBe("none (no home directory, JB_CACHE_HOME unset)");
        warmer.Outcome.ShouldBe(WarmUpOutcome.Disabled);
        _logs.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task Start_NoCacheHomeToResolve_ReportsNoTargetSilently()
    {
        // The pre-warm is on, with a jb and a solution to be found, so the cache home is all that is missing.
        _environment.SetVariable("JB_CACHE_HOME", null);
        _environment.HomeDirectory = string.Empty;
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        // No analysis ran, and the one version probe says the pass got as far as finding a jb.
        _probe.Runs.ShouldBeEmpty();
        _probe.Calls.ShouldBe(1);
        warmer.Outcome.ShouldBe(WarmUpOutcome.NoTarget);
        _logs.Warnings.ShouldBeEmpty();
    }

    /// <summary>
    ///     The pre-warm records how it ended, at <see cref="LogLevel.Information" />, pairing with the
    ///     <c>Information</c> start it already wrote.
    /// </summary>
    [Fact]
    public async Task Start_APassThatRanJb_RecordsTheOutcomeAtInformationWithItsTargetAndDuration()
    {
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        LogEntry finished = ShouldHaveSingleOutcomeLine();
        finished.Level.ShouldBe(LogLevel.Information);
        finished.Property("Outcome").ShouldBe(WarmUpOutcome.Warmed);
        finished.Property("SolutionPath").ShouldBe(_solutionPath);
        finished.Property("ElapsedMs").ShouldNotBeNull();
    }

    [Fact]
    public async Task Start_APassThatFoundNothingToWarm_StillRecordsItsOutcomeAtInformation()
    {
        // The line has to be written on every path, not only the interesting one, or the pairing
        // with the start breaks where the reader most needs it: a pass that did nothing. A server in a
        // repo that is not a .NET one lands here, and nothing else in the log would say so.
        _environment.CurrentDirectory = _environment.CreateTempDirectory();
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        LogEntry finished = ShouldHaveSingleOutcomeLine();
        finished.Level.ShouldBe(LogLevel.Information);
        finished.Property("Outcome").ShouldBe(WarmUpOutcome.NoTarget);
        finished.Property("SolutionPath").ShouldBe("no target");
    }

    [Fact]
    public async Task Start_TurnedOff_KeepsItsOutcomeAtDebugBecauseTheStartupLineAlreadySaysSo()
    {
        _environment.SetVariable(CacheWarmer.EnableVariable, "off");
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        LogEntry finished = ShouldHaveSingleOutcomeLine();
        finished.Level.ShouldBe(LogLevel.Debug);
        finished.Property("Outcome").ShouldBe(WarmUpOutcome.Disabled);
    }

    [Fact]
    public async Task Start_APassThatRan_TagsEveryLineItCausedWithOneRunId()
    {
        // A pass overlaps a tool call by design, and in one shared log file their cache-state, queue
        // wait and run lines interleave with nothing to tell them apart. The scope is what separates them.
        using CacheWarmer warmer = BuildWarmer();

        warmer.Start();
        await warmer.Finished.WaitAsync(Generous, Ct);

        // Every line the pass caused carries the same id, the resolution's and the run's among them.
        IReadOnlyList<LogEntry> entries = _logs.Entries;
        entries.ShouldAllBe(entry => entry.ScopeValue(RunIdScope.PropertyName) != null);
        entries.Select(entry => entry.ScopeValue(RunIdScope.PropertyName)).Distinct().ShouldHaveSingleItem();

        List<string> categories = entries.Select(entry => entry.Category).ToList();
        categories.ShouldContain(typeof(ConfigResolver).FullName!);
        categories.ShouldContain(typeof(JbRunner).FullName!);
    }

    /// <summary>Asserts that exactly one line says how the pass settled, and returns it.</summary>
    private LogEntry ShouldHaveSingleOutcomeLine()
    {
        return _logs.ShouldHaveSingleLineWith("Outcome");
    }

    private CacheWarmer BuildWarmer()
    {
        return BuildGraph().Warmer;
    }

    /// <summary>
    ///     Builds the tool graph as far as <see cref="InspectService" />, topped with the warmer, so these tests
    ///     drive the real discovery, lock and process path rather than a stubbed one.
    /// </summary>
    /// <remarks>
    ///     The lock is private to the returned warmer, so a test that needs the cache generation held takes the
    ///     lock file instead. Every class in the graph logs to the capture, so a claim about the pass's warnings
    ///     covers the whole of what the pass logged.
    /// </remarks>
    private WarmerGraph BuildGraph()
    {
        JbLocator jbLocator = new(_probe, _environment, _loggerFactory.CreateLogger<JbLocator>());
        ConfigResolver configResolver = new(jbLocator, _environment, _loggerFactory.CreateLogger<ConfigResolver>());
        JbRunLock runLock = JbRunners.Lock(logs: _loggerFactory);
        JbRunYield runYield = JbRunners.Yield(_loggerFactory);
        JbRunner jbRunner = JbRunners.Create(_probe, runLock, runYield, logs: _loggerFactory);
        InspectService inspectService = new(jbRunner);
        CacheReclaimer reclaimer = JbRunners.Reclaimer(runLock, runYield, _loggerFactory);
        ILogger<CacheWarmer> logger = _loggerFactory.CreateLogger<CacheWarmer>();
        CacheWarmer warmer = new(configResolver, inspectService, jbRunner, reclaimer, _environment, logger);
        return new WarmerGraph(warmer, jbRunner);
    }

    /// <summary>
    ///     Holds a warmer and the runner underneath it, handed back together because the two are wired to each
    ///     other.
    /// </summary>
    private sealed record WarmerGraph(CacheWarmer Warmer, JbRunner Runner);

    /// <summary>
    ///     Fakes a scriptable <c>jb</c> that answers the version probe, so discovery succeeds, and records every
    ///     real run.
    /// </summary>
    private sealed class JbProbe : IProcessRunner
    {
        private readonly List<IReadOnlyList<string>> _runs = [];
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _teardown = new();
        private int _calls;

        /// <summary>Gets or sets the exit code every non-probe run reports.</summary>
        public int ExitCode { get; set; }

        /// <summary>Gets or sets the build the version probe reports; change it to stand in for an update.</summary>
        public string Version { get; set; } = JbStubs.Version;

        /// <summary>
        ///     Gets or sets a value indicating whether every <c>jb</c> candidate fails its version probe, so the
        ///     toolchain reads as absent.
        /// </summary>
        public bool JbMissing { get; set; }

        /// <summary>Gets or sets an exception every non-probe run throws instead of running.</summary>
        public Exception? Fault { get; set; }

        /// <summary>
        ///     Gets or sets the last run number <see cref="Fault" /> applies to, so a later run can succeed.
        /// </summary>
        public int FaultUntilRun { get; set; } = int.MaxValue;

        /// <summary>
        ///     Gets or sets a value indicating whether every non-probe run parks until its own token is cancelled,
        ///     so a test observes a pass mid-run rather than racing it with a sleep.
        /// </summary>
        public bool BlockUntilCancelled { get; set; }

        /// <summary>
        ///     Gets or sets what every non-probe run does as it starts, for a test reading the disk at that moment.
        /// </summary>
        public Action? OnRun { get; set; }

        /// <summary>Gets a task that completes as soon as a non-probe run has started.</summary>
        public Task Started => _started.Task;

        /// <summary>Gets the number of processes this fake was asked to start, version probes included.</summary>
        public int Calls => Volatile.Read(ref _calls);

        /// <summary>Gets the argument lists of every run except the version probes.</summary>
        public IReadOnlyList<IReadOnlyList<string>> Runs
        {
            get
            {
                lock (_runs)
                {
                    return _runs.ToList();
                }
            }
        }

        public async Task<ProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken,
            Action<string>? onOutputLine = null)
        {
            Interlocked.Increment(ref _calls);

            if (JbStubs.IsVersionProbe(arguments))
                return JbMissing
                    ? new ProcessResult(1, string.Empty, "jb: command not found")
                    : JbStubs.VersionProbeAnswerFor(Version);

            int runNumber;
            lock (_runs)
            {
                _runs.Add(arguments);
                runNumber = _runs.Count;
            }

            OnRun?.Invoke();
            _started.TrySetResult();

            if (Fault is not null && runNumber <= FaultUntilRun) throw Fault;

            if (BlockUntilCancelled)
            {
                using var parked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _teardown.Token);
                await Task.Delay(Timeout.InfiniteTimeSpan, parked.Token);
            }

            JbStubs.WriteEmptySarifIfRequested(arguments);

            return ExitCode == 0
                ? JbStubs.Succeed(arguments)
                : new ProcessResult(ExitCode, string.Empty, string.Empty);
        }

        /// <summary>
        ///     Cancels every parked run, so a test that failed before its own drain leaves no run holding the slot,
        ///     the lease and the lock file open in the temp cache home.
        /// </summary>
        public void ReleaseAll()
        {
            _teardown.Cancel();
        }
    }
}