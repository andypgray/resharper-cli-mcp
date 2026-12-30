using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Infrastructure;
using Zphil.ReSharperCli.Sarif;
using Zphil.ReSharperCli.Services;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Contract;

/// <summary>
///     Produces everything <see cref="JbContractTests" /> asserts over, once, from a handful of real <c>jb</c>
///     runs against a copy of the fixture solution.
/// </summary>
/// <remarks>
///     <para>
///         The runs live here rather than in the test methods because each costs tens of seconds and several
///         of them answer more than one contract.
///     </para>
///     <para>
///         The fixture solution is copied to a temp directory and built there, never analysed in the repo
///         tree: cleanup rewrites the files it is given, and <c>obj/project.assets.json</c> records absolute
///         paths, so copying the built output would point back at the working tree.
///     </para>
///     <para>
///         <see cref="InitializeAsync" /> returns before creating anything when <c>jb</c> is absent, which is
///         why the environment seam, whose constructor creates temp directories, and the child-process lifetime
///         are created there rather than in field initializers. The skip gate on the test methods reports them
///         as skipped either way, but a class fixture is built before those gates decide anything, so the
///         fixture is what has to cost nothing on a machine with no <c>jb</c> installed, a release runner
///         included.
///     </para>
/// </remarks>
public sealed class JbContractFixture : IAsyncLifetime
{
    /// <summary>The <c>jb</c> major line (<c>YYYY.N</c>) these contracts were last read against by hand.</summary>
    /// <remarks>
    ///     JetBrains ships patch releases far more often than major lines, and a finding on every patch would
    ///     drown the signal, so only a change of major line is reported.
    /// </remarks>
    internal const string LastVerifiedMajorLine = "2026.3";

    /// <summary>
    ///     The environment variable naming a file the soft-tier report is also written to, for a workflow to
    ///     publish.
    /// </summary>
    /// <remarks>Unset, the report reaches the test output and nothing else.</remarks>
    internal const string ReportVariable = "JB_CONTRACT_REPORT";

    /// <summary>The one fixture file inspection finds nothing in.</summary>
    /// <remarks>
    ///     Every other file is bait, so without it no run could show what a report says about a file that was
    ///     inspected and came out clean.
    /// </remarks>
    internal const string CleanFileName = "Clean.cs";

    /// <summary>The file cleanup is run over: committed misformatted, and restored before every pass.</summary>
    internal const string MisformattedFileName = "Misformatted.cs";

    /// <summary>The cleanup profile the fixture solution's <c>.DotSettings</c> declares.</summary>
    internal const string DeclaredProfile = "Built-in: Reformat Code";

    private const string FixtureDirectoryName = "ContractSolution";
    private const string SolutionFileName = "ContractFixture.slnx";

    /// <summary>
    ///     The solution with one file two projects compile, only one of which defines the symbol it tests.
    /// </summary>
    private const string LinkedFixtureDirectoryName = "LinkedSourceSolution";

    private const string LinkedSolutionFileName = "LinkedSource.slnx";

    /// <summary>The linked file, relative to its solution.</summary>
    private const string LinkedFileName = "Owner/Shared.cs";

    /// <summary>The project that owns <see cref="LinkedFileName" /> by directory, as the solution spells it.</summary>
    private const string LinkedFileOwner = "Owner/Owner.csproj";

    /// <summary>The using the linked file needs only in the project that links it.</summary>
    private const string LinkedUsingDirective = "using System.Text;";

    /// <summary>The directory below a solution's that holds the filter a probe runs through.</summary>
    private const string FilterDirectoryName = "filters";

    private const string SubdirectoryFilterFileName = "Subdirectory.slnf";

    /// <summary>
    ///     The fixture file <see cref="SubdirectoryFilter" /> names: warning-tier bait, so a run that reaches it
    ///     reports something.
    /// </summary>
    private const string NamedFileName = "Unused.cs";

    /// <summary>A file that does not compile, planted only in the broken copy.</summary>
    private const string BrokenFileName = "Broken.cs";

    private const string BrokenFileContent = """
                                             namespace ContractFixture;

                                             internal class Broken
                                             {
                                                 public int Value => NoSuchType.NoSuchMember;
                                             }

                                             """;

    /// <summary>How much of jb's output a cleanup pass keeps as evidence, from the end.</summary>
    private const int StandardOutputTailLines = 60;

    private const int StandardErrorTailLines = 20;

    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(5);

    /// <summary>The <c>jb</c> this machine has, probed once per process.</summary>
    /// <remarks>
    ///     Not <see cref="JbLocator.LocateAsync" />, because the gate has to be synchronous (<c>SkipUnless</c>
    ///     reads a bool property) and the tests assert on the raw version banner, which this keeps. It does
    ///     enumerate <see cref="JbLocator.Candidates" /> and spawn <see cref="JbLocator.ProbeArguments" />, so a
    ///     candidate added to the product is a candidate this gate finds. What <see cref="JbLocator" /> makes of
    ///     the same candidates is a contract of its own, asserted rather than assumed.
    /// </remarks>
    private static readonly Lazy<JbPresence> Presence = new(LocateJb);

    /// <summary>Filled as the runs below go past, keyed by subcommand.</summary>
    private readonly Dictionary<string, ProgressVocabulary> _progressVocabularies = new(StringComparer.Ordinal);

    /// <summary>
    ///     What the server logged while the runs below were made, kept so a cleanup pass can quote its own share.
    /// </summary>
    private readonly CapturingLoggerProvider _serverLog = new();

    private ChildProcessLifetime? _childLifetime;

    private FakeEnvironment? _environment;

    /// <summary>
    ///     The process seam every run goes through, kept so a cleanup pass can read back what <c>jb</c> printed.
    /// </summary>
    private LineRecordingRunner? _runs;

    /// <summary>
    ///     Gets a value indicating whether a <c>jb</c> was found, and so whether any of the members below were
    ///     filled in.
    /// </summary>
    public static bool IsInstalled => Presence.Value.ExecutablePath is not null;

    /// <summary>Gets the banner <c>jb inspectcode --version</c> printed, captured by the gate probe.</summary>
    /// <remarks>
    ///     Throws when no <c>jb</c> was found, which a test the gate let through never reaches. A throw rather
    ///     than a defaulted result, because a defaulted one reads as "exit code 0, no output", which is a failure
    ///     this suite would report as a jb that stopped printing its version.
    /// </remarks>
    internal static ProcessResult VersionProbe =>
        Presence.Value.Probe ?? throw new InvalidOperationException("No jb was found, so no version was captured.");

    /// <summary>Gets what <see cref="JbLocator" /> made of this machine, by the product's own discovery path.</summary>
    internal JbInstallation Installation { get; private set; } = null!;

    /// <summary>Gets the configuration a real call resolves for the fixture solution, warnings and all.</summary>
    internal ResolvedConfig Config { get; private set; } = null!;

    /// <summary>Gets what a solution-wide <c>resharper_inspect</c> reports, at the widest severity.</summary>
    internal IReadOnlyList<InspectIssue> Issues { get; private set; } = [];

    /// <summary>Gets the same report over a copy carrying a compilation error.</summary>
    internal IReadOnlyList<InspectIssue> BrokenSolutionIssues { get; private set; } = [];

    /// <summary>Gets the broken copy's configuration, whose cache home the compilation-error note must name.</summary>
    internal ResolvedConfig BrokenSolutionConfig { get; private set; } = null!;

    /// <summary>Gets a cleanup pass with the built-in profile literal, over a relative path.</summary>
    internal CleanupRun BuiltInProfileCleanup { get; private set; } = null!;

    /// <summary>
    ///     Gets a cleanup pass with no profile argument, over an absolute path, through the solution filter the
    ///     server builds.
    /// </summary>
    internal CleanupRun DeclaredProfileCleanup { get; private set; } = null!;

    /// <summary>Gets the same pass as <see cref="DeclaredProfileCleanup" /> with the cleanup filter off.</summary>
    internal CleanupRun SolutionWideCleanup { get; private set; } = null!;

    /// <summary>Gets where the server wrote the solution filter the filtered passes ran through.</summary>
    internal string FilterPath { get; private set; } = "";

    /// <summary>
    ///     Gets what cleanup made of a file another project links, once as the server decides and once over
    ///     its owner alone.
    /// </summary>
    internal LinkedUsingProbe LinkedUsing { get; private set; } = null!;

    /// <summary>
    ///     Gets what an inspection through a solution filter in a subdirectory of the solution reported and
    ///     left in an empty cache home.
    /// </summary>
    internal SubdirectoryFilterProbe SubdirectoryFilter { get; private set; } = null!;

    /// <summary>
    ///     Gets how <c>jb inspectcode</c> read a bracket in an include pattern, in both spellings the server sends.
    /// </summary>
    internal BracketIncludeProbe BracketInclude { get; private set; } = null!;

    /// <summary>Gets how each subcommand answered an absolute <c>--include</c>.</summary>
    internal RawIncludeProbe RawAbsoluteInclude { get; private set; } = null!;

    /// <summary>Gets what the solution-wide inspect's report lists under <c>run.artifacts</c>.</summary>
    internal SarifArtifactsProbe SarifArtifacts { get; private set; } = null!;

    /// <summary>
    ///     Gets what <see cref="JbProgressLines" /> made of the standard output of the runs above, per subcommand.
    /// </summary>
    /// <remarks>
    ///     The progress heartbeat's phase and file count come from that classification, which reads someone
    ///     else's undocumented output, so it is watched here rather than assumed.
    /// </remarks>
    // The lock guards the runs' output callbacks while InitializeAsync awaits them; xUnit hands the fixture to a
    // test only after it returns, so a reader never races a writer.
    // ReSharper disable once InconsistentlySynchronizedField
    internal IReadOnlyDictionary<string, ProgressVocabulary> ProgressVocabularies => _progressVocabularies;

    /// <summary>Gets the solution file the runs above analysed.</summary>
    internal string SolutionPath { get; private set; } = "";

    /// <summary>Gets the cache home the runs above filled.</summary>
    internal string CacheHome { get; private set; } = "";

    private static string FixtureDirectory => Fixtures.PathTo(FixtureDirectoryName);

    /// <summary>
    ///     Gets <see cref="_environment" />, for the steps <see cref="InitializeAsync" /> reaches only after
    ///     creating it.
    /// </summary>
    private FakeEnvironment SeamEnvironment =>
        _environment ?? throw new InvalidOperationException("No jb was found, so no environment was created.");

    public async ValueTask InitializeAsync()
    {
        if (!IsInstalled) return;

        _environment = new FakeEnvironment();
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        // The machine's real home directory, so JbLocator's ~/.dotnet/tools/jb candidate resolves for a
        // client that did not inherit PATH. Reading the real environment is allowed here; it is writing it
        // that the parallel run cannot survive.
        SeamEnvironment.HomeDirectory = new SystemEnvironment().HomeDirectory;
        CacheHome = SeamEnvironment.CreateTempDirectory();
        SeamEnvironment.SetVariable("JB_CACHE_HOME", CacheHome);

        ILoggerFactory serverLog = Logs.Capturing(_serverLog);

        _childLifetime = new ChildProcessLifetime(new SystemEnvironment(), NullLogger<ChildProcessLifetime>.Instance);
        ProcessRunner realProcessRunner = new(_childLifetime, serverLog.CreateLogger<ProcessRunner>());

        // Every run below goes through the recorder, so the runs that answer the other contracts also answer
        // the progress-vocabulary one, from the bytes jb wrote, split by the product's own reader rather than
        // by a re-spelling of it.
        _runs = new LineRecordingRunner(realProcessRunner, RecordProgressLine);
        IProcessRunner processRunner = _runs;

        SolutionPath = PlantSolution(FixtureDirectoryName, SolutionFileName, "solution");
        await BuildAsync(processRunner, SolutionPath, cancellationToken);

        // The second copy is deliberately never built: it carries a file that does not compile, which is
        // how the compilation-error rule id gets provoked at all.
        string brokenSolutionPath = PlantSolution(FixtureDirectoryName, SolutionFileName, "broken");
        await File.WriteAllTextAsync(
            Path.Combine(Path.GetDirectoryName(brokenSolutionPath)!, BrokenFileName),
            BrokenFileContent,
            cancellationToken);

        SeamEnvironment.SetVariable("JB_SOLUTION_PATH", SolutionPath);

        JbLocator locator = new(processRunner, SeamEnvironment, NullLogger<JbLocator>.Instance);
        ConfigResolver configResolver = new(locator, SeamEnvironment, NullLogger<ConfigResolver>.Instance);
        JbRunner jbRunner = JbRunners.Create(processRunner, logs: serverLog);
        InspectService inspectService = new(jbRunner);
        CleanupFilter cleanupFilter = JbRunners.Filter(SeamEnvironment.CreateTempDirectory(), logs: serverLog);
        CleanupService cleanupService = new(jbRunner, cleanupFilter, serverLog.CreateLogger<CleanupService>());
        CleanupService solutionWideCleanupService = new(
            jbRunner, JbRunners.Filter(SeamEnvironment.CreateTempDirectory(), false, serverLog), serverLog.CreateLogger<CleanupService>());

        Installation = await locator.LocateAsync(cancellationToken);
        Config = await configResolver.ResolveAsync(null, cancellationToken);

        // Suggestion rather than the default Warning: the report has to carry both tiers for the severity
        // token to be worth checking at all.
        Issues = await inspectService.RunAsync(Config, null, InspectSeverity.Suggestion, cancellationToken);
        SarifArtifacts = ObserveSarifArtifacts(_runs.LastReport, _runs.LastResult);

        // After the inspection, so a setting only the filter contract reads cannot change what inspect reports.
        await DeclareTypeBracesAtEndOfLineAsync(cancellationToken);

        FilterPath = cleanupFilter.PathFor(SolutionPath, Config.CacheHome);

        BuiltInProfileCleanup = await CleanUpAsync(
            cleanupService, [MisformattedFileName], CleanupService.DefaultProfile, cancellationToken);

        // Absolute, and with no profile argument, so each pass resolves the declared profile and translates the
        // path. The filter contracts compare the first pass, through the server's filter, with the solution-wide
        // second; the translation contract reads the second, whose include FilePathList.ToIncludePattern spells.
        string absoluteMisformatted = Path.Combine(Config.SolutionDirectory, MisformattedFileName);
        DeclaredProfileCleanup = await CleanUpAsync(cleanupService, [absoluteMisformatted], null, cancellationToken);
        SolutionWideCleanup = await CleanUpAsync(solutionWideCleanupService, [absoluteMisformatted], null, cancellationToken);

        RawAbsoluteInclude = await ProbeRawAbsoluteIncludeAsync(jbRunner, absoluteMisformatted, cancellationToken);

        BrokenSolutionConfig = await ResolveInCacheHomeAsync(
            configResolver, brokenSolutionPath, SeamEnvironment.CreateTempDirectory(), cancellationToken);
        BrokenSolutionIssues = await inspectService.RunAsync(
            BrokenSolutionConfig, null, InspectSeverity.Suggestion, cancellationToken);

        LinkedUsing = await ProbeLinkedUsingAsync(processRunner, configResolver, cleanupFilter, cleanupService, cancellationToken);
        SubdirectoryFilter = await ProbeSubdirectoryFilterAsync(configResolver, inspectService, cancellationToken);
        BracketInclude = await ProbeBracketIncludeAsync(processRunner, configResolver, inspectService, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        // Every run this fixture made has finished by now, so closing the job kills nothing it still needed.
        _childLifetime?.Dispose();
        _environment?.Dispose();

        return ValueTask.CompletedTask;
    }

    /// <summary>
    ///     Copies the fixture solution under <paramref name="fixture" /> into a directory of its own called
    ///     <paramref name="name" />, and returns the copied <paramref name="solutionFileName" />'s path.
    /// </summary>
    private string PlantSolution(string fixture, string solutionFileName, string name)
    {
        string destination = Path.Combine(SeamEnvironment.CreateTempDirectory(), name);
        CopyDirectory(Fixtures.PathTo(fixture), destination);

        return Path.Combine(destination, solutionFileName);
    }

    /// <summary>
    ///     Cleans the linked fixture's shared file twice with a profile that removes unused usings: once as the
    ///     server decides, and once through a filter holding only the file's owner, the narrowing a filter that
    ///     read directories alone would choose.
    /// </summary>
    /// <remarks>
    ///     The second pass resolves its configuration on that filter, so the server's own filter stands down as it
    ///     does for any solution filter, and <c>jb</c> loads exactly the projects the filter names.
    /// </remarks>
    private async Task<LinkedUsingProbe> ProbeLinkedUsingAsync(
        IProcessRunner processRunner,
        ConfigResolver configResolver,
        CleanupFilter cleanupFilter,
        CleanupService cleanupService,
        CancellationToken cancellationToken)
    {
        string solutionPath = PlantSolution(LinkedFixtureDirectoryName, LinkedSolutionFileName, "linked");
        await BuildAsync(processRunner, solutionPath, cancellationToken);
        ResolvedConfig config = await configResolver.ResolveAsync(solutionPath, cancellationToken);

        CleanupScope scope = cleanupFilter.Decide(config, [LinkedFileName]);
        LinkedUsingPass asDecided = await CleanLinkedFileAsync(cleanupService, config, cancellationToken);

        string ownerOnlyPath = Path.Combine(config.SolutionDirectory, "OwnerOnly.slnf");
        IEnumerable<SolutionProject> owner = SolutionModel.ReadProjects(solutionPath).Value!
            .Where(project => project.Spelling == LinkedFileOwner);
        await File.WriteAllTextAsync(ownerOnlyPath, SolutionFilterFile.Compose(solutionPath, owner), cancellationToken);
        ResolvedConfig ownerOnlyConfig = await configResolver.ResolveAsync(ownerOnlyPath, cancellationToken);
        LinkedUsingPass ownerOnly = await CleanLinkedFileAsync(cleanupService, ownerOnlyConfig, cancellationToken);

        return new LinkedUsingProbe(scope.SolutionWideBecause, asDecided, ownerOnly);
    }

    /// <summary>
    ///     Restores the linked file, cleans it with the built-in full profile, and records whether its using
    ///     survived, or why the pass could not say.
    /// </summary>
    private static async Task<LinkedUsingPass> CleanLinkedFileAsync(
        CleanupService cleanupService, ResolvedConfig config, CancellationToken cancellationToken)
    {
        string path = Path.Combine(config.SolutionDirectory, LinkedFileName);
        File.Copy(Fixtures.PathTo(LinkedFixtureDirectoryName, LinkedFileName), path, true);

        // A pass that fails is an observation like any other: a throw here would fail every contract in the class.
        return await SoftProbe.ObserveAsync(
            async () =>
            {
                CleanupOutcome outcome = await cleanupService.RunAsync(
                    config, [LinkedFileName], CleanupService.DefaultProfile, cancellationToken);
                string text = await File.ReadAllTextAsync(path, cancellationToken);
                CleanupFileStatus? status = outcome.Entries.FirstOrDefault()?.Status;

                return new LinkedUsingPass(status, text.Contains(LinkedUsingDirective, StringComparison.Ordinal), null);
            },
            failure => new LinkedUsingPass(null, null, failure));
    }

    /// <summary>
    ///     Inspects one file of the solution through a filter planted in a subdirectory of it, naming the file
    ///     by its absolute path, over an empty cache home, and records what the report and that cache home show.
    /// </summary>
    /// <remarks>
    ///     The filter names its solution as a saved filter does, relative to its own directory, so the path
    ///     <c>jb</c> reads for the solution is not the spelling the server hashes. The named file is outside
    ///     the filter's directory, so the include is the whole-path pattern.
    /// </remarks>
    private Task<SubdirectoryFilterProbe> ProbeSubdirectoryFilterAsync(
        ConfigResolver configResolver, InspectService inspectService, CancellationToken cancellationToken)
    {
        return SoftProbe.ObserveAsync(
            async () =>
            {
                string filterPath = await PlantSubdirectoryFilterAsync(SolutionPath, cancellationToken);
                ResolvedConfig config = await ResolveInCacheHomeAsync(
                    configResolver, filterPath, SeamEnvironment.CreateTempDirectory(), cancellationToken);
                string namedFile = Path.Combine(Config.SolutionDirectory, NamedFileName);

                IReadOnlyList<InspectIssue> issues = await inspectService.RunAsync(
                    config, [namedFile], InspectSeverity.Suggestion, cancellationToken);

                return SubdirectoryFilterProbe.From(issues, NamedFileName, config.CacheHome, config.SolutionPath, filterPath);
            },
            failure => new SubdirectoryFilterProbe(failure, 0, 0, [], []));
    }

    /// <summary>
    ///     Writes a filter over every project of the solution at <paramref name="solutionPath" /> into a
    ///     subdirectory of it, naming the solution by a path that leads back up, and returns the filter's path.
    /// </summary>
    private static async Task<string> PlantSubdirectoryFilterAsync(string solutionPath, CancellationToken cancellationToken)
    {
        string directory = Path.Combine(Path.GetDirectoryName(solutionPath)!, FilterDirectoryName);
        Directory.CreateDirectory(directory);

        IReadOnlyList<SolutionProject> projects = SolutionModel.ReadProjects(solutionPath).Value
                                                  ?? throw new InvalidOperationException("The fixture solution's projects could not be read.");
        string filterPath = Path.Combine(directory, SubdirectoryFilterFileName);
        string solutionFromTheFilter = Path.Combine("..", Path.GetFileName(solutionPath));
        await File.WriteAllTextAsync(filterPath, SolutionFilterFile.Compose(solutionFromTheFilter, projects), cancellationToken);

        return filterPath;
    }

    /// <summary>
    ///     Plants a copy of the fixture solution with the bracket bait in it, builds it, inspects it whole over
    ///     a cache home of its own, and then inspects the bracketed file and the control in both spellings.
    /// </summary>
    /// <remarks>
    ///     A copy and a cache home of its own, so that no run another contract reads sees a bracketed path.
    /// </remarks>
    private Task<BracketIncludeProbe> ProbeBracketIncludeAsync(
        IProcessRunner processRunner,
        ConfigResolver configResolver,
        InspectService inspectService,
        CancellationToken cancellationToken)
    {
        return BracketIncludeProbe.ObserveAsync(
            async () =>
            {
                string solutionPath = PlantSolution(FixtureDirectoryName, SolutionFileName, "bracket");
                await BracketBait.PlantAsync(Path.GetDirectoryName(solutionPath)!, cancellationToken);
                await BuildAsync(processRunner, solutionPath, cancellationToken);
                ResolvedConfig solution = await ResolveInCacheHomeAsync(
                    configResolver, solutionPath, SeamEnvironment.CreateTempDirectory(), cancellationToken);

                IReadOnlyList<InspectIssue> issues = await inspectService.RunAsync(
                    solution, null, InspectSeverity.Suggestion, cancellationToken);

                return (solution, issues);
            },
            solution => InspectBracketBaitAsync(inspectService, solution, "", cancellationToken),
            async solution =>
            {
                string filterPath = await PlantSubdirectoryFilterAsync(solution.SolutionPath, cancellationToken);
                ResolvedConfig filtered = await ResolveInCacheHomeAsync(
                    configResolver, filterPath, solution.CacheHome, cancellationToken);

                return await InspectBracketBaitAsync(inspectService, filtered, solution.SolutionDirectory, cancellationToken);
            });
    }

    /// <summary>
    ///     Inspects the file below <see cref="BracketBait.BracketDirectory" /> and the control through
    ///     <paramref name="config" />, each named by its path below <paramref name="root" />, which is empty for
    ///     paths relative to the solution.
    /// </summary>
    private static Task<IReadOnlyList<InspectIssue>> InspectBracketBaitAsync(
        InspectService inspectService, ResolvedConfig config, string root, CancellationToken cancellationToken)
    {
        string[] files =
        [
            Path.Combine(root, BracketBait.BracketDirectory, BracketBait.FileName),
            Path.Combine(root, BracketBait.ControlDirectory, BracketBait.FileName)
        ];

        return inspectService.RunAsync(config, files, InspectSeverity.Suggestion, cancellationToken);
    }

    /// <summary>
    ///     Declares end-of-line type braces in the copy's solution settings, so a cleanup shows whether <c>jb</c>
    ///     mounted that file.
    /// </summary>
    /// <remarks>
    ///     The built-in profiles put a type's brace on its own line, so a brace at the end of the declaration line
    ///     can only have come from this file.
    /// </remarks>
    private async Task DeclareTypeBracesAtEndOfLineAsync(CancellationToken cancellationToken)
    {
        const string closing = "</wpf:ResourceDictionary>";
        const string entry =
            """<s:String x:Key="/Default/CodeStyle/CodeFormatting/CSharpFormat/TYPE_DECLARATION_BRACES/@EntryValue">END_OF_LINE</s:String>""";

        string settingsPath = SolutionPath + ".DotSettings";
        string settings = await File.ReadAllTextAsync(settingsPath, cancellationToken);
        await File.WriteAllTextAsync(settingsPath, settings.Replace(closing, $"\t{entry}\n{closing}"), cancellationToken);
    }

    /// <summary>Builds the copy.</summary>
    /// <remarks>
    ///     A fixture that does not compile would make every inspection result meaningless, so this is the one
    ///     step here allowed to fail the whole suite loudly.
    /// </remarks>
    private static async Task BuildAsync(
        IProcessRunner processRunner, string solutionPath, CancellationToken cancellationToken)
    {
        ProcessResult result = await processRunner.RunAsync(
            "dotnet", ["build", solutionPath, "--nologo", "-v", "quiet"], BuildTimeout, cancellationToken);

        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"Building the contract fixture solution failed with exit code {result.ExitCode}.\n"
                + $"{result.StandardOutput}\n{result.StandardError}");
    }

    /// <summary>Resolves <paramref name="path" /> with <paramref name="cacheHome" /> as its cache home.</summary>
    /// <remarks>
    ///     For a run that must not meet the cache the main copy filled. The broken copy shares a solution file
    ///     name with the main one, which makes each a transplant donor for the other, and a run seeded from a
    ///     sibling is not the cold run the compilation-error check means to make.
    /// </remarks>
    private async Task<ResolvedConfig> ResolveInCacheHomeAsync(
        ConfigResolver configResolver, string path, string cacheHome, CancellationToken cancellationToken)
    {
        SeamEnvironment.SetVariable("JB_CACHE_HOME", cacheHome);
        try
        {
            return await configResolver.ResolveAsync(path, cancellationToken);
        }
        finally
        {
            SeamEnvironment.SetVariable("JB_CACHE_HOME", CacheHome);
        }
    }

    /// <summary>
    ///     Restores the misformatted file, then runs a real cleanup over it, reading the file, the cache
    ///     generations and the server's log on either side.
    /// </summary>
    /// <remarks>
    ///     The restore is what makes a pass detectable more than once: cleanup is idempotent, so a second pass
    ///     over an already-formatted file rewrites nothing and the check would pass with nothing to detect.
    /// </remarks>
    private async Task<CleanupRun> CleanUpAsync(
        CleanupService cleanupService,
        IReadOnlyList<string> files,
        string? profile,
        CancellationToken cancellationToken)
    {
        string path = Path.Combine(Config.SolutionDirectory, MisformattedFileName);
        File.Copy(Path.Combine(FixtureDirectory, MisformattedFileName), path, true);

        FileFacts restored = FileFacts.Read(path);
        string generationsBefore = Safely(GenerationNames);
        int firstLogEntry = _serverLog.Entries.Count;

        CleanupOutcome outcome = await cleanupService.RunAsync(Config, files, profile, cancellationToken);

        FileFacts afterPass = FileFacts.Read(path);
        ProcessResult? jb = _runs?.LastResult;

        StringBuilder details = new();
        details.Append($"generations before: {generationsBefore}\n");
        details.Append($"generations after:  {Safely(GenerationNames)}\n");
        details.Append($"solution directory: {Safely(SolutionDirectoryListing)}\n");
        details.Append($"classified:         {Classification(outcome)}\n");
        details.Append($"jb stdout, last {StandardOutputTailLines} lines:\n{Tail(jb?.StandardOutput, StandardOutputTailLines)}");
        details.Append($"jb stderr, last {StandardErrorTailLines} lines:\n{Tail(jb?.StandardError, StandardErrorTailLines)}");
        details.Append($"server log during the pass:\n{ServerLogSince(firstLogEntry)}");

        CleanupEvidence evidence = new(restored, afterPass, Printed(jb, MisformattedFileName), details.ToString());

        return new CleanupRun(outcome, evidence);
    }

    /// <summary>Lists this solution's cache generations under the run's cache home, by directory name.</summary>
    private string GenerationNames()
    {
        JbSolutionGenerations generations = JbCacheGenerations.FindFor(Config.CacheHome, Config.SolutionPath);
        IEnumerable<string> owned = generations.Owned.Select(generation => generation.Name);
        IEnumerable<string> neighbours = generations.Neighbours.Select(generation => $"{generation.Name} (neighbour)");
        List<string> names = [.. owned, .. neighbours];

        return names.Count == 0 ? "none" : string.Join(", ", names);
    }

    /// <summary>Lists everything beside the cleanup target, so a save that left a temp file behind shows.</summary>
    private string SolutionDirectoryListing()
    {
        IEnumerable<string> entries = new DirectoryInfo(Config.SolutionDirectory)
            .EnumerateFileSystemInfos()
            .OrderBy(entry => entry.Name, StringComparer.Ordinal)
            .Select(entry => entry is FileInfo file ? $"{file.Name} ({file.Length})" : $"{entry.Name}/");

        return string.Join(", ", entries);
    }

    private static string Classification(CleanupOutcome outcome)
    {
        return string.Join(", ", outcome.Entries.Select(entry => $"{entry.Display} {entry.Status}"));
    }

    /// <summary>Renders the server's log from entry <paramref name="first" /> on, one indented line each.</summary>
    private string ServerLogSince(int first)
    {
        IEnumerable<string> lines = _serverLog.Entries
            .Skip(first)
            .Select(entry => $"  [{entry.Level}] {entry.Category[(entry.Category.LastIndexOf('.') + 1)..]}: {entry.Message}\n");

        return string.Concat(lines);
    }

    /// <summary>
    ///     Returns whether a line <c>jb</c> printed names <paramref name="fileName" /> after
    ///     <paramref name="prefix" />, or <see langword="null" /> when no run was captured.
    /// </summary>
    private static bool? Printed(ProcessResult? jb, string fileName, string prefix = "")
    {
        return jb?.StandardOutput
            .Split('\n')
            .Select(line => line.Trim())
            .Any(line => line.StartsWith(prefix, StringComparison.Ordinal) && NamesFile(line[prefix.Length..], fileName));
    }

    /// <summary>
    ///     Determines whether <paramref name="path" /> ends in the file <paramref name="fileName" />: a path, a
    ///     line of <c>jb</c>'s output naming one, or a SARIF <c>file://</c> URI, whose last segment is the file
    ///     name all the same.
    /// </summary>
    internal static bool NamesFile(string path, string fileName)
    {
        // Case-blind: these observations ask whether jb names the file, not how it cases it, and a soft-tier
        // check that read a casing change as drift would report a finding that is not one.
        return string.Equals(Path.GetFileName(path.Trim()), fileName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns <paramref name="text" />'s last <paramref name="count" /> non-blank lines, indented.</summary>
    private static string Tail(string? text, int count)
    {
        if (text is null) return "  (no run captured)\n";

        List<string> lines = text
            .Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => line.Trim().Length > 0)
            .ToList();

        return lines.Count == 0 ? "  (none)\n" : string.Concat(lines.TakeLast(count).Select(line => $"  {line}\n"));
    }

    /// <summary>
    ///     Returns what <paramref name="read" /> produces, or why it could not, as <see cref="DescribeFailure" />
    ///     puts it.
    /// </summary>
    private static string Safely(Func<string> read)
    {
        try
        {
            return read();
        }
        catch (Exception exception)
        {
            return $"unavailable: {DescribeFailure(exception)}";
        }
    }

    /// <summary>Describes a reading that failed as one line of evidence.</summary>
    /// <remarks>
    ///     Evidence is gathered inside <see cref="InitializeAsync" />, where one exception would fail every test in
    ///     the class, so every reading that can fail is caught and described with this instead. Line breaks are
    ///     flattened so a message cannot break the one-fact-per-line layout of the report and the failure message.
    /// </remarks>
    internal static string DescribeFailure(Exception exception)
    {
        return $"{exception.GetType().Name}: {exception.Message.ReplaceLineEndings(" ")}";
    }

    /// <summary>Runs both subcommands with the <c>--include</c> left absolute.</summary>
    /// <remarks>
    ///     This is the one place the suite spells a <c>jb</c> argument itself, because what the probe observes is
    ///     <c>jb</c> given an include that <see cref="FilePathList.ToIncludePattern" /> never translated. Even
    ///     here only the include entry is swapped, so a change to how a run is configured still reaches it.
    /// </remarks>
    private async Task<RawIncludeProbe> ProbeRawAbsoluteIncludeAsync(
        JbRunner jbRunner, string absolutePath, CancellationToken cancellationToken)
    {
        List<string> cleanupArguments = CleanupService.BuildArguments(
            Config, [MisformattedFileName], CleanupService.DefaultProfile);
        ReplaceIncludeWith(cleanupArguments, absolutePath);

        int cleanupExitCode = await ExitCodeOfAsync(jbRunner, cleanupArguments, cancellationToken);

        // The environment's temp-directory lifecycle, like every other scratch this fixture makes: the
        // few-KB SARIF lives until DisposeAsync deletes it with the rest.
        string outputFile = Path.Combine(SeamEnvironment.CreateTempDirectory(), "results.json");
        List<string> inspectArguments = InspectService.BuildArguments(
            Config, outputFile, [MisformattedFileName], InspectSeverity.Suggestion);
        ReplaceIncludeWith(inspectArguments, absolutePath);

        int inspectExitCode = await ExitCodeOfAsync(jbRunner, inspectArguments, cancellationToken);

        // Writing no output file is one way jb refuses an absolute include, so a missing file is read as
        // "reported nothing" rather than as a failure.
        var issues = 0;
        if (File.Exists(outputFile))
        {
            await using FileStream sarif = File.OpenRead(outputFile);
            issues = (await SarifParser.ParseAsync(sarif, cancellationToken)).Count;
        }

        return new RawIncludeProbe(cleanupExitCode, new RawIncludeInspect(inspectExitCode, issues));
    }

    /// <summary>Returns the exit code of one run, whichever way it ended.</summary>
    /// <remarks>
    ///     <see cref="JbRunner" /> raises a non-zero exit as an exception; here the code itself is the observation.
    /// </remarks>
    private async Task<int> ExitCodeOfAsync(
        JbRunner jbRunner, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        try
        {
            ProcessResult result = await jbRunner.RunAsync(Config, arguments, cancellationToken);

            return result.ExitCode;
        }
        catch (JbExitCodeException exception)
        {
            return exception.ExitCode;
        }
    }

    private static void ReplaceIncludeWith(List<string> arguments, string absolutePath)
    {
        int index = arguments.FindIndex(argument => argument.StartsWith("--include=", StringComparison.Ordinal));
        if (index < 0)
            throw new InvalidOperationException(
                $"No --include= argument to leave absolute in: {string.Join(' ', arguments)}");

        arguments[index] = $"--include={absolutePath}";
    }

    /// <summary>
    ///     Records what the solution-wide inspect's report lists under <c>run.artifacts</c>, beside what jb printed
    ///     about <see cref="CleanFileName" /> and what <see cref="SarifParser" /> made of the same report.
    /// </summary>
    /// <remarks>
    ///     The array is read as raw JSON because no product code reads it: reading it is the observation.
    /// </remarks>
    private SarifArtifactsProbe ObserveSarifArtifacts(string? report, ProcessResult? jb)
    {
        int filesWithFindings = Issues.Select(issue => issue.File).Distinct(StringComparer.Ordinal).Count();
        int cleanFileFindings = Issues.Count(issue => NamesFile(issue.File, CleanFileName));
        bool cleanFileInspected = Printed(jb, CleanFileName, JbProgressLines.InspectingFilePrefix) == true;

        // What is known without the report. Each ending below adds what the report said, or why it said nothing.
        SarifArtifactsProbe probe = new(null, null, filesWithFindings, cleanFileInspected, cleanFileFindings, null);

        if (report is null) return probe with { Unreadable = "no report was captured from the run" };

        // A report shaped other than expected is recorded as the reason it could not be read.
        try
        {
            using JsonDocument document = JsonDocument.Parse(report);
            List<string?>? uris = ArtifactUris(document.RootElement);

            return probe with
            {
                ArtifactCount = uris?.Count,
                CleanFileListed = uris is not null && uris.Any(uri => uri is not null && NamesFile(uri, CleanFileName))
            };
        }
        catch (Exception exception)
        {
            return probe with { Unreadable = DescribeFailure(exception) };
        }
    }

    /// <summary>
    ///     Returns the location URI of every entry in every run's <c>artifacts</c> array, null for an entry that
    ///     names none, or <see langword="null" /> when no run carries the array at all.
    /// </summary>
    private static List<string?>? ArtifactUris(JsonElement report)
    {
        List<string?>? uris = null;

        foreach (JsonElement run in report.GetProperty("runs").EnumerateArray())
        {
            if (!run.TryGetProperty("artifacts", out JsonElement artifacts)) continue;

            uris ??= [];
            foreach (JsonElement artifact in artifacts.EnumerateArray())
                uris.Add(
                    artifact.TryGetProperty("location", out JsonElement location)
                    && location.TryGetProperty("uri", out JsonElement uri)
                        ? uri.GetString()
                        : null);
        }

        return uris;
    }

    /// <summary>
    ///     Files one line of a real run's standard output under the subcommand that produced it, and records
    ///     what <see cref="JbProgressLines" /> made of it.
    /// </summary>
    private void RecordProgressLine(string subcommand, string line)
    {
        lock (_progressVocabularies)
        {
            if (!_progressVocabularies.TryGetValue(subcommand, out ProgressVocabulary? vocabulary))
                _progressVocabularies[subcommand] = vocabulary = new ProgressVocabulary();

            vocabulary.Add(line);
        }
    }

    /// <summary>Returns the first candidate that answers the version probe, with the banner it printed.</summary>
    private static JbPresence LocateJb()
    {
        SystemEnvironment environment = new();

        // Scoped to the gate: the probes below are the only thing it spawns, and all of them have ended by the
        // time this is disposed.
        using ChildProcessLifetime childLifetime = new(environment, NullLogger<ChildProcessLifetime>.Instance);
        ProcessRunner runner = new(childLifetime, NullLogger<ProcessRunner>.Instance);

        foreach (string candidate in JbLocator.Candidates(environment.HomeDirectory))
            try
            {
                // Blocking, because the gate cannot be async; xUnit installs no synchronization context for
                // this to deadlock against.
                ProcessResult result = runner
                    .RunAsync(candidate, JbLocator.ProbeArguments, JbLocator.ProbeTimeout, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();

                if (result.ExitCode == 0) return new JbPresence(candidate, result);
            }
            catch (Exception)
            {
                // A missing executable (Win32Exception) or a probe that ran out of time — try the next.
            }

        return new JbPresence(null, null);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);

        foreach (string file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);

        foreach (string directory in Directory.EnumerateDirectories(source))
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }

    /// <summary>Represents what the gate probe found: an accepted <c>jb</c> and its banner, or neither.</summary>
    private sealed record JbPresence(string? ExecutablePath, ProcessResult? Probe);

    /// <summary>
    ///     Tees every line of a run's standard output to <paramref name="record" /> on its way to whatever
    ///     the product asked for, keyed by the subcommand that produced it, and keeps the report an inspect run
    ///     wrote.
    /// </summary>
    /// <remarks>
    ///     A decorator rather than a progress sink threaded through the services, because a progress sink
    ///     receives this server's own rendering on a heartbeat, which says nothing about the words <c>jb</c>
    ///     used: the vocabulary has to be observed where <c>jb</c>'s output is. The report is kept here because
    ///     <see cref="InspectService" /> deletes it once parsed, so its raw text exists only between <c>jb</c>'s
    ///     exit and this method's return.
    /// </remarks>
    private sealed class LineRecordingRunner(IProcessRunner inner, Action<string, string> record) : IProcessRunner
    {
        /// <summary>Gets what the most recent run returned, or <see langword="null" /> when it threw.</summary>
        /// <remarks>
        ///     The fixture runs one thing at a time, so a caller that reads this as soon as its run returns reads
        ///     its own result.
        /// </remarks>
        public ProcessResult? LastResult { get; private set; }

        /// <summary>
        ///     Gets the report the most recent run wrote, or <see langword="null" /> when it named no output file,
        ///     wrote none, or the file could not be read.
        /// </summary>
        public string? LastReport { get; private set; }

        public async Task<ProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken,
            Action<string>? onOutputLine = null)
        {
            string subcommand = arguments.Count > 0 ? arguments[0] : "";
            LastResult = null;
            LastReport = null;

            ProcessResult result = await inner.RunAsync(fileName, arguments, timeout, cancellationToken, line =>
            {
                record(subcommand, line);
                onOutputLine?.Invoke(line);
            });

            LastResult = result;
            LastReport = await ReadReportAsync(arguments, cancellationToken);

            return result;
        }

        private static async Task<string?> ReadReportAsync(
            IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            if (JbStubs.OutputPathOf(arguments) is not { } path) return null;

            try
            {
                return File.Exists(path) ? await File.ReadAllTextAsync(path, cancellationToken) : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Inside the run the product is waiting on: a throw here would fail the inspect it observes.
                return null;
            }
        }
    }
}