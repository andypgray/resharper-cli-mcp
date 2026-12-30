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
///     Pins <see cref="CleanupService" /> through its structured <see cref="CleanupOutcome" />, over real files
///     planted in a temp directory. The fake <see cref="IProcessRunner" /> never touches files, so a test that
///     needs a <c>Changed</c> (or a deleted-file <c>StatusUnknown</c>) drives the mutation from a
///     side-effecting jb stub.
/// </summary>
public sealed class CleanupServiceTests : IDisposable
{
    private readonly ResolvedConfig _config;
    private readonly FakeEnvironment _environment = new();
    private readonly CleanupFilter _filter;
    private readonly IProcessRunner _processRunner = Substitute.For<IProcessRunner>();
    private readonly CleanupService _service;
    private readonly string _solutionDirectory;

    public CleanupServiceTests()
    {
        _solutionDirectory = _environment.CurrentDirectory;
        string solutionPath = _environment.PlantSolution("App.sln");

        // The cache home is a real directory: JbRunLock creates it and takes its lock file there, so a
        // literal like "/cache" would leave a stray folder at the drive root.
        _config = Configs.Bare(solutionPath, _environment.CreateTempDirectory());
        _filter = JbRunners.Filter(_environment.CreateTempDirectory());
        _service = new CleanupService(JbRunners.Create(_processRunner), _filter, NullLogger<CleanupService>.Instance);
    }

    public static bool OnWindows => OperatingSystem.IsWindows();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Fact]
    public async Task RunAsync_FileRewritten_ClassifiesChanged()
    {
        string path = SolutionFiles.Plant(_solutionDirectory, "src/A.cs", "original");
        StubJbRunning(() => File.WriteAllText(path, "cleaned up"));

        CleanupOutcome outcome = await _service.RunAsync(_config, ["src/A.cs"], CleanupService.DefaultProfile, Ct);

        outcome.Profile.ShouldBe(CleanupService.DefaultProfile);
        CleanupEntry entry = outcome.Entries.ShouldHaveSingleItem();
        entry.Display.ShouldBe("src/A.cs");
        entry.Status.ShouldBe(CleanupFileStatus.Changed);
    }

    [Fact]
    public async Task RunAsync_RewrittenWithIdenticalBytes_ClassifiesUnchanged()
    {
        // jb re-writes the file with byte-identical content (a new mtime, same bytes). Content
        // hashing must call this Unchanged; a (length, mtime) heuristic would wrongly report Changed.
        string path = SolutionFiles.Plant(_solutionDirectory, "src/A.cs", "same bytes");
        StubJbRunning(() =>
        {
            DateTime planted = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, "same bytes");
            File.SetLastWriteTimeUtc(path, planted + TimeSpan.FromMinutes(1));
        });

        CleanupOutcome outcome = await _service.RunAsync(_config, ["src/A.cs"], CleanupService.DefaultProfile, Ct);

        outcome.Entries.ShouldHaveSingleItem().Status.ShouldBe(CleanupFileStatus.Unchanged);
    }

    [Fact]
    public async Task RunAsync_AfterReadFails_ClassifiesStatusUnknownWithoutThrowing()
    {
        // jb deletes the file (exit 0), so the after-hash read fails. The run already succeeded, so
        // the outcome must classify it StatusUnknown rather than letting the hash failure throw.
        string path = SolutionFiles.Plant(_solutionDirectory, "src/A.cs", "content");
        StubJbRunning(() => File.Delete(path));

        CleanupOutcome outcome = await _service.RunAsync(_config, ["src/A.cs"], CleanupService.DefaultProfile, Ct);

        outcome.Entries.ShouldHaveSingleItem().Status.ShouldBe(CleanupFileStatus.StatusUnknown);
    }

    [Fact]
    public async Task RunAsync_MixedConcreteAndWildcard_ClassifiesEachInOrder()
    {
        string path = SolutionFiles.Plant(_solutionDirectory, "src/A.cs", "before");
        StubJbRunning(() => File.WriteAllText(path, "after"));

        CleanupOutcome outcome = await _service.RunAsync(
            _config, ["src/A.cs", "src/**/*.cs"], CleanupService.DefaultProfile, Ct);

        // Request order preserved; the wildcard is Pattern (outside the hashed count).
        outcome.Entries.ShouldBe([new CleanupEntry("src/A.cs", CleanupFileStatus.Changed), new CleanupEntry("src/**/*.cs", CleanupFileStatus.Pattern)]);
    }

    [Fact]
    public async Task RunAsync_WildcardEntry_SkipsValidationAndClassifiesPattern()
    {
        // A wildcard is handed to jb unvalidated even though nothing matches it on disk.
        StubExit(0);

        CleanupOutcome outcome = await _service.RunAsync(_config, ["src/**/*.cs"], CleanupService.DefaultProfile, Ct);

        outcome.Entries.ShouldHaveSingleItem().Status.ShouldBe(CleanupFileStatus.Pattern);
        await _processRunner.Received(1).AnyRunOf("jb");
    }

    [Fact]
    public async Task RunAsync_AbsoluteExistingPathUntouched_ClassifiesUnchanged()
    {
        string absolute = SolutionFiles.Plant(_solutionDirectory, "src/Real.cs", "x");
        StubExit(0);

        CleanupOutcome outcome = await _service.RunAsync(_config, [absolute], CleanupService.DefaultProfile, Ct);

        CleanupEntry entry = outcome.Entries.ShouldHaveSingleItem();
        entry.Display.ShouldBe(absolute);
        entry.Status.ShouldBe(CleanupFileStatus.Unchanged);
    }

    [Fact]
    public async Task RunAsync_AbsolutePath_ReachesJbAsARelativeIncludePattern()
    {
        // Through the service that builds the argument. jb matches --include against the solution model,
        // where an absolute path on the solution's own volume can never hit.
        string absolute = SolutionFiles.Plant(_solutionDirectory, "src/A.cs", "x");
        List<string>? arguments = null;
        _processRunner
            .AnyRunOf("jb")
            .Returns(call =>
            {
                arguments = [.. call.Arguments()];
                return JbStubs.Success;
            });

        await _service.RunAsync(_config, [absolute], CleanupService.DefaultProfile, Ct);

        arguments.ShouldNotBeNull();
        arguments.ShouldContain("--include=src/A.cs");
    }

    [Fact]
    public async Task RunAsync_FileInASolutionAFilterNarrows_SendsJbTheFilterAndAnAnchoredPattern()
    {
        string root = _environment.CreateTempDirectory();
        ResolvedConfig config = Configs.Bare(SolutionFiles.PlantThreeProjects(root), _environment.CreateTempDirectory());
        string filterPath = _filter.PathFor(config.SolutionPath, config.CacheHome);
        List<string>? arguments = null;
        _processRunner
            .AnyRunOf("jb")
            .Returns(call =>
            {
                arguments = [.. call.Arguments()];
                return JbStubs.Success;
            });

        await _service.RunAsync(config, ["A/Foo.cs"], CleanupService.DefaultProfile, Ct);

        // The filter in place of the solution and written to disk, and the file reached by the spelling
        // jb matches through a filter in another directory.
        arguments.ShouldNotBeNull();
        arguments[1].ShouldBe(filterPath);
        arguments.ShouldContain($"--include={FilePathList.ToFilterIncludePattern("A/Foo.cs", root)}");
        File.Exists(filterPath).ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_AbsoluteEntryWhoseBracketAParentSegmentLeaves_IsHashedAndSentThroughTheFilterWithoutTheBracket()
    {
        (string root, ResolvedConfig config) = PlantThreeProjects(false);
        string entry = root + "/x[1]/../A/Foo.cs";
        string filterPath = _filter.PathFor(config.SolutionPath, config.CacheHome);
        List<string> arguments = [];
        _processRunner
            .AnyRunOf("jb")
            .Returns(call =>
            {
                arguments.AddRange(call.Arguments());
                return JbStubs.Success;
            });

        CleanupOutcome outcome = await _service.RunAsync(config, [entry], CleanupService.DefaultProfile, Ct);

        outcome.ShouldSatisfyAllConditions(
            result => result.Entries.ShouldBe([new CleanupEntry(entry, CleanupFileStatus.Unchanged)]),
            _ => arguments.ShouldContain(filterPath),
            _ => arguments.ShouldContain($"--include={FilePathList.ToFilterIncludePattern("A/Foo.cs", root)}"));
    }

    [Fact]
    public async Task RunAsync_FileInASolutionBelowADirectoryWithABracketInItsName_SendsJbTheSolutionAndARelativePattern()
    {
        // Through the server's filter the file would be spelt by its whole path, bracket included.
        (_, ResolvedConfig config) = PlantThreeProjects(false, "repo[1]");
        List<string>? arguments = null;
        _processRunner
            .AnyRunOf("jb")
            .Returns(call =>
            {
                arguments = [.. call.Arguments()];
                return JbStubs.Success;
            });

        await _service.RunAsync(config, ["A/Foo.cs"], CleanupService.DefaultProfile, Ct);

        arguments.ShouldNotBeNull().ShouldSatisfyAllConditions(
            sent => sent[1].ShouldBe(config.SolutionPath),
            sent => sent.ShouldContain("--include=A/Foo.cs"));
    }

    [Fact]
    public async Task RunAsync_FileOutsideACallersFilter_RefusesNamingTheFileAndTheSolutionBeforeJbRuns()
    {
        (string root, ResolvedConfig solutionConfig) = PlantThreeProjects(false);
        string filterDirectory = _environment.CreateTempDirectory();
        string filter = SolutionFiles.PlantFilter(filterDirectory, solutionConfig.SolutionPath);
        ResolvedConfig config = solutionConfig with { SolutionFilterPath = filter };
        string outside = Path.Combine(root, "A", "Foo.cs");
        byte[] before = await File.ReadAllBytesAsync(outside, Ct);
        SolutionFiles.Plant(filterDirectory, "Inside.cs");
        StubJbRunning(() => File.WriteAllText(outside, "cleaned"));

        var exception = await Should.ThrowAsync<UserErrorException>(() => _service.RunAsync(
            config, [outside, "Inside.cs"], CleanupService.DefaultProfile, Ct));

        exception.Message.ShouldBe(
            $"resharper_cleanup cannot name the following files to jb exactly through the solution filter \"{filter}\", "
            + "because, as they are spelt, they are outside its directory:\n"
            + $"  - {outside}\n"
            + $"Pass the solution \"{config.SolutionPath}\" as solutionPath instead, or use a filter stored at or above the files.");
        await _processRunner.DidNotReceive().AnyRun();
        (await File.ReadAllBytesAsync(outside, Ct)).ShouldBe(before);
    }

    [Theory]
    [InlineData("A/Foo.cs")]
    // Out of the filter's directory and back, which jb matches only as the path below it.
    [InlineData("A/../../{0}/A/Foo.cs")]
    public async Task RunAsync_FileBelowACallersFilter_SendsJbTheFilterAndARelativePattern(string entry)
    {
        (string root, ResolvedConfig solutionConfig) = PlantThreeProjects(false);
        string filter = SolutionFiles.PlantFilter(root, solutionConfig.SolutionPath);
        ResolvedConfig config = solutionConfig with { SolutionFilterPath = filter };
        List<string>? arguments = null;
        _processRunner
            .AnyRunOf("jb")
            .Returns(call =>
            {
                arguments = [.. call.Arguments()];
                return JbStubs.Success;
            });

        string file = string.Format(entry, Path.GetFileName(root));
        await _service.RunAsync(config, [file], CleanupService.DefaultProfile, Ct);

        arguments.ShouldNotBeNull();
        arguments[1].ShouldBe(filter);
        arguments.ShouldContain("--include=A/Foo.cs");
    }

    [Fact]
    public async Task RunAsync_WildcardOutsideACallersFilter_IsRefusedToo()
    {
        // The missing-file check skips a wildcard, so the refusal cannot depend on it.
        (string root, ResolvedConfig solutionConfig) = PlantThreeProjects(false);
        string filter = SolutionFiles.PlantFilter(Path.Combine(root, "filters"), solutionConfig.SolutionPath);
        ResolvedConfig config = solutionConfig with { SolutionFilterPath = filter };
        StubExit(0);

        var exception = await Should.ThrowAsync<UserErrorException>(() => _service.RunAsync(
            config, ["../**/*.cs"], CleanupService.DefaultProfile, Ct));

        exception.Message.ShouldBe(
            $"resharper_cleanup cannot name the following files to jb exactly through the solution filter \"{filter}\", "
            + "because, as they are spelt, they are outside its directory:\n"
            + "  - ../**/*.cs\n"
            + $"Pass the solution \"{config.SolutionPath}\" as solutionPath instead, or use a filter stored at or above the files.");
        await _processRunner.DidNotReceive().AnyRun();
    }

    [Theory]
    // Resolved, the pattern is **/*.cs, which matches every loaded file.
    [InlineData("../filters/Missing*/../**/*.cs", "it has a \"..\" after a wildcard")]
    // One file on disk, which jb would read as the two patterns A.cs and Missing.cs.
    [InlineData("../filters/A.cs;Missing.cs", "jb reads \";\" as the separator between patterns")]
    [InlineData("A.cs;Missing.cs", "jb reads \";\" as the separator between patterns")]
    public async Task RunAsync_EntryACallersFilterCannotCarryExactly_IsRefusedBeforeJbRuns(string entry, string reason)
    {
        (string root, ResolvedConfig solutionConfig) = PlantThreeProjects(false);
        string filter = SolutionFiles.PlantFilter(Path.Combine(root, "filters"), solutionConfig.SolutionPath);
        ResolvedConfig config = solutionConfig with { SolutionFilterPath = filter };
        SolutionFiles.Plant(root, "filters/A.cs");
        SolutionFiles.Plant(root, "filters/A.cs;Missing.cs");
        StubExit(0);

        var exception = await Should.ThrowAsync<UserErrorException>(() => _service.RunAsync(
            config, ["A.cs", entry], CleanupService.DefaultProfile, Ct));

        exception.Message.ShouldBe(
            $"The following files entries cannot be passed to jb exactly through the solution filter \"{filter}\":\n"
            + $"  - {entry} ({reason})\n"
            + "jb could match files they do not name, so nothing was inspected or cleaned up. Rewrite those entries or leave them out.");
        await _processRunner.DidNotReceive().AnyRun();
    }

    [Fact(Skip = "Only Windows has drive-relative paths.", SkipUnless = nameof(OnWindows))]
    public async Task RunAsync_DriveRelativeEntryWithAParentSegmentAfterAWildcard_IsRefusedBeforeJbRuns()
    {
        // Elsewhere the same text is an absolute path outside the filter's directory, which is refused as that.
        (string root, ResolvedConfig solutionConfig) = PlantThreeProjects(false);
        string filter = SolutionFiles.PlantFilter(Path.Combine(root, "filters"), solutionConfig.SolutionPath);
        ResolvedConfig config = solutionConfig with { SolutionFilterPath = filter };
        StubExit(0);

        var exception = await Should.ThrowAsync<UserErrorException>(() => _service.RunAsync(
            config, ["/src/*/../A.cs"], CleanupService.DefaultProfile, Ct));

        exception.Message.ShouldContain("  - /src/*/../A.cs (it has a \"..\" after a wildcard)\n");
        await _processRunner.DidNotReceive().AnyRun();
    }

    [Fact(Skip = "Windows reads a backslash as a separator, so no file name holds one.", SkipWhen = nameof(OnWindows))]
    public async Task RunAsync_FileNameHoldingABackslashThroughACallersFilter_IsRefusedBeforeJbRuns()
    {
        (string root, ResolvedConfig solutionConfig) = PlantThreeProjects(false);
        string filter = SolutionFiles.PlantFilter(Path.Combine(root, "filters"), solutionConfig.SolutionPath);
        ResolvedConfig config = solutionConfig with { SolutionFilterPath = filter };
        SolutionFiles.Plant(root, "filters/src/A.cs");
        SolutionFiles.Plant(root, @"filters/src\A.cs");
        StubExit(0);

        var exception = await Should.ThrowAsync<UserErrorException>(() => _service.RunAsync(
            config, [@"../filters/src\A.cs"], CleanupService.DefaultProfile, Ct));

        exception.Message.ShouldContain(@"  - ../filters/src\A.cs (");
        await _processRunner.DidNotReceive().AnyRun();
    }

    [Fact]
    public async Task RunAsync_JbMatchedNothingThroughAFilter_ListsThePatternsItWasActuallyGiven()
    {
        string root = _environment.CreateTempDirectory();
        ResolvedConfig config = Configs.Bare(SolutionFiles.PlantThreeProjects(root), _environment.CreateTempDirectory());
        StubExit(3);

        var exception = await Should.ThrowAsync<UserErrorException>(() => _service.RunAsync(config, ["A/Foo.cs"], CleanupService.DefaultProfile, Ct));

        exception.Message.ShouldContain($"The 1 --include pattern(s) it was given:\n  - {FilePathList.ToFilterIncludePattern("A/Foo.cs", root)}");
    }

    [Fact]
    public async Task RunAsync_NonZeroExit_ThrowsUserErrorSurfacingStderr()
    {
        // A non-zero exit throws before any classification.
        SolutionFiles.Plant(_solutionDirectory, "A.cs", "x");
        _processRunner
            .AnyRunOf("jb")
            .Returns(new ProcessResult(1, string.Empty, "Unknown profile 'No Such Profile'"));

        var exception = await Should.ThrowAsync<UserErrorException>(() => _service.RunAsync(_config, ["A.cs"], "No Such Profile", Ct));

        exception.Message.ShouldContain("Unknown profile 'No Such Profile'");
    }

    [Fact]
    public async Task RunAsync_JbMatchedNothing_SaysTheWholePassFailedAndNamesThePatterns()
    {
        // jb's own signal for this reads as a success to an agent that has just made a batch of
        // edits: "No items were found to cleanup" is the whole of the stderr, which is enough to have the pass
        // skipped. The framing is cleanup's to give, since only cleanup knows N files were named.
        SolutionFiles.Plant(_solutionDirectory, "src/A.cs", "x");
        SolutionFiles.Plant(_solutionDirectory, "src/B.cs", "x");
        _processRunner
            .AnyRunOf("jb")
            .Returns(new ProcessResult(3, string.Empty, "No items were found to cleanup"));

        var exception = await Should.ThrowAsync<UserErrorException>(() => _service.RunAsync(_config, ["src/A.cs", "src/B.cs"], CleanupService.DefaultProfile, Ct));

        // The contradiction is stated outright, the patterns jb was given are listed, and the one
        // remaining cause of a matched-nothing run is named.
        exception.Message.ShouldStartWith("jb cleanupcode exited with code 3. No file was cleaned up");
        exception.Message.ShouldContain("not as \"nothing needed changing\"");
        exception.Message.ShouldContain("jb reported: No items were found to cleanup");
        exception.Message.ShouldContain("The 2 --include pattern(s) it was given:");
        exception.Message.ShouldContain("  - src/A.cs");
        exception.Message.ShouldContain("  - src/B.cs");
        exception.Message.ShouldContain("on disk but in no project matches nothing");
    }

    [Fact]
    public async Task RunAsync_AbsolutePathAndJbMatchedNothing_ListsTheTranslatedPattern()
    {
        // The report echoes the caller's own spelling, so the failure message is the one place the
        // translated form is visible. That is what makes "these are the patterns jb was given" true.
        string absolute = SolutionFiles.Plant(_solutionDirectory, "src/A.cs", "x");
        _processRunner
            .AnyRunOf("jb")
            .Returns(new ProcessResult(3, string.Empty, "No items were found to cleanup"));

        var exception = await Should.ThrowAsync<UserErrorException>(() => _service.RunAsync(_config, [absolute], CleanupService.DefaultProfile, Ct));

        exception.Message.ShouldContain("The 1 --include pattern(s) it was given:\n  - src/A.cs");
        exception.Message.ShouldNotContain(absolute);
    }

    [Fact]
    public async Task RunAsync_NonZeroExitWithNoStandardError_OmitsTheQuotedLineRatherThanLeavingItEmpty()
    {
        // jb does not always say why. A bare "jb reported:" with nothing after it reads as output
        // that went missing, so the line is only there when there is something to quote.
        SolutionFiles.Plant(_solutionDirectory, "src/A.cs", "x");
        StubExit(9);

        var exception = await Should.ThrowAsync<UserErrorException>(() => _service.RunAsync(_config, ["src/A.cs"], CleanupService.DefaultProfile, Ct));

        exception.Message.ShouldNotContain("jb reported:");
        exception.Message.ShouldContain("The 1 --include pattern(s) it was given:\n  - src/A.cs");
    }

    [Fact]
    public async Task RunAsync_RunHitTheCap_IsNotReframedAsAFailedPass()
    {
        // The discriminator the typed exception exists for. A cleanup killed at the cap may already
        // have rewritten files, so it must not be told nothing was cleaned up, and the runner's message names
        // the variable that moves the cap.
        SolutionFiles.Plant(_solutionDirectory, "src/A.cs", "x");
        _processRunner
            .AnyRunOf("jb")
            .ThrowsAsync(new ProcessTimeoutException("'jb' timed out."));

        var exception = await Should.ThrowAsync<UserErrorException>(() => _service.RunAsync(_config, ["src/A.cs"], CleanupService.DefaultProfile, Ct));

        exception.Message.ShouldStartWith("jb cleanupcode timed out after");
        exception.Message.ShouldNotContain("No file was cleaned up");
    }

    [Fact]
    public async Task RunAsync_ColdCleanupOfAWildcardHitsTheCap_SaysWhatNamingTheFilesCanLoad()
    {
        (_, ResolvedConfig config) = PlantThreeProjects(false);
        _processRunner
            .AnyRunOf("jb")
            .ThrowsAsync(new ProcessTimeoutException("'jb' timed out."));

        var exception = await Should.ThrowAsync<UserErrorException>(() => _service.RunAsync(config, ["src/**/*.cs"], CleanupService.DefaultProfile, Ct));

        exception.Message.ShouldContain(
            "This cleanup loaded the whole solution because \"src/**/*.cs\" is a wildcard, which only jb can expand. "
            + "A call that names its files can load only their projects and the projects those reference. ");
    }

    [Fact]
    public async Task RunAsync_ColdCleanupThroughTheCallersSolutionFilterHitsTheCap_SaysTheFilterSetWhatItLoaded()
    {
        (string root, ResolvedConfig solutionConfig) = PlantThreeProjects(true);
        string filter = SolutionFiles.Plant(root, "Only.slnf", """{"solution":{"path":"App.slnx","projects":["A/A.csproj"]}}""");
        ResolvedConfig config = solutionConfig with { SolutionFilterPath = filter };
        _processRunner
            .AnyRunOf("jb")
            .ThrowsAsync(new ProcessTimeoutException("'jb' timed out."));

        var exception = await Should.ThrowAsync<UserErrorException>(() => _service.RunAsync(config, ["A/Foo.cs"], CleanupService.DefaultProfile, Ct));

        exception.Message.ShouldContain(
            "A run that long is almost always a cold ReSharper cache. This cleanup ran against a solution filter and "
            + "loaded every project it selects, so scoping the next call with `files` will not help. The cache keeps "
            + "most of what this run built");
        exception.Message.ShouldNotContain("whole solution");
    }

    [Fact]
    public async Task RunAsync_MissingPlainFile_ThrowsNamingItAndDoesNotInvokeJb()
    {
        // No file planted, so the concrete path does not exist; validation runs before hashing.

        var exception = await Should.ThrowAsync<UserErrorException>(() => _service.RunAsync(_config, ["src/Missing.cs"], CleanupService.DefaultProfile, Ct));

        exception.Message.ShouldContain("src/Missing.cs");
        await _processRunner.DidNotReceive().AnyRun();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task RunAsync_NoProfileAndAnUnreadableSettingsFile_RefusesNamingTheFileTheReasonAndBothWaysOn(string? profile)
    {
        // A blank profile reads as none passed, so it is refused as an omitted one is.
        SolutionFiles.Plant(_solutionDirectory, "src/A.cs");
        SettingsReadFailure failure = new(
            "C:/repo/App.sln.DotSettings", "An XML comment cannot contain '--'. Line 12, position 40.");
        ResolvedConfig config = _config with { CleanupProfileFailure = failure };

        var exception = await Should.ThrowAsync<UserErrorException>(() => _service.RunAsync(config, ["src/A.cs"], profile, Ct));

        exception.Message.ShouldBe(
            "Could not read the ReSharper settings file \"C:/repo/App.sln.DotSettings\" "
            + "(An XML comment cannot contain '--'. Line 12, position 40.), so the cleanup profile it may declare "
            + "is unknown. No file was cleaned up. Repair the file, or pass the profile argument to name the "
            + "profile to run.");
        await _processRunner.DidNotReceive().AnyRun();
    }

    [Fact]
    public async Task RunAsync_ReadFailureReasonSpanningLines_IsFlattenedOntoOne()
    {
        // The reason is an exception message, and an embedded newline would break the sentence it sits in.
        SolutionFiles.Plant(_solutionDirectory, "src/A.cs");
        SettingsReadFailure failure = new("C:/repo/App.sln.DotSettings", "Access denied.\r\nRetry as admin.");
        ResolvedConfig config = _config with { CleanupProfileFailure = failure };

        var exception = await Should.ThrowAsync<UserErrorException>(() => _service.RunAsync(config, ["src/A.cs"], null, Ct));

        exception.Message.ShouldContain("(Access denied. Retry as admin.)");
    }

    [Fact]
    public async Task RunAsync_RewroteAFileAnotherProjectLinks_CarriesItWithBothProjects()
    {
        (string root, ResolvedConfig config) = PlantThreeProjects(true);
        StubJbRunning(() => File.WriteAllText(Path.Combine(root, "A/Foo.cs"), "cleaned"));

        CleanupOutcome outcome = await _service.RunAsync(config, ["A/Foo.cs"], CleanupService.DefaultProfile, Ct);

        ShouldBeSharedOnly(outcome, "A/Foo.cs", CleanupFileStatus.Changed, ["A/A.csproj", "C/C.csproj <- ../A/Foo.cs"]);
        outcome.SharedCompile.NotChecked.ShouldBe(0);
        outcome.SharedCompile.SolutionBehindFilter.ShouldBeNull();
    }

    [Fact]
    public async Task RunAsync_LinkedFileLeftUnchanged_CarriesNothing()
    {
        (_, ResolvedConfig config) = PlantThreeProjects(true);
        StubExit(0);

        CleanupOutcome outcome = await _service.RunAsync(config, ["A/Foo.cs"], CleanupService.DefaultProfile, Ct);

        outcome.SharedCompile.Shared.ShouldBeEmpty();
        outcome.SharedCompile.NotChecked.ShouldBe(0);
    }

    [Fact]
    public async Task RunAsync_RewroteAFileOnlyItsProjectCompiles_CarriesNothing()
    {
        (string root, ResolvedConfig config) = PlantThreeProjects(false);
        StubJbRunning(() => File.WriteAllText(Path.Combine(root, "A/Foo.cs"), "cleaned"));

        CleanupOutcome outcome = await _service.RunAsync(config, ["A/Foo.cs"], CleanupService.DefaultProfile, Ct);

        outcome.SharedCompile.Shared.ShouldBeEmpty();
        outcome.SharedCompile.NotChecked.ShouldBe(0);
    }

    [Fact]
    public async Task RunAsync_FilterSwitchedOff_StillReadsTheRewrittenFile()
    {
        CleanupService service = new(
            JbRunners.Create(_processRunner),
            JbRunners.Filter(_environment.CreateTempDirectory(), false),
            NullLogger<CleanupService>.Instance);
        (string root, ResolvedConfig config) = PlantThreeProjects(true);
        StubJbRunning(() => File.WriteAllText(Path.Combine(root, "A/Foo.cs"), "cleaned"));

        CleanupOutcome outcome = await service.RunAsync(config, ["A/Foo.cs"], CleanupService.DefaultProfile, Ct);

        ShouldBeSharedOnly(outcome, "A/Foo.cs", CleanupFileStatus.Changed, ["A/A.csproj", "C/C.csproj <- ../A/Foo.cs"]);
    }

    [Theory]
    [InlineData("A/Counter.razor,A/Foo.cs,B/Baz.cs,A/*.cs")]
    [InlineData("A/Foo.cs,A/Counter.razor,B/Baz.cs,A/*.cs")]
    public async Task RunAsync_SeveralRewrittenEntries_ReadsEveryOneOfThem(string entries)
    {
        // The file that cannot be read comes first in one row and the shared one in the other.
        (string root, ResolvedConfig config) = PlantThreeProjects(true);
        SolutionFiles.Plant(root, "A/Counter.razor");
        SolutionFiles.Plant(root, "B/Baz.cs");
        StubJbRunning(() =>
        {
            foreach (string file in (string[])["A/Counter.razor", "A/Foo.cs", "B/Baz.cs"])
                File.WriteAllText(Path.Combine(root, file), "cleaned");
        });

        CleanupOutcome outcome = await _service.RunAsync(config, entries.Split(','), CleanupService.DefaultProfile, Ct);

        ShouldBeSharedOnly(outcome, "A/Foo.cs", CleanupFileStatus.Changed, ["A/A.csproj", "C/C.csproj <- ../A/Foo.cs"]);
        // Unchecked: the razor file and the wildcard.
        outcome.SharedCompile.NotChecked.ShouldBe(2);
    }

    [Theory]
    [InlineData("A/Foo.cs,A/Counter.razor,A/*.cs,A/Foo.cs,A/Counter.razor,A/*.cs")]
    [InlineData("A/Foo.cs,A/Counter.razor,A/*.cs,./A/Foo.cs,A/../A/Counter.razor,A/*.cs")]
    public async Task RunAsync_AFileNamedTwice_IsReadAndCountedOnce(string entries)
    {
        (string root, ResolvedConfig config) = PlantThreeProjects(true);
        SolutionFiles.Plant(root, "A/Counter.razor");
        StubJbRunning(() =>
        {
            File.WriteAllText(Path.Combine(root, "A/Foo.cs"), "cleaned");
            File.WriteAllText(Path.Combine(root, "A/Counter.razor"), "cleaned");
        });

        CleanupOutcome outcome = await _service.RunAsync(config, entries.Split(','), CleanupService.DefaultProfile, Ct);

        ShouldBeSharedOnly(outcome, "A/Foo.cs", CleanupFileStatus.Changed, ["A/A.csproj", "C/C.csproj <- ../A/Foo.cs"]);
        outcome.SharedCompile.NotChecked.ShouldBe(2);
    }

    [Fact]
    public async Task RunAsync_AbsolutePathBelowADirectoryWithABracketInItsName_IsHashedAndReadAsTheFileItNames()
    {
        // The bracket is in the solution directory's name and not in the path relative to it, so the absolute
        // spelling names the file the relative spelling names: both are hashed, and the file is read once.
        (string root, ResolvedConfig config) = PlantThreeProjects(true, "repo[1]");
        StubJbRunning(() => File.WriteAllText(Path.Combine(root, "A/Foo.cs"), "cleaned"));
        string[] files = [Path.GetFullPath("A/Foo.cs", config.SolutionDirectory), "A/Foo.cs"];
        CleanupEntry[] expected = [new(files[0], CleanupFileStatus.Changed), new("A/Foo.cs", CleanupFileStatus.Changed)];

        CleanupOutcome outcome = await _service.RunAsync(config, files, CleanupService.DefaultProfile, Ct);

        outcome.ShouldSatisfyAllConditions(
            result => result.Entries.ShouldBe(expected),
            result => ShouldBeSharedOnly(result, files[0], CleanupFileStatus.Changed, ["A/A.csproj", "C/C.csproj <- ../A/Foo.cs"]),
            result => result.SharedCompile.NotChecked.ShouldBe(0));
    }

    [Fact]
    public async Task RunAsync_AbsolutePathBelowADirectoryWithABracketInItsNameLeftAsItWas_ClassifiesUnchanged()
    {
        (string root, ResolvedConfig config) = PlantThreeProjects(false, "repo[1]");
        string absolute = Path.Combine(root, "A", "Foo.cs");
        StubExit(0);

        CleanupOutcome outcome = await _service.RunAsync(config, [absolute], CleanupService.DefaultProfile, Ct);

        outcome.Entries.ShouldBe([new CleanupEntry(absolute, CleanupFileStatus.Unchanged)]);
    }

    [Theory]
    [InlineData("""{"solution":{"path":"OnlyA.slnx","projects":[]}}""")]
    [InlineData("{}")]
    public async Task RunAsync_FilterRewrittenWhileJbRuns_ReadsTheProjectsOfTheSolutionTheRunWasAgainst(string rewritten)
    {
        // The solution the first row's filter turns to compiles the file once, so reading it would drop the note.
        (string root, ResolvedConfig solutionConfig) = PlantThreeProjects(true);
        SolutionFiles.PlantSlnx(root, "OnlyA.slnx", "A/A.csproj");
        string filter = SolutionFiles.PlantFilter(root, solutionConfig.SolutionPath);
        ResolvedConfig config = solutionConfig with { SolutionFilterPath = filter };
        StubJbRunning(() =>
        {
            File.WriteAllText(filter, rewritten);
            File.WriteAllText(Path.Combine(root, "A/Foo.cs"), "cleaned");
        });

        CleanupOutcome outcome = await _service.RunAsync(config, ["A/Foo.cs"], CleanupService.DefaultProfile, Ct);

        ShouldBeSharedOnly(outcome, "A/Foo.cs", CleanupFileStatus.Changed, ["A/A.csproj", "C/C.csproj <- ../A/Foo.cs"]);
        outcome.SharedCompile.SolutionBehindFilter.ShouldBe(solutionConfig.SolutionPath);
    }

    [Fact]
    public async Task RunAsync_SolutionWhoseProjectsCannotBeRead_CountsTheFileUncheckedWithoutAWarning()
    {
        // The class's own App.sln is empty, so it lists no projects.
        string path = SolutionFiles.Plant(_solutionDirectory, "src/A.cs", "original");
        using CapturingLoggerProvider logs = new();
        CleanupService service = new(JbRunners.Create(_processRunner), _filter, Logs.For<CleanupService>(logs));
        StubJbRunning(() => File.WriteAllText(path, "cleaned"));

        CleanupOutcome outcome = await service.RunAsync(_config, ["src/A.cs"], CleanupService.DefaultProfile, Ct);

        outcome.SharedCompile.Shared.ShouldBeEmpty();
        outcome.SharedCompile.NotChecked.ShouldBe(1);
        LogEntry line = logs.ShouldHaveSingleLineWith("FirstUnread");
        line.Level.ShouldBe(LogLevel.Debug);
        line.Property("FirstUnread").ShouldBe("the solution file lists no projects");
        logs.Entries.ShouldNotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Theory]
    [InlineData("B/Baz.cs,V/Mod.vb,A/Foo.cs")]
    [InlineData("A/Foo.cs,V/Mod.vb,B/Baz.cs")]
    public async Task RunAsync_AProjectThatCannotBeRead_LeavesOnlyItsEntryUnchecked(string entries)
    {
        // The filter is on, as the class builds it: it declines for the project it cannot read and the cleanup
        // runs over the whole solution.
        (string root, _) = PlantThreeProjects(true);
        SolutionFiles.PlantSdkProject(root, "V/V.vbproj", """<ItemGroup><Compile Include="%00.vb" /></ItemGroup>""");
        string solution = SolutionFiles.PlantSlnx(root, "App.slnx", "A/A.csproj", "B/B.csproj", "C/C.csproj", "V/V.vbproj");
        ResolvedConfig config = Configs.Bare(solution, _environment.CreateTempDirectory());
        SolutionFiles.Plant(root, "B/Baz.cs");
        SolutionFiles.Plant(root, "V/Mod.vb");
        using CapturingLoggerProvider logs = new();
        CleanupService service = new(JbRunners.Create(_processRunner), _filter, Logs.For<CleanupService>(logs));
        StubJbRunning(() =>
        {
            foreach (string file in (string[])["B/Baz.cs", "V/Mod.vb", "A/Foo.cs"])
                File.WriteAllText(Path.Combine(root, file), "cleaned");
        });

        CleanupOutcome outcome = await service.RunAsync(config, entries.Split(','), CleanupService.DefaultProfile, Ct);

        ShouldBeSharedOnly(outcome, "A/Foo.cs", CleanupFileStatus.Changed, ["A/A.csproj", "C/C.csproj <- ../A/Foo.cs"]);
        outcome.SharedCompile.NotChecked.ShouldBe(1);
        logs.ShouldHaveSingleLineWith("FirstUnread").Property("FirstUnread").ShouldBeOfType<string>()
            .ShouldContain("V.vbproj declares Compile Include \"%00.vb\", which does not resolve to a path (Null character in path");
    }

    [Fact]
    public async Task RunAsync_SolutionIsAFilter_ReadsEveryProjectOfTheSolutionItNames()
    {
        (string root, ResolvedConfig solutionConfig) = PlantThreeProjects(true);
        string filter = SolutionFiles.Plant(root, "Only.slnf", """{"solution":{"path":"App.slnx","projects":["A/A.csproj"]}}""");
        ResolvedConfig config = solutionConfig with { SolutionFilterPath = filter };
        StubJbRunning(() => File.WriteAllText(Path.Combine(root, "A/Foo.cs"), "cleaned"));

        CleanupOutcome outcome = await _service.RunAsync(config, ["A/Foo.cs"], CleanupService.DefaultProfile, Ct);

        ShouldBeSharedOnly(outcome, "A/Foo.cs", CleanupFileStatus.Changed, ["A/A.csproj", "C/C.csproj <- ../A/Foo.cs"]);
        outcome.SharedCompile.SolutionBehindFilter.ShouldBe(Path.GetFullPath(solutionConfig.SolutionPath));
    }

    [Fact]
    public async Task RunAsync_LinkedFileThatCouldNotBeHashedAfterTheRun_IsCarriedAsStatusUnknown()
    {
        (string root, ResolvedConfig config) = PlantThreeProjects(true);
        StubJbRunning(() => File.Delete(Path.Combine(root, "A/Foo.cs")));

        CleanupOutcome outcome = await _service.RunAsync(config, ["A/Foo.cs"], CleanupService.DefaultProfile, Ct);

        ShouldBeSharedOnly(outcome, "A/Foo.cs", CleanupFileStatus.StatusUnknown, ["A/A.csproj", "C/C.csproj <- ../A/Foo.cs"]);
    }

    [Fact]
    public async Task RunAsync_ProfileThatLeavesUsingsAlone_CarriesNothing()
    {
        (string root, ResolvedConfig config) = PlantThreeProjects(true);
        StubJbRunning(() => File.WriteAllText(Path.Combine(root, "A/Foo.cs"), "cleaned"));

        CleanupOutcome outcome = await _service.RunAsync(config, ["A/Foo.cs"], "Built-in: Reformat Code", Ct);

        outcome.SharedCompile.Shared.ShouldBeEmpty();
        outcome.SharedCompile.NotChecked.ShouldBe(0);
    }

    /// <summary>
    ///     Plants <see cref="SolutionFiles.PlantThreeProjects" /> in a root of its own, or in
    ///     <paramref name="subdirectory" /> of one, with C linking <c>A/Foo.cs</c> when
    ///     <paramref name="linkFooIntoC" /> is set, and returns the root and a config on it.
    /// </summary>
    private (string Root, ResolvedConfig Config) PlantThreeProjects(bool linkFooIntoC, string? subdirectory = null)
    {
        string root = _environment.CreateTempDirectory();
        if (subdirectory is not null) root = Path.Combine(root, subdirectory);

        string solution = SolutionFiles.PlantThreeProjects(root);
        if (linkFooIntoC)
            SolutionFiles.PlantSdkProject(root, "C/C.csproj", """<ItemGroup><Compile Include="../A/Foo.cs" Link="Foo.cs" /></ItemGroup>""");

        return (root, Configs.Bare(solution, _environment.CreateTempDirectory()));
    }

    /// <summary>
    ///     Asserts that <paramref name="outcome" /> carries one shared file, the entry <paramref name="display" />
    ///     with <paramref name="status" />, compiled by <paramref name="compilers" /> in solution order.
    /// </summary>
    private static void ShouldBeSharedOnly(CleanupOutcome outcome, string display, CleanupFileStatus status, string[] compilers)
    {
        SharedFile file = outcome.SharedCompile.Shared.ShouldHaveSingleItem();
        file.Display.ShouldBe(display);
        file.Status.ShouldBe(status);
        file.Compilers
            .Select(compiler => compiler.Include is null ? compiler.Project : $"{compiler.Project} <- {compiler.Include}")
            .ShouldBe(compilers);
    }

    private void StubExit(int exitCode)
    {
        _processRunner
            .AnyRunOf("jb")
            .Returns(new ProcessResult(exitCode, string.Empty, string.Empty));
    }

    /// <summary>Stubs jb to run <paramref name="duringRun" /> (a filesystem side effect) then exit 0.</summary>
    private void StubJbRunning(Action duringRun)
    {
        _processRunner
            .AnyRunOf("jb")
            .Returns(_ =>
            {
                duringRun();
                return JbStubs.Success;
            });
    }
}