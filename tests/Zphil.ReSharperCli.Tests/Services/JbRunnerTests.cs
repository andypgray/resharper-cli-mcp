using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Services;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Services;

/// <summary>
///     Pins what <see cref="JbRunner" /> owns for every <c>jb</c> run, whichever entry point starts it.
/// </summary>
public sealed class JbRunnerTests : IDisposable
{
    private static readonly TimeSpan RecentlyEnough = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Brisk = TimeSpan.FromMilliseconds(40);

    private readonly ResolvedConfig _config;
    private readonly FakeEnvironment _environment = new();
    private readonly IProcessRunner _processRunner = Substitute.For<IProcessRunner>();
    private readonly JbRunLock _runLock = JbRunners.Lock();
    private readonly JbRunner _runner;

    public JbRunnerTests()
    {
        _config = Configs.Bare("/sln/App.sln", _environment.CreateTempDirectory());
        _runner = JbRunners.Create(_processRunner, _runLock);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Fact]
    public async Task RunAsync_NonZeroExit_NamesTheSubcommandItWasGiven()
    {
        // The subcommand comes from the argument list rather than a parameter, so it cannot drift
        // from what jb was asked to do.
        StubExit(3, "profile not found");

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, ["cleanupcode", _config.SolutionPath], Ct));

        exception.Message.ShouldStartWith("jb cleanupcode exited with code 3.");
        exception.Message.ShouldContain("profile not found");
    }

    [Fact]
    public async Task RunAsync_VeryLongStandardError_KeepsOnlyTheTail()
    {
        // jb can emit megabytes on a bad run, and only the end of it diagnoses anything, so only
        // the end is quoted into the error.
        string noise = new('x', 5000);
        StubExit(1, noise + "the actual failure");

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct));

        exception.Message.ShouldContain("the actual failure");
        exception.Message.Length.ShouldBeLessThan(2500);
    }

    [Fact]
    public void StandardErrorTail_NoStandardErrorAtAll_IsEmptyRatherThanThrowing()
    {
        // A defaulted ProcessResult carries a null standard error, and a tail is quoted into
        // a failure report, so a NullReferenceException here would replace the diagnosis with a crash.
        string tail = JbRunner.StandardErrorTail(null);

        tail.ShouldBeEmpty();
    }

    [Fact]
    public void StandardErrorTail_ExactlyTheTailsLength_IsReturnedWhole()
    {
        // Nothing is cut, so no code unit before a cut is read.
        string text = new('x', 2000);

        string tail = JbRunner.StandardErrorTail(text);

        tail.ShouldBe(text, "the whole text");
    }

    [Theory]
    [InlineData(9, "HL", 11)]
    [InlineData(8, "HL", 10)]
    [InlineData(10, "HL", 10)]
    [InlineData(9, "H", 10)]
    [InlineData(10, "L", 10)]
    public void StandardErrorTail_ASurrogateAtTheCut_StepsForwardOnlyFromBetweenTheHalvesOfAPair(
        int before, string halves, int start)
    {
        // H is a high surrogate and L a low one, placed after the letters before them in 2,010 code units, so
        // the cut that keeps the last 2,000 falls at index 10. A cut between the halves of a pair moves to after
        // the pair. A pair that ends or begins at the cut, and a half with no partner, leave the cut where it is.
        string surrogates = halves.Replace('H', '\uD83D').Replace('L', '\uDE00');
        string text = new string('a', before) + surrogates + new string('b', 2010 - before - surrogates.Length);

        string tail = JbRunner.StandardErrorTail(text);

        tail.ShouldBe(text[start..]);
    }

    [Fact]
    public void AppendConfigArguments_SettingsFileJbDiscoversItself_OmitsSettingsFlag()
    {
        // Resolved, but a file jb mounts on its own (the adjacent .DotSettings). Passing it as
        // --settings would re-mount it as a Custom layer above the project layers: inspect would silently
        // demote every {project}.csproj.DotSettings in the solution, and cleanup, which rewrites files, would
        // normalize away the style such a file protects. Each service's exact-order argument pin is what
        // proves it appends through this helper.
        List<string> arguments = [];
        ResolvedConfig config = Configs.With("/sln/App.sln", "/cache", "/sln/App.sln.DotSettings");

        JbRunner.AppendConfigArguments(arguments, config);

        arguments.ShouldBe(["--caches-home=/cache"]);
    }

    [Fact]
    public void IncludeArgument_AbsolutePathUnderTheSolution_ReachesJbRelative()
    {
        // jb's --include matches no absolute path on the solution's own volume: given one, cleanupcode
        // exits 3 with "No items were found to cleanup", and an inspect can come back as "No issues found."
        // rather than as any kind of failure.
        string solutionDirectory = Path.GetFullPath("/sln");
        string absolute = Path.Combine(solutionDirectory, "src", "A.cs");

        string include = JbRunner.IncludeArgument([absolute], solutionDirectory, false);

        include.ShouldBe("--include=src/A.cs");
    }

    [Fact]
    public void IncludeArgument_APatternHoldingASemicolon_IsRefusedByName()
    {
        // The spelling a whole path under a directory with ";" in its name takes, which no check of the entry as
        // the caller wrote it can see.
        Should.Throw<UserErrorException>(() => JbRunner.IncludeArgument(["src/A.cs", "**/w;x/repo/B.cs"])).Message.ShouldBe(
            "The --include pattern \"**/w;x/repo/B.cs\" holds \";\", which jb reads as the separator between include "
            + "patterns, so it cannot reach jb as one pattern. No jb run was started.");
    }

    [Fact]
    public async Task RunAsync_SucceedingRun_StampsTheWarmMarker()
    {
        // A real call warms the cache generation just as thoroughly as a pre-warm does, so it has
        // to refresh the debounce too, or every session start would re-analyse a solution just worked on.
        StubExit(0, string.Empty);

        await _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        JbWarmMarker.IsFreshWithin(_config.SolutionPath, _config.CacheHome, RecentlyEnough, NullLogger.Instance).ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_FailingRun_LeavesEverySidecarAsItFoundIt()
    {
        // Stamping the warm marker, discharging a reset's tombstone and recording a cost belong to a
        // clean exit alone, and a jb that exited non-zero earns none of them. It warmed nothing worth skipping a
        // pre-warm over. It may have built nothing, so a preceding reset's promise of a cold next run still
        // stands and the next attempt must not shortcut it. And it may have given up in seconds, which is no
        // measure of the run the next caller is about to make.
        JbColdTombstone.Write(_config.SolutionPath, _config.CacheHome, NullLogger.Instance);
        StubExit(2, "boom");

        await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct));

        _config.ShouldSatisfyAllConditions(
            config => JbWarmMarker.IsFreshWithin(config.SolutionPath, config.CacheHome, RecentlyEnough, NullLogger.Instance).ShouldBeFalse("warm marker stamped"),
            config => JbColdTombstone.Exists(config.SolutionPath, config.CacheHome, NullLogger.Instance).ShouldBeTrue("cache reset discharged"),
            config => File.Exists(JbCostRecord.PathFor(config.SolutionPath, config.CacheHome)).ShouldBeFalse("cost recorded"));
    }

    [Fact]
    public async Task RunAsync_SucceedingRunLeavingNoRecognisableGeneration_WarnsThatNamingHasDrifted()
    {
        // A jb that exits zero and leaves no directory carrying this solution's computed hash. On a
        // real machine that means jb's cache-generation naming has moved away from what this server
        // reproduces, and nothing else in the process would ever report it.
        CapturingLoggerProvider logs = new();
        JbRunner runner = JbRunners.Create(_processRunner, _runLock, logs: Logs.Capturing(logs));
        StubExit(0, string.Empty);

        await runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        // The solution path and cache home an operator needs to check the derivation by hand, plus
        // the phrase that says which derivation broke. Pinned here because the runner owns the wording: the
        // marker reports the condition and says nothing about it.
        LogEntry drift = logs.Warnings.ShouldHaveSingleItem();
        drift.Property("SolutionPath").ShouldBe(_config.SolutionPath);
        drift.Property("CacheHome").ShouldBe(_config.CacheHome);
        drift.Message.ShouldContain("matching its computed hash");
    }

    [Fact]
    public async Task RunAsync_TwoSucceedingRunsBothLeavingNoRecognisableGeneration_WarnsOnlyOnce()
    {
        // The naming is one fact about this machine's jb rather than one fact per run, so a session
        // that repeated it would fill its log with the same sentence for as long as the drift lasted.
        CapturingLoggerProvider logs = new();
        JbRunner runner = JbRunners.Create(_processRunner, _runLock, logs: Logs.Capturing(logs));
        StubExit(0, string.Empty);

        await runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);
        await runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        logs.Warnings.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task RunAsync_TwoServerSessionsBothSeeingDrift_EachWarnsInItsOwnLog()
    {
        // Two runners is two server sessions, which is what a parallel test run puts inside one
        // process. Each has a log of its own, and the latch is per instance for this reason: held on a static,
        // the first session to warn swallows the second's, and the second's log then denies a drift its own
        // run had just met.
        CapturingLoggerProvider firstLogs = new();
        CapturingLoggerProvider secondLogs = new();
        JbRunner firstSession = JbRunners.Create(_processRunner, _runLock, logs: Logs.Capturing(firstLogs));
        JbRunner secondSession = JbRunners.Create(_processRunner, _runLock, logs: Logs.Capturing(secondLogs));
        StubExit(0, string.Empty);

        await firstSession.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);
        await secondSession.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        firstLogs.Warnings.ShouldHaveSingleItem();
        secondLogs.Warnings.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task TryRunAsync_SucceedingRunLeavingNoRecognisableGeneration_WarnsThatNamingHasDrifted()
    {
        // The pre-warm stamps through the same spawn, so on a session that starts by warming it is
        // the run that meets the drift first. Warning only from the foreground path would leave that session
        // silent about a drift that has just disabled the cache features keyed on that hash.
        CapturingLoggerProvider logs = new();
        JbRunner runner = JbRunners.Create(_processRunner, _runLock, logs: Logs.Capturing(logs));
        StubExit(0, string.Empty);

        SpeculativeRunOutcome result = await runner.TryRunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        // Speculative work reports rather than throws, but a drift is still worth a warning: the
        // condition is about jb rather than about the pass that happened to notice it.
        result.ShouldBe(SpeculativeRunOutcome.Completed);
        logs.Warnings.ShouldHaveSingleItem().Message.ShouldContain("matching its computed hash");
    }

    [Fact]
    public async Task RunAsync_SucceedingRunLeavingItsGeneration_WarnsNothing()
    {
        // The ordinary successful run, which leaves a generation directory carrying this solution's
        // computed hash. A warning that cannot stay quiet says nothing when it fires.
        CapturingLoggerProvider logs = new();
        JbRunner runner = JbRunners.Create(_processRunner, _runLock, logs: Logs.Capturing(logs));
        StubExit(0, string.Empty, () => CacheHomes.PlantGenerationFor(_config.CacheHome, _config.SolutionPath));

        await runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        logs.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task RunAsync_SucceedingRun_DischargesAPrecedingCacheReset()
    {
        // A reset promises the next run is cold, and this is that run: the cache it just built is
        // this solution's own, so the promise is kept and there is nothing left to hold anything back from.
        JbColdTombstone.Write(_config.SolutionPath, _config.CacheHome, NullLogger.Instance);
        JbColdTombstone.Exists(_config.SolutionPath, _config.CacheHome, NullLogger.Instance).ShouldBeTrue();
        StubExit(0, string.Empty);

        await _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        JbColdTombstone.Exists(_config.SolutionPath, _config.CacheHome, NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public async Task TryRunAsync_CacheGenerationFree_RunsAndStampsTheWarmMarker()
    {
        StubExit(0, string.Empty);

        SpeculativeRunOutcome result = await _runner.TryRunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        result.ShouldBe(SpeculativeRunOutcome.Completed);
        JbWarmMarker.IsFreshWithin(_config.SolutionPath, _config.CacheHome, RecentlyEnough, NullLogger.Instance).ShouldBeTrue();
    }

    [Theory]
    [InlineData("inspectcode", CleanupService.Subcommand)]
    [InlineData(CleanupService.Subcommand, "inspectcode")]
    public async Task RunAsync_SucceedingRun_RecordsWhatItCostUnderItsSubcommandAndTheBandItStartedIn(string subcommand, string other)
    {
        // A cold solution whose run leaves a generation behind, which is the ordinary first run. The
        // band is read before jb starts, so what gets recorded is what a cold run costs — not what the warm
        // cache this run has just produced would. A cold cleanup and a cold inspection differ by minutes, so
        // the figure is the run's own subcommand's and no other's.
        StubExit(0, string.Empty, () => CacheHomes.PlantGenerationFor(_config.CacheHome, _config.SolutionPath));

        await _runner.RunAsync(_config, [subcommand, _config.SolutionPath], Ct);

        Recorded(subcommand, JbCostBand.Cold).ShouldNotBeNull();
        Recorded(other, JbCostBand.Cold).ShouldBeNull();
    }

    [Fact]
    public async Task RunAsync_CleanupThroughAFilter_RecordsNoCost()
    {
        // A filter's projects follow from the call's files, so the next filtered cleanup can load a
        // different set and this one's figure would predict nothing about it.
        SolutionFilterPlan filter = FilterIn(_environment.CreateTempDirectory());
        StubExit(0, string.Empty, () => CacheHomes.PlantGenerationFor(_config.CacheHome, _config.SolutionPath));

        await _runner.RunAsync(_config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter));

        File.Exists(JbCostRecord.PathFor(_config.SolutionPath, _config.CacheHome)).ShouldBeFalse();
    }

    [Fact]
    public async Task RunAsync_CleanupThroughAFilterOverAColdCache_StampsNoWarmMarker()
    {
        // The filter loads a few of the solution's projects, so the generation it leaves holds their
        // share of the analysis and no more. A marker would report the next inspection warm, skip the
        // pre-warm, and offer the generation as a seeding donor.
        SolutionFilterPlan filter = FilterIn(_environment.CreateTempDirectory());
        StubExit(0, string.Empty, () => CacheHomes.PlantGenerationFor(_config.CacheHome, _config.SolutionPath));

        await _runner.RunAsync(_config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter));

        Directory.Exists(CacheHomes.GenerationPathFor(_config.CacheHome, _config.SolutionPath)).ShouldBeTrue();
        JbWarmMarker.Exists(_config.SolutionPath, _config.CacheHome, NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public async Task RunAsync_CleanupThroughAFilterAfterAReset_LeavesTheResetOnRecord()
    {
        // The reset asked for a cold rebuild of the whole solution, which a filtered cleanup does
        // not make, so seeding stays barred until an inspection or a solution-wide cleanup succeeds.
        JbColdTombstone.Write(_config.SolutionPath, _config.CacheHome, NullLogger.Instance);
        SolutionFilterPlan filter = FilterIn(_environment.CreateTempDirectory());
        StubExit(0, string.Empty, () => CacheHomes.PlantGenerationFor(_config.CacheHome, _config.SolutionPath));

        await _runner.RunAsync(_config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter));

        JbColdTombstone.Exists(_config.SolutionPath, _config.CacheHome, NullLogger.Instance).ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_CleanupThroughAFilterOverAWarmCache_StampsTheMarkerAgain()
    {
        // A cache a whole-solution run made warm stays warm through a cleanup that reads part of it,
        // so the marker's age is refreshed as any other successful run refreshes it.
        SolutionFilterPlan filter = FilterIn(_environment.CreateTempDirectory());
        CacheHomes.PlantWarmDonor(_config.CacheHome, _config.SolutionPath);
        CacheHomes.BackDateWarmMarker(_config.CacheHome, _config.SolutionPath, TimeSpan.FromHours(2));
        JbWarmMarker.IsFreshWithin(_config.SolutionPath, _config.CacheHome, TimeSpan.FromHours(1), NullLogger.Instance).ShouldBeFalse();
        StubExit(0, string.Empty);

        await _runner.RunAsync(_config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter));

        JbWarmMarker.IsFreshWithin(_config.SolutionPath, _config.CacheHome, TimeSpan.FromHours(1), NullLogger.Instance).ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_CleanupThroughAFilterOverACacheAnotherBuildWrote_KeepsItsBuildAndNamesNoDonor()
    {
        // jb rebuilds another build's cache in place, and a filtered cleanup rebuilds only its
        // projects' share. Stamping this build would call the rest warm; leaving the name would let that
        // build's other checkouts seed from a cache this run has part rewritten.
        ResolvedConfig config = Configs.Bare(_config.SolutionPath, _config.CacheHome, "2026.2.1");
        CacheHomes.PlantWarmDonor(config.CacheHome, config.SolutionPath, "2026.2.0.2");
        SolutionFilterPlan filter = FilterIn(_environment.CreateTempDirectory());
        StubExit(0, string.Empty);

        await _runner.RunAsync(config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter));

        WarmMarkerContent marker = ReadMarker(config);
        marker.JbVersion.ShouldBe("2026.2.0.2");
        marker.GenerationName.ShouldBeNull();
    }

    [Fact]
    public async Task RunAsync_CleanupThroughAFilterOverAResetThatLeftItsMarker_StampsNothingAndLeavesTheResetOnRecord()
    {
        // What a reset interrupted part way leaves: a nameless marker that still reads as warm by its
        // age and build, and the tombstone. The generation on disk is not known to be whole.
        SolutionFilterPlan filter = FilterIn(_environment.CreateTempDirectory());
        CacheHomes.PlantWarmDonor(_config.CacheHome, _config.SolutionPath);
        JbWarmMarker.WithdrawGenerationName(_config.SolutionPath, _config.CacheHome, NullLogger.Instance).ShouldBeTrue();
        CacheHomes.BackDateWarmMarker(_config.CacheHome, _config.SolutionPath, TimeSpan.FromHours(2));
        JbColdTombstone.Write(_config.SolutionPath, _config.CacheHome, NullLogger.Instance);
        StubExit(0, string.Empty);

        await _runner.RunAsync(_config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter));

        JbColdTombstone.Exists(_config.SolutionPath, _config.CacheHome, NullLogger.Instance).ShouldBeTrue();
        JbWarmMarker.IsFreshWithin(_config.SolutionPath, _config.CacheHome, TimeSpan.FromHours(1), NullLogger.Instance).ShouldBeFalse();
        ReadMarker(_config).GenerationName.ShouldBeNull();
    }

    [Fact]
    public async Task RunAsync_CleanupThroughAFilterThatLeavesAFork_NamesNoGeneration()
    {
        // A fork that appears during the run is one the run built cold from a few projects, and a
        // stamp would name it.
        SolutionFilterPlan filter = FilterIn(_environment.CreateTempDirectory());
        string ours = CacheHomes.PlantWarmDonor(_config.CacheHome, _config.SolutionPath);
        var fork = string.Empty;
        StubExit(0, string.Empty, () => fork = CacheHomes.PlantFork(_config.CacheHome, ours));

        await _runner.RunAsync(_config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter));

        Directory.Exists(fork).ShouldBeTrue();
        ReadMarker(_config).GenerationName.ShouldBeNull();
    }

    [Fact]
    public async Task RunAsync_SecondFilteredCleanupOverTheMarkerAForkLeftNameless_NamesNoGeneration()
    {
        // The first cleanup leaves a fork and a nameless marker that still reads warm by its age and
        // build. A second one that leaves the same directories must not stamp, or the marker would name
        // the newest of them, the fork built from a few projects.
        SolutionFilterPlan filter = FilterIn(_environment.CreateTempDirectory());
        string ours = CacheHomes.PlantWarmDonor(_config.CacheHome, _config.SolutionPath);
        var fork = string.Empty;
        StubExit(0, string.Empty, () => fork = CacheHomes.PlantFork(_config.CacheHome, ours));
        await _runner.RunAsync(_config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter));
        ReadMarker(_config).GenerationName.ShouldBeNull();
        StubExit(0, string.Empty, () => Directory.SetLastWriteTimeUtc(fork, DateTime.UtcNow.AddMinutes(1)));

        await _runner.RunAsync(_config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter));

        ReadMarker(_config).GenerationName.ShouldBeNull();
    }

    [Fact]
    public async Task RunAsync_CleanupThroughAFilterThatSwapsOneGenerationForAnother_NamesNeither()
    {
        // As many generations after the run as before, and one of them new: the new one is a fork the
        // run built from a few projects, and a stamp would name it as the newest.
        SolutionFilterPlan filter = FilterIn(_environment.CreateTempDirectory());
        string ours = CacheHomes.PlantWarmDonor(_config.CacheHome, _config.SolutionPath);
        string fork = CacheHomes.PlantFork(_config.CacheHome, ours);
        var second = string.Empty;
        StubExit(0, string.Empty, () =>
        {
            Directory.Delete(fork, true);
            second = CacheHomes.PlantGeneration(_config.CacheHome, Path.GetFileName(ours).Replace(".00", ".02"));
        });

        await _runner.RunAsync(_config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter));

        Directory.Exists(second).ShouldBeTrue();
        ReadMarker(_config).GenerationName.ShouldBeNull();
    }

    [Fact]
    public async Task RunAsync_CleanupThroughAFilterWhoseCacheHomeCannotBeListedAfterwards_StampsNothingAndWarnsNothing()
    {
        // A cache home that cannot be listed after the run is not known to hold the generations the run
        // started with, so the marker is not refreshed; and a listing that failed is not one that found
        // nothing, so it says nothing about jb's naming.
        Assert.SkipWhen(
            !OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess,
            "A privileged process lists a directory whatever its mode.");
        CapturingLoggerProvider logs = new();
        JbRunner runner = JbRunners.Create(_processRunner, _runLock, logs: Logs.Capturing(logs));
        SolutionFilterPlan filter = FilterIn(_environment.CreateTempDirectory());
        CacheHomes.PlantWarmDonor(_config.CacheHome, _config.SolutionPath);
        IDisposable? unlistable = null;
        try
        {
            StubExit(0, string.Empty, () => unlistable = DeniedAccess.ToListing(_config.CacheHome));

            await runner.RunAsync(_config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter));
        }
        finally
        {
            unlistable?.Dispose();
        }

        logs.Entries.ShouldContain(
            entry => entry.Message.Contains("stamps no warm marker"), "the run declines to stamp a cache it cannot list");
        logs.Warnings.ShouldNotContain(
            warning => warning.Message.Contains("left no cache generation directory matching"),
            "a listing that failed found nothing about jb's naming");
    }

    [Fact]
    public async Task RunAsync_CleanupThroughAFilterOverAMarkerItCanNeitherReachNorSee_WarnsThatItStillNamesADonor()
    {
        // A marker that cannot be read, rewritten or deleted can also look absent, so a delete that failed
        // reads as one that succeeded unless the marker is read again.
        Assert.SkipWhen(
            !OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess,
            "A privileged process reaches a file whatever its directory's mode.");
        CapturingLoggerProvider logs = new();
        JbRunner runner = JbRunners.Create(_processRunner, _runLock, logs: Logs.Capturing(logs));
        ResolvedConfig config = Configs.Bare(_config.SolutionPath, _config.CacheHome, "2026.2.1");
        CacheHomes.PlantWarmDonor(config.CacheHome, config.SolutionPath, "2026.2.0.2");
        SolutionFilterPlan filter = FilterIn(_environment.CreateTempDirectory());
        string markerPath = JbWarmMarker.PathFor(config.SolutionPath, config.CacheHome);
        IDisposable? unreachable = null;
        try
        {
            StubExit(0, string.Empty, () => unreachable = DeniedAccess.ToReaching(markerPath));

            await runner.RunAsync(config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter));
        }
        finally
        {
            unreachable?.Dispose();
        }

        logs.Warnings.ShouldHaveSingleItem("a marker the run could not stop naming the generation is reported once")
            .Message.ShouldContain("could be neither rewritten nor deleted");
        ReadMarker(config).GenerationName.ShouldNotBeNull("the warning is true: the marker still names the generation");
    }

    [Fact]
    public async Task RunAsync_CleanupThroughAFilterOverAMarkerThatWillNotRewrite_DeletesIt()
    {
        // A marker another process holds open against writing keeps its generation name, and with it
        // the offer of a cache this run part rewrote to that build's other checkouts. Deleted, it offers
        // nothing.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to rewrite a file another handle opened without sharing writes.");
        CapturingLoggerProvider logs = new();
        JbRunner runner = JbRunners.Create(_processRunner, _runLock, logs: Logs.Capturing(logs));
        ResolvedConfig config = Configs.Bare(_config.SolutionPath, _config.CacheHome, "2026.2.1");
        CacheHomes.PlantWarmDonor(config.CacheHome, config.SolutionPath, "2026.2.0.2");
        SolutionFilterPlan filter = FilterIn(_environment.CreateTempDirectory());
        string markerPath = JbWarmMarker.PathFor(config.SolutionPath, config.CacheHome);
        StubExit(0, string.Empty);

        using (new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            await runner.RunAsync(config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter));
        }

        File.Exists(markerPath).ShouldBeFalse();
        logs.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task RunAsync_CleanupThroughAFilterOverAMarkerThatWillNeitherRewriteNorDelete_WarnsThatItStillNamesADonor()
    {
        // Nothing this run can do stops the marker naming the generation, so the one record left of it is
        // a warning.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to rewrite or delete a file another handle opened without sharing either.");
        CapturingLoggerProvider logs = new();
        JbRunner runner = JbRunners.Create(_processRunner, _runLock, logs: Logs.Capturing(logs));
        ResolvedConfig config = Configs.Bare(_config.SolutionPath, _config.CacheHome, "2026.2.1");
        CacheHomes.PlantWarmDonor(config.CacheHome, config.SolutionPath, "2026.2.0.2");
        SolutionFilterPlan filter = FilterIn(_environment.CreateTempDirectory());
        string markerPath = JbWarmMarker.PathFor(config.SolutionPath, config.CacheHome);
        StubExit(0, string.Empty);

        using (new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await runner.RunAsync(config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter));
        }

        logs.Warnings.ShouldHaveSingleItem("a marker that still names a part-rewritten generation is reported once")
            .Message.ShouldContain("could be neither rewritten nor deleted");
    }

    [Fact]
    public async Task RunAsync_CleanupThroughAFilterLeavingNoRecognisedGeneration_WarnsAboutTheNaming()
    {
        // A clean exit that left no directory carrying the computed hash is the naming drift a stamp
        // reports, and a filtered run that stamps nothing still has to report it.
        CapturingLoggerProvider logs = new();
        JbRunner runner = JbRunners.Create(_processRunner, _runLock, logs: Logs.Capturing(logs));
        SolutionFilterPlan filter = FilterIn(_environment.CreateTempDirectory());
        StubExit(0, string.Empty);

        await runner.RunAsync(_config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter));

        logs.Warnings.ShouldHaveSingleItem("a filtered clean exit leaving no recognised generation warns once")
            .Message.ShouldContain("left no cache generation directory matching its computed hash");
    }

    [Theory]
    [InlineData("inspectcode")]
    [InlineData(CleanupService.Subcommand)]
    public async Task RunAsync_ThroughACallersFilterOverAColdCache_StampsNoMarkerAndKeepsTheReset(string subcommand)
    {
        // A caller's filter loads some of the solution's projects, whichever tool runs through it, so a clean
        // exit is not the whole-solution run a marker vouches for or a reset asked for.
        ResolvedConfig config = ConfigThroughACallersFilter();
        JbColdTombstone.Write(config.SolutionPath, config.CacheHome, NullLogger.Instance);
        StubExit(0, string.Empty, () => CacheHomes.PlantGenerationFor(config.CacheHome, config.SolutionPath));

        await _runner.RunAsync(config, [subcommand, config.TargetPath], Ct);

        Directory.Exists(CacheHomes.GenerationPathFor(config.CacheHome, config.SolutionPath)).ShouldBeTrue();
        JbWarmMarker.Exists(config.SolutionPath, config.CacheHome, NullLogger.Instance).ShouldBeFalse();
        JbColdTombstone.Exists(config.SolutionPath, config.CacheHome, NullLogger.Instance).ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_ThroughACallersFilterOverAWarmCache_KeepsTheMarkerNamingItsGeneration()
    {
        ResolvedConfig config = ConfigThroughACallersFilter();
        string generation = CacheHomes.PlantWarmDonor(config.CacheHome, config.SolutionPath);
        StubExit(0, string.Empty);

        await _runner.RunAsync(config, ["inspectcode", config.TargetPath], Ct);

        ReadMarker(config).GenerationName.ShouldBe(Path.GetFileName(generation));
    }

    [Fact]
    public async Task TryRunAsync_ThroughACallersFilterOverAColdCache_ReportsAPartialRunAndStampsNoMarker()
    {
        // With JB_SOLUTION_PATH naming a filter, the pre-warm runs through it as a call does.
        ResolvedConfig config = ConfigThroughACallersFilter();
        StubExit(0, string.Empty, () => CacheHomes.PlantGenerationFor(config.CacheHome, config.SolutionPath));

        SpeculativeRunOutcome result = await _runner.TryRunAsync(config, ["inspectcode", config.TargetPath], Ct);

        result.ShouldBe(SpeculativeRunOutcome.Partial);
        Directory.Exists(CacheHomes.GenerationPathFor(config.CacheHome, config.SolutionPath)).ShouldBeTrue();
        JbWarmMarker.Exists(config.SolutionPath, config.CacheHome, NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public async Task TryRunAsync_ThroughACallersFilterOverAWarmCache_ReportsACompletedRun()
    {
        // The run leaves the warm cache as it found it, so a partial load is no reason to call it partial.
        ResolvedConfig config = ConfigThroughACallersFilter();
        CacheHomes.PlantWarmDonor(config.CacheHome, config.SolutionPath);
        StubExit(0, string.Empty);

        SpeculativeRunOutcome result = await _runner.TryRunAsync(config, ["inspectcode", config.TargetPath], Ct);

        result.ShouldBe(SpeculativeRunOutcome.Completed);
    }

    [Fact]
    public async Task RunAsync_ThroughACallersFilterThatHitsTheCapOverAColdCache_QuotesNoRunCostAndStillSaysScopingCannotHelp()
    {
        // The figure on record is a whole-solution run's, which a run over some of the projects is not
        // comparable with. The filter's project list is fixed, so narrowing files cannot shorten the run.
        ResolvedConfig config = ConfigThroughACallersFilter();
        JbCostRecord.Stamp(config.SolutionPath, config.CacheHome, "inspectcode", JbCostBand.Cold, TimeSpan.FromSeconds(497), NullLogger.Instance);
        StubTimeout();

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(config, ["inspectcode", config.TargetPath], Ct));

        exception.Message.ShouldContain(
            "A run that long is almost always a cold ReSharper cache. Scoping the next call with `files` will not help");
    }

    [Fact]
    public async Task RunAsync_CallersFilterNamingAnotherSolutionOnceTheLeaseIsHeld_RefusesNamingBoth()
    {
        // jb would open the second solution's cache under the first one's lease.
        string leased = _environment.CreateCheckout("App.sln");
        string named = _environment.CreateCheckout("Other.sln");
        string filter = SolutionFiles.PlantFilter(_environment.CreateTempDirectory(), named);
        ResolvedConfig config = Configs.With(leased, _config.CacheHome, solutionFilterPath: filter);
        StubExit(0, string.Empty);

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(config, ["inspectcode", filter], Ct));

        exception.Message.ShouldBe(
            $"The solution filter \"{filter}\" changed while this call waited: it named the solution "
            + $"\"{leased}\" and names \"{named}\". Call again.");
        await _processRunner.DidNotReceive().AnyRun();
    }

    [Fact]
    public async Task RunAsync_CallersFilterGoneOnceTheLeaseIsHeld_RefusesWithTheFiltersOwnError()
    {
        string filter = Path.Combine(_environment.CreateTempDirectory(), "Gone.slnf");
        ResolvedConfig config = Configs.With(_environment.CreateCheckout("App.sln"), _config.CacheHome, solutionFilterPath: filter);
        StubExit(0, string.Empty);

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(config, ["inspectcode", filter], Ct));

        exception.Message.ShouldStartWith($"The solution filter \"{filter}\" could not be read");
        await _processRunner.DidNotReceive().AnyRun();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryRunAsync_CallersFilterThatNoLongerNamesTheSolution_SkipsWithoutRunningJb(bool namesAnother)
    {
        // The other row's filter is gone.
        string directory = _environment.CreateTempDirectory();
        string filter = namesAnother
            ? SolutionFiles.PlantFilter(directory, _environment.CreateCheckout("Other.sln"))
            : Path.Combine(directory, "Gone.slnf");
        ResolvedConfig config = Configs.With(_environment.CreateCheckout("App.sln"), _config.CacheHome, solutionFilterPath: filter);
        StubExit(0, string.Empty);

        SpeculativeRunOutcome result = await _runner.TryRunAsync(config, ["inspectcode", filter], Ct);

        result.ShouldBe(SpeculativeRunOutcome.NotStarted);
        await _processRunner.DidNotReceive().AnyRun();
    }

    [Fact]
    public async Task RunAsync_RunFiredByATransplant_RecordsItAsSeededRatherThanCold()
    {
        // A solution about to be seeded reads as cold when its band is read, before the transplant
        // runs. A seeded run and a cold one cost differently, so filing this run by that reading would quote
        // its figure to the next cold run.
        CacheHomes.PlantWarmDonor(_config.CacheHome, SiblingSolutionPath());
        StubExit(0, string.Empty);

        await _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        Recorded(JbCostBand.Seeded).ShouldNotBeNull();
        Recorded(JbCostBand.Cold).ShouldBeNull();
    }

    [Fact]
    public async Task RunAsync_WarmRun_RecordsNoCost()
    {
        // Warm is not a band: the figure a warm run leaves does not predict the next one's duration,
        // so there is nothing here worth a file. The record is not written, rather than written and then
        // declined on the way out.
        CacheHomes.PlantWarmDonor(_config.CacheHome, _config.SolutionPath);
        StubExit(0, string.Empty);

        await _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        File.Exists(JbCostRecord.PathFor(_config.SolutionPath, _config.CacheHome)).ShouldBeFalse();
    }

    [Fact]
    public async Task TryRunAsync_SucceedingRun_RecordsWhatItCostToo()
    {
        // A pre-warm's cold run is a comparable cold run, and on a session that starts by warming
        // it is the only measurement of one there will be.
        StubExit(0, string.Empty);

        SpeculativeRunOutcome result = await _runner.TryRunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        result.ShouldBe(SpeculativeRunOutcome.Completed);
        Recorded(JbCostBand.Cold).ShouldNotBeNull();
    }

    [Fact]
    public async Task RunAsync_RunHitsTheCap_RecordsNoCostAtAll()
    {
        // A run killed at the cap did not finish, so its duration is the cap rather than the
        // solution's. Recording it would teach the next caller that this solution takes exactly as long as
        // whatever budget it was given.
        StubTimeout();

        await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct));

        Recorded(JbCostBand.Cold).ShouldBeNull();
    }

    [Fact]
    public async Task RunAsync_RunHitsTheCapWithAComparableRunOnRecord_NamesWhatThatRunCost()
    {
        // The figure that turns "the cap was ten minutes" into evidence about whether raising it
        // will help. A solution recorded at eight minutes cold will fit in twelve; one that has never finished
        // will not, and the message can only say which if it knows.
        JbCostRecord.Stamp(_config.SolutionPath, _config.CacheHome, "inspectcode", JbCostBand.Cold, TimeSpan.FromSeconds(497), NullLogger.Instance);
        StubTimeout();

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct));

        // Beside the advice it already gives, and keyed by the band this run started in.
        exception.Message.ShouldContain(
            "A run that long is almost always a cold ReSharper cache. The last cold run of this solution took "
            + "8 minutes 17 seconds. Scoping the next call with `files` will not help");
    }

    [Fact]
    public async Task RunAsync_CleanupHitsTheCapWithOnlyAnInspectionOnRecord_NamesNoFigure()
    {
        // An inspection's cold figure is minutes longer than a cleanup's, so quoting it here would tell
        // the caller a raised cap cannot help when it would.
        JbCostRecord.Stamp(_config.SolutionPath, _config.CacheHome, "inspectcode", JbCostBand.Cold, TimeSpan.FromSeconds(497), NullLogger.Instance);
        StubTimeout();

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, [CleanupService.Subcommand, _config.SolutionPath], Ct));

        exception.Message.ShouldNotContain("The last cold run of this solution took");
    }

    [Fact]
    public async Task RunAsync_RunHitsTheCapWithNothingOnRecord_ReadsExactlyAsItAlwaysHas()
    {
        // The first run of a solution is both the one most likely to hit the cap and the one that
        // can never have a figure, so the no-figure message is the common case rather than an edge. No
        // progress callback is passed, so nothing counts how far jb got: cleanupcode lands here too, because
        // its per-file output is unrecognisable and its count is always zero.
        StubTimeout();

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct));

        // A timeout this server reports is one it chose, not jb giving up, so the message says so, names
        // the variable that moves it, and heads off the scoped retry that does not work. With nothing on
        // record, no figure sits between the cold-cache sentence and the scoping one, and the closing claim
        // about the cache is the general one, with no count.
        exception.Message.ShouldBe(
            "jb inspectcode timed out after 10 minutes and was stopped.\n"
            + "That cap is this server's, not jb's own: raise it by setting RESHARPER_MCP_TIMEOUT_SECS (in seconds) "
            + "in this server's env block in your MCP client config, then restart the server.\n"
            + "A run that long is almost always a cold ReSharper cache. "
            + "Scoping the next call with `files` will not help — jb analyses the whole solution whatever "
            + "the report is narrowed to. "
            + "The cache keeps most of what this run built, so a retry resumes rather than starting over.");
    }

    [Fact]
    public async Task RunAsync_WarmInspectHitsTheCap_BlamesTheAnalysisRatherThanAColdCache()
    {
        // A warm cache was building nothing, so the cold-cache diagnosis is wrong and a retry has
        // nothing to resume. The analysis stays solution-wide, so scoping still cannot shorten it.
        CacheHomes.PlantWarmDonor(_config.CacheHome, _config.SolutionPath);
        StubTimeout();

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct));

        exception.Message.ShouldBe(
            "jb inspectcode timed out after 10 minutes and was stopped.\n"
            + "That cap is this server's, not jb's own: raise it by setting RESHARPER_MCP_TIMEOUT_SECS (in seconds) "
            + "in this server's env block in your MCP client config, then restart the server.\n"
            + "The ReSharper cache was warm, so this was not the slow first run: a warm analysis of this "
            + "solution takes longer than the cap, and raising the cap is the fix. Scoping the next call with "
            + "`files` will not help — jb analyses the whole solution whatever the report is narrowed to.");
    }

    [Fact]
    public async Task RunAsync_WarmCleanupHitsTheCap_PointsAtTheFileCountRatherThanAColdCache()
    {
        // A warm cleanup's time grows with the files it rewrites, so narrowing them is the remedy
        // that works, and the message must not rule it out.
        CacheHomes.PlantWarmDonor(_config.CacheHome, _config.SolutionPath);
        StubTimeout();

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, [CleanupService.Subcommand, _config.SolutionPath], Ct));

        // The cold-cache advice first, so a leak of it reds by name before the whole-string diff.
        exception.Message.ShouldNotContain("cold ReSharper cache");
        exception.Message.ShouldNotContain("will not help");
        exception.Message.ShouldBe(
            "jb cleanupcode timed out after 10 minutes and was stopped.\n"
            + "That cap is this server's, not jb's own: raise it by setting RESHARPER_MCP_TIMEOUT_SECS (in seconds) "
            + "in this server's env block in your MCP client config, then restart the server.\n"
            + "The ReSharper cache was warm, so this was not the slow first run. A cleanup's time grows with the "
            + "number of files it rewrites, so narrow `files` to the ones that changed, or split them across "
            + "several calls, before raising the cap. Files this run reached before it was stopped may already "
            + "have been rewritten."
            + " Build before relying on them: a stopped run does not report which of them more than one project compiles.");
    }

    [Fact]
    public async Task RunAsync_ColdCleanupHitsTheCap_KeepsTheColdCacheDiagnosisAndWarnsOfRewrittenFiles()
    {
        // A cold cleanup builds the whole solution's cache before it rewrites anything, so the cold
        // wording still holds for it: of the cache states, only warm changes the advice. The cap can still fall
        // after the rewriting began, so the caller is warned that files may already be rewritten.
        StubTimeout();

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, [CleanupService.Subcommand, _config.SolutionPath], Ct));

        exception.Message.ShouldBe(
            "jb cleanupcode timed out after 10 minutes and was stopped.\n"
            + "That cap is this server's, not jb's own: raise it by setting RESHARPER_MCP_TIMEOUT_SECS (in seconds) "
            + "in this server's env block in your MCP client config, then restart the server.\n"
            + "A run that long is almost always a cold ReSharper cache. "
            + "Scoping the next call with `files` will not help — jb analyses the whole solution whatever "
            + "the report is narrowed to. "
            + "The cache keeps most of what this run built, so a retry resumes rather than starting over. "
            + "Files this run reached before it was stopped may already have been rewritten."
            + " Build before relying on them: a stopped run does not report which of them more than one project compiles.");
    }

    [Fact]
    public async Task RunAsync_CleanupThroughAFilterHitsTheCapCold_DropsTheScopingClaimAndRearmsThePreWarm()
    {
        // A cold cache. A run through a filter opens the solution's own generation, so it gets the cold
        // diagnosis and the pre-warm is worth re-arming, but it loaded only its files' projects and the projects
        // those reference, so scoping helps.
        SolutionFilterPlan filter = FilterIn(_environment.CreateTempDirectory());
        StubTimeout();
        List<ResolvedConfig> announced = [];
        _runner.ForegroundRunTimedOut += announced.Add;

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter)));

        exception.Message.ShouldBe(
            "jb cleanupcode timed out after 10 minutes and was stopped.\n"
            + "That cap is this server's, not jb's own: raise it by setting RESHARPER_MCP_TIMEOUT_SECS (in seconds) "
            + "in this server's env block in your MCP client config, then restart the server.\n"
            + "A run that long is almost always a cold ReSharper cache. "
            + "The cache keeps most of what this run built, so a retry resumes rather than starting over. "
            + "Files this run reached before it was stopped may already have been rewritten."
            + " Build before relying on them: a stopped run does not report which of them more than one project compiles.");
        announced.ShouldHaveSingleItem().ShouldBe(_config);
    }

    [Theory]
    [InlineData(
        nameof(SolutionWideCause.Wildcard),
        "\"A/*.cs\" is a wildcard, which only jb can expand",
        "A call that names its files can load only their projects and the projects those reference. ")]
    [InlineData(
        nameof(SolutionWideCause.File),
        "\"Loose.cs\": no project of the solution is in a directory above it",
        "A call without that file can load only its files' projects and the projects those reference. ")]
    [InlineData(
        nameof(SolutionWideCause.EveryProject),
        "the files' projects and their references are all 2 of the solution's projects",
        "A call whose files' projects and their references are fewer projects can load only those. ")]
    [InlineData(nameof(SolutionWideCause.Unread), "the solution file could not be read (boom)", "")]
    public async Task RunAsync_ColdSolutionWideCleanupHitsTheCap_SaysWhatANarrowerCallCanLoad(string cause, string reason, string advice)
    {
        CleanupScope scope = CleanupScope.SolutionWide(reason, Enum.Parse<SolutionWideCause>(cause));
        StubTimeout();

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, [CleanupService.Subcommand, _config.SolutionPath], Ct, scope: scope));

        exception.Message.ShouldBe(
            "jb cleanupcode timed out after 10 minutes and was stopped.\n"
            + "That cap is this server's, not jb's own: raise it by setting RESHARPER_MCP_TIMEOUT_SECS (in seconds) "
            + "in this server's env block in your MCP client config, then restart the server.\n"
            + "A run that long is almost always a cold ReSharper cache. "
            + $"This cleanup loaded the whole solution because {reason}. {advice}"
            + "The cache keeps most of what this run built, so a retry resumes rather than starting over. "
            + "Files this run reached before it was stopped may already have been rewritten."
            + " Build before relying on them: a stopped run does not report which of them more than one project compiles.");
    }

    [Fact]
    public async Task RunAsync_ColdCleanupWithTheFilterSwitchedOffHitsTheCap_NamesTheSwitchAndKeepsTheScopingClaim()
    {
        CleanupScope scope = CleanupScope.SolutionWide("RESHARPER_MCP_CLEANUP_FILTER is off", SolutionWideCause.Standing);
        StubTimeout();

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, [CleanupService.Subcommand, _config.SolutionPath], Ct, scope: scope));

        exception.Message.ShouldBe(
            "jb cleanupcode timed out after 10 minutes and was stopped.\n"
            + "That cap is this server's, not jb's own: raise it by setting RESHARPER_MCP_TIMEOUT_SECS (in seconds) "
            + "in this server's env block in your MCP client config, then restart the server.\n"
            + "A run that long is almost always a cold ReSharper cache. "
            + "This cleanup loaded the whole solution because RESHARPER_MCP_CLEANUP_FILTER is off. "
            + "Scoping the next call with `files` will not help — jb analyses the whole solution whatever "
            + "the report is narrowed to. "
            + "The cache keeps most of what this run built, so a retry resumes rather than starting over. "
            + "Files this run reached before it was stopped may already have been rewritten."
            + " Build before relying on them: a stopped run does not report which of them more than one project compiles.");
    }

    [Fact]
    public async Task RunAsync_ColdCleanupOfACallersSolutionFilterHitsTheCap_SaysTheFilterSetWhatItLoaded()
    {
        CleanupScope scope = CleanupScope.SolutionWide("the solution is already a solution filter", SolutionWideCause.SolutionFilter);
        StubTimeout();

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, [CleanupService.Subcommand, _config.SolutionPath], Ct, scope: scope));

        exception.Message.ShouldBe(
            "jb cleanupcode timed out after 10 minutes and was stopped.\n"
            + "That cap is this server's, not jb's own: raise it by setting RESHARPER_MCP_TIMEOUT_SECS (in seconds) "
            + "in this server's env block in your MCP client config, then restart the server.\n"
            + "A run that long is almost always a cold ReSharper cache. "
            + "This cleanup ran against a solution filter and loaded every project it selects, so scoping the next call with `files` will not help. "
            + "The cache keeps most of what this run built, so a retry resumes rather than starting over. "
            + "Files this run reached before it was stopped may already have been rewritten."
            + " Build before relying on them: a stopped run does not report which of them more than one project compiles.");
    }

    [Fact]
    public async Task RunAsync_WarmSolutionWideCleanupHitsTheCap_ReadsAsAnyWarmCleanup()
    {
        CacheHomes.PlantWarmDonor(_config.CacheHome, _config.SolutionPath);
        CleanupScope scope = CleanupScope.SolutionWide("\"Loose.cs\": no project of the solution is in a directory above it", SolutionWideCause.File);
        StubTimeout();

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, [CleanupService.Subcommand, _config.SolutionPath], Ct, scope: scope));

        exception.Message.ShouldBe(
            "jb cleanupcode timed out after 10 minutes and was stopped.\n"
            + "That cap is this server's, not jb's own: raise it by setting RESHARPER_MCP_TIMEOUT_SECS (in seconds) "
            + "in this server's env block in your MCP client config, then restart the server.\n"
            + "The ReSharper cache was warm, so this was not the slow first run. A cleanup's time grows with the "
            + "number of files it rewrites, so narrow `files` to the ones that changed, or split them across "
            + "several calls, before raising the cap. Files this run reached before it was stopped may already "
            + "have been rewritten."
            + " Build before relying on them: a stopped run does not report which of them more than one project compiles.");
    }

    [Fact]
    public async Task RunAsync_ReasonSpanningLines_IsQuotedOnOne()
    {
        CleanupScope scope = CleanupScope.SolutionWide("first\nsecond", SolutionWideCause.Unread);
        StubTimeout();

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, [CleanupService.Subcommand, _config.SolutionPath], Ct, scope: scope));

        exception.Message.ShouldContain("because first second. ");
    }

    [Fact]
    public async Task RunAsync_WithAFilter_WritesItUnderTheSolutionsLeaseBeforeJbStarts()
    {
        // The solution's lease held by another run, which is the only state in which a second session
        // could be rewriting the same file: jb opens the solution's generation through a filter, so that lease is
        // the one a filtered run queues on.
        SolutionFilterPlan filter = FilterIn(_environment.CreateTempDirectory());
        string? atSpawn = null;
        _processRunner
            .AnyRunOf("jb")
            .Returns(_ =>
            {
                atSpawn = File.ReadAllText(filter.Path);
                return JbStubs.Success;
            });
        JbRunner runner = JbRunners.Create(_processRunner, _runLock, JbRunners.Yield(), heartbeat: Brisk);
        RecordingSink<string> lines = new(Generous);

        // Waits for the beat that says the run is queued on the lease, which comes only once the wait has
        // outlasted JbRunLock.NotableWait, rather than for an interval that may end before the run gets there.
        Task run;
        await using (CacheHomes.HoldLockFile(_config.CacheHome, _config.SolutionPath))
        {
            run = runner.RunAsync(_config, [CleanupService.Subcommand, filter.Path], Ct, lines.Record, CleanupScope.Through(filter));
            await lines.FirstAsync(line => line.Contains("waiting for another run"), "a beat naming the queue wait", Ct);

            // Nothing written while the lease was someone else's.
            File.Exists(filter.Path).ShouldBeFalse("the filter was written before its lease was held");
        }

        await run;

        // And in place by the time jb opened it.
        atSpawn.ShouldBe(filter.Content);
    }

    [Fact]
    public async Task RunAsync_FilterThatCannotBeWritten_FailsNamingTheSwitchThatTurnsItOffAndLogsAWarning()
    {
        // The filter's directory would have to be created where a file already is.
        SolutionFilterPlan filter = FilterIn(CacheHomes.BlockedCacheHome(_environment));
        CapturingLoggerProvider logs = new();
        JbRunner runner = JbRunners.Create(_processRunner, _runLock, logs: Logs.Capturing(logs));

        var exception = await Should.ThrowAsync<UserErrorException>(() => runner.RunAsync(_config, [CleanupService.Subcommand, filter.Path], Ct, scope: CleanupScope.Through(filter)));

        // The caller's text, then the server's own record: the call filter logs nothing for a user
        // error, so this line is the only trace the log keeps.
        exception.Message.ShouldStartWith($"Could not write the solution filter this cleanup runs through to \"{filter.Path}\" (");
        exception.Message.ShouldEndWith(
            "). To clean up through the whole solution instead, set RESHARPER_MCP_CLEANUP_FILTER=off in this server's "
            + "env block in your MCP client config, then restart the server.");
        await _processRunner.DidNotReceive().AnyRunOf("jb");
        LogEntry failed = logs.ShouldHaveSingleLineWith("FilterPath");
        failed.Level.ShouldBe(LogLevel.Warning);
        failed.Property("FilterPath").ShouldBe(filter.Path);
        failed.Exception.ShouldNotBeNull().ShouldBeSameAs(exception.InnerException);
    }

    [Fact]
    public async Task RunAsync_ColdSolutionWithAWarmSibling_SeedsTheCacheBeforeJbStarts()
    {
        // The ordering is the contract: a copy landing after jb opened the generation is worse than
        // none, so the check is made from inside the spawn rather than after the call returns.
        CacheHomes.PlantWarmDonor(_config.CacheHome, SiblingSolutionPath());
        var seededAtSpawn = false;
        StubExit(0, string.Empty, () => seededAtSpawn = Directory.Exists(SeededGenerationPath()));

        await _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        seededAtSpawn.ShouldBeTrue();
    }

    [Fact]
    public async Task TryRunAsync_ColdSolutionWithAWarmSibling_SeedsTheCacheBeforeJbStarts()
    {
        // The speculative entry point too: a server launched inside a worktree pre-warms that
        // worktree, and the pre-warm is the run most likely to be the cold one worth seeding.
        CacheHomes.PlantWarmDonor(_config.CacheHome, SiblingSolutionPath());
        var seededAtSpawn = false;
        StubExit(0, string.Empty, () => seededAtSpawn = Directory.Exists(SeededGenerationPath()));

        await _runner.TryRunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        seededAtSpawn.ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_RunHitsTheCapAfterAnalysingFiles_NamesHowFarItGot()
    {
        // Without the count, the promise that "a retry resumes rather than starting over" is made
        // with confidence it has not earned: a run killed having analysed 40 files and one killed at 1,200
        // read identically.
        StubTimeoutAfterAnalysing(40);

        // With a progress callback, even one that drops every line: the runner watches jb's output only
        // when it has somewhere to report progress, so without one there is no count to report.
        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct, _ => { }));

        // The count spelled as the progress line spelled it, not as "40 file(s)".
        exception.Message.ShouldContain("jb had reached 40 files by the time it was stopped");
        exception.Message.ShouldContain("a retry resumes from there");
    }

    [Fact]
    public async Task RunAsync_RunHitsARaisedCap_ReportsThatCapExactlyAsItWasSet()
    {
        // A raised cap that still ran out must say so with the raised number, or the advice to
        // raise it reads as though nothing happened the first time. 455 seconds and not a round number of
        // minutes on purpose: the variable is configured in seconds, so a cap must never be reported back
        // rounded to a value the user did not choose.
        JbRunner runner = JbRunners.Create(_processRunner, _runLock, TimeSpan.FromSeconds(455));
        StubTimeout();

        var exception = await Should.ThrowAsync<UserErrorException>(() => runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct));

        exception.Message.ShouldStartWith("jb inspectcode timed out after 7 minutes 35 seconds");
    }

    [Fact]
    public async Task TryRunAsync_RunHitsTheCap_ReportsCappedRatherThanAFailureOrASkip()
    {
        // The cap protects a caller who is waiting, and nobody waits on speculative work. A big
        // cold solution is both the likeliest to exceed it and the one pre-warming exists for, so treating
        // that as a fault would make the warmer log a warning for its own best-case workload. Nor is it the
        // word for having done nothing: a run killed at the cap spent the whole cap building this cache.
        StubTimeout();

        SpeculativeRunOutcome result = await _runner.TryRunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        result.ShouldBe(SpeculativeRunOutcome.Capped);
        JbWarmMarker.IsFreshWithin(_config.SolutionPath, _config.CacheHome, RecentlyEnough, NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public async Task TryRunAsync_CacheGenerationAlreadyTaken_ReportsNotStartedWithoutSpawningJb()
    {
        // A lease held by someone else, standing in for a real call or another server process.
        using IDisposable? held = _runLock.TryAcquire(_config.SolutionPath, _config.CacheHome);
        held.ShouldNotBeNull();

        SpeculativeRunOutcome result = await _runner.TryRunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        // Not only "did not wait": speculative work that cannot prove exclusivity never starts jb at
        // all, because a second jb on one cache generation forks a cold one. Nothing ran and nothing was
        // spent, which is the only ending the summary may call a skip.
        result.ShouldBe(SpeculativeRunOutcome.NotStarted);
        await _processRunner.DidNotReceive().AnyRun();
    }

    [Fact]
    public async Task TryRunAsync_NonZeroExit_ReportsFailedInsteadOfThrowing()
    {
        // Background work has no channel to raise an error through, so its caller decides. The exit
        // code itself is nobody's to read: the spawn already turned it into the stamp-or-not decision.
        StubExit(4, "something went wrong");

        SpeculativeRunOutcome result = await _runner.TryRunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        result.ShouldBe(SpeculativeRunOutcome.Failed);
        JbWarmMarker.IsFreshWithin(_config.SolutionPath, _config.CacheHome, RecentlyEnough, NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public async Task TryRunAsync_ItsOwnCallerCancelled_PropagatesInsteadOfReportingASkip()
    {
        // A jb killed on the caller's own token, which is how host shutdown reaches a pre-warm.
        // The runner sees the same OperationCanceledException either way, so only the caller's token tells
        // "I was shut down" apart from "a foreground run reclaimed the cache".
        // Cancelled from inside the run, so the cancellation meets a jb in flight rather than the guard before
        // the spawn.
        using var callerCancelled = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _processRunner
            .AnyRunOf("jb")
            .Returns(callInfo =>
            {
                // The run is awaited below before the using disposes, so the capture outlives nothing.
                // ReSharper disable once AccessToDisposedClosure
                callerCancelled.Cancel();
                callInfo.Token().ThrowIfCancellationRequested();

                return JbStubs.Success;
            });

        await Should.ThrowAsync<OperationCanceledException>(() => _runner.TryRunAsync(_config, ["inspectcode", _config.SolutionPath], callerCancelled.Token));
        await _processRunner.Received(1).AnyRunOf("jb");
    }

    [Fact]
    public async Task RunAsync_RunHitsTheCap_AnnouncesItWithTheConfigurationThatRanOut()
    {
        // The config travels with the signal so a listener warms the solution that timed out,
        // rather than whatever the server's working directory would resolve to.
        StubTimeout();
        List<ResolvedConfig> announced = [];
        _runner.ForegroundRunTimedOut += announced.Add;

        await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct));

        announced.ShouldHaveSingleItem().SolutionPath.ShouldBe(_config.SolutionPath);
    }

    [Fact]
    public async Task RunAsync_RunsThatDidNotTimeOut_AnnounceNothing()
    {
        // The signal means "an idle user and usually a part-built cache", which a run killed at the cap
        // gives and nothing else does. A clean run left the cache warm; a failed one left a problem no
        // amount of speculative warming addresses.
        List<ResolvedConfig> announced = [];
        _runner.ForegroundRunTimedOut += announced.Add;

        StubExit(0, string.Empty);
        await _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        StubExit(7, "boom");
        await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct));

        announced.ShouldBeEmpty();
    }

    [Fact]
    public async Task TryRunAsync_RunHitsTheCap_AnnouncesNothing()
    {
        // Speculative work must never re-arm itself. A pre-warm that announced its own timeout
        // would warm, hit the cap, re-arm, and repeat for the life of the process, with only the run lock
        // pacing it. Recurrence has to advance on something the user did.
        StubTimeout();
        List<ResolvedConfig> announced = [];
        _runner.ForegroundRunTimedOut += announced.Add;

        SpeculativeRunOutcome result = await _runner.TryRunAsync(_config, ["inspectcode", _config.SolutionPath], Ct);

        result.ShouldBe(SpeculativeRunOutcome.Capped);
        announced.ShouldBeEmpty();
    }

    [Fact]
    public async Task RunAsync_RunHitsTheCap_AnnouncesOnlyOnceTheLeaseIsFreeAndTheCountIsBack()
    {
        // Both orderings pinned through behaviour rather than by reading privates. A listener that
        // can take the lease proves the lease went first; one whose own speculative run starts proves the
        // count was decremented first. Reverse either and nothing throws: the re-armed pass settles as a skip
        // and the feature silently buys nothing.
        StubTimeout();
        var leaseWasFree = false;
        Task<SpeculativeRunOutcome>? speculative = null;

        _runner.ForegroundRunTimedOut += timedOut =>
        {
            IDisposable? lease = _runLock.TryAcquire(timedOut.SolutionPath, timedOut.CacheHome);
            leaseWasFree = lease is not null;
            lease?.Dispose();

            StubExit(0, string.Empty);
            speculative = _runner.TryRunAsync(timedOut, ["inspectcode", timedOut.SolutionPath], Ct);
        };

        await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct));

        leaseWasFree.ShouldBeTrue();
        Task<SpeculativeRunOutcome> reArmed = speculative.ShouldNotBeNull();
        (await reArmed.WaitAsync(Generous, Ct)).ShouldBe(SpeculativeRunOutcome.Completed);
    }

    [Fact]
    public async Task RunAsync_ListenerThrows_StillReportsTheTimeoutToTheCaller()
    {
        // The signal fires while the timeout error is unwinding, so a throwing listener would
        // replace the one message telling the user whose cap it was and which variable moves it.
        StubTimeout();
        _runner.ForegroundRunTimedOut += _ => throw new InvalidOperationException("this listener is broken");

        var exception = await Should.ThrowAsync<UserErrorException>(() => _runner.RunAsync(_config, ["inspectcode", _config.SolutionPath], Ct));

        exception.Message.ShouldStartWith("jb inspectcode timed out");
        exception.Message.ShouldContain(JbRunTimeout.Variable);
    }

    [Fact]
    public async Task TryRunAsync_AlreadyCancelled_NeverStartsJbAtAll()
    {
        // ProcessRunner calls Start() before it ever looks at its token, so without the check a
        // pre-warm cancelled in that window forks a jb only to tree-kill and reap it, holding for those
        // seconds the lease the foreground call is queueing for.
        StubExit(0, string.Empty);
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => _runner.TryRunAsync(_config, ["inspectcode", _config.SolutionPath], cancelled.Token));

        await _processRunner.DidNotReceive().AnyRun();
    }

    /// <summary>Reads every fact the warm marker of <paramref name="config" />'s solution holds.</summary>
    private static WarmMarkerContent ReadMarker(ResolvedConfig config)
    {
        string markerPath = JbWarmMarker.PathFor(config.SolutionPath, config.CacheHome);
        return JbWarmMarker.TryReadMarker(markerPath, config.CacheHome, NullLogger.Instance);
    }

    /// <summary>
    ///     Returns a config on a solution that exists, run through a caller's filter in another directory that
    ///     names it.
    /// </summary>
    /// <remarks>The run reads the filter once it holds the lease, so both files are real.</remarks>
    private ResolvedConfig ConfigThroughACallersFilter()
    {
        string solution = _environment.CreateCheckout("App.sln");
        string filter = SolutionFiles.PlantFilter(_environment.CreateTempDirectory(), solution);
        return Configs.With(solution, _config.CacheHome, solutionFilterPath: filter);
    }

    /// <summary>Returns a filter of one project of two, to be written under <paramref name="directory" />.</summary>
    private static SolutionFilterPlan FilterIn(string directory)
    {
        return new SolutionFilterPlan(
            Path.Combine(directory, "cleanup-filters", "App.cleanup-0123456789abcdef.slnf"),
            """{ "solution": { "path": "/sln/App.sln", "projects": [ "A/A.csproj" ] } }""",
            1,
            2);
    }

    /// <summary>
    ///     Stubs a run killed at the cap as <see cref="Zphil.ReSharperCli.Execution.ProcessRunner" /> reports
    ///     it: the mechanical message, carrying no idea of whose cap it was.
    /// </summary>
    private void StubTimeout()
    {
        _processRunner
            .AnyRunOf("jb")
            .ThrowsAsync(new ProcessTimeoutException("'jb' timed out."));
    }

    /// <summary>
    ///     Stubs a jb that reports <paramref name="files" /> analysed files and is then killed at the cap, the
    ///     way a cold run that runs out of budget looks when its output is watched.
    /// </summary>
    private void StubTimeoutAfterAnalysing(int files)
    {
        _processRunner
            .AnyRunOf("jb")
            .Returns<ProcessResult>(callInfo =>
            {
                Action<string> onLine = callInfo.OutputLineObserver()!;
                onLine(JbProgressLines.AnalyzingPhaseLine);
                for (var i = 0; i < files; i++) onLine($"Analyzing File{i}.cs");

                throw new ProcessTimeoutException("'jb' timed out.");
            });
    }

    private void StubExit(int exitCode, string standardError, Action? whileRunning = null)
    {
        _processRunner
            .AnyRunOf("jb")
            .Returns(_ =>
            {
                whileRunning?.Invoke();
                return new ProcessResult(exitCode, string.Empty, standardError);
            });
    }

    /// <summary>
    ///     Returns what this solution has on record for an inspection's runs in <paramref name="band" />.
    /// </summary>
    private TimeSpan? Recorded(JbCostBand band)
    {
        return Recorded("inspectcode", band);
    }

    /// <summary>
    ///     Returns what this solution has on record for <paramref name="subcommand" />'s runs in
    ///     <paramref name="band" />.
    /// </summary>
    /// <remarks>
    ///     A stubbed run finishes in microseconds, so presence is the assertable fact and the figure itself is
    ///     not.
    /// </remarks>
    private TimeSpan? Recorded(string subcommand, JbCostBand band)
    {
        return JbCostRecord.TryRead(_config.SolutionPath, _config.CacheHome, subcommand, band, NullLogger.Instance);
    }

    /// <summary>Returns a same-named solution path in another checkout, whose warm cache can be a donor.</summary>
    private string SiblingSolutionPath()
    {
        return _environment.CreateSolutionPath(Path.GetFileName(_config.SolutionPath));
    }

    /// <summary>Returns where a cache seeded for this runner's own solution would land.</summary>
    private string SeededGenerationPath()
    {
        return CacheHomes.GenerationPathFor(_config.CacheHome, _config.SolutionPath);
    }
}