using System.Text.Json;
using NSubstitute;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Formatting;
using Zphil.ReSharperCli.Services;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;
using Zphil.ReSharperCli.Tools;

namespace Zphil.ReSharperCli.Tests.Tools;

/// <summary>
///     Drives <see cref="ResharperTools.InspectAsync" /> end to end over the faked process and environment
///     seams, with the config and service graph real.
/// </summary>
public sealed class ResharperToolsInspectTests : IDisposable
{
    private readonly FakeEnvironment _environment = new();
    private readonly IProcessRunner _processRunner = Substitute.For<IProcessRunner>();

    public ResharperToolsInspectTests()
    {
        _environment.PlantSolution("App.sln");
    }

    public static bool OnWindows => OperatingSystem.IsWindows();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Fact]
    public async Task InspectAsync_SolutionInWorkingDirectory_ReturnsFormattedIssues()
    {
        string sarif = Fixtures.ReadSarif("inspect-sample.json");
        JbStubs.AnswerAsHealthyJb(_processRunner, sarif);
        ResharperTools tools = Tools();

        string result = await tools.InspectAsync(cancellationToken: Ct);

        // FakeEnvironment sets no MAX_MCP_OUTPUT_TOKENS, so the budget is the 25,000-character default
        // and this small result renders at Full: the small-batch case is unchanged by the ladder.
        result.ShouldStartWith("Found 3 issue(s)");
        result.ShouldNotContain("--- DETAIL REDUCED ---");
    }

    // Only the non-default values: a Warning row would pass with the argument ignored, since Warning is the
    // default. Rows are names because the internal enum cannot appear in a public [Theory] signature
    // (CS0051). Case-insensitive string input is coerced at the binding layer — see the converter and
    // coercion tests.
    [Theory]
    [InlineData(nameof(InspectSeverity.Suggestion), "--severity=SUGGESTION")]
    [InlineData(nameof(InspectSeverity.Error), "--severity=ERROR")]
    public async Task InspectAsync_NonDefaultSeverity_DrivesTheCliToken(string severityName, string expectedArgument)
    {
        List<string>? inspectArguments = null;
        JbStubs.AnswerAsHealthyJb(
            _processRunner,
            Fixtures.ReadSarif("inspect-sample.json"),
            args => inspectArguments = [.. args]);
        ResharperTools tools = Tools();
        var severity = Enum.Parse<InspectSeverity>(severityName);

        await tools.InspectAsync(severity: severity, cancellationToken: Ct);

        inspectArguments.ShouldNotBeNull();
        inspectArguments.ShouldContain(expectedArgument);
    }

    [Fact]
    public async Task InspectAsync_AbsolutePaths_ReachJbRelative()
    {
        // jb's --include matches no absolute path on the solution's own volume, so one passed through
        // verbatim would match nothing.
        List<string>? inspectArguments = null;
        JbStubs.AnswerAsHealthyJb(
            _processRunner,
            Fixtures.ReadSarif("inspect-sample.json"),
            args => inspectArguments = [.. args]);
        ResharperTools tools = Tools();

        await tools.InspectAsync([Path.Combine(_environment.CurrentDirectory, "src", "A.cs")], cancellationToken: Ct);

        inspectArguments.ShouldNotBeNull();
        inspectArguments.ShouldContain("--include=src/A.cs");
    }

    [Fact]
    public async Task InspectAsync_EntryJoiningSeveralGlobs_IsSplitIntoSeparatePatterns()
    {
        // Several globs joined into one array element. Unsplit, the joined string reaches jb as one
        // pattern that matches nothing, so the scan never looks at the files asked for.
        List<string>? inspectArguments = null;
        JbStubs.AnswerAsHealthyJb(
            _processRunner,
            Fixtures.ReadSarif("inspect-sample.json"),
            args => inspectArguments = [.. args]);
        ResharperTools tools = Tools();

        await tools.InspectAsync(["src/**/*.cs,tests/**/*.cs"], cancellationToken: Ct);

        // jb's own separator is ";", so the two patterns arrive as two.
        inspectArguments.ShouldNotBeNull();
        inspectArguments.ShouldContain("--include=src/**/*.cs;tests/**/*.cs");
    }

    [Fact]
    public async Task InspectAsync_AFileWithASemicolonInItsName_IsRefusedBeforeAnyInspection()
    {
        // The entry names a real file, so the split keeps it whole, and jb would read it as two other files and
        // report on those.
        SolutionFiles.Plant(_environment.CurrentDirectory, "A.cs;B.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("empty-runs.json"));
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() => tools.InspectAsync(["A.cs;B.cs"], cancellationToken: Ct));

        exception.Message.ShouldBe(
            "The files entry \"A.cs;B.cs\" still holds \";\" after joined paths were split. jb reads \";\" as the "
            + "separator between include patterns, so the entry cannot reach it as one pattern. Nothing was inspected "
            + "or cleaned up.");
        await _processRunner.DidNotReceive().AnyJbRunOf("inspectcode");
    }

    [Fact]
    public async Task InspectAsync_AWildcardEntryHoldingANul_IsRefusedBeforeAnyInspection()
    {
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("empty-runs.json"));
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() => tools.InspectAsync(["src/*.cs\0.bak"], cancellationToken: Ct));

        exception.Message.ShouldBe(
            "The files entry \"src/*.cs\\0.bak\" holds a NUL character, which cannot be passed on jb's command line. "
            + "Nothing was inspected or cleaned up.");
        await _processRunner.DidNotReceive().AnyJbRunOf("inspectcode");
    }

    [Fact]
    public async Task InspectAsync_AnEntryThatComesBackIntoACallersFilterDirectory_IsNotRefusedForThatDirectorysSemicolon()
    {
        // The ";" is in the directory the entry comes back through, and the pattern jb is sent does not hold it.
        string root = Path.Combine(_environment.CreateTempDirectory(), "w;x");
        SolutionFiles.PlantThreeProjects(root);
        string filter = SolutionFiles.PlantFilter(root, "App.slnx");
        List<string>? inspectArguments = null;
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("empty-runs.json"), args => inspectArguments = [.. args]);
        ResharperTools tools = Tools();

        await tools.InspectAsync(["../w;x/A/Foo.cs"], solutionPath: filter, cancellationToken: Ct);

        inspectArguments.ShouldNotBeNull();
        inspectArguments.ShouldContain("--include=A/Foo.cs");
    }

    [Fact]
    public async Task InspectAsync_ABracketedPathOutsideACallersFilterDirectory_IsNotCalledMissing()
    {
        // Through the filter jb is sent the whole path, bracket included, which it can match to another file.
        string root = Path.Combine(_environment.CreateTempDirectory(), "repo[1]");
        SolutionFiles.PlantThreeProjects(Path.Combine(root, "app"));
        string filter = SolutionFiles.PlantFilter(Path.Combine(root, "app"), "App.slnx");
        string entry = Path.Combine(root, "A", "Gone.cs");
        string belowTheDrive = entry[Path.GetPathRoot(entry)!.Length..].Replace('\\', '/');
        List<string>? inspectArguments = null;
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("empty-runs.json"), args => inspectArguments = [.. args]);
        ResharperTools tools = Tools();

        string result = await tools.InspectAsync([entry], solutionPath: filter, cancellationToken: Ct);

        inspectArguments.ShouldNotBeNull();
        inspectArguments.ShouldContain("--include=**/" + belowTheDrive);
        result.ShouldBe("No issues found.");
    }

    [Fact]
    public async Task InspectAsync_ABracketedPathOutsideTheSolutionDirectory_IsCalledMissing()
    {
        // Relative to the solution the path is without the bracket, so what jb is sent names one file.
        string root = Path.Combine(_environment.CreateTempDirectory(), "repo[1]");
        string solution = SolutionFiles.PlantThreeProjects(Path.Combine(root, "app"));
        List<string>? inspectArguments = null;
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("empty-runs.json"), args => inspectArguments = [.. args]);
        ResharperTools tools = Tools();

        string result = await tools.InspectAsync([Path.Combine(root, "A", "Gone.cs")], solutionPath: solution, cancellationToken: Ct);

        inspectArguments.ShouldNotBeNull();
        inspectArguments.ShouldContain("--include=../A/Gone.cs");
        result.ShouldStartWith("NOTE: 1 of the 1 files entry(s) named no file");
    }

    [Fact]
    public async Task InspectAsync_AnAbsoluteWildcardBelowADirectoryWithASemicolonInItsName_ReachesJbAsOnePattern()
    {
        // Split at the ";", the pieces would reach jb as two patterns, neither of them the one asked for.
        string root = Path.Combine(_environment.CreateTempDirectory(), "work;v2");
        string solution = SolutionFiles.PlantThreeProjects(root);
        List<string>? inspectArguments = null;
        JbStubs.AnswerAsHealthyJb(
            _processRunner,
            Fixtures.ReadSarif("empty-runs.json"),
            args => inspectArguments = [.. args]);
        ResharperTools tools = Tools();

        await tools.InspectAsync([Path.Combine(root, "A", "*.cs")], solutionPath: solution, cancellationToken: Ct);

        inspectArguments.ShouldNotBeNull();
        inspectArguments.ShouldContain("--include=A/*.cs");
    }

    [Fact]
    public async Task InspectAsync_AnAbsoluteWildcardWithAParentSegmentAfterAWildcard_IsRefusedBeforeAnyInspection()
    {
        // Relative to the solution the entry is every C# file the solution loads.
        string root = _environment.CreateTempDirectory();
        string solution = SolutionFiles.PlantThreeProjects(root);
        string entry = root + "/Missing*/../**/*.cs";
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("empty-runs.json"));
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() =>
            tools.InspectAsync([entry], solutionPath: solution, cancellationToken: Ct));

        exception.Message.ShouldBe(
            $"The files entry \"{entry}\" cannot be passed to jb exactly (it has a \"..\" after a wildcard): the pattern "
            + "jb would be given for it, \"**/*.cs\", could match files it does not name. Nothing was inspected or "
            + "cleaned up. Rewrite the entry or leave it out.");
        await _processRunner.DidNotReceive().AnyJbRunOf("inspectcode");
    }

    [Fact(Skip = "Windows reads a backslash as a separator, so no file name holds one.", SkipWhen = nameof(OnWindows))]
    public async Task InspectAsync_AFileWithABackslashInItsNameGivenByItsAbsolutePath_IsRefusedBeforeAnyInspection()
    {
        // Its pattern names the other file.
        string root = _environment.CreateTempDirectory();
        string solution = SolutionFiles.PlantThreeProjects(root);
        SolutionFiles.Plant(root, "A/src/A.cs");
        string entry = SolutionFiles.Plant(root, @"A/src\A.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("empty-runs.json"));
        ResharperTools tools = Tools();

        var exception = await Should.ThrowAsync<UserErrorException>(() =>
            tools.InspectAsync([entry], solutionPath: solution, cancellationToken: Ct));

        exception.Message.ShouldBe(
            $"The files entry \"{entry}\" cannot be passed to jb exactly (a \"\\\" in its path would reach jb as \"/\"): "
            + "the pattern jb would be given for it, \"A/src/A.cs\", could match files it does not name. Nothing was "
            + "inspected or cleaned up. Rewrite the entry or leave it out.");
        await _processRunner.DidNotReceive().AnyJbRunOf("inspectcode");
    }

    [Fact]
    public async Task InspectAsync_UnreadableSettings_LeadsWithAWarning()
    {
        // jb finishes a run without the settings it could not read and exits 0, so without the warning the
        // severities in force would read as the ones the file declares. The call still runs: a cleanup that
        // names no profile refuses on this file, and an inspection runs no profile.
        string settings = DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Unparseable());
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("inspect-sample.json"));
        ResharperTools tools = Tools();

        string result = await tools.InspectAsync(cancellationToken: Ct);

        // The reason between the two is an exception message, which the runtime words.
        result.ShouldStartWith($"WARNING: This server could not read the ReSharper settings file \"{settings}\" (");
        result.ShouldContain(
            "), so some or all of the settings that file declares may be missing from this result.\n\nFound 3 issue(s)");
    }

    [Fact]
    public async Task InspectAsync_MissingJbSettingsPathAndUnreadableSolutionSettings_WarnsOfBothInTheResponseAndTheReport()
    {
        // The report is read later without the response, and a clean one over settings that never applied would
        // read as a clean bill of health.
        string missing = Path.Combine(_environment.CurrentDirectory, "missing.DotSettings");
        _environment.SetVariable("JB_SETTINGS_PATH", missing);
        string settings = DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Unparseable());
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("empty-runs.json"));
        ResharperTools tools = Tools(_environment.CreateTempDirectory());

        string result = await tools.InspectAsync(report: InspectReport.Markdown, cancellationToken: Ct);

        string warnings =
            $"WARNING: JB_SETTINGS_PATH is set to \"{missing}\" but no such file exists, so the ReSharper settings it "
            + "names were not applied to this run.\n\n"
            + $"WARNING: This server could not read the ReSharper settings file \"{settings}\" (";
        const string rest = "), so some or all of the settings that file declares may be missing from this result.\n\n";
        string document = File.ReadAllText(ShouldNameAReportFile(result));
        result.ShouldStartWith(warnings);
        result.ShouldContain(rest + "FULL REPORT: no issues found");
        document.ShouldContain(" UTC\n\n" + warnings);
        document.ShouldEndWith(rest + "No issues found.");
    }

    [Fact]
    public async Task InspectAsync_JbSettingsPathNamesAMissingFile_LeadsWithAWarning()
    {
        // This one does reach inspect: the file the variable names reaches jb neither by flag
        // nor by its own discovery, so the severities it was supposed to carry are absent. On an empty
        // result especially, a bare "No issues found." would read as a clean bill of health for a scan
        // that ran unconfigured.
        string missing = Path.Combine(_environment.CurrentDirectory, "missing.DotSettings");
        _environment.SetVariable("JB_SETTINGS_PATH", missing);
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("empty-runs.json"));
        ResharperTools tools = Tools();

        string result = await tools.InspectAsync(cancellationToken: Ct);

        result.ShouldBe(
            $"WARNING: JB_SETTINGS_PATH is set to \"{missing}\" but no such file exists, so the ReSharper "
            + "settings it names were not applied to this run.\n\n"
            + "No issues found.");
    }

    [Fact]
    public async Task InspectAsync_SolutionAndProjectLayersDisagree_LeavesSettingsDiscoveryToJb()
    {
        // A tree where the project layer narrows a rule the solution layer reports: on a direct
        // jb run ProjectShared outranks SolutionShared, so the project's DO_NOT_SHOW wins. Passing the
        // solution file as --settings would re-mount it as a Custom layer above the project layer and
        // resurrect every finding the project scoped away.
        DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.SettingSeverity("MethodHasAsyncOverload", "WARNING"));
        SolutionFiles.Plant(_environment.CurrentDirectory, "Proj/Proj.csproj");
        SolutionFiles.Plant(_environment.CurrentDirectory, "Proj/Proj.csproj.DotSettings", DotSettingsFixtures.SettingSeverity("MethodHasAsyncOverload", "DO_NOT_SHOW"));
        List<string>? inspectArguments = null;
        JbStubs.AnswerAsHealthyJb(
            _processRunner,
            Fixtures.ReadSarif("empty-runs.json"),
            args => inspectArguments = [.. args]);
        ResharperTools tools = Tools();

        await tools.InspectAsync(cancellationToken: Ct);

        // No --settings: the pin that the project layer is left able to win.
        inspectArguments.ShouldNotBeNull();
        inspectArguments.ShouldNotContain(argument => argument.StartsWith("--settings", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InspectAsync_AFilesEntryThatNamesNoFile_NamesItAndStillReturns()
    {
        // Inspect is read-only, and a files scope buys no time, so failing the call would charge a
        // full second run for what a note gives away free. Without the note the result is bare, and the scan
        // silently covers less than asked.
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("empty-runs.json"));
        ResharperTools tools = Tools();

        string result = await tools.InspectAsync(["src/Typo.cs"], cancellationToken: Ct);

        result.ShouldStartWith("NOTE: 1 of the 1 files entry(s) named no file under the solution root");
        result.ShouldContain("\"src/Typo.cs\"");
        result.ShouldEndWith("No issues found.");
    }

    [Fact]
    public async Task InspectAsync_APartialScope_ReportsTheFindingsAndTheEntryThatMatchedNothing()
    {
        // The case jb reports on in no release: one entry matches, jb exits 0 with its findings,
        // and nothing anywhere mentions the other. The all-miss case fails loudly on a current jb; this one
        // never has.
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        List<string>? inspectArguments = null;
        JbStubs.AnswerAsHealthyJb(
            _processRunner,
            Fixtures.ReadSarif("inspect-sample.json"),
            args => inspectArguments = [.. args]);
        ResharperTools tools = Tools();

        string result = await tools.InspectAsync(["src/A.cs", "src/Typo.cs"], cancellationToken: Ct);

        // Both entries still reach jb, which is the one that can judge them, and the findings come
        // back under a note naming only the entry this server could rule out.
        inspectArguments.ShouldNotBeNull();
        inspectArguments.ShouldContain("--include=src/A.cs;src/Typo.cs");
        result.ShouldStartWith("NOTE: 1 of the 2 files entry(s) named no file");
        result.ShouldContain("\"src/Typo.cs\"");
        result.ShouldContain("Found 3 issue(s)");
    }

    [Fact]
    public async Task InspectAsync_AScopeThatAllResolves_IsByteIdenticalToTheRunWithoutTheNote()
    {
        // The default-path pin. The scope note may not move a byte of what a well-formed scoped
        // call already gets, which is what makes it free to add.
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("inspect-sample.json"));
        ResharperTools tools = Tools();

        string scoped = await tools.InspectAsync(["src/A.cs"], cancellationToken: Ct);
        string wildcard = await tools.InspectAsync(["src/**/*.cs"], cancellationToken: Ct);
        string unscoped = await tools.InspectAsync(cancellationToken: Ct);

        scoped.ShouldBe(unscoped);
        wildcard.ShouldBe(unscoped);
    }

    [Fact]
    public async Task InspectAsync_AMissingScopeEntryAndCompilationErrors_ReadsScopeBeforeResults()
    {
        // The preamble block reads before-the-run, then the run's scope, then how to read the
        // results. A scope entry that was never inspected is a fact about the run, so it comes above a note
        // about what came back.
        string cacheHome = _environment.CreateTempDirectory();
        _environment.SetVariable("JB_CACHE_HOME", cacheHome);
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("inspect-phantom-errors.json"));
        ResharperTools tools = Tools();

        string result = await tools.InspectAsync(["src/Typo.cs"], cancellationToken: Ct);

        result.ShouldContainInOrder("files entry(s) named no file", "are compilation errors");
    }

    [Fact]
    public async Task InspectAsync_ResultCarriesCompilationErrors_LeadsWithTheStaleCacheNote()
    {
        // Phantom compilation errors reaching a real tool result: the note has to be joined onto the
        // banner inside the tool method, or it exists and nobody ever sees it.
        string cacheHome = _environment.CreateTempDirectory();
        _environment.SetVariable("JB_CACHE_HOME", cacheHome);
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("inspect-phantom-errors.json"));
        ResharperTools tools = Tools();

        string result = await tools.InspectAsync(cancellationToken: Ct);

        // The discriminator, the cures, the version the locator resolved, and the resolved cache home
        // the caller could not derive.
        result.ShouldStartWith("NOTE: 2 of these issue(s) are compilation errors (`.CSharpErrors`).");
        result.ShouldContain("Build the solution first");
        result.ShouldContain($"If this jb ({JbStubs.Version}) predates the project's C# version");
        result.ShouldContain(ResharperTools.ResetCacheToolName);
        result.ShouldContain($"under \"{cacheHome}\"");
        result.ShouldContain("Found 3 issue(s) across 2 file(s)");
    }

    [Fact]
    public async Task InspectAsync_CompilationErrorsAndASqueezedBudget_KeepsTheNoteDownToMinimal()
    {
        // The case the note exists for is a wall of phantom errors, which is the result too big to
        // render in full. Charging the note to the budget before rendering is what makes it survive
        // every reduction step instead of vanishing at the level that fires.
        _environment.SetVariable("MAX_MCP_OUTPUT_TOKENS", "300"); // 750 characters
        string cacheHome = _environment.CreateTempDirectory();
        _environment.SetVariable("JB_CACHE_HOME", cacheHome);
        JbStubs.AnswerAsHealthyJb(_processRunner, ManyIssuesSarif(200));
        ResharperTools tools = Tools();

        string result = await tools.InspectAsync(cancellationToken: Ct);

        // Reduced all the way to the one-liner with the note whole, both ends of it. At a budget this
        // small ResponseTruncator's MinimumBodyChars floor engages and the pair can run a few characters over
        // the cap; that is the backstop's business, and it cuts from the tail, so the note is the last thing
        // that could ever be lost.
        result.ShouldStartWith("NOTE: 1 of these issue(s) are compilation errors");
        result.ShouldContain("See the resharper://guides/setup resource.");
        result.ShouldContain("totals, severity counts, and the top rules only.");
        result.ShouldContain("Found 201 issue(s) across 201 file(s)");
    }

    // The report and detail parameters are internal enums too, so every case below is a Fact with the value
    // as a body literal.
    [Fact]
    public async Task InspectAsync_NoReportAsked_WritesNothingAndReturnsWhatItAlwaysDid()
    {
        // The default. Nothing about a response without the parameter may change, which is what
        // makes the report free for every caller that does not want one.
        string reportRoot = _environment.CreateTempDirectory();
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("inspect-sample.json"));
        ResharperTools tools = Tools(reportRoot);

        string result = await tools.InspectAsync(cancellationToken: Ct);

        result.ShouldStartWith("Found 3 issue(s)");
        result.ShouldNotContain("FULL REPORT");
        Directory.Exists(Path.Combine(reportRoot, InspectReportWriter.ReportsDirectoryName)).ShouldBeFalse();
    }

    [Fact]
    public async Task InspectAsync_ReportMarkdown_NamesAFileCarryingTheRunAndEveryMessage()
    {
        // Arrange
        string reportRoot = _environment.CreateTempDirectory();
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("inspect-sample.json"));
        ResharperTools tools = Tools(reportRoot);

        // Act
        string result = await tools.InspectAsync(severity: InspectSeverity.Suggestion, report: InspectReport.Markdown, cancellationToken: Ct);

        // Assert — the note leads, and the path it names holds the provenance a file read later cannot
        // reconstruct plus the Full listing.
        result.ShouldStartWith("FULL REPORT: all 3 issue(s)");
        string reportPath = ShouldNameAReportFile(result);
        string document = File.ReadAllText(reportPath);
        document.ShouldStartWith("# ReSharper inspection report\n");
        document.ShouldContain("- Minimum severity: SUGGESTION");
        document.ShouldContain("- Scope: whole solution");
        document.ShouldContain("Found 3 issue(s)");

        // Every level opens with the count, so only the messages show the listing is the Full one.
        document.ShouldContain("Using directive is not required by the code and can be safely removed");
        document.ShouldContain("Field 'unusedField' is never used");
        document.ShouldContain("Method 'Total' is never used");
    }

    [Fact]
    public async Task InspectAsync_ReportMarkdownAndNothingFound_StillWritesTheFile()
    {
        // "a report was asked for, so the response names a file that exists" is a contract a caller
        // can script against; one that sometimes yields no file is not.
        string reportRoot = _environment.CreateTempDirectory();
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("empty-runs.json"));
        ResharperTools tools = Tools(reportRoot);

        string result = await tools.InspectAsync(report: InspectReport.Markdown, cancellationToken: Ct);

        // The file is named without claiming the response was reduced to fit a budget, since there
        // is no listing for it to hold more of. What it carries is the provenance header: a dated clean bill
        // of health for this solution at this severity over this scope.
        result.ShouldStartWith("FULL REPORT: no issues found; the run and its scope were written to");
        result.ShouldEndWith("No issues found.");
        string document = File.ReadAllText(ShouldNameAReportFile(result));
        document.ShouldContain("No issues found.");
        document.ShouldContain("- Scope: whole solution");
    }

    [Fact]
    public async Task InspectAsync_ReportOverAScopeWithAMissingEntry_NamesItApartFromTheScope()
    {
        // The response leads with a note naming the entry, and the file is read later without it: listed as
        // scope, the entry would read as covered by the clean result below it.
        SolutionFiles.Plant(_environment.CurrentDirectory, "src/A.cs");
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("empty-runs.json"));
        ResharperTools tools = Tools(_environment.CreateTempDirectory());

        string result = await tools.InspectAsync(["src/A.cs", "src/Typo.cs"], report: InspectReport.Markdown, cancellationToken: Ct);

        string document = File.ReadAllText(ShouldNameAReportFile(result));
        document.ShouldContain("- Scope: src/A.cs\n- Named no file before the run: \"src/Typo.cs\"\n- Generated: ");
        document.ShouldEndWith("No issues found.");
    }

    [Fact]
    public async Task InspectAsync_ReportOverAScopeThatNamedNoFileAtAll_DoesNotCallItTheWholeSolution()
    {
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("empty-runs.json"));
        ResharperTools tools = Tools(_environment.CreateTempDirectory());

        string result = await tools.InspectAsync(["src/Typo.cs"], report: InspectReport.Markdown, cancellationToken: Ct);

        string document = File.ReadAllText(ShouldNameAReportFile(result));
        document.ShouldContain("- Scope: none of the files entries named a file before the run\n");
        document.ShouldNotContain("whole solution");
    }

    [Fact]
    public async Task InspectAsync_ReportMarkdownAndASqueezedBudget_KeepsTheNoteAndHoldsWhatTheResponseDropped()
    {
        // The case the parameter exists for. The response is reduced to the one-liner while the
        // file keeps every finding, and the note naming that file has to survive the whole ladder or it
        // vanishes when it matters.
        _environment.SetVariable("MAX_MCP_OUTPUT_TOKENS", "300"); // 750 characters
        string reportRoot = _environment.CreateTempDirectory();
        JbStubs.AnswerAsHealthyJb(_processRunner, ManyIssuesSarif(200));
        ResharperTools tools = Tools(reportRoot);

        string result = await tools.InspectAsync(report: InspectReport.Markdown, cancellationToken: Ct);

        // This SARIF also trips the compilation-error note, so both preambles are present and the
        // report note is the last of them, sitting immediately above the listing it refers to.
        result.ShouldStartWith("NOTE: 1 of these issue(s) are compilation errors");
        result.ShouldContain("FULL REPORT: all 201 issue(s)");
        result.ShouldContainInOrder("FULL REPORT", "Found 201 issue(s)");
        result.ShouldContain("totals, severity counts, and the top rules only.");

        // Having written the file, the reduction note does not go on to suggest writing one.
        result.ShouldNotContain(IssueMarkdownFormatter.FullReportHint);

        string document = File.ReadAllText(ShouldNameAReportFile(result));
        document.ShouldContain("File000.cs");
        document.ShouldContain("File199.cs");
        result.ShouldNotContain("File199.cs"); // the response could not carry what the file does
    }

    [Fact]
    public async Task InspectAsync_DetailLowOnAResultThatFitsAtFull_ReturnsTheRollupAndSaysItWasAskedFor()
    {
        // 3 issues render at Full well inside the default 25,000-character budget, so nothing
        // about this response is the budget's doing.
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("inspect-sample.json"));
        ResharperTools tools = Tools();

        string result = await tools.InspectAsync(detail: InspectDetail.Low, cancellationToken: Ct);

        // The rollup, under a note that does not blame a limit nothing came near, and without the
        // remedy that would tell a caller to do what it just did.
        result.ShouldContain("By rule (");
        result.ShouldContain("By file (");
        result.ShouldContain("Rendered at the requested detail level Low");
        result.ShouldNotContain("character limit");
        result.ShouldNotContain(IssueMarkdownFormatter.NarrowingHint);
    }

    [Fact]
    public async Task InspectAsync_DetailLowAndABudgetTooSmallForIt_StepsBelowTheCapAndNamesTheLimit()
    {
        // A cap is not a floor. 201 issues do not roll up inside 750 characters, so the ladder
        // keeps stepping and the note has to stop claiming the level was the caller's choice.
        _environment.SetVariable("MAX_MCP_OUTPUT_TOKENS", "300"); // 750 characters
        JbStubs.AnswerAsHealthyJb(_processRunner, ManyIssuesSarif(200));
        ResharperTools tools = Tools();

        string result = await tools.InspectAsync(detail: InspectDetail.Low, cancellationToken: Ct);

        // Below the cap the budget decided, so both the limit and the narrowing remedy come back.
        result.ShouldContain("Output exceeded the");
        result.ShouldContain("Reduced to Minimal");
        result.ShouldContain(IssueMarkdownFormatter.NarrowingHint);
    }

    [Fact]
    public async Task InspectAsync_DetailFull_IsByteIdenticalToTheCallThatPassesNoDetail()
    {
        // The default-path pin. The detail parameter may not move a byte of what a caller that omits
        // it gets, which is what makes it free to add.
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("inspect-sample.json"));
        ResharperTools tools = Tools();

        string withoutDetail = await tools.InspectAsync(cancellationToken: Ct);
        string withFull = await tools.InspectAsync(detail: InspectDetail.Full, cancellationToken: Ct);

        withFull.ShouldBe(withoutDetail);
        withFull.ShouldNotContain("--- DETAIL REDUCED ---");
    }

    [Fact]
    public async Task InspectAsync_EveryDetailValue_SettlesAtTheLevelItNames()
    {
        // A 3-issue result fits at every level, so where a response lands is the parameter's
        // doing alone. The note is asserted against the enum member's own name, which is also what pins
        // the tool-facing enum and the formatting ladder to the same spellings. Full is the no-cap
        // default and comes back verbatim with nothing to announce, which DetailFull_IsByteIdentical pins.
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("inspect-sample.json"));
        ResharperTools tools = Tools();
        IEnumerable<InspectDetail> cappingDetails = Enum.GetValues<InspectDetail>()
            .Where(detail => detail != InspectDetail.Full);

        foreach (InspectDetail detail in cappingDetails)
        {
            string result = await tools.InspectAsync(detail: detail, cancellationToken: Ct);

            result.ShouldContain($"Rendered at the requested detail level {detail}");
        }
    }

    [Fact]
    public async Task InspectAsync_DetailMinimalAndReportMarkdown_AnswersInOneLineAndFilesEveryFinding()
    {
        // The composition the pair exists for, and the survey-a-legacy-solution case in one
        // call: a cheap verdict in the response while every finding stays reachable in the file. Neither
        // parameter delivers it alone.
        string reportRoot = _environment.CreateTempDirectory();
        JbStubs.AnswerAsHealthyJb(_processRunner, ManyIssuesSarif(200));
        ResharperTools tools = Tools(reportRoot);

        string result = await tools.InspectAsync(
            report: InspectReport.Markdown, detail: InspectDetail.Minimal, cancellationToken: Ct);

        // The one-liner, at a level the response says was asked for rather than forced.
        result.ShouldContain("Rendered at the requested detail level Minimal");
        result.ShouldContain("Found 201 issue(s) across 201 file(s).");
        result.ShouldNotContain("File199.cs");

        // Neither remedy fires: a report was written, and the caller chose this level.
        result.ShouldNotContain(IssueMarkdownFormatter.FullReportHint);
        result.ShouldNotContain(IssueMarkdownFormatter.NarrowingHint);

        string document = File.ReadAllText(ShouldNameAReportFile(result));
        document.ShouldContain("File000.cs");
        document.ShouldContain("File199.cs");
    }

    [Fact]
    public async Task InspectAsync_ReportThatCannotBeWritten_LeadsWithTheWarningAndStillOffersAReport()
    {
        // A file where the reports directory belongs makes the write fail. The call asked for Minimal, so the
        // only remedy the note can carry is the report, and a failed write must not read as one already written.
        string reportRoot = _environment.CreateTempDirectory();
        File.WriteAllText(Path.Combine(reportRoot, InspectReportWriter.ReportsDirectoryName), "not a directory");
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("inspect-sample.json"));
        ResharperTools tools = Tools(reportRoot);

        string result = await tools.InspectAsync(
            report: InspectReport.Markdown, detail: InspectDetail.Minimal, cancellationToken: Ct);

        result.ShouldStartWith("WARNING: the full report could not be written to \"");
        result.ShouldEndWith(
            "Found 3 issue(s) across 2 file(s). 2 WARNING, 1 SUGGESTION. Top rules: `RedundantUsingDirective` x1, "
            + "`UnusedField.Compiler` x1, `UnusedMember.Global` x1.\n\n--- DETAIL REDUCED ---\n"
            + "Rendered at the requested detail level Minimal: totals, severity counts, and the top rules only. "
            + IssueMarkdownFormatter.FullReportHint);
    }

    [Fact]
    public async Task InspectAsync_DetailMinimalAndNothingFound_ReturnsOnlyTheOneLine()
    {
        // A zero-issue run at a capped level. The formatter answers "No issues found." at every
        // level, so passing detail reduces nothing, and a note here would describe a collapse of a listing that
        // never existed and offer a report file for findings there are none of.
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("empty-runs.json"));
        ResharperTools tools = Tools();

        string result = await tools.InspectAsync(detail: InspectDetail.Minimal, cancellationToken: Ct);

        result.ShouldBe("No issues found.");
    }

    [Fact]
    public async Task InspectAsync_DetailMinimalReportAndNothingFound_NamesTheFileAndNothingElse()
    {
        // The same run with a report asked for. The file is still written and still named; what
        // goes is the claim that the listing below was rendered to fit a budget.
        string reportRoot = _environment.CreateTempDirectory();
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("empty-runs.json"));
        ResharperTools tools = Tools(reportRoot);

        string result = await tools.InspectAsync(
            report: InspectReport.Markdown, detail: InspectDetail.Minimal, cancellationToken: Ct);

        result.ShouldStartWith("FULL REPORT: no issues found; the run and its scope were written to");
        result.ShouldEndWith("No issues found.");
        result.ShouldNotContain("--- DETAIL REDUCED ---");
        ShouldNameAReportFile(result);
    }

    [Fact]
    public async Task InspectAsync_ReportThroughASolutionFilter_NamesTheFilterInItsHeaderAndItsFileName()
    {
        // The findings are those of the projects the filter loads, so a report naming the solution would claim
        // more than was analysed.
        string solutionPath = _environment.PlantSolution("Filtered.sln");
        string filter = SolutionFiles.PlantFilter(_environment.CreateTempDirectory(), solutionPath, "Team.slnf");
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("inspect-sample.json"));
        ResharperTools tools = Tools(_environment.CreateTempDirectory());

        string result = await tools.InspectAsync(report: InspectReport.Markdown, solutionPath: filter, cancellationToken: Ct);

        string report = ShouldNameAReportFile(result);
        Path.GetFileName(report).ShouldStartWith("Team-inspect-");
        File.ReadAllText(report).ShouldContain($"- Solution: {filter}\n");
    }

    [Fact]
    public async Task InspectAsync_DetailValueThatIsNoMember_FailsBeforeSpendingAJbRun()
    {
        // Unreachable through the binder, which rejects anything not a member by name. It is
        // reachable by a member added to InspectDetail and not to the mapping, and the reason the two enums
        // are mapped by hand is that such a gap must not silently resolve to a plausible-looking level.
        JbStubs.AnswerAsHealthyJb(_processRunner, Fixtures.ReadSarif("inspect-sample.json"));
        ResharperTools tools = Tools();

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => tools.InspectAsync(detail: (InspectDetail)99, cancellationToken: Ct));

        // And it fails ahead of the analysis, so a bad argument never costs the minutes a run does.
        await _processRunner.DidNotReceive().AnyJbRunOf("inspectcode");
    }

    [Fact]
    public async Task InspectAsync_SolutionPathThatDoesNotExist_StillFails()
    {
        // The relaxation is the reset's alone. An analysis tool handed a path with no file on it
        // has nothing to analyse, and letting it through would trade a clear error for a jb failure.
        using FakeEnvironment environment = new();
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = ToolHarness.Build(_processRunner, environment);
        string missing = environment.CreateSolutionPath("Gone.sln");

        var exception = await Should.ThrowAsync<UserErrorException>(() => tools.InspectAsync(solutionPath: missing, cancellationToken: Ct));

        exception.Message.ShouldBe($"Specified solution path \"{missing}\" does not exist.");
    }

    [Fact]
    public async Task InspectAsync_NoSolutionInWorkingDirectory_ThrowsUserErrorMentioningJbSolutionPath()
    {
        // The working directory is an empty temp dir, so discovery finds no solution.
        using FakeEnvironment environment = new();
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = ToolHarness.Build(_processRunner, environment);

        var exception = await Should.ThrowAsync<UserErrorException>(() => tools.InspectAsync(cancellationToken: Ct));

        exception.Message.ShouldContain("JB_SOLUTION_PATH");
    }

    /// <summary>Builds the tool methods over this class's environment and process runner.</summary>
    private ResharperTools Tools(string? reportRoot = null)
    {
        return ToolHarness.Build(_processRunner, _environment, reportRoot);
    }

    /// <summary>
    ///     Returns a SARIF document with one compilation error and <paramref name="warnings" /> ordinary warnings,
    ///     each in its own long-pathed file, so the issue listing cannot fit a squeezed budget at any level above
    ///     Minimal.
    /// </summary>
    /// <remarks>
    ///     Generated rather than a fixture: the only thing that matters about it is its size, and a JSON file of
    ///     hundreds of results would be unreadable to a maintainer.
    /// </remarks>
    private static string ManyIssuesSarif(int warnings)
    {
        List<object> results =
        [
            Result("CSharpErrors", "error", "Cannot resolve symbol 'DllPath'", "src/very/long/path/to/Consumer.cs", 12)
        ];

        for (var i = 0; i < warnings; i++)
            results.Add(Result(
                "RedundantUsingDirective", "warning", "Using directive is not required by the code",
                $"src/very/long/path/to/generated/File{i:D3}.cs", i + 1));

        return JsonSerializer.Serialize(new { version = "2.1.0", runs = new[] { new { results } } });

        static object Result(string ruleId, string level, string message, string path, int line)
        {
            return new
            {
                ruleId,
                level,
                message = new { text = message },
                locations = new[]
                {
                    new
                    {
                        physicalLocation = new
                        {
                            artifactLocation = new { uri = $"file:///C:/work/AppSample/{path}" },
                            region = new { startLine = line }
                        }
                    }
                }
            };
        }
    }

    /// <summary>
    ///     Reads the report path out of the response's preamble, the way an agent would, and asserts the file is
    ///     there.
    /// </summary>
    /// <remarks>
    ///     Anchored on the report note's own wording rather than on the first quotation mark in the response:
    ///     the compilation-error note leads when it applies, and it quotes the cache home.
    /// </remarks>
    private static string ShouldNameAReportFile(string result)
    {
        const string anchor = "written to \"";
        result.ShouldContain(anchor);
        int start = result.IndexOf(anchor, StringComparison.Ordinal) + anchor.Length;
        int end = result.IndexOf('"', start);
        end.ShouldBeGreaterThan(start, $"no closing quote after the report path in:\n{result}");

        string path = result[start..end];
        File.Exists(path).ShouldBeTrue($"the response names \"{path}\", which does not exist");
        return path;
    }
}