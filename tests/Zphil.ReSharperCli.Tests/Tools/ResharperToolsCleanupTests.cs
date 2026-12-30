using ModelContextProtocol.Client;
using NSubstitute;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;
using Zphil.ReSharperCli.Tools;

namespace Zphil.ReSharperCli.Tests.Tools;

/// <summary>
///     Drives <see cref="ResharperTools.CleanupAsync" /> end to end over the faked process and environment
///     seams, with the config and service graph real.
/// </summary>
/// <remarks>
///     The <c>files</c> validation the tool method performs itself is pinned here. An invalid enum argument is
///     validated at the binding layer instead (see <c>EnumValidationConverterFactoryTests</c> and
///     <c>CoercionIntegrationTests</c>).
/// </remarks>
public sealed class ResharperToolsCleanupTests : IDisposable
{
    /// <summary>The result of a cleanup that rewrote <c>A/Foo.cs</c>, which project C links.</summary>
    private const string NotedResult =
        "NOTE: 1 file(s) in this cleanup may be compiled by more than one project. jb cleans a file as one project "
        + "sees it, so a using that only another project needs may have been removed. Build before relying on this "
        + "result. A profile that leaves usings alone, such as \"Built-in: Reformat Code\", cleans such a file "
        + "without that risk.\n"
        + "  - A/Foo.cs (changed): A/A.csproj (its directory holds it), C/C.csproj (Compile Include \"../A/Foo.cs\")\n\n"
        + "Cleanup completed with profile \"Built-in: Full Cleanup\". 1 of 1 file(s) changed on disk:\n"
        + "  - A/Foo.cs (changed)";

    private readonly FakeEnvironment _environment = new();
    private readonly IProcessRunner _processRunner = Substitute.For<IProcessRunner>();

    public ResharperToolsCleanupTests()
    {
        _environment.PlantSolution("App.sln");
    }

    public static bool OnWindows => OperatingSystem.IsWindows();

    /// <summary>Gets whether <see cref="Path.GetRelativePath" /> ignores case here.</summary>
    public static bool FoldsCase => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    ///     Gets the <c>profile</c> argument a caller passes against a solution declaring
    ///     <c>House: Keep Named Arguments</c>, and the profile the cleanup runs with.
    /// </summary>
    public static TheoryData<string?, string> ProfileArgumentsAgainstADeclaredProfile =>
        new()
        {
            // Omitted: the declared profile applies, so a caller that does not know it exists still gets it.
            // Without this, a repo that narrowed its cleanup silently gets Full Cleanup instead.
            { null, "House: Keep Named Arguments" },
            // Passed: the caller's profile overrides the declared one.
            { "Built-in: Reformat Code", "Built-in: Reformat Code" },
            // Blank: it would reach jb as --profile= and fail the run, so it reads as "unspecified" and falls
            // through, as a blank declared profile does.
            { "   ", "House: Keep Named Arguments" },
            // Padded with whitespace: trimmed before it is used.
            { "  Built-in: Reformat Code  ", "Built-in: Reformat Code" }
        };

    public static TheoryData<string[]?> NoFiles => new() { Array.Empty<string>(), null! };

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Fact]
    public async Task CleanupAsync_ValidFiles_ReturnsFullSummaryClassifyingEachFile()
    {
        // The jb stub returns exit 0 without touching the files, so both hash identically before
        // and after: a small batch renders at DetailLevel.Full, classifying each entry.
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/B.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        string result = await tools.CleanupAsync(["src/A.cs", "src/B.cs"], cancellationToken: Ct);

        result.ShouldBe(
            "Cleanup completed with profile \"Built-in: Full Cleanup\". 0 of 2 file(s) changed on disk:\n"
            + "  - src/A.cs (unchanged)\n"
            + "  - src/B.cs (unchanged)");
    }

    [Fact]
    public async Task CleanupAsync_EveryEntryAWildcard_ReportsNoRatioRatherThanZeroOfZero()
    {
        // "0 of 0 file(s) changed on disk" reads as "nothing changed" while jb has rewritten
        // whatever the globs matched. Nothing here is measurable, so nothing here is claimed.
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        string result = await tools.CleanupAsync(["src/**/*.cs", "tests/**/*.cs"], cancellationToken: Ct);

        // And the run is affirmed, not only left undenied.
        result.ShouldNotContain("0 of 0");
        result.ShouldContain("Every entry was a wildcard pattern: jb cleaned what they matched");
        result.ShouldContain("  - src/**/*.cs (pattern, not hashed)");
    }

    [Fact]
    public async Task CleanupAsync_EntryJoiningSeveralPaths_IsSplitIntoSeparatePaths()
    {
        // Several paths joined into one array element. Without the split this fails the whole call
        // as a missing file, wasting a round trip on a list every path of which is real.
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/B.cs");
        List<string>? cleanupArguments = null;
        JbStubs.AnswerAsHealthyJb(_processRunner, onRun: args => cleanupArguments = [.. args]);
        ResharperTools tools = Tools();

        string result = await tools.CleanupAsync(["src/A.cs, src/B.cs"], cancellationToken: Ct);

        cleanupArguments.ShouldNotBeNull();
        cleanupArguments.ShouldContain("--include=src/A.cs;src/B.cs");
        result.ShouldBe(
            "Cleanup completed with profile \"Built-in: Full Cleanup\". 0 of 2 file(s) changed on disk:\n"
            + "  - src/A.cs (unchanged)\n"
            + "  - src/B.cs (unchanged)");
    }

    [Fact]
    public async Task CleanupAsync_AbsolutePaths_ReachJbRelativeAndAreReportedAsTheCallerSpeltThem()
    {
        // jb's --include matches no absolute path on the solution's own volume: passed one verbatim, the
        // run exits 3 with "No items were found to cleanup". The tool documents an absolute
        // path as accepted, so this is that promise kept.
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/B.cs");
        string[] absolute =
        [
            Path.Combine(_environment.CurrentDirectory, "src", "A.cs"),
            Path.Combine(_environment.CurrentDirectory, "src", "B.cs")
        ];
        List<string>? cleanupArguments = null;
        JbStubs.AnswerAsHealthyJb(_processRunner, onRun: args => cleanupArguments = [.. args]);
        ResharperTools tools = Tools();

        string result = await tools.CleanupAsync(absolute, cancellationToken: Ct);

        // Translated on the way to jb, verbatim on the way back: the report answers "what you asked
        // for", which is the caller's own string.
        cleanupArguments.ShouldNotBeNull();
        cleanupArguments.ShouldContain("--include=src/A.cs;src/B.cs");
        result.ShouldBe(
            "Cleanup completed with profile \"Built-in: Full Cleanup\". 0 of 2 file(s) changed on disk:\n"
            + $"  - {absolute[0]} (unchanged)\n"
            + $"  - {absolute[1]} (unchanged)");
    }

    [Fact]
    public async Task CleanupAsync_AFileWithASemicolonInItsName_IsRefusedBeforeAnyCleanup()
    {
        // The entry names a real file, so the split keeps it whole, and jb would read it as a request to rewrite
        // the other two.
        SolutionFiles.Plant(_environment.CurrentDirectory, "A.cs");
        SolutionFiles.Plant(_environment.CurrentDirectory, "B.cs");
        SolutionFiles.Plant(_environment.CurrentDirectory, "A.cs;B.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() => tools.CleanupAsync(["A.cs;B.cs"], cancellationToken: Ct));

        exception.Message.ShouldBe(
            "The files entry \"A.cs;B.cs\" still holds \";\" after joined paths were split. jb reads \";\" as the "
            + "separator between include patterns, so the entry cannot reach it as one pattern. Nothing was inspected "
            + "or cleaned up.");
        await _processRunner.DidNotReceive().AnyJbRunOf("cleanupcode");
    }

    [Fact]
    public async Task CleanupAsync_AWildcardEntryHoldingANul_IsRefusedBeforeAnyCleanup()
    {
        // A wildcard is never resolved against the disk, so the missing-file check does not meet the NUL.
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() => tools.CleanupAsync(["src/*.cs\0.bak"], cancellationToken: Ct));

        exception.Message.ShouldBe(
            "The files entry \"src/*.cs\\0.bak\" holds a NUL character, which cannot be passed on jb's command line. "
            + "Nothing was inspected or cleaned up.");
        await _processRunner.DidNotReceive().AnyJbRunOf("cleanupcode");
    }

    [Fact]
    public async Task CleanupAsync_AnEntryThatComesBackIntoACallersFilterDirectory_IsNotRefusedForThatDirectorysSemicolon()
    {
        // The ";" is in the directory the entry comes back through, and the pattern jb is sent does not hold it.
        string root = Path.Combine(_environment.CreateTempDirectory(), "w;x");
        SolutionFiles.PlantThreeProjects(root);
        string filter = SolutionFiles.PlantFilter(root, "App.slnx");
        List<string>? cleanupArguments = null;
        JbStubs.AnswerAsHealthyJb(_processRunner, onRun: args => cleanupArguments = [.. args]);
        ResharperTools tools = Tools();

        await tools.CleanupAsync(["../w;x/A/Foo.cs"], solutionPath: filter, cancellationToken: Ct);

        cleanupArguments.ShouldNotBeNull();
        cleanupArguments.ShouldContain("--include=A/Foo.cs");
    }

    [Fact]
    public async Task CleanupAsync_ASolutionUnderADirectoryWithASemicolonInItsPath_SendsJbOnePatternAndTheSolution()
    {
        // Through the server's filter the file would be spelt by its whole path, ";" included.
        string root = Path.Combine(_environment.CreateTempDirectory(), "work;v2");
        string solution = SolutionFiles.PlantThreeProjects(root);
        List<string>? cleanupArguments = null;
        JbStubs.AnswerAsHealthyJb(_processRunner, onRun: args => cleanupArguments = [.. args]);
        ResharperTools tools = Tools();

        await tools.CleanupAsync(["A/Foo.cs"], solutionPath: solution, cancellationToken: Ct);

        cleanupArguments.ShouldNotBeNull();
        cleanupArguments[1].ShouldBe(solution);
        cleanupArguments.ShouldContain("--include=A/Foo.cs");
    }

    [Fact]
    public async Task CleanupAsync_AnAbsoluteWildcardBelowADirectoryWithASemicolonInItsName_ReachesJbAsOnePattern()
    {
        // Split at the ";", the first piece would fail the call as a missing file nobody named.
        string root = Path.Combine(_environment.CreateTempDirectory(), "work;v2");
        string solution = SolutionFiles.PlantThreeProjects(root);
        List<string>? cleanupArguments = null;
        JbStubs.AnswerAsHealthyJb(_processRunner, onRun: args => cleanupArguments = [.. args]);
        ResharperTools tools = Tools();

        await tools.CleanupAsync([Path.Combine(root, "A", "*.cs")], solutionPath: solution, cancellationToken: Ct);

        cleanupArguments.ShouldNotBeNull();
        cleanupArguments[1].ShouldBe(solution);
        cleanupArguments.ShouldContain("--include=A/*.cs");
    }

    [Fact]
    public async Task CleanupAsync_JoinedPathsWhoseParentSegmentTakesTheSemicolonAway_FailsOnTheMissingFile()
    {
        // Resolved as one path, the entry is a wildcard over another directory, and the missing file is not in it.
        string root = _environment.CreateTempDirectory();
        string solution = SolutionFiles.PlantThreeProjects(root);
        string missing = Path.Combine(root, "A", "Missing.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() =>
            tools.CleanupAsync([missing + ";src/../B/*.cs"], solutionPath: solution, cancellationToken: Ct));

        exception.Message.ShouldBe(MissingFile(root, missing));
        await _processRunner.DidNotReceive().AnyJbRunOf("cleanupcode");
    }

    [Theory]
    [InlineData("./work;v2/A/Gone.cs")]
    [InlineData("work;v2//A/Gone.cs")]
    [InlineData("x/../work;v2/A/Gone.cs")]
    public async Task CleanupAsync_AMissingFileBelowADirectoryWithASemicolon_IsNotCutIntoFilesThatExist(string entry)
    {
        // Each piece of the entry names a file here, so cut in two it would pass the missing-file check.
        string above = _environment.CreateTempDirectory() + Path.DirectorySeparatorChar;
        string root = above + "work;v2";
        string solution = SolutionFiles.PlantThreeProjects(root);
        SolutionFiles.Plant(above, "work");
        SolutionFiles.Plant(root, "v2/A/Gone.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() =>
            tools.CleanupAsync([above + entry], solutionPath: solution, cancellationToken: Ct));

        exception.Message.ShouldBe(MissingFile(root, above + entry));
        await _processRunner.DidNotReceive().AnyJbRunOf("cleanupcode");
    }

    [Theory]
    [InlineData("work;v2[1]/A/Gone.cs")]
    [InlineData("./work;v2[1]/A/Gone.cs")]
    public async Task CleanupAsync_AMissingFileBelowADirectoryWithABracket_FailsBeforeTheOtherFileIsCleaned(string entry)
    {
        // The bracket is in the solution directory's name and not in the pattern, so the entry is no wildcard.
        string above = _environment.CreateTempDirectory() + Path.DirectorySeparatorChar;
        string root = above + "work;v2[1]";
        string solution = SolutionFiles.PlantThreeProjects(root);
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() =>
            tools.CleanupAsync([above + entry, "A/Foo.cs"], solutionPath: solution, cancellationToken: Ct));

        exception.Message.ShouldBe(MissingFile(root, above + entry));
        await _processRunner.DidNotReceive().AnyJbRunOf("cleanupcode");
    }

    [Fact]
    public async Task CleanupAsync_AnAbsoluteEntryItsPatternMayNotCarryOver_IsRefusedBeforeAnyCleanup()
    {
        // As a pattern the entry is the whole solution. Cut at the ";", its first piece names a file here.
        string above = _environment.CreateTempDirectory() + Path.DirectorySeparatorChar;
        string root = above + "work;v2";
        string solution = SolutionFiles.PlantThreeProjects(root);
        SolutionFiles.Plant(above, "work");
        string entry = above + "work;v2/Missing*/../**/*.cs";
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() =>
            tools.CleanupAsync([entry], solutionPath: solution, cancellationToken: Ct));

        exception.Message.ShouldBe(
            $"The files entry \"{entry}\" holds \";\" or \",\" in the name of a directory it shares with \"{root}\", and "
            + "the pattern jb would be given for it, \"**/*.cs\", may not name the same files. Nothing was inspected or "
            + "cleaned up. If the entry joins several paths, pass each as an entry of its own. If it is one path, "
            + "rewrite it or leave it out, and do not respell it as a relative path that holds \";\" or \",\", which "
            + "would be split.");
        await _processRunner.DidNotReceive().AnyJbRunOf("cleanupcode");
    }

    [Fact]
    public async Task CleanupAsync_AnAbsoluteWildcardWithAParentSegmentAfterAWildcard_IsRefusedBeforeAnyCleanup()
    {
        // Relative to the solution the entry is every C# file the solution loads.
        string root = _environment.CreateTempDirectory();
        string solution = SolutionFiles.PlantThreeProjects(root);
        string entry = root + "/Missing*/../**/*.cs";
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() =>
            tools.CleanupAsync([entry], solutionPath: solution, cancellationToken: Ct));

        exception.Message.ShouldBe(
            $"The files entry \"{entry}\" cannot be passed to jb exactly (it has a \"..\" after a wildcard): the pattern "
            + "jb would be given for it, \"**/*.cs\", could match files it does not name. Nothing was inspected or "
            + "cleaned up. Rewrite the entry or leave it out.");
        await _processRunner.DidNotReceive().AnyJbRunOf("cleanupcode");
    }

    [Fact(Skip = "Windows reads a backslash as a separator, so no file name holds one.", SkipWhen = nameof(OnWindows))]
    public async Task CleanupAsync_AFileWithABackslashInItsNameGivenByItsAbsolutePath_IsRefusedBeforeAnyCleanup()
    {
        // Its pattern names the other file.
        string root = _environment.CreateTempDirectory();
        string solution = SolutionFiles.PlantThreeProjects(root);
        SolutionFiles.Plant(root, "A/src/A.cs");
        string entry = SolutionFiles.Plant(root, @"A/src\A.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() =>
            tools.CleanupAsync([entry], solutionPath: solution, cancellationToken: Ct));

        exception.Message.ShouldBe(
            $"The files entry \"{entry}\" cannot be passed to jb exactly (a \"\\\" in its path would reach jb as \"/\"): "
            + "the pattern jb would be given for it, \"A/src/A.cs\", could match files it does not name. Nothing was "
            + "inspected or cleaned up. Rewrite the entry or leave it out.");
        await _processRunner.DidNotReceive().AnyJbRunOf("cleanupcode");
    }

    [Fact(Skip = "Only Windows and macOS take a path in another letter case for the same path.", SkipUnless = nameof(FoldsCase))]
    public async Task CleanupAsync_AnAbsolutePathThroughADirectorySpeltInAnotherCase_IsCleanedAsBefore()
    {
        // One directory under both spellings, so the pattern names the file the entry names.
        string above = _environment.CreateTempDirectory();
        string solution = SolutionFiles.PlantThreeProjects(Path.Combine(above, "Team"));
        Assert.SkipUnless(
            Directory.Exists(Path.Combine(above, "team")),
            "The temp directory keeps names that differ only in case apart, so the other spelling names no directory.");
        List<string>? cleanupArguments = null;
        JbStubs.AnswerAsHealthyJb(_processRunner, onRun: args => cleanupArguments = [.. args]);
        ResharperTools tools = Tools();

        await tools.CleanupAsync([Path.Combine(above, "team", "A", "Foo.cs")], solutionPath: solution, cancellationToken: Ct);

        cleanupArguments.ShouldNotBeNull();
    }

    [Fact]
    public async Task ListTools_TheFilesParameterOfBothTools_SaysWhichJoinedPathsAreRefused()
    {
        // A caller told only that joined paths are split would join these as well, and have the call refused.
        const string note =
            " Pass one path per element. An element joining several with ; or , is split, or refused where it starts "
            + "with an absolute path that shares with the solution a directory that has ; or , in its name.";
        await using McpPipelineHarness harness = await McpPipelineHarness.StartAsync(Ct);

        IList<McpClientTool> tools = await harness.Client.ListToolsAsync(cancellationToken: Ct);

        string cleanup = tools.ShouldAdvertise(ResharperTools.CleanupToolName).PropertySchema("files").GetProperty("description").GetString()!;
        string inspect = tools.ShouldAdvertise(ResharperTools.InspectToolName).PropertySchema("files").GetProperty("description").GetString()!;
        cleanup.ShouldEndWith(note);
        inspect.ShouldEndWith(note);
    }

    [Fact]
    public async Task CleanupAsync_JbMatchedNothing_FailsLoudlyRatherThanReadingAsANoOp()
    {
        // A file that is on disk but in no project: jb exits 3 and says "No items were found to
        // cleanup", which an agent that has just edited the file reads as "nothing needed changing".
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/Orphan.cs");
        StubJbCleanupFailing(3, "No items were found to cleanup");
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() => tools.CleanupAsync(["src/Orphan.cs"], cancellationToken: Ct));

        exception.Message.ShouldStartWith("jb cleanupcode exited with code 3. No file was cleaned up");
        exception.Message.ShouldContain("The 1 --include pattern(s) it was given:\n  - src/Orphan.cs");
    }

    [Fact]
    public async Task CleanupAsync_JoinedEntryWithAMissingFragment_NamesTheFragmentAndDoesNotRunJb()
    {
        // Splitting must not blur which path is wrong: the error names the fragment that does not
        // exist, not the joined string the caller sent, and nothing is rewritten.
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() => tools.CleanupAsync(["src/A.cs,src/Missing.cs"], cancellationToken: Ct));

        exception.Message.ShouldContain("The following files were not found");
        exception.Message.ShouldContain("- src/Missing.cs");
        exception.Message.ShouldNotContain("src/A.cs,src/Missing.cs");
        await _processRunner.DidNotReceive().AnyJbRunOf("cleanupcode");
    }

    [Theory]
    [MemberData(nameof(ProfileArgumentsAgainstADeclaredProfile))]
    public async Task CleanupAsync_SolutionDeclaresAProfile_RunsWithTheProfileTheArgumentResolvesTo(
        string? profile,
        string expected)
    {
        DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Declaring("House: Keep Named Arguments"));
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        List<string>? cleanupArguments = null;
        JbStubs.AnswerAsHealthyJb(_processRunner, onRun: args => cleanupArguments = [.. args]);
        ResharperTools tools = Tools();

        string result = await tools.CleanupAsync(["src/A.cs"], profile, cancellationToken: Ct);

        // The profile jb was given, not only the one the summary names.
        result.ShouldStartWith($"Cleanup completed with profile \"{expected}\".");
        cleanupArguments.ShouldNotBeNull();
        cleanupArguments.ShouldContain($"--profile={expected}");
    }

    [Fact]
    public async Task CleanupAsync_SolutionDeclaresNoProfile_FallsBackToFullCleanup()
    {
        // The end of the chain, kept out of the theory above because it plants no settings file.
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        string result = await tools.CleanupAsync(["src/A.cs"], cancellationToken: Ct);

        result.ShouldStartWith("Cleanup completed with profile \"Built-in: Full Cleanup\".");
    }

    [Fact]
    public async Task CleanupAsync_JbSettingsPathFileDeclaresNoProfile_RunsTheProfileTheSolutionDeclares()
    {
        // jb applies the JB_SETTINGS_PATH file together with the solution's settings, not in place of them, so
        // a named file that declares no profile leaves the solution's declared one in force. Without the fall
        // back this call runs Full Cleanup over code the declared profile protects.
        DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Declaring("House: Keep Named Arguments"));
        string custom = SolutionFiles.Plant(
            _environment.CreateTempDirectory(), "Custom.DotSettings", DotSettingsFixtures.SettingSeverity("RedundantCast", "DO_NOT_SHOW"));
        _environment.SetVariable("JB_SETTINGS_PATH", custom);
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        List<string>? cleanupArguments = null;
        JbStubs.AnswerAsHealthyJb(_processRunner, onRun: args => cleanupArguments = [.. args]);
        ResharperTools tools = Tools();

        string result = await tools.CleanupAsync(["src/A.cs"], cancellationToken: Ct);

        result.ShouldStartWith("Cleanup completed with profile \"House: Keep Named Arguments\".");
        cleanupArguments.ShouldNotBeNull();
        cleanupArguments.ShouldContain("--profile=House: Keep Named Arguments");
        // jb is still given the named file: only the profile lookup read past it.
        cleanupArguments.ShouldContain($"--settings={custom}");
    }

    [Fact]
    public async Task CleanupAsync_SettingsDeclareProfileBehindAnIllegalComment_AppliesItAndSaysNothing()
    {
        // End to end: `--` inside a comment is illegal XML, so without the lenient retry this file reads as
        // unreadable and a call that names no profile is refused, though jb itself reads the file.
        DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.DeclaringBehindIllegalComment("House: Keep Named Arguments"));
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        List<string>? cleanupArguments = null;
        JbStubs.AnswerAsHealthyJb(_processRunner, onRun: args => cleanupArguments = [.. args]);
        ResharperTools tools = Tools();

        string result = await tools.CleanupAsync(["src/A.cs"], cancellationToken: Ct);

        // Recovered, so jb runs the declared profile, the caller is told so, and no warning follows.
        result.ShouldStartWith("Cleanup completed with profile \"House: Keep Named Arguments\".");
        result.ShouldNotContain("WARNING:");
        cleanupArguments.ShouldNotBeNull();
        cleanupArguments.ShouldContain("--profile=House: Keep Named Arguments");
    }

    [Fact]
    public async Task CleanupAsync_UnreadableSettingsAndNoProfile_RefusesBeforeTheCleanupRuns()
    {
        // The profile the file declares is unknown, and Full Cleanup could rewrite the code a declared profile
        // exists to protect, so the call fails while every file is still as the caller left it.
        string settings = DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Unparseable());
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() => tools.CleanupAsync(["src/A.cs"], cancellationToken: Ct));

        exception.Message.ShouldStartWith($"Could not read the ReSharper settings file \"{settings}\" (");
        exception.Message.ShouldEndWith(
            "), so the cleanup profile it may declare is unknown. No file was cleaned up. Repair the file, or "
            + "pass the profile argument to name the profile to run.");
        await _processRunner.DidNotReceive().AnyJbRunOf("cleanupcode");
    }

    [Fact]
    public async Task CleanupAsync_MissingJbSettingsPathAndAnUnreadableNextFile_RefusesLedByTheMissingPathWarning()
    {
        // The refusal names the file resolution fell through to, which the caller did not name. Without the
        // warning ahead of it, nothing says why that file was read rather than the one JB_SETTINGS_PATH names.
        string missing = Path.Combine(_environment.CurrentDirectory, "missing.DotSettings");
        _environment.SetVariable("JB_SETTINGS_PATH", missing);
        string settings = DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Unparseable());
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() => tools.CleanupAsync(["src/A.cs"], cancellationToken: Ct));

        exception.Message.ShouldStartWith(
            $"WARNING: JB_SETTINGS_PATH is set to \"{missing}\" but no such file exists, so the ReSharper settings it "
            + "names were not applied to this run.\n\n"
            + $"Could not read the ReSharper settings file \"{settings}\" (");
        await _processRunner.DidNotReceive().AnyJbRunOf("cleanupcode");
    }

    [Fact]
    public async Task CleanupAsync_SettingsFileLockedThenReleased_RefusesThenRunsTheDeclaredProfile()
    {
        // A lock another process holds is a read failure like any other, and it lasts only as long as the lock:
        // nothing caches the failure, so the call after the release reads the file again.
        string settings = DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Declaring("House: Keep Named Arguments"));
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        List<string>? cleanupArguments = null;
        JbStubs.AnswerAsHealthyJb(_processRunner, onRun: args => cleanupArguments = [.. args]);
        ResharperTools tools = Tools();

        UserErrorException refusal;
        await using (new FileStream(settings, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            refusal = await Should.ThrowAsync<UserErrorException>(() => tools.CleanupAsync(["src/A.cs"], cancellationToken: Ct));
        }

        List<string>? argumentsWhileLocked = cleanupArguments;
        string result = await tools.CleanupAsync(["src/A.cs"], cancellationToken: Ct);

        refusal.Message.ShouldStartWith($"Could not read the ReSharper settings file \"{settings}\" (");
        argumentsWhileLocked.ShouldBeNull(); // no cleanupcode run while the file was locked
        result.ShouldStartWith("Cleanup completed with profile \"House: Keep Named Arguments\".");
        cleanupArguments.ShouldNotBeNull();
        cleanupArguments.ShouldContain("--profile=House: Keep Named Arguments");
    }

    [Fact]
    public async Task CleanupAsync_UnreadableSettingsAndAProfilePassed_RunsWithItAndLeadsWithAWarning()
    {
        // The caller chose the profile, so the profile the unreadable file may declare does not matter. The code
        // style it declares does: jb rewrites the files without what it could not read, and exits 0.
        string settings = DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Unparseable());
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        List<string>? cleanupArguments = null;
        JbStubs.AnswerAsHealthyJb(_processRunner, onRun: args => cleanupArguments = [.. args]);
        ResharperTools tools = Tools();

        string result = await tools.CleanupAsync(["src/A.cs"], "Built-in: Reformat Code", cancellationToken: Ct);

        // The reason between the two is an exception message, which the runtime words.
        result.ShouldStartWith($"WARNING: This server could not read the ReSharper settings file \"{settings}\" (");
        result.ShouldEndWith(
            "), so some or all of the settings that file declares may be missing from this result.\n\n"
            + "Cleanup completed with profile \"Built-in: Reformat Code\". 0 of 1 file(s) changed on disk:\n"
            + "  - src/A.cs (unchanged)");
        cleanupArguments.ShouldNotBeNull();
        cleanupArguments.ShouldContain("--profile=Built-in: Reformat Code");
    }

    [Fact]
    public async Task CleanupAsync_JbSettingsPathIsADanglingLinkAndNoProfile_RefusesRatherThanFallingBack()
    {
        // A link whose target is gone is a settings file that was found and cannot be read. The solution's own
        // settings declare a profile, and the call must not reach past the unreadable file for it.
        DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Declaring("House: Keep Named Arguments"));
        string linkDirectory = _environment.CreateTempDirectory();
        string link = Path.Combine(linkDirectory, "Linked.DotSettings");
        CreateDanglingLinkOrSkip(link, Path.Combine(linkDirectory, "gone.DotSettings"));
        _environment.SetVariable("JB_SETTINGS_PATH", link);
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() => tools.CleanupAsync(["src/A.cs"], cancellationToken: Ct));

        exception.Message.ShouldStartWith($"Could not read the ReSharper settings file \"{link}\" (");
        await _processRunner.DidNotReceive().AnyJbRunOf("cleanupcode");
    }

    [Fact]
    public async Task CleanupAsync_JbSettingsPathNamesAMissingFile_LeadsWithTheSameWarning()
    {
        // A missing JB_SETTINGS_PATH file refuses nothing: the settings it names reach neither axis, so the
        // call runs under the next settings source and the result has to say so, as inspect's does.
        string missing = Path.Combine(_environment.CurrentDirectory, "missing.DotSettings");
        _environment.SetVariable("JB_SETTINGS_PATH", missing);
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        string result = await tools.CleanupAsync(["src/A.cs"], cancellationToken: Ct);

        result.ShouldStartWith($"WARNING: JB_SETTINGS_PATH is set to \"{missing}\"");
        result.ShouldContain("Cleanup completed with profile \"Built-in: Full Cleanup\".");
    }

    [Fact]
    public async Task CleanupAsync_MissingSettingsPathAndASqueezedBudget_KeepsTheWarningAndStaysWithinBudget()
    {
        // The wiring the banner depends on: it is charged to the output budget before the body is
        // rendered, so the body reduces around it instead of the pair overflowing into the truncator. A
        // 400-token client budget is 1,000 characters. These files list in full inside it when nothing leads
        // the result, which the first call shows, so the reduction in the second is the banner's charge.
        _environment.SetVariable("MAX_MCP_OUTPUT_TOKENS", "400");
        string[] files = [.. Enumerable.Range(0, 18).Select(i => $"src/very/long/path/to/File{i:D3}.cs")];
        foreach (string file in files) SolutionFiles.Plant(_environment.CurrentDirectory, file);

        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();
        string unbannered = await tools.CleanupAsync(files, cancellationToken: Ct);
        _environment.SetVariable("JB_SETTINGS_PATH", Path.Combine(_environment.CurrentDirectory, "missing.DotSettings"));

        string result = await tools.CleanupAsync(files, cancellationToken: Ct);

        unbannered.ShouldNotContain("--- DETAIL REDUCED ---"); // precondition: only the banner pushes it over
        result.ShouldStartWith("WARNING: JB_SETTINGS_PATH is set to ");
        result.ShouldContain("--- DETAIL REDUCED ---"); // the body had to reduce
        result.Length.ShouldBeLessThanOrEqualTo(1_000); // banner included, so the truncator never bites
    }

    [Theory]
    [MemberData(nameof(NoFiles))]
    public async Task CleanupAsync_NoFiles_ThrowsUserErrorAndDoesNotProbeJb(string[]? files)
    {
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() => tools.CleanupAsync(files!, cancellationToken: Ct));

        exception.Message.ShouldBe("At least one file must be specified.");
        await _processRunner.DidNotReceive().AnyRun();
    }

    [Fact]
    public async Task CleanupAsync_BlankFileEntry_ThrowsUserErrorNamingThePositionAndDoesNotProbeJb()
    {
        // A blank entry names no file and would throw out of path resolution as an internal
        // error. This tool rewrites what it is given, so the whole list is rejected rather than partly run.
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() => tools.CleanupAsync(["src/A.cs", "  "], cancellationToken: Ct));

        exception.Message.ShouldBe("File paths must not be blank (files[1] is empty).");
        await _processRunner.DidNotReceive().AnyRun();
    }

    [Fact]
    public async Task CleanupAsync_RewroteAFileAnotherProjectLinks_CarriesTheBuildFirstNoteAboveTheSummary()
    {
        string solution = PlantLinkedSolutionRewritingFoo();

        string result = await Tools().CleanupAsync(["A/Foo.cs"], solutionPath: solution, cancellationToken: Ct);

        result.ShouldBe(NotedResult);
    }

    [Fact]
    public async Task CleanupAsync_SettingsWarningAndASharedFile_PutsTheWarningFirst()
    {
        string missing = Path.Combine(_environment.CurrentDirectory, "missing.DotSettings");
        _environment.SetVariable("JB_SETTINGS_PATH", missing);
        string solution = PlantLinkedSolutionRewritingFoo();

        string result = await Tools().CleanupAsync(["A/Foo.cs"], solutionPath: solution, cancellationToken: Ct);

        result.ShouldStartWith($"WARNING: JB_SETTINGS_PATH is set to \"{missing}\"");
        result.ShouldEndWith("\n\n" + NotedResult);
    }

    [Fact]
    public async Task CleanupAsync_SharedFileLinkedByALongIncludeAndASqueezedBudget_StillNamesTheFileAndTheSummary()
    {
        // A 400-token client budget is 1,000 characters.
        _environment.SetVariable("MAX_MCP_OUTPUT_TOKENS", "400");
        string include = "../A/Foo.cs;" + string.Join(";", Enumerable.Range(0, 60).Select(index => $"../Generated/Source{index:000}.cs"));
        string solution = PlantLinkedSolutionRewritingFoo(include);

        string result = await Tools().CleanupAsync(["A/Foo.cs"], solutionPath: solution, cancellationToken: Ct);

        include.Length.ShouldBeGreaterThan(1_000); // precondition: the Include alone overflows the budget
        result.ShouldContain("\n  - A/Foo.cs (changed): A/A.csproj (its directory holds it), C/C.csproj (Compile Include \"");
        result.ShouldContain("Cleanup completed with profile \"Built-in: Full Cleanup\".");
        result.Length.ShouldBeLessThanOrEqualTo(1_000);
    }

    /// <summary>
    ///     Plants three projects with C linking <c>A/Foo.cs</c> through <paramref name="include" />, stubs
    ///     <c>jb</c> to rewrite that file, and returns the solution's path.
    /// </summary>
    private string PlantLinkedSolutionRewritingFoo(string include = "../A/Foo.cs")
    {
        string root = _environment.CreateTempDirectory();
        string solution = SolutionFiles.PlantThreeProjects(root);
        SolutionFiles.PlantSdkProject(root, "C/C.csproj", $"""<ItemGroup><Compile Include="{include}" Link="Foo.cs" /></ItemGroup>""");
        string foo = Path.Combine(root, "A", "Foo.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner, onRun: _ => File.WriteAllText(foo, "cleaned"));

        return solution;
    }

    /// <summary>Returns the error a cleanup fails with when <paramref name="entry" /> alone names no file.</summary>
    private static string MissingFile(string root, string entry)
    {
        return $"The following files were not found (relative to the solution root \"{root}\", or absolute):\n  - {entry}";
    }

    /// <summary>Builds the tool methods over this class's environment and process runner.</summary>
    private ResharperTools Tools()
    {
        return ToolHarness.Build(_processRunner, _environment);
    }

    /// <summary>
    ///     Stubs jb as <see cref="JbStubs.AnswerAsHealthyJb" /> does, except that a <c>cleanupcode</c> run exits with
    ///     <paramref name="exitCode" /> and <paramref name="standardError" />. The version probe still succeeds,
    ///     or discovery would fail before cleanup ever ran.
    /// </summary>
    private void StubJbCleanupFailing(int exitCode, string standardError)
    {
        _processRunner
            .AnyRun()
            .Returns(callInfo =>
            {
                IReadOnlyList<string> arguments = callInfo.Arguments();

                return JbStubs.IsVersionProbe(arguments)
                    ? JbStubs.VersionProbeAnswer
                    : new ProcessResult(exitCode, string.Empty, standardError);
            });
    }

    /// <summary>
    ///     Creates a symbolic link at <paramref name="link" /> to a file that does not exist, or skips the test
    ///     where this account may not create one.
    /// </summary>
    private static void CreateDanglingLinkOrSkip(string link, string missingTarget)
    {
        try
        {
            File.CreateSymbolicLink(link, missingTarget);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"This account may not create a symbolic link: {exception.Message}");
        }
    }
}