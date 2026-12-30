using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Formatting;
using Zphil.ReSharperCli.Infrastructure;
using Zphil.ReSharperCli.Sarif;
using Zphil.ReSharperCli.Services;
using Zphil.ReSharperCli.Tests.TestSupport;
using Zphil.ReSharperCli.Tools;

namespace Zphil.ReSharperCli.Tests.Contract;

/// <summary>Checks what this server assumes about <c>jb</c> against a real one.</summary>
/// <remarks>
///     <para>
///         No other test in the suite runs a real <c>jb</c>: they run against recorded SARIF or a double, so
///         JetBrains could change any of these behaviours and the build would stay green.
///     </para>
///     <para>
///         Two tiers. A hard-tier test turns the run red, because it pins a behaviour without which the server
///         stops working. <see cref="SoftContracts_AreReportedRatherThanAsserted" /> reports rather than
///         asserts, because the code degrades safely on every surface it watches, and a red build for one of
///         those would be a false alarm.
///     </para>
///     <para>
///         Every check drives the product's own code rather than a re-spelling of it: a test that hardcoded
///         its own <c>jb</c> argument list would drift from <see cref="InspectService" /> and stop testing it.
///     </para>
///     <para>
///         Gated behind the <c>JbContract</c> trait, so <c>ci.yml</c> keeps the every-PR suite offline, and
///         behind <see cref="JbIsInstalled" />, so the unfiltered <c>dotnet test</c> the release workflow runs
///         on a machine with no <c>jb</c> reports these as skipped rather than failing the release.
///     </para>
/// </remarks>
[Trait("Category", "JbContract")]
public sealed class JbContractTests(JbContractFixture fixture, ITestOutputHelper output)
    : IClassFixture<JbContractFixture>
{
    private const string NoJb =
        "Requires the JetBrains ReSharper command-line tools: dotnet tool install -g JetBrains.ReSharper.GlobalTools";

    private const string VersionPrefix = "Version:";

    /// <summary>The severity labels <see cref="SarifParser.MapSeverity" /> knows how to produce.</summary>
    /// <remarks>
    ///     Derived from <see cref="InspectSeverity" /> rather than re-spelled, so a tier added to the product does
    ///     not reach this watcher as false "unmapped level" drift.
    /// </remarks>
    private static readonly string[] MappedSeverities =
        Enum.GetValues<InspectSeverity>().Select(severity => severity.ToJbToken()).ToArray();

    /// <summary>
    ///     Gets <see cref="JbContractFixture.IsInstalled" /> on the test class, for <c>SkipUnless</c> to read.
    /// </summary>
    public static bool JbIsInstalled => JbContractFixture.IsInstalled;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(Skip = NoJb, SkipUnless = nameof(JbIsInstalled))]
    public void VersionProbe_PrintsTheVersionLineJbLocatorParses()
    {
        ProcessResult probe = JbContractFixture.VersionProbe;
        List<string> versions = VersionLineValues();

        // JbLocator reads the version off a line starting "Version:", falling back to the whole
        // trimmed output. The fallback would swallow a banner reshuffle silently, reporting a paragraph as a
        // version number, so the line itself is what gets pinned.
        probe.ExitCode.ShouldBe(0);
        versions.ShouldNotBeEmpty();
        versions.ShouldAllBe(version => version.Length > 0);
    }

    [Fact(Skip = NoJb, SkipUnless = nameof(JbIsInstalled))]
    public void JbLocator_ResolvesTheVersionTheProbePrinted()
    {
        JbInstallation installation = fixture.Installation;

        // The discovery path a real call takes lands on the same jb, and reads the same version out
        // of it. An empty version here is how a candidate that "worked" but said nothing would look, and a
        // version that is not the banner's "Version:" line is how the whole-output fallback would.
        installation.ExecutablePath.ShouldNotBeNullOrWhiteSpace();
        installation.Version.ShouldNotBeNullOrWhiteSpace();
        List<string> versions = VersionLineValues();
        versions.ShouldNotBeEmpty();
        installation.Version.ShouldBe(versions[0]);
    }

    [Fact(Skip = NoJb, SkipUnless = nameof(JbIsInstalled))]
    public void InspectArguments_AreAcceptedInFull()
    {
        // InspectService.RunAsync raises a non-zero exit through JbRunner and a missing output file
        // itself, so a report that parsed at all is every flag in the argument list being accepted together.
        fixture.Issues.ShouldNotBeEmpty();

        // And the settings axis that decides whether --settings rides the command line at all: the fixture
        // declares a solution-level .DotSettings, which jb mounts itself, so the flag must stay off.
        fixture.Config.SettingsPath.ShouldNotBeNull();
        fixture.Config.SettingsPathIsCustomLayer.ShouldBeFalse();
        fixture.Config.Warnings.ShouldBe(new ConfigWarnings(null));
        fixture.Config.CleanupProfileFailure.ShouldBeNull();
    }

    [Fact(Skip = NoJb, SkipUnless = nameof(JbIsInstalled))]
    public void Sarif_YieldsIssuesTheFormatterCanPointAt()
    {
        IReadOnlyList<InspectIssue> issues = fixture.Issues;

        // The shape every consumer downstream of SarifParser assumes: a rule id to name, a file that
        // is rooted (the --absolute-paths contract) and still on disk, and a line to jump to. A URI scheme
        // change or a switch to relative paths would land here rather than as an agent opening nothing.
        issues.ShouldNotBeEmpty();
        issues.ShouldAllBe(issue => issue.RuleId.Length > 0);
        issues.ShouldAllBe(issue => Path.IsPathRooted(issue.File));
        issues.ShouldAllBe(issue => File.Exists(issue.File));
        issues.ShouldContain(issue => issue.Line > 0);
    }

    [Fact(Skip = NoJb, SkipUnless = nameof(JbIsInstalled))]
    public void SeverityToken_WidensTheReportRatherThanSelectingOneTier()
    {
        int suggestions = CountOf(InspectSeverity.Suggestion.ToJbToken());
        int warnings = CountOf(InspectSeverity.Warning.ToJbToken());

        // --severity=SUGGESTION is a floor, not an exact match: warnings have to come back with the
        // suggestions. If it ever became an exact filter, `severity: "Suggestion"` would silently stop
        // reporting the tier callers care most about.
        suggestions.ShouldBeGreaterThan(0);
        warnings.ShouldBeGreaterThan(0);
        suggestions.ShouldBeGreaterThanOrEqualTo(warnings);
    }

    [Fact(Skip = NoJb, SkipUnless = nameof(JbIsInstalled))]
    public void CleanupWithTheBuiltInProfile_RewritesTheFile()
    {
        CleanupRun run = fixture.BuiltInProfileCleanup;

        // The profile literal this server falls back to is still one jb knows. An unknown profile is
        // a non-zero exit, which CleanupService restates as a failed pass, so this failing red is the whole
        // default path being gone.
        run.Outcome.Profile.ShouldBe(CleanupService.DefaultProfile);
        run.ShouldHaveRewrittenTheFile();
        run.Outcome.Entries.ShouldHaveSingleItem().Status.ShouldBe(CleanupFileStatus.Changed);
    }

    [Fact(Skip = NoJb, SkipUnless = nameof(JbIsInstalled))]
    public void CleanupWithTheSolutionsDeclaredProfile_RewritesTheFile()
    {
        // The declared profile end to end, from the fixture's .DotSettings to a pass jb accepted. jb
        // never reads SilentCleanupProfile itself, so this is the only thing making a repo's declared narrowing
        // apply to a call that named no profile.
        fixture.Config.CleanupProfile.ShouldBe(JbContractFixture.DeclaredProfile);
        fixture.DeclaredProfileCleanup.Outcome.Profile.ShouldBe(JbContractFixture.DeclaredProfile);
        fixture.DeclaredProfileCleanup.ShouldHaveRewrittenTheFile();
    }

    [Fact(Skip = NoJb, SkipUnless = nameof(JbIsInstalled))]
    public void IncludePattern_TranslatedFromAnAbsolutePath_Matches()
    {
        // The entry the solution-wide pass was given, which is the form an agent tends to send.
        string absolute = Path.Combine(fixture.Config.SolutionDirectory, JbContractFixture.MisformattedFileName);

        string pattern = FilePathList.ToIncludePattern(absolute, fixture.Config.SolutionDirectory);

        // The translation still produces the spelling jb matches against the solution model, and the
        // file it named was rewritten. Its own report echoes the caller's absolute path back untranslated,
        // which is the half a unit test cannot check.
        pattern.ShouldBe("Misformatted.cs");
        fixture.SolutionWideCleanup.Outcome.Entries.ShouldHaveSingleItem().Display.ShouldBe(absolute);
        fixture.SolutionWideCleanup.ShouldHaveRewrittenTheFile();
    }

    [Fact(Skip = NoJb, SkipUnless = nameof(JbIsInstalled))]
    public void CleanupThroughTheServersFilter_RewritesWhatTheWholeSolutionDoes()
    {
        CleanupRun filtered = fixture.DeclaredProfileCleanup;
        string solutionWide = fixture.SolutionWideCleanup.Evidence.AfterPass.Text
                              ?? throw new InvalidOperationException(fixture.SolutionWideCleanup.Describe());

        IReadOnlyList<string> filterProjects = SolutionFilterProjects(fixture.FilterPath);

        // The filter left the second project out, and jb still found the file through it, by the
        // anchored include spelling, and rewrote it to the same text a solution-wide pass does.
        filterProjects.ShouldBe(["ContractFixture.csproj"]);
        filtered.ShouldHaveRewrittenTheFile();
        filtered.Evidence.AfterPass.Text.ShouldBe(solutionWide, filtered.Describe());
    }

    [Fact(Skip = NoJb, SkipUnless = nameof(JbIsInstalled))]
    public void CleanupOfAFileAnotherProjectLinks_LoadsTheWholeSolution()
    {
        LinkedUsingProbe probe = fixture.LinkedUsing;

        // Whatever jb makes of the file in one context, the server never narrows it to one.
        probe.SolutionWideBecause.ShouldBe(
            "\"Owner/Shared.cs\": Linker/Linker.csproj may compile it too, through Compile Include \"../Owner/Shared.cs\"");
    }

    [Fact(Skip = NoJb, SkipUnless = nameof(JbIsInstalled))]
    public void CleanupThroughAFilterInAnotherDirectory_AppliesTheSolutionsSettings()
    {
        string? filtered = fixture.DeclaredProfileCleanup.Evidence.AfterPass.Text;

        // The brace style is declared only in the solution's .DotSettings, beside the solution rather
        // than beside the filter, so jb mounted that file through the filter's solution.path.
        Path.GetDirectoryName(fixture.FilterPath).ShouldNotBe(fixture.Config.SolutionDirectory);
        filtered.ShouldNotBeNull(fixture.DeclaredProfileCleanup.Describe());
        filtered.ShouldContain("internal class Misformatted {", fixture.DeclaredProfileCleanup.Describe());
    }

    [Fact(Skip = NoJb, SkipUnless = nameof(JbIsInstalled))]
    public async Task ToolsCall_Inspect_ReturnsIssuesNamingAFixtureFile()
    {
        // The production DI graph over the real process seam, so a real jb run reaches an MCP client
        // end to end. Declared ahead of the harness so it is disposed after it: closing the job while jb was
        // still in it would kill the run this is measuring.
        using ChildProcessLifetime childLifetime = new(new SystemEnvironment(), NullLogger<ChildProcessLifetime>.Instance);
        await using McpPipelineHarness harness = await McpPipelineHarness.StartAsync(
            Ct,
            arrange: (environment, _) =>
            {
                environment.HomeDirectory = new SystemEnvironment().HomeDirectory;
                environment.SetVariable("JB_SOLUTION_PATH", fixture.SolutionPath);
                environment.SetVariable("JB_CACHE_HOME", fixture.CacheHome);
            },
            processRunner: new ProcessRunner(childLifetime, NullLogger<ProcessRunner>.Instance));

        CallToolResult result = await harness.Client.CallToolAsync(
            ResharperTools.InspectToolName, cancellationToken: Ct);

        // Everything the other checks assert one layer at a time has to hold at once for this call to succeed.
        string text = result.ShouldHaveSucceeded();
        text.ShouldContain("Unused.cs");
        harness.Logs.Warnings.ShouldBeEmpty();
    }

    /// <summary>The soft tier: the surfaces the server degrades safely on.</summary>
    /// <remarks>A drifted surface is a finding in the report, never a failure.</remarks>
    [Fact(Skip = NoJb, SkipUnless = nameof(JbIsInstalled))]
    public async Task SoftContracts_AreReportedRatherThanAsserted()
    {
        // The one hard assertion, and the reason it is here: without it a broken fixture would report an
        // empty finding list, which reads the same as a clean bill of health.
        fixture.Issues.ShouldNotBeEmpty();

        List<string> findings = [];

        // Hash drift costs a skipped optimisation, never a wrong delete: a computed hash matching no
        // directory means "nothing here is known to be ours". Cache reset then drops nothing and transplanting
        // stops seeding, both silently — which is why it is watched at all.
        string generation = CacheHomes.GenerationPathFor(fixture.CacheHome, fixture.SolutionPath);

        if (!Directory.Exists(generation))
            findings.Add(
                $"Cache generation naming has drifted: nothing at \"{Path.GetFileName(generation)}\" under the "
                + "run's cache home. resharper_reset_cache will drop nothing and CacheTransplanter will stop "
                + "seeding, both without an error.");

        // CleanupFilterCacheProbe says what rides on a cleanup's filter having no cache of its own.
        CleanupFilterCacheProbe filterCache = await CleanupFilterCacheProbe.ObserveAsync(fixture.CacheHome, fixture.FilterPath);
        if (filterCache.Finding() is { } filterFinding) findings.Add(filterFinding);

        // The leading dot on the rule id is jb's own and nothing documents it. CompilationErrorNote already
        // matches the undotted spelling too, so a rename here is cosmetic rather than a break.
        if (BrokenCompilationErrors() == 0)
            findings.Add(
                $"A solution with a genuine compilation error reported no `{CompilationErrorNote.RuleId}` "
                + $"issue. Rule ids seen: {RuleIdsOf(fixture.BrokenSolutionIssues)}.");

        ResolvedConfig broken = fixture.BrokenSolutionConfig;
        if (CompilationErrorNote.For(fixture.BrokenSolutionIssues, broken.CacheHome, broken.JbVersion).Length == 0)
            findings.Add(
                "CompilationErrorNote did not fire on a solution that does not compile, so an agent meeting "
                + "phantom errors would not be told how to tell them from real ones.");

        // The premise behind ToIncludePattern. How jb refuses an absolute --include varies by release (see
        // RawIncludeInspect), so what is watched is that it still refuses, not how.
        RawIncludeProbe raw = fixture.RawAbsoluteInclude;
        if (raw.CleanupExitCode == 0)
            findings.Add(
                "jb cleanupcode now accepts an absolute --include (exit 0). The translation in "
                + "FilePathList.ToIncludePattern may no longer be needed.");

        if (raw.Inspect is { ExitCode: 0, IssueCount: > 0 })
            findings.Add(
                $"jb inspectcode now matches an absolute --include ({raw.Inspect.IssueCount} issue(s) at exit 0). "
                + "The translation in FilePathList.ToIncludePattern may no longer be needed.");

        // SarifArtifactsProbe says why run.artifacts is watched. A probe that can no longer see a clean file is
        // reported too: a watch that silently stops watching is worse than a warning.
        SarifArtifactsProbe artifacts = fixture.SarifArtifacts;
        if (artifacts.Unreadable is not null)
            findings.Add(
                $"The solution-wide inspect's report could not be read ({artifacts.Unreadable}), so what "
                + "run.artifacts lists went unobserved.");
        else if (!artifacts.CleanFileInspected)
            findings.Add(
                $"jb inspectcode never named {JbContractFixture.CleanFileName} as a file it inspected, so what "
                + "run.artifacts lists went unobserved. Give the fixture a file this jb inspects and finds "
                + "nothing in.");
        else if (artifacts.CleanFileFindings > 0)
            findings.Add(
                $"{JbContractFixture.CleanFileName} drew {artifacts.CleanFileFindings} finding(s), so what "
                + "run.artifacts lists went unobserved. Give the fixture a file this jb inspects and finds "
                + "nothing in.");
        else if (artifacts.CleanFileListed == true)
            findings.Add(
                "jb's SARIF now lists a file it inspected and found nothing in. SarifParser could read "
                + "run.artifacts, which would let InspectScopeNote tell a files entry that matched nothing "
                + "from a clean file.");

        // The heartbeat reads jb's per-file output to say "analyzing 402 files", and the timeout message
        // spends that count on a claim about a retry resuming. Losing the vocabulary costs a quieter
        // notification and a hedged timeout message, never a broken run, so it is watched, not pinned. Only
        // inspectcode is held to producing per-file lines: cleanupcode names its files as bare paths that
        // nothing can recognise, and that is its normal output rather than drift.
        ProgressVocabulary? inspectVocabulary = VocabularyOf("inspectcode");
        if (inspectVocabulary is null)
            findings.Add(
                "No inspectcode output reached the progress reader at all, so a long inspect would report "
                + "only elapsed time. JbProgressLines is reading a stream that is no longer there.");
        else if (inspectVocabulary.FileLines == 0)
            findings.Add(
                "jb inspectcode wrote no line JbProgressLines reads as a file "
                + $"({inspectVocabulary.Recognised} of {inspectVocabulary.Lines} lines recognised). A long "
                + "inspect now reports elapsed time with no file count, and the timeout message can no longer "
                + "say how far a killed run got.");
        else if (!inspectVocabulary.Phases.Contains(JbRunPhase.Analyzing))
            findings.Add(
                "jb inspectcode never announced its analysis phase. That phase is over 90% of a cold run, so "
                + "a heartbeat keyed to the inspection phase alone would stay silent for almost all of it.");

        if (VocabularyOf("cleanupcode") is { } cleanupVocabulary
            && !cleanupVocabulary.Phases.Contains(JbRunPhase.Cleaning))
            findings.Add(
                "jb cleanupcode no longer announces its profile, which is the only line of its output this "
                + "server recognises. A long cleanup now reports elapsed time and nothing else.");

        // LinkedUsingProbe records the shape this jb was read at. A change in either pass changes what a cleanup of
        // a linked file is worth, and a failed pass means the probe stopped watching.
        LinkedUsingProbe linked = fixture.LinkedUsing;
        if (linked.AsDecided.UsingKept != false || linked.OwnerOnly.UsingKept != false)
            findings.Add(
                "Cleanup of a file another project links no longer strips the using only the linking project needs "
                + $"in both passes ({LinkedUsingPass.SignatureColumns}: as decided {linked.AsDecided.Signature}; "
                + $"owner only {linked.OwnerOnly.Signature}). Re-read LinkedUsingProbe and the setup guide's note.");

        // SubdirectoryFilterProbe says which records ride on each premise.
        findings.AddRange(fixture.SubdirectoryFilter.Findings());

        // BracketIncludeRun says which readings bear the wildcard premise out, and for which subcommand.
        findings.AddRange(fixture.BracketInclude.Findings());

        string majorLine = MajorLineOf(fixture.Installation.Version);
        if (majorLine != JbContractFixture.LastVerifiedMajorLine)
            findings.Add(
                $"jb has moved to major line {majorLine}; these contracts were last read by hand against "
                + $"{JbContractFixture.LastVerifiedMajorLine}. Re-read them and move LastVerifiedMajorLine.");

        // An unmapped level passes through upper-cased but otherwise verbatim, so it would reach an agent as a
        // severity label nothing in the formatter knows: sortable, but not one of the InspectSeverity tiers.
        List<string> unmapped = fixture.Issues
            .Select(issue => issue.Severity)
            .Where(severity => !MappedSeverities.Contains(severity))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        if (unmapped.Count > 0)
            findings.Add(
                $"SARIF carried level(s) SarifParser.MapSeverity does not map: {string.Join(", ", unmapped)}. "
                + "They reach the client as-is.");

        string report = BuildReport(findings);
        output.WriteLine(report);

        // Reading env is fine here; the no-env-mutation rule bars only writes.
        string? reportPath = Environment.GetEnvironmentVariable(JbContractFixture.ReportVariable);
        if (!string.IsNullOrWhiteSpace(reportPath)) await File.WriteAllTextAsync(reportPath, report, Ct);
    }

    /// <summary>Builds the report the workflow publishes: what was observed, then the drift.</summary>
    /// <remarks>
    ///     Only the finding lines start with <c>- </c>, which is what the workflow turns into annotations, so the
    ///     observations can stay in the summary of a run with nothing wrong with it. Explicit <c>'\n'</c> keeps
    ///     the file byte-identical across OSes, so the workflow's line-by-line bash parse is deterministic.
    /// </remarks>
    private string BuildReport(IReadOnlyList<string> findings)
    {
        RawIncludeProbe raw = fixture.RawAbsoluteInclude;

        StringBuilder builder = new();
        builder.Append("## jb contract report\n\n");
        builder.Append("| Observation | Value |\n|---|---|\n");
        builder.Append($"| jb version | {fixture.Installation.Version} |\n");
        builder.Append($"| Last hand-verified major line | {JbContractFixture.LastVerifiedMajorLine} |\n");
        builder.Append($"| Issues reported solution-wide at SUGGESTION | {fixture.Issues.Count} |\n");
        builder.Append($"| Of those, WARNING | {CountOf(InspectSeverity.Warning.ToJbToken())} |\n");
        builder.Append($"| Compilation-error issues on the broken copy | {BrokenCompilationErrors()} |\n");
        builder.Append($"| Absolute --include, cleanupcode exit | {raw.CleanupExitCode} |\n");
        builder.Append(
            $"| Absolute --include, inspectcode exit / issues | {raw.Inspect.ExitCode} / {raw.Inspect.IssueCount} |\n");
        builder.Append(
            $"| SARIF run.artifacts: {SarifArtifactsProbe.SignatureColumns} | {fixture.SarifArtifacts.Signature} |\n");

        // The normal shape of a pass, recorded on green runs too, so a pass that one day rewrites nothing can be
        // read against what a good one looked like on the same jb.
        foreach ((string profile, CleanupRun run) in new[]
                 {
                     ("built-in profile", fixture.BuiltInProfileCleanup),
                     ("declared profile", fixture.DeclaredProfileCleanup)
                 })
            builder.Append($"| Cleanup, {profile} ({CleanupRun.SignatureColumns}) | {run.Signature} |\n");

        // What a filter that trusted the file's directory would have cost, beside what the server does instead.
        foreach ((string pass, LinkedUsingPass run) in new[]
                 {
                     ("as the server decides", fixture.LinkedUsing.AsDecided),
                     ("owner's project only", fixture.LinkedUsing.OwnerOnly)
                 })
            builder.Append($"| Linked file cleanup, {pass} ({LinkedUsingPass.SignatureColumns}) | {run.Signature} |\n");

        builder.Append(
            $"| Inspect through a filter below its solution ({SubdirectoryFilterProbe.SignatureColumns}) | "
            + $"{fixture.SubdirectoryFilter.Signature} |\n");

        builder.Append(
            $"| Bracket probe, whole solution ({BracketBaseline.SignatureColumns}) | {fixture.BracketInclude.Baseline.Signature} |\n");

        foreach ((string spelling, BracketIncludeRun run) in new[]
                 {
                     ("relative to the solution", fixture.BracketInclude.Relative),
                     ("whole path through a filter", fixture.BracketInclude.WholePath)
                 })
            builder.Append($"| Bracket in an include, {spelling} ({BracketIncludeRun.SignatureColumns}) | {run.Signature} |\n");

        foreach ((string subcommand, ProgressVocabulary vocabulary) in fixture.ProgressVocabularies.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            builder.Append(
                $"| Progress lines, {subcommand} (recognised / total, of which files) | "
                + $"{vocabulary.Recognised} / {vocabulary.Lines}, {vocabulary.FileLines} "
                + $"[{string.Join(", ", vocabulary.Phases.Order())}] |\n");

        builder.Append('\n');

        if (findings.Count == 0)
        {
            builder.Append("No drift: every soft contract held.\n");

            return builder.ToString();
        }

        builder.Append($"{findings.Count} soft contract(s) drifted. These degrade safely rather than breaking ");
        builder.Append("the server, so the run stays green — but the code that assumes them is now assuming ");
        builder.Append("something this jb no longer does.\n\n");

        foreach (string finding in findings) builder.Append($"- {finding}\n");

        return builder.ToString();
    }

    private int BrokenCompilationErrors()
    {
        return fixture.BrokenSolutionIssues.Count(issue => issue.RuleId == CompilationErrorNote.RuleId);
    }

    private int CountOf(string severity)
    {
        return fixture.Issues.Count(issue => issue.Severity == severity);
    }

    /// <summary>
    ///     Returns what one subcommand's output looked like to the progress reader, or <see langword="null" />
    ///     when no run of it wrote a line at all.
    /// </summary>
    private ProgressVocabulary? VocabularyOf(string subcommand)
    {
        return fixture.ProgressVocabularies.GetValueOrDefault(subcommand);
    }

    private static string RuleIdsOf(IReadOnlyList<InspectIssue> issues)
    {
        IEnumerable<string> distinct = issues
            .Select(issue => issue.RuleId)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

        return issues.Count == 0 ? "none" : string.Join(", ", distinct);
    }

    /// <summary>
    ///     Returns the <c>YYYY.N</c> prefix of a full <c>jb</c> version, the part
    ///     <see cref="JbContractFixture.LastVerifiedMajorLine" /> is compared against.
    /// </summary>
    private static string MajorLineOf(string version)
    {
        string[] parts = version.Split('.');

        return parts.Length >= 2 ? $"{parts[0]}.{parts[1]}" : version;
    }

    /// <summary>Returns the value of every line of the version probe's banner that starts "Version:".</summary>
    private static List<string> VersionLineValues()
    {
        return JbContractFixture.VersionProbe.StandardOutput
            .Split('\n')
            .Where(line => line.StartsWith(VersionPrefix, StringComparison.Ordinal))
            .Select(line => line[VersionPrefix.Length..].Trim())
            .ToList();
    }

    private static List<string> SolutionFilterProjects(string filterPath)
    {
        using JsonDocument filter = JsonDocument.Parse(File.ReadAllText(filterPath));

        return filter.RootElement
            .GetProperty("solution")
            .GetProperty("projects")
            .EnumerateArray()
            .Select(project => project.GetString()!)
            .ToList();
    }
}