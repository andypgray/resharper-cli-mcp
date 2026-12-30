using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Sarif;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Contract;

/// <summary>
///     Provides the negative control for the soft-tier probes: proof that each reports the drift it exists to
///     report, which no run against a <c>jb</c> that behaves as it was read can give.
/// </summary>
/// <remarks>
///     Readings written by hand, or taken from files a test plants, with no <c>jb</c> and no fixture, so the class
///     carries no <c>JbContract</c> trait and runs with the unit suite.
/// </remarks>
public sealed class ContractProbesTests
{
    [Fact]
    public void SubdirectoryFilter_EveryPremiseHeld_ReportsNoFinding()
    {
        SubdirectoryFilterProbe held = new(null, 3, 0, ["_ContractFixture.123.00"], []);

        held.Findings().ShouldBeEmpty();
    }

    [Fact]
    public void SubdirectoryFilter_ARunThatFailed_ReportsOnlyThatNothingWasObserved()
    {
        SubdirectoryFilterProbe failed = new("JbExitCodeException: jb exited with code 3", 0, 0, [], []);

        failed.Findings().ShouldBe(
        [
            "An inspection through a solution filter in a subdirectory of its solution failed "
            + "(JbExitCodeException: jb exited with code 3), so the cache name and the whole-path include through "
            + "a caller's solution filter went unobserved."
        ]);
    }

    [Fact]
    public void SubdirectoryFilter_NothingInTheNamedFile_ReportsThatThePatternNoLongerReachesIt()
    {
        SubdirectoryFilterProbe unreached = new(null, 0, 0, ["_ContractFixture.123.00"], []);

        unreached.Findings().ShouldBe(
        [
            "An inspection through a solution filter reported nothing in the file it was given by absolute path. "
            + "The \"**/\" and whole-path pattern FilePathList.ToCallerFilterIncludePattern spells for a file "
            + "outside the filter's directory no longer reaches that file, so such a call leaves its issues out."
        ]);
    }

    [Fact]
    public void SubdirectoryFilter_IssuesInOtherFiles_ReportsThatThePatternNoLongerNarrows()
    {
        SubdirectoryFilterProbe widened = new(null, 3, 2, ["_ContractFixture.123.00"], []);

        widened.Findings().ShouldBe(
        [
            "An inspection through a solution filter, given one file by absolute path, reported 2 issue(s) in "
            + "other files. The whole-path pattern no longer narrows the report to the file it names."
        ]);
    }

    [Fact]
    public void SubdirectoryFilter_NoGenerationOfTheSolution_ReportsACacheTheRecordsDoNotCover()
    {
        SubdirectoryFilterProbe unowned = new(null, 3, 0, [], []);

        unowned.Findings().ShouldBe(
        [
            "An inspection through a solution filter in a subdirectory of its solution, over an empty cache home, "
            + "left no cache generation under the name the server computes for the solution the filter names. The "
            + "run lock, the warm marker and resharper_reset_cache are keyed by that solution, so they do not "
            + "cover the cache such a run builds."
        ]);
    }

    [Fact]
    public void SubdirectoryFilter_AGenerationNamedForTheFilter_ReportsACacheAResetWillNotDrop()
    {
        SubdirectoryFilterProbe filterNamed = new(null, 3, 0, ["_ContractFixture.123.00"], ["_Subdirectory.456.00"]);

        filterNamed.Findings().ShouldBe(
        [
            "An inspection through a solution filter in a subdirectory of its solution built a cache of the "
            + "filter's own (_Subdirectory.456.00), which resharper_reset_cache will not drop."
        ]);
    }

    [Fact]
    public void SubdirectoryFilter_EveryPremiseDrifted_ReportsEachInOrder()
    {
        SubdirectoryFilterProbe drifted = new(null, 0, 2, [], ["_Subdirectory.456.00"]);

        drifted.Findings().ShouldBe(
        [
            "An inspection through a solution filter reported nothing in the file it was given by absolute path. "
            + "The \"**/\" and whole-path pattern FilePathList.ToCallerFilterIncludePattern spells for a file "
            + "outside the filter's directory no longer reaches that file, so such a call leaves its issues out.",
            "An inspection through a solution filter, given one file by absolute path, reported 2 issue(s) in "
            + "other files. The whole-path pattern no longer narrows the report to the file it names.",
            "An inspection through a solution filter in a subdirectory of its solution, over an empty cache home, "
            + "left no cache generation under the name the server computes for the solution the filter names. The "
            + "run lock, the warm marker and resharper_reset_cache are keyed by that solution, so they do not "
            + "cover the cache such a run builds.",
            "An inspection through a solution filter in a subdirectory of its solution built a cache of the "
            + "filter's own (_Subdirectory.456.00), which resharper_reset_cache will not drop."
        ]);
    }

    [Theory]
    [InlineData(null, 3, 0, new[] { "_ContractFixture.123.00" }, new string[0], "3 / 0; _ContractFixture.123.00; none")]
    [InlineData(null, 0, 2, new string[0], new[] { "_Subdirectory.456.00", "_Subdirectory.456.01" }, "0 / 2; none; _Subdirectory.456.00, _Subdirectory.456.01")]
    [InlineData("IOException: denied", 0, 0, new string[0], new string[0], "failed: IOException: denied")]
    public void SubdirectoryFilter_Signature_IsTheRowTheReportPrints(
        string? failure, int named, int other, string[] generations, string[] filterGenerations, string signature)
    {
        SubdirectoryFilterProbe probe = new(failure, named, other, generations, filterGenerations);

        probe.Signature.ShouldBe(signature);
    }

    [Theory]
    [InlineData(null, "00")]
    [InlineData(null, "01")]
    [InlineData("456", "00")]
    public void SubdirectoryFilter_AGenerationTheRunNamedForTheFilter_IsRecordedWhateverItsHashAndNumber(string? hash, string number)
    {
        using FakeEnvironment environment = new();
        string cacheHome = environment.CreateTempDirectory();
        string solution = environment.CreateSolutionPath("ContractFixture.slnx");
        string filter = environment.CreateSolutionPath("Subdirectory.slnf");
        CacheHomes.PlantGenerationFor(cacheHome, solution);
        var filterGeneration = $"_Subdirectory.{hash ?? JbSolutionCacheHash.Compute(filter)}.{number}";
        CacheHomes.PlantGeneration(cacheHome, filterGeneration);

        SubdirectoryFilterProbe named = SubdirectoryFilterProbe.From([IssueIn("Unused.cs")], "Unused.cs", cacheHome, solution, filter);

        named.FilterGenerations.ShouldBe([filterGeneration]);
    }

    [Fact]
    public void SubdirectoryFilter_AFinishedRun_IsReadFromItsReportAndTheSolutionsGenerations()
    {
        using FakeEnvironment environment = new();
        string cacheHome = environment.CreateTempDirectory();
        string solution = environment.CreateSolutionPath("ContractFixture.slnx");
        string filter = environment.CreateSolutionPath("Subdirectory.slnf");
        string first = CacheHomes.PlantGenerationFor(cacheHome, solution);
        string fork = CacheHomes.PlantFork(cacheHome, first);
        InspectIssue[] issues = [IssueIn("Unused.cs"), IssueIn("Unused.cs"), IssueIn("Sample.cs")];

        SubdirectoryFilterProbe finished = SubdirectoryFilterProbe.From(issues, "Unused.cs", cacheHome, solution, filter);

        finished.Signature.ShouldBe($"2 / 1; {Path.GetFileName(first)}, {Path.GetFileName(fork)}; none");
    }

    [Fact]
    public async Task CleanupFilterCache_OnlyALaterGenerationOfTheFilter_IsReportedByItsName()
    {
        using FakeEnvironment environment = new();
        string cacheHome = environment.CreateTempDirectory();
        string solution = environment.CreateSolutionPath("ContractFixture.slnx");
        string filter = JbRunners.Filter(environment.CreateTempDirectory()).PathFor(solution, cacheHome);
        CacheHomes.PlantGenerationFor(cacheHome, solution);
        var later = $"_{Path.GetFileNameWithoutExtension(filter)}.{JbSolutionCacheHash.Compute(filter)}.01";
        CacheHomes.PlantGeneration(cacheHome, later);

        CleanupFilterCacheProbe ownCache = await CleanupFilterCacheProbe.ObserveAsync(cacheHome, filter);

        ownCache.Finding().ShouldBe(
            $"A cleanup through a solution filter built a cache of its own ({later}) rather than opening the "
            + "solution's. resharper_reset_cache will not drop it.");
    }

    [Fact]
    public async Task CleanupFilterCache_OnlyTheSolutionsGenerations_HasNoFinding()
    {
        using FakeEnvironment environment = new();
        string cacheHome = environment.CreateTempDirectory();
        string solution = environment.CreateSolutionPath("ContractFixture.slnx");
        string filter = JbRunners.Filter(environment.CreateTempDirectory()).PathFor(solution, cacheHome);
        string first = CacheHomes.PlantGenerationFor(cacheHome, solution);
        CacheHomes.PlantFork(cacheHome, first);

        CleanupFilterCacheProbe shared = await CleanupFilterCacheProbe.ObserveAsync(cacheHome, filter);

        shared.Finding().ShouldBeNull();
    }

    [Fact]
    public async Task CleanupFilterCache_ACacheHomeThatCannotBeListed_ReportsThatNothingWasObserved()
    {
        Assert.SkipWhen(
            !OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess,
            "A privileged process lists a directory whatever its mode.");
        using FakeEnvironment environment = new();
        string cacheHome = environment.CreateTempDirectory();
        string solution = environment.CreateSolutionPath("ContractFixture.slnx");
        string filter = JbRunners.Filter(environment.CreateTempDirectory()).PathFor(solution, cacheHome);
        using IDisposable unlistable = DeniedAccess.ToListing(cacheHome);

        CleanupFilterCacheProbe unread = await CleanupFilterCacheProbe.ObserveAsync(cacheHome, filter);

        string finding = unread.Finding().ShouldNotBeNull();
        finding.ShouldStartWith("The cache home of a cleanup through a solution filter could not be read (UnauthorizedAccessException: ");
        finding.ShouldEndWith("), so whether that cleanup built a cache of its own went unobserved.");
    }

    [Fact]
    public async Task CleanupFilterCache_NoCacheHome_ReportsThatNothingWasObserved()
    {
        using FakeEnvironment environment = new();
        string cacheHome = Path.Combine(environment.CreateTempDirectory(), "gone");
        string solution = environment.CreateSolutionPath("ContractFixture.slnx");
        string filter = JbRunners.Filter(environment.CreateTempDirectory()).PathFor(solution, cacheHome);

        CleanupFilterCacheProbe missing = await CleanupFilterCacheProbe.ObserveAsync(cacheHome, filter);

        missing.Finding().ShouldBe(
            "The cache home of a cleanup through a solution filter could not be read (DirectoryNotFoundException: "
            + $"no cache home at \"{cacheHome}\"), so whether that cleanup built a cache of its own went unobserved.");
    }

    [Fact]
    public async Task Observe_AReadingThatThrows_BecomesTheFailedRecordThatDescribesIt()
    {
        var described = await SoftProbe.ObserveAsync<string>(
            () => throw new IOException("denied\nagain"), failure => $"failed: {failure}");

        described.ShouldBe("failed: IOException: denied again");
    }

    [Fact]
    public async Task Observe_ACancelledReading_PassesTheCancellationThrough()
    {
        await Should.ThrowAsync<OperationCanceledException>(() => SoftProbe.ObserveAsync<string>(
            () => throw new OperationCanceledException(), failure => $"failed: {failure}"));
    }

    [Fact]
    public async Task Observe_AReadingThatSucceeds_IsReturnedAsItIs()
    {
        string passed = await SoftProbe.ObserveAsync(() => Task.FromResult("read"), _ => "failed");

        passed.ShouldBe("read");
    }

    [Theory]
    [InlineData("IOException: denied", 0, 0, 0, 0, "Failed")]
    [InlineData(null, 2, 0, 0, 0, "NoControl")]
    [InlineData(null, 0, 0, 0, 5, "NoControl")]
    [InlineData(null, 2, 0, 3, 1, "NotNarrowed")]
    [InlineData(null, 2, 2, 3, 1, "NotNarrowed")]
    [InlineData(null, 2, 0, 3, 0, "Literal")]
    [InlineData(null, 0, 2, 3, 0, "CharacterClass")]
    [InlineData(null, 2, 2, 3, 0, "Both")]
    [InlineData(null, 0, 0, 3, 0, "Neither")]
    public void BracketRun_Reading_NamesWhatTheReportShows(
        string? failure, int literal, int characterClass, int control, int other, string reading)
    {
        // The reading travels as its name, because a public test method cannot take the internal enum.
        BracketIncludeRun run = new(failure, literal, characterClass, control, other);

        run.Reading.ShouldBe(Enum.Parse<BracketReading>(reading));
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(2, 2)]
    public void BracketRun_APatternThatMatchedTheSecondFile_HasNoFinding(int literal, int characterClass)
    {
        BracketIncludeRun matched = new(null, literal, characterClass, 3, 0);

        matched.Finding(BracketIncludeProbe.RelativeSpelling, BracketIncludeProbe.RelativeConsequence).ShouldBeNull();
    }

    [Fact]
    public void BracketRun_AFailedRun_ReportsTheReadingUnobserved()
    {
        BracketIncludeRun failedRun = new("IOException: denied", 0, 0, 0, 0);

        failedRun.Finding(BracketIncludeProbe.RelativeSpelling, BracketIncludeProbe.RelativeConsequence).ShouldBe(
            "An inspection given a file below a bracketed directory by a path relative to the solution failed "
            + "(IOException: denied), so how jb inspectcode reads \"[\" in an include pattern went unobserved.");
    }

    [Fact]
    public void BracketRun_NothingInTheControlFile_ReportsTheReadingUnobserved()
    {
        BracketIncludeRun uncontrolled = new(null, 2, 0, 0, 0);

        uncontrolled.Finding(BracketIncludeProbe.RelativeSpelling, BracketIncludeProbe.RelativeConsequence).ShouldBe(
            "An inspection given a file below a bracketed directory by a path relative to the solution reported "
            + "nothing in the control file named beside it, so how jb inspectcode reads \"[\" in an include pattern went "
            + "unobserved.");
    }

    [Fact]
    public void BracketRun_IssuesInFilesNoEntryNames_ReportsTheReadingUnobserved()
    {
        BracketIncludeRun unnarrowed = new(null, 2, 0, 3, 1);

        unnarrowed.Finding(BracketIncludeProbe.RelativeSpelling, BracketIncludeProbe.RelativeConsequence).ShouldBe(
            "An inspection given a file below a bracketed directory by a path relative to the solution reported "
            + "1 issue(s) in files no entry names, so how jb inspectcode reads \"[\" in an include pattern went unobserved.");
    }

    [Fact]
    public void BracketRun_OnlyTheBracketedFileByARelativePath_ReportsTheWildcardRuleItBearsOn()
    {
        BracketIncludeRun literal = new(null, 2, 0, 3, 0);

        literal.Finding(BracketIncludeProbe.RelativeSpelling, BracketIncludeProbe.RelativeConsequence).ShouldBe(
            "An inspection given a file below a bracketed directory by a path relative to the solution reported "
            + "the file in the directory of that name and nothing in the one a character class matches: jb "
            + "inspectcode reads \"[\" in such a pattern literally. FilePathList.IsWildcard counts such an entry as a "
            + "wildcard for both subcommands, so it is not checked for existence and a cleanup does not hash it. How "
            + "jb cleanupcode reads the pattern was not observed, so this run does not show that the rule can go.");
    }

    [Fact]
    public void BracketRun_OnlyTheBracketedFileByItsWholePath_ReportsTheFilterDeclineItBearsOn()
    {
        BracketIncludeRun literalWholePath = new(null, 2, 0, 3, 0);

        literalWholePath.Finding(BracketIncludeProbe.WholePathSpelling, BracketIncludeProbe.WholePathConsequence).ShouldBe(
            "An inspection given a file below a bracketed directory by its whole path through a solution filter "
            + "reported the file in the directory of that name and nothing in the one a character class matches: "
            + "jb inspectcode reads \"[\" in such a pattern literally. CleanupFilter writes no filter for a "
            + "solution whose directory has \"[\" in its path, because a cleanup through one would send such a "
            + "pattern. Neither how jb cleanupcode reads the pattern nor a bracket in the path of the solution's "
            + "own directory was observed, so this run does not show that the rule can go.");
    }

    [Fact]
    public void BracketRun_NeitherFile_ReportsThatTheEntryReachesNoFile()
    {
        BracketIncludeRun unmatched = new(null, 0, 0, 3, 0);

        unmatched.Finding(BracketIncludeProbe.RelativeSpelling, BracketIncludeProbe.RelativeConsequence).ShouldBe(
            "An inspection given a file below a bracketed directory by a path relative to the solution reported "
            + "neither the file in the directory of that name nor the one a character class matches, so such an "
            + "entry reaches no file in an inspection.");
    }

    [Fact]
    public void BracketProbe_OneRunWithAFinding_ReportsItUnderThatRunsSpellingAndConsequence()
    {
        BracketIncludeProbe mixed = new(new BracketBaseline(null, 2, 2, 2, 2), new BracketIncludeRun(null, 2, 0, 3, 0), new BracketIncludeRun(null, 0, 2, 3, 0));

        mixed.Findings().ShouldBe(
        [
            "An inspection given a file below a bracketed directory by a path relative to the solution reported "
            + "the file in the directory of that name and nothing in the one a character class matches: jb "
            + "inspectcode reads \"[\" in such a pattern literally. FilePathList.IsWildcard counts such an entry as a "
            + "wildcard for both subcommands, so it is not checked for existence and a cleanup does not hash it. How "
            + "jb cleanupcode reads the pattern was not observed, so this run does not show that the rule can go."
        ]);
    }

    [Fact]
    public void BracketProbe_BothRunsWithFindings_ReportsTheRelativeRunFirst()
    {
        BracketIncludeProbe twice = new(new BracketBaseline(null, 2, 2, 2, 2), new BracketIncludeRun(null, 2, 0, 3, 0), new BracketIncludeRun(null, 2, 0, 3, 0));

        twice.Findings().ShouldBe(
        [
            "An inspection given a file below a bracketed directory by a path relative to the solution reported "
            + "the file in the directory of that name and nothing in the one a character class matches: jb "
            + "inspectcode reads \"[\" in such a pattern literally. FilePathList.IsWildcard counts such an entry as a "
            + "wildcard for both subcommands, so it is not checked for existence and a cleanup does not hash it. How "
            + "jb cleanupcode reads the pattern was not observed, so this run does not show that the rule can go.",
            "An inspection given a file below a bracketed directory by its whole path through a solution filter "
            + "reported the file in the directory of that name and nothing in the one a character class matches: "
            + "jb inspectcode reads \"[\" in such a pattern literally. CleanupFilter writes no filter for a "
            + "solution whose directory has \"[\" in its path, because a cleanup through one would send such a "
            + "pattern. Neither how jb cleanupcode reads the pattern nor a bracket in the path of the solution's "
            + "own directory was observed, so this run does not show that the rule can go."
        ]);
    }

    [Fact]
    public void BracketProbe_AFileTheWholeSolutionRunDidNotReport_ReportsOnlyThatNothingWasObserved()
    {
        BracketIncludeProbe unanalysed = new(new BracketBaseline(null, 2, 0, 2, 2), new BracketIncludeRun(null, 2, 0, 3, 0), new BracketIncludeRun(null, 2, 0, 3, 0));

        unanalysed.Findings().ShouldBe(
        [
            "An inspection of the whole bracket-probe solution reported 2 / 0 / 2 / 2 issue(s) in the files "
            + "below Bracket[1], Bracket1, Control and Unrelated, where each has to draw one, so how jb "
            + "inspectcode reads \"[\" in an include pattern went unobserved."
        ]);
    }

    [Fact]
    public void BracketProbe_AWholeSolutionRunThatFailed_ReportsOnlyThatNothingWasObserved()
    {
        BracketIncludeRun notRun = new("the inspection of the whole solution failed first", 0, 0, 0, 0);
        BracketIncludeProbe unbuilt = new(new BracketBaseline("IOException: denied", 0, 0, 0, 0), notRun, notRun);

        unbuilt.Findings().ShouldBe(
        [
            "An inspection of the whole bracket-probe solution failed (IOException: denied), so how jb "
            + "inspectcode reads \"[\" in an include pattern went unobserved."
        ]);
    }

    [Theory]
    [InlineData(null, 2, 2, 2, 2, true)]
    [InlineData(null, 0, 2, 2, 2, false)]
    [InlineData(null, 2, 0, 2, 2, false)]
    [InlineData(null, 2, 2, 0, 2, false)]
    [InlineData(null, 2, 2, 2, 0, false)]
    [InlineData("IOException: denied", 2, 2, 2, 2, false)]
    public void BracketBaseline_Analysed_NeedsAnIssueInEachOfTheBaitFiles(
        string? failure, int literal, int characterClass, int control, int unrelated, bool analysed)
    {
        BracketBaseline baseline = new(failure, literal, characterClass, control, unrelated);

        baseline.Analysed.ShouldBe(analysed);
    }

    [Theory]
    [InlineData(null, 2, 3, 4, 5, "2 / 3 / 4 / 5")]
    [InlineData("IOException: denied", 0, 0, 0, 0, "failed: IOException: denied")]
    public void BracketBaseline_Signature_IsTheRowTheReportPrints(
        string? failure, int literal, int characterClass, int control, int unrelated, string signature)
    {
        BracketBaseline baseline = new(failure, literal, characterClass, control, unrelated);

        baseline.Signature.ShouldBe(signature);
    }

    [Theory]
    [InlineData(null, 2, 0, 3, 0, "Literal: 2 / 0 / 3 / 0")]
    [InlineData("IOException: denied", 0, 0, 0, 0, "failed: IOException: denied")]
    public void BracketRun_Signature_IsTheRowTheReportPrints(
        string? failure, int literal, int characterClass, int control, int other, string signature)
    {
        BracketIncludeRun run = new(failure, literal, characterClass, control, other);

        run.Signature.ShouldBe(signature);
    }

    [Fact]
    public async Task BracketBait_AMatchByFileNameAlone_IsReadAsNotNarrowed()
    {
        // What a jb that ignores the directories of a pattern reports: every planted file, since all share one name.
        using FakeEnvironment environment = new();
        string solutionDirectory = environment.CreateTempDirectory();
        await BracketBait.PlantAsync(solutionDirectory, TestContext.Current.CancellationToken);
        InspectIssue[] issues = Directory
            .EnumerateFiles(solutionDirectory, BracketBait.FileName, SearchOption.AllDirectories)
            .Select(IssueIn)
            .ToArray();

        BracketIncludeRun byFileName = BracketIncludeRun.From(issues);

        byFileName.Reading.ShouldBe(BracketReading.NotNarrowed);
        BracketBaseline planted = BracketBaseline.From(issues);
        planted.Signature.ShouldBe("1 / 1 / 1 / 1");
    }

    [Fact]
    public void BracketBait_AFinishedRun_IsCountedByTheDirectoryOfEachBaitFile()
    {
        // A count of its own for each directory, so that no two can be taken for each other.
        InspectIssue[] issues =
        [
            .. Enumerable.Repeat(IssueIn(Path.Combine("Bracket[1]", "Bait.cs")), 2),
            .. Enumerable.Repeat(IssueIn(Path.Combine("Bracket1", "Bait.cs")), 1),
            .. Enumerable.Repeat(IssueIn(Path.Combine("Control", "Bait.cs")), 3),
            .. Enumerable.Repeat(IssueIn(Path.Combine("Unrelated", "Bait.cs")), 4),
            IssueIn(Path.Combine("Control", "Sample.cs"))
        ];

        BracketBaseline whole = BracketBaseline.From(issues);
        BracketIncludeRun scoped = BracketIncludeRun.From(issues);

        whole.ShouldBe(new BracketBaseline(null, 2, 1, 3, 4));
        scoped.ShouldBe(new BracketIncludeRun(null, 2, 1, 3, 5));
    }

    [Fact]
    public async Task BracketProbe_ABaselineThatThrows_MakesNeitherScopedInspection()
    {
        List<string> made = [];

        BracketIncludeProbe stopped = await BracketIncludeProbe.ObserveAsync<string>(
            () => throw new IOException("denied"),
            _ => Scoped(made, "relative", "Bracket[1]"),
            _ => Scoped(made, "whole path", "Bracket[1]"));

        made.ShouldBeEmpty();
        BracketIncludeRun notRun = new("the inspection of the whole solution failed first", 0, 0, 0, 0);
        stopped.ShouldBe(new BracketIncludeProbe(new BracketBaseline("IOException: denied", 0, 0, 0, 0), notRun, notRun));
    }

    [Fact]
    public async Task BracketProbe_ABaselineThatRan_MakesBothScopedInspectionsOfItsSolutionInOrder()
    {
        List<string> made = [];

        BracketIncludeProbe complete = await BracketIncludeProbe.ObserveAsync(
            () => WholeSolution("App"),
            solution => Scoped(made, $"relative, {solution}", "Bracket[1]"),
            solution => Scoped(made, $"whole path, {solution}", "Bracket1"));

        made.ShouldBe(["relative, App", "whole path, App"]);
        BracketIncludeRun literal = new(null, 1, 0, 0, 0);
        BracketIncludeRun characterClass = new(null, 0, 1, 0, 0);
        complete.ShouldBe(new BracketIncludeProbe(new BracketBaseline(null, 0, 0, 1, 0), literal, characterClass));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BracketProbe_AScopedInspectionThatThrows_IsRecordedAsFailedBesideTheOther(bool relativeThrows)
    {
        Task<IReadOnlyList<InspectIssue>> Inspect(bool throws)
        {
            return throws ? throw new IOException("denied") : Scoped([], "", "Bracket[1]");
        }

        BracketIncludeProbe halfRead = await BracketIncludeProbe.ObserveAsync(
            () => WholeSolution("App"), _ => Inspect(relativeThrows), _ => Inspect(!relativeThrows));

        BracketIncludeRun failed = new("IOException: denied", 0, 0, 0, 0);
        BracketIncludeRun read = new(null, 1, 0, 0, 0);
        (BracketIncludeRun, BracketIncludeRun) scoped = (halfRead.Relative, halfRead.WholePath);
        scoped.ShouldBe(relativeThrows ? (failed, read) : (read, failed));
    }

    /// <summary>Returns a whole-solution report of <paramref name="solution" /> with one issue, in the control file.</summary>
    private static Task<(string Solution, IReadOnlyList<InspectIssue> Issues)> WholeSolution(string solution)
    {
        return Task.FromResult<(string, IReadOnlyList<InspectIssue>)>((solution, [IssueIn(Path.Combine("Control", "Bait.cs"))]));
    }

    /// <summary>
    ///     Adds <paramref name="name" /> to <paramref name="made" />, and returns a report with one issue, in the bait
    ///     file below <paramref name="directory" />.
    /// </summary>
    private static Task<IReadOnlyList<InspectIssue>> Scoped(List<string> made, string name, string directory)
    {
        made.Add(name);

        return Task.FromResult<IReadOnlyList<InspectIssue>>([IssueIn(Path.Combine(directory, "Bait.cs"))]);
    }

    private static InspectIssue IssueIn(string file)
    {
        return new InspectIssue(file, 1, null, "WARNING", "UnusedMember.Local", "Never used");
    }
}