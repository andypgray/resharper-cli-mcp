using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Sarif;
using Zphil.ReSharperCli.Services;

namespace Zphil.ReSharperCli.Tests.Contract;

/// <summary>
///     Records what one subcommand's standard output looked like to <see cref="JbProgressLines" />: how much of
///     it was recognised, and which phases it announced.
/// </summary>
internal sealed class ProgressVocabulary
{
    private readonly HashSet<JbRunPhase> _phases = [];

    /// <summary>Gets how many non-blank lines the run wrote.</summary>
    public int Lines { get; private set; }

    /// <summary>Gets how many of those lines this server recognised.</summary>
    public int Recognised { get; private set; }

    /// <summary>Gets how many of the recognised lines name a file, which is what a heartbeat counts.</summary>
    public int FileLines { get; private set; }

    /// <summary>Gets the phases the run announced.</summary>
    public IReadOnlySet<JbRunPhase> Phases => _phases;

    public void Add(string line)
    {
        if (line.Trim().Length == 0) return;

        Lines++;

        if (JbProgressLines.Classify(line) is not { } step) return;

        Recognised++;
        _phases.Add(step.Phase);

        if (step.NamesAFile) FileLines++;
    }
}

/// <summary>Records how each subcommand answered an <c>--include</c> that was left absolute.</summary>
internal sealed record RawIncludeProbe(int CleanupExitCode, RawIncludeInspect Inspect);

/// <summary>Records what <c>inspectcode</c> did with an absolute <c>--include</c>.</summary>
/// <remarks>
///     It refuses the argument in a shape that varies by release: 2026.1 and earlier exit 0 with an empty
///     report, and 2026.2 and 2026.3 exit non-zero without writing a report file. So the probe records the exit
///     code and the issue count rather than pinning either shape.
/// </remarks>
internal sealed record RawIncludeInspect(int ExitCode, int IssueCount);

/// <summary>
///     Records what a solution-wide inspect's report lists under SARIF's <c>run.artifacts</c>, against
///     <see cref="JbContractFixture.CleanFileName" />, a file the same run inspected and found nothing in.
/// </summary>
/// <remarks>
///     On <c>jb</c> 2026.2.3.1 and 2026.3.0 the array holds one entry per file with a finding and leaves the
///     clean file out, so it cannot tell a <c>files</c> entry that matched nothing from a file that came out
///     clean, and <see cref="SarifParser" /> leaves it unread. A report that lists the clean file would make
///     that distinction possible, so the soft tier reports it as drift.
/// </remarks>
/// <param name="Unreadable">Why the report could not be read, or <see langword="null" /> when it was.</param>
/// <param name="ArtifactCount">
///     How many entries the <c>artifacts</c> arrays hold, or <see langword="null" /> when the report carries
///     none.
/// </param>
/// <param name="FilesWithFindings">How many distinct files the report's results name.</param>
/// <param name="CleanFileInspected">Whether jb's own output named the clean file as one it inspected.</param>
/// <param name="CleanFileFindings">How many findings the clean file drew.</param>
/// <param name="CleanFileListed">
///     Whether <c>artifacts</c> lists the clean file, or <see langword="null" /> when the report could not be
///     read.
/// </param>
internal sealed record SarifArtifactsProbe(
    string? Unreadable,
    int? ArtifactCount,
    int FilesWithFindings,
    bool CleanFileInspected,
    int CleanFileFindings,
    bool? CleanFileListed)
{
    /// <summary>What each part of <see cref="Signature" /> says, in its order, for whatever labels the row.</summary>
    internal const string SignatureColumns =
        "listed / files with findings; " + JbContractFixture.CleanFileName + " inspected / findings / listed";

    /// <summary>Gets the probe as one row of the soft report, in <see cref="SignatureColumns" /> order.</summary>
    /// <remarks>
    ///     Whether the clean file is listed answers something only when it was inspected and drew nothing.
    /// </remarks>
    public string Signature
    {
        get
        {
            string listed = Unreadable is not null ? "unreadable"
                : ArtifactCount is { } count ? $"{count}"
                : "no array";

            return $"{listed} / {FilesWithFindings}; {SoftReport.YesNo(CleanFileInspected)} / {CleanFileFindings} / "
                   + SoftReport.YesNo(CleanFileListed);
        }
    }
}

/// <summary>
///     Records what cleanup did to a file two projects compile, where only the project that links it defines the
///     symbol under which the file needs one of its usings.
/// </summary>
/// <remarks>
///     On <c>jb</c> 2026.2.4.1 and 2026.3.0 the built-in full profile strips that using in both passes, with the
///     linking project loaded and without it, so the linking project stops building either way. The server's
///     filter is therefore not what decides that outcome, and the soft tier reports either pass keeping the using
///     as drift.
/// </remarks>
/// <param name="SolutionWideBecause">
///     Why the server's filter ran the cleanup solution-wide, or <see langword="null" /> when it narrowed it.
/// </param>
/// <param name="AsDecided">The pass the server's own filter decision shaped.</param>
/// <param name="OwnerOnly">The pass through a filter holding only the project that owns the file by directory.</param>
internal sealed record LinkedUsingProbe(string? SolutionWideBecause, LinkedUsingPass AsDecided, LinkedUsingPass OwnerOnly);

/// <summary>Records one cleanup pass over the linked file.</summary>
/// <param name="Status">
///     What the product classified the file as, or <see langword="null" /> when the pass failed.
/// </param>
/// <param name="UsingKept">Whether the using survived, or <see langword="null" /> when the pass failed.</param>
/// <param name="Failure">Why the pass failed, or <see langword="null" /> when it ran.</param>
internal sealed record LinkedUsingPass(CleanupFileStatus? Status, bool? UsingKept, string? Failure)
{
    /// <summary>What each part of <see cref="Signature" /> says, in its order, for whatever labels the row.</summary>
    internal const string SignatureColumns = "classified / using kept";

    /// <summary>Gets the pass as one row of the soft report, in <see cref="SignatureColumns" /> order.</summary>
    public string Signature => Failure is null ? $"{Status} / {SoftReport.YesNo(UsingKept)}" : $"failed: {Failure}";
}

/// <summary>Turns a failed reading into evidence, so that it costs one observation and not the others.</summary>
internal static class SoftProbe
{
    /// <summary>
    ///     Returns what <paramref name="observe" /> produces, or what <paramref name="failed" /> makes of the
    ///     failure, described as <see cref="JbContractFixture.DescribeFailure" /> puts it.
    /// </summary>
    /// <remarks>
    ///     A throw while the fixture is being built would fail every contract in the class, and one while the
    ///     soft findings are collected would lose the whole report, so a probe that fails is an observation like
    ///     any other. A cancellation is not a failure, and passes through.
    /// </remarks>
    public static async Task<T> ObserveAsync<T>(Func<Task<T>> observe, Func<string, T> failed)
    {
        try
        {
            return await observe();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return failed(JbContractFixture.DescribeFailure(exception));
        }
    }
}

/// <summary>Finds the cache generations <c>jb</c> named for a solution filter.</summary>
internal static class FilterCaches
{
    /// <summary>
    ///     Returns the names of the generations under <paramref name="cacheHome" /> that carry the file name of the
    ///     filter at <paramref name="filterPath" />, whatever their hash and number.
    /// </summary>
    /// <remarks>
    ///     A generation numbered above <c>00</c> is as much a cache of the filter's own as the first. Nor is the
    ///     hash compared: <c>jb</c> can spell the filter's path in another way than the caller, and the file name
    ///     alone sets such a generation apart from the solution's where the two files have different names.
    /// </remarks>
    public static IReadOnlyList<string> NamedFor(string cacheHome, string filterPath)
    {
        string filterName = Path.GetFileNameWithoutExtension(filterPath);

        return JbCacheGenerations.Find(cacheHome, filterName).Select(generation => generation.Name).ToList();
    }
}

/// <summary>
///     Records the cache generations found under the name of the filter the server wrote for a cleanup, in the
///     cache home that cleanup used.
/// </summary>
/// <remarks>
///     A filtered cleanup queues on the solution's lock because <c>jb</c> opens the solution's generation through
///     a filter. Keyed by the filter instead, those runs would build a cache that <c>resharper_reset_cache</c>
///     never drops, and the lock, though it would still keep that cache from forking, would queue more than it
///     needs to.
/// </remarks>
/// <param name="Failure">Why the cache home could not be read, or <see langword="null" /> when it was.</param>
/// <param name="Generations">The names <see cref="FilterCaches.NamedFor" /> found for the filter.</param>
internal sealed record CleanupFilterCacheProbe(string? Failure, IReadOnlyList<string> Generations)
{
    /// <summary>
    ///     Reads <paramref name="cacheHome" /> for generations of the filter at <paramref name="filterPath" />. A
    ///     cache home that is not found or cannot be listed is recorded as a failure, since the cleanup used one.
    /// </summary>
    public static Task<CleanupFilterCacheProbe> ObserveAsync(string cacheHome, string filterPath)
    {
        return SoftProbe.ObserveAsync(
            () =>
            {
                // JbCacheGenerations.Find reads a home it does not find as one that holds nothing.
                if (!Directory.Exists(cacheHome)) throw new DirectoryNotFoundException($"no cache home at \"{cacheHome}\"");

                return Task.FromResult(new CleanupFilterCacheProbe(null, FilterCaches.NamedFor(cacheHome, filterPath)));
            },
            failure => new CleanupFilterCacheProbe(failure, []));
    }

    /// <summary>
    ///     Returns the soft finding for a cache of the filter's own or for a reading that failed, or
    ///     <see langword="null" /> when the cache home was read and holds none.
    /// </summary>
    public string? Finding()
    {
        if (Failure is not null)
            return $"The cache home of a cleanup through a solution filter could not be read ({Failure}), so whether "
                   + "that cleanup built a cache of its own went unobserved.";

        if (Generations.Count == 0) return null;

        return $"A cleanup through a solution filter built a cache of its own ({string.Join(", ", Generations)}) "
               + "rather than opening the solution's. resharper_reset_cache will not drop it.";
    }
}

/// <summary>
///     Records an inspection through a solution filter planted in a subdirectory of its solution, which names
///     that solution by a relative path, over an empty cache home, given the absolute path of one file outside
///     the filter's directory.
/// </summary>
/// <remarks>
///     <para>
///         The server keys the run lock, the warm marker and <c>resharper_reset_cache</c> by the solution a
///         filter names, on the premise that <c>jb</c> builds that solution's cache generation through the
///         filter. The cache home starts empty, so a generation under the name the server computes for that
///         solution is one this run built.
///     </para>
///     <para>
///         A file outside the filter's directory reaches <c>jb</c> as <c>**/</c> and its whole path
///         (<see cref="FilePathList.ToCallerFilterIncludePattern" />). The fixture solution holds no other file
///         whose path ends the same way, so the report is expected to hold that file's issues and no others. Nor
///         does it hold another file of that name, so a match by file name alone is not seen here:
///         <see cref="BracketIncludeProbe.WholePath" /> is the run that shows one.
///     </para>
/// </remarks>
/// <param name="Failure">
///     Why the run or a reading around it failed, or <see langword="null" /> when all of them were made.
/// </param>
/// <param name="NamedFileIssues">How many issues the report holds in the file the call named.</param>
/// <param name="OtherFileIssues">How many it holds in any other file.</param>
/// <param name="SolutionGenerations">
///     The names of the generations in the cache home that <see cref="JbCacheGenerations.FindFor" /> attributes to
///     the solution the filter names.
/// </param>
/// <param name="FilterGenerations">
///     The names of the generations in the cache home that <see cref="FilterCaches.NamedFor" /> finds for the
///     filter.
/// </param>
internal sealed record SubdirectoryFilterProbe(
    string? Failure,
    int NamedFileIssues,
    int OtherFileIssues,
    IReadOnlyList<string> SolutionGenerations,
    IReadOnlyList<string> FilterGenerations)
{
    /// <summary>What each part of <see cref="Signature" /> says, in its order, for whatever labels the row.</summary>
    internal const string SignatureColumns =
        "issues in the named file / in other files; the solution's generations; generations named for the filter";

    /// <summary>Gets the probe as one row of the soft report, in <see cref="SignatureColumns" /> order.</summary>
    public string Signature => Failure is null ? $"{NamedFileIssues} / {OtherFileIssues}; {NamesOf(SolutionGenerations)}; {NamesOf(FilterGenerations)}" : $"failed: {Failure}";

    /// <summary>
    ///     Reads the probe off a run that finished: <paramref name="issues" />, its report, and
    ///     <paramref name="cacheHome" />, which was empty before it.
    /// </summary>
    public static SubdirectoryFilterProbe From(
        IReadOnlyList<InspectIssue> issues, string namedFileName, string cacheHome, string solutionPath, string filterPath)
    {
        int inNamedFile = issues.Count(issue => JbContractFixture.NamesFile(issue.File, namedFileName));
        List<string> owned = JbCacheGenerations.FindFor(cacheHome, solutionPath).Owned
            .Select(generation => generation.Name)
            .ToList();

        return new SubdirectoryFilterProbe(
            null,
            inNamedFile,
            issues.Count - inNamedFile,
            owned,
            FilterCaches.NamedFor(cacheHome, filterPath));
    }

    private static string NamesOf(IReadOnlyList<string> generations)
    {
        return generations.Count == 0 ? "none" : string.Join(", ", generations);
    }

    /// <summary>
    ///     Returns one soft finding for each premise the run did not bear out, or the one finding that says
    ///     nothing was observed.
    /// </summary>
    public IReadOnlyList<string> Findings()
    {
        if (Failure is not null)
            return
            [
                $"An inspection through a solution filter in a subdirectory of its solution failed ({Failure}), so "
                + "the cache name and the whole-path include through a caller's solution filter went unobserved."
            ];

        List<string> findings = [];

        if (NamedFileIssues == 0)
            findings.Add(
                "An inspection through a solution filter reported nothing in the file it was given by absolute "
                + "path. The \"**/\" and whole-path pattern FilePathList.ToCallerFilterIncludePattern spells for a "
                + "file outside the filter's directory no longer reaches that file, so such a call leaves its issues out.");

        if (OtherFileIssues > 0)
            findings.Add(
                $"An inspection through a solution filter, given one file by absolute path, reported {OtherFileIssues} "
                + "issue(s) in other files. The whole-path pattern no longer narrows the report to the file it names.");

        if (SolutionGenerations.Count == 0)
            findings.Add(
                "An inspection through a solution filter in a subdirectory of its solution, over an empty cache "
                + "home, left no cache generation under the name the server computes for the solution the filter "
                + "names. The run lock, the warm marker and resharper_reset_cache are keyed by that solution, so "
                + "they do not cover the cache such a run builds.");

        if (FilterGenerations.Count > 0)
            findings.Add(
                "An inspection through a solution filter in a subdirectory of its solution built a cache of the "
                + $"filter's own ({NamesOf(FilterGenerations)}), which resharper_reset_cache will not drop.");

        return findings;
    }
}

/// <summary>Plants the files the bracket probe inspects, and counts the issues a report holds in each.</summary>
/// <remarks>
///     The files share one file name, so a match by file name alone reaches every one of them. The one below
///     <see cref="UnrelatedDirectory" /> is there to show such a match: no entry names it, and its directory is
///     matched neither by <c>Bracket[1]</c> read literally nor by <c>[1]</c> read as a character class.
/// </remarks>
internal static class BracketBait
{
    /// <summary>The directory whose name holds the bracket the probe is about.</summary>
    internal const string BracketDirectory = "Bracket[1]";

    /// <summary>
    ///     The one directory name <see cref="BracketDirectory" /> matches in its place when <c>[1]</c> is read as a
    ///     character class.
    /// </summary>
    internal const string ClassDirectory = "Bracket1";

    /// <summary>The directory of the file named beside the bracketed one, which shows that a run reported at all.</summary>
    internal const string ControlDirectory = "Control";

    /// <summary>The directory of the file no entry names, which shows a match by file name alone.</summary>
    internal const string UnrelatedDirectory = "Unrelated";

    internal const string FileName = "Bait.cs";

    /// <summary>
    ///     Writes the same bait, under a type name of its own, below each of the bracket-probe directories of
    ///     <paramref name="solutionDirectory" />.
    /// </summary>
    public static async Task PlantAsync(string solutionDirectory, CancellationToken cancellationToken)
    {
        foreach ((string directory, string typeName) in new[]
                 {
                     (BracketDirectory, "LiteralBracketBait"),
                     (ClassDirectory, "ClassBracketBait"),
                     (ControlDirectory, "ControlBracketBait"),
                     (UnrelatedDirectory, "UnrelatedBracketBait")
                 })
        {
            string path = Path.Combine(solutionDirectory, directory, FileName);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, Content(typeName), cancellationToken);
        }
    }

    /// <summary>Counts the issues in the bait file directly below a directory called <paramref name="directoryName" />.</summary>
    public static int IssuesBelow(IReadOnlyList<InspectIssue> issues, string directoryName)
    {
        return issues.Count(issue =>
            JbContractFixture.NamesFile(issue.File, FileName)
            && string.Equals(
                Path.GetFileName(Path.GetDirectoryName(issue.File.Trim())), directoryName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Returns a file that compiles and draws warning-tier findings: an unread field and an uncalled method.</summary>
    private static string Content(string typeName)
    {
        return $$"""
                 namespace ContractFixture;

                 internal class {{typeName}}
                 {
                     private readonly int _neverRead = 42;

                     private void NeverCalled()
                     {
                     }
                 }

                 """;
    }
}

/// <summary>Names what one inspection showed about a bracket in its include pattern.</summary>
internal enum BracketReading
{
    /// <summary>The run failed.</summary>
    Failed,

    /// <summary>The run reported nothing in the control file, so its report says nothing about the pattern.</summary>
    NoControl,

    /// <summary>
    ///     The run reported issues in files no entry names, so a file it reported need not have matched the bracket.
    /// </summary>
    NotNarrowed,

    /// <summary>Only the file below the directory called <c>Bracket[1]</c> was reported.</summary>
    Literal,

    /// <summary>Only the file below <c>Bracket1</c> was reported.</summary>
    CharacterClass,

    /// <summary>Both files were reported.</summary>
    Both,

    /// <summary>Neither file was reported.</summary>
    Neither
}

/// <summary>
///     Records an inspection of the whole bracket-probe solution, with no include: the proof that <c>jb</c>
///     reports each of the bait files when nothing narrows the run.
/// </summary>
/// <remarks>
///     A SARIF report lists only the files with findings, so a scoped run that reports nothing in a file
///     cannot tell a pattern that did not match it from a file <c>jb</c> never analysed. This run settles the
///     second.
/// </remarks>
/// <param name="Failure">Why setting the solution up or inspecting it failed, or <see langword="null" />.</param>
/// <param name="LiteralIssues">How many issues the report holds in the file below <c>Bracket[1]</c>.</param>
/// <param name="ClassIssues">How many it holds in the file below <c>Bracket1</c>.</param>
/// <param name="ControlIssues">How many it holds in the file below <c>Control</c>.</param>
/// <param name="UnrelatedIssues">How many it holds in the file below <c>Unrelated</c>.</param>
internal sealed record BracketBaseline(string? Failure, int LiteralIssues, int ClassIssues, int ControlIssues, int UnrelatedIssues)
{
    /// <summary>What each part of <see cref="Signature" /> says, in its order, for whatever labels the row.</summary>
    internal const string SignatureColumns = "issues below Bracket[1] / Bracket1 / Control / Unrelated";

    /// <summary>Gets a value indicating whether the run reported every one of the bait files.</summary>
    public bool Analysed => Failure is null && LiteralIssues > 0 && ClassIssues > 0 && ControlIssues > 0 && UnrelatedIssues > 0;

    /// <summary>Gets the run as one row of the soft report, in <see cref="SignatureColumns" /> order.</summary>
    public string Signature => Failure is null ? $"{LiteralIssues} / {ClassIssues} / {ControlIssues} / {UnrelatedIssues}" : $"failed: {Failure}";

    /// <summary>Counts <paramref name="issues" />, the report of a run that finished.</summary>
    public static BracketBaseline From(IReadOnlyList<InspectIssue> issues)
    {
        return new BracketBaseline(
            null,
            BracketBait.IssuesBelow(issues, BracketBait.BracketDirectory),
            BracketBait.IssuesBelow(issues, BracketBait.ClassDirectory),
            BracketBait.IssuesBelow(issues, BracketBait.ControlDirectory),
            BracketBait.IssuesBelow(issues, BracketBait.UnrelatedDirectory));
    }

    /// <summary>
    ///     Returns the finding that says the scoped runs cannot be read, or <see langword="null" /> when the
    ///     run reported all of the bait files.
    /// </summary>
    public string? Finding()
    {
        if (Analysed) return null;

        return Failure is null
            ? $"An inspection of the whole bracket-probe solution reported {Signature} issue(s) in the files below "
              + $"Bracket[1], Bracket1, Control and Unrelated, where each has to draw one, {BracketIncludeProbe.Unobserved}"
            : $"An inspection of the whole bracket-probe solution failed ({Failure}), {BracketIncludeProbe.Unobserved}";
    }
}

/// <summary>
///     Records one inspection given two files: one below a directory called <c>Bracket[1]</c>, and a control
///     below <c>Control</c>. The solution holds the same file below <c>Bracket1</c>, the one name
///     <c>Bracket[1]</c> matches in that place when <c>[1]</c> is read as a character class.
/// </summary>
/// <remarks>
///     <para>
///         The server acts on the premise that <c>jb</c> can match such a pattern to a second file.
///         <see cref="BracketReading.CharacterClass" /> and <see cref="BracketReading.Both" /> bear that premise
///         out for <c>inspectcode</c>; the other readings are findings.
///     </para>
///     <para>
///         The run is an inspection, so no reading says how <c>cleanupcode</c> reads the pattern, as
///         <see cref="RawIncludeProbe" /> records an absolute include for each subcommand apart. The bracket is in
///         the name of a directory below the solution's, not in the path of the solution's own.
///     </para>
/// </remarks>
/// <param name="Failure">Why the run failed, or <see langword="null" /> when it ran.</param>
/// <param name="LiteralIssues">How many issues the report holds in the file below <c>Bracket[1]</c>.</param>
/// <param name="ClassIssues">How many it holds in the file below <c>Bracket1</c>.</param>
/// <param name="ControlIssues">How many it holds in the control file.</param>
/// <param name="OtherIssues">How many it holds in any other file.</param>
internal sealed record BracketIncludeRun(string? Failure, int LiteralIssues, int ClassIssues, int ControlIssues, int OtherIssues)
{
    /// <summary>What each part of <see cref="Signature" /> says, in its order, for whatever labels the row.</summary>
    internal const string SignatureColumns = "inspectcode reading: issues below Bracket[1] / Bracket1 / Control / elsewhere";

    /// <summary>Gets what the run showed, the readings that say nothing about the bracket first.</summary>
    public BracketReading Reading =>
        Failure is not null ? BracketReading.Failed
        : ControlIssues == 0 ? BracketReading.NoControl
        : OtherIssues > 0 ? BracketReading.NotNarrowed
        : LiteralIssues > 0 && ClassIssues > 0 ? BracketReading.Both
        : LiteralIssues > 0 ? BracketReading.Literal
        : ClassIssues > 0 ? BracketReading.CharacterClass
        : BracketReading.Neither;

    /// <summary>Gets the run as one row of the soft report, in <see cref="SignatureColumns" /> order.</summary>
    public string Signature => Failure is null ? $"{Reading}: {LiteralIssues} / {ClassIssues} / {ControlIssues} / {OtherIssues}" : $"failed: {Failure}";

    /// <summary>Counts <paramref name="issues" />, the report of a run that finished.</summary>
    public static BracketIncludeRun From(IReadOnlyList<InspectIssue> issues)
    {
        int literal = BracketBait.IssuesBelow(issues, BracketBait.BracketDirectory);
        int characterClass = BracketBait.IssuesBelow(issues, BracketBait.ClassDirectory);
        int control = BracketBait.IssuesBelow(issues, BracketBait.ControlDirectory);

        return new BracketIncludeRun(null, literal, characterClass, control, issues.Count - literal - characterClass - control);
    }

    /// <summary>
    ///     Returns the soft finding for this run, or <see langword="null" /> when <c>jb</c> matched the pattern
    ///     to the second file. <paramref name="spelling" /> says how the files were named to the run, and
    ///     <paramref name="consequence" /> which rule of the server a literal reading of that spelling bears on,
    ///     and what the run leaves open about it.
    /// </summary>
    public string? Finding(string spelling, string consequence)
    {
        var subject = $"An inspection given a file below a bracketed directory {spelling}";

        return Reading switch
        {
            BracketReading.Failed => $"{subject} failed ({Failure}), {BracketIncludeProbe.Unobserved}",
            BracketReading.NoControl => $"{subject} reported nothing in the control file named beside it, {BracketIncludeProbe.Unobserved}",
            BracketReading.NotNarrowed => $"{subject} reported {OtherIssues} issue(s) in files no entry names, {BracketIncludeProbe.Unobserved}",
            BracketReading.Literal =>
                $"{subject} reported the file in the directory of that name and nothing in the one a character "
                + $"class matches: jb inspectcode reads \"[\" in such a pattern literally. {consequence}",
            BracketReading.Neither =>
                $"{subject} reported neither the file in the directory of that name nor the one a character "
                + "class matches, so such an entry reaches no file in an inspection.",
            BracketReading.CharacterClass or BracketReading.Both => null,
            _ => $"{subject} gave the reading {Reading}, which this probe has no finding for."
        };
    }
}

/// <summary>
///     Records how <c>jb inspectcode</c> read a bracket in an include pattern in the two spellings the server
///     sends: a path relative to the solution, and <c>**/</c> with the whole path, through a solution filter.
/// </summary>
/// <param name="Baseline">The inspection with no include, which shows the bait files are analysed.</param>
/// <param name="Relative">The run that named its files by paths relative to the solution.</param>
/// <param name="WholePath">The run that named them by absolute paths through a filter in a subdirectory.</param>
internal sealed record BracketIncludeProbe(BracketBaseline Baseline, BracketIncludeRun Relative, BracketIncludeRun WholePath)
{
    internal const string Unobserved = "so how jb inspectcode reads \"[\" in an include pattern went unobserved.";

    internal const string RelativeSpelling = "by a path relative to the solution";

    internal const string WholePathSpelling = "by its whole path through a solution filter";

    internal const string RelativeConsequence =
        "FilePathList.IsWildcard counts such an entry as a wildcard for both subcommands, so it is not checked "
        + "for existence and a cleanup does not hash it. How jb cleanupcode reads the pattern was not observed, so "
        + "this run does not show that the rule can go.";

    internal const string WholePathConsequence =
        "CleanupFilter writes no filter for a solution whose directory has \"[\" in its path, because a cleanup "
        + "through one would send such a pattern. Neither how jb cleanupcode reads the pattern nor a bracket in "
        + "the path of the solution's own directory was observed, so this run does not show that the rule can go.";

    /// <summary>Why neither scoped inspection was made, in the records of a probe whose baseline failed.</summary>
    internal const string BaselineFailed = "the inspection of the whole solution failed first";

    /// <summary>
    ///     Makes the baseline and then the two scoped inspections, the relative one first, and records each. A
    ///     baseline that throws is recorded as failed, and neither scoped inspection is made.
    /// </summary>
    /// <param name="inspectWhole">Sets the solution up and inspects it whole, returning it with the report.</param>
    /// <param name="inspectRelative">Inspects the bait in that solution by paths relative to it.</param>
    /// <param name="inspectWholePath">Inspects the bait in that solution by absolute paths through a filter.</param>
    public static async Task<BracketIncludeProbe> ObserveAsync<TSolution>(
        Func<Task<(TSolution Solution, IReadOnlyList<InspectIssue> Issues)>> inspectWhole,
        Func<TSolution, Task<IReadOnlyList<InspectIssue>>> inspectRelative,
        Func<TSolution, Task<IReadOnlyList<InspectIssue>>> inspectWholePath)
        where TSolution : class
    {
        (TSolution? solution, BracketBaseline baseline) = await SoftProbe.ObserveAsync<(TSolution?, BracketBaseline)>(
            async () =>
            {
                (TSolution inspected, IReadOnlyList<InspectIssue> issues) = await inspectWhole();

                return (inspected, BracketBaseline.From(issues));
            },
            failure => (null, new BracketBaseline(failure, 0, 0, 0, 0)));

        if (solution is null)
        {
            BracketIncludeRun notRun = new(BaselineFailed, 0, 0, 0, 0);

            return new BracketIncludeProbe(baseline, notRun, notRun);
        }

        BracketIncludeRun relative = await ObserveScopedAsync(() => inspectRelative(solution));
        BracketIncludeRun wholePath = await ObserveScopedAsync(() => inspectWholePath(solution));

        return new BracketIncludeProbe(baseline, relative, wholePath);
    }

    private static Task<BracketIncludeRun> ObserveScopedAsync(Func<Task<IReadOnlyList<InspectIssue>>> inspect)
    {
        return SoftProbe.ObserveAsync(
            async () => BracketIncludeRun.From(await inspect()),
            failure => new BracketIncludeRun(failure, 0, 0, 0, 0));
    }

    /// <summary>
    ///     Returns the baseline's finding alone when the bait files were not all reported, and otherwise the
    ///     finding of each run that has one, the relative run's first.
    /// </summary>
    public IReadOnlyList<string> Findings()
    {
        if (Baseline.Finding() is { } unanalysed) return [unanalysed];

        string?[] findings = [Relative.Finding(RelativeSpelling, RelativeConsequence), WholePath.Finding(WholePathSpelling, WholePathConsequence)];

        return findings.OfType<string>().ToList();
    }
}