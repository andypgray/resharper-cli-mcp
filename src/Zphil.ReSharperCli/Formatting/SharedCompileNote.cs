using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Services;

namespace Zphil.ReSharperCli.Formatting;

/// <summary>
///     Renders the note a cleanup result carries, above its summary, when a file it rewrote or could not hash may
///     be compiled by more than one project.
/// </summary>
/// <remarks>
///     <para>
///         <c>jb</c> cleans such a file as one project sees it, and a full cleanup can remove a <c>using</c>
///         only another project needs, so the note tells the caller to build before relying on the result.
///     </para>
///     <para>
///         It says nothing when no such file is shared, whatever could not be checked: a note on every
///         cleanup of a file this server cannot read would be charged to every such response. When it says
///         something it counts the entries that could not be checked, so the files it lists are not read as the
///         only ones that could be shared.
///     </para>
///     <para>
///         It sits outside the reduction ladder, charged to the budget before the summary renders, and bounds
///         its own list and each <c>Compile Include</c> it quotes.
///     </para>
/// </remarks>
internal static class SharedCompileNote
{
    /// <summary>
    ///     How many files are listed before the tail collapses to a count, the bound
    ///     <see cref="InspectScopeNote" /> keeps for the same reason.
    /// </summary>
    private const int MaxListedFiles = 10;

    /// <summary>How many of one file's projects are named before the rest are counted.</summary>
    private const int MaxListedCompilers = 2;

    /// <summary>
    ///     How many characters of a <c>Compile Include</c> are quoted before its length is counted instead, since an
    ///     Include can list any number of files. A character that takes two UTF-16 code units counts as two, and is
    ///     left out where the cap falls between them.
    /// </summary>
    private const int MaxIncludeChars = 80;

    /// <summary>
    ///     Renders the note for <paramref name="findings" />, or <c>""</c> when no entry is shared.
    /// </summary>
    public static string For(SharedCompileFindings findings)
    {
        if (findings.Shared.Count == 0) return "";

        List<string> lines =
        [
            $"NOTE: {findings.Shared.Count} file(s) in this cleanup may be compiled by more than one project. jb "
            + "cleans a file as one project sees it, so a using that only another project needs may have been "
            + "removed. Build before relying on this result. A profile that leaves usings alone, such as "
            + $"\"{CleanupService.UsingsKeptProfile}\", cleans such a file without that risk."
        ];

        if (findings.SolutionBehindFilter is { } solution)
            lines.Add(
                "This cleanup ran against a solution filter, and a build of that filter can leave out a project "
                + $"listed here. Build the solution it names, \"{solution}\".");

        foreach (SharedFile file in findings.Shared.Take(MaxListedFiles))
        {
            List<string> compilers = file.Compilers.Select(Describe).ToList();
            string listed = IssueMarkdownFormatter.Collapse(compilers, MaxListedCompilers);
            lines.Add($"  - {file.Display} ({CleanupSummaryFormatter.StatusLabel(file.Status)}): {listed}");
        }

        if (findings.Shared.Count > MaxListedFiles)
            lines.Add($"  (+{findings.Shared.Count - MaxListedFiles} more)");

        if (findings.NotChecked > 0)
            lines.Add(
                $"Not checked: {findings.NotChecked} other entry(s), which are wildcard patterns, files other "
                + "than .cs and .vb, or files in a solution this server could not read in full.");

        return string.Join("\n", lines) + "\n\n";
    }

    private static string Describe(MayCompile compiler)
    {
        if (compiler.Include is not { } include) return $"{compiler.Project} (its directory holds it)";

        if (include.Length <= MaxIncludeChars) return $"{compiler.Project} (Compile Include \"{include}\")";

        int quoted = char.IsHighSurrogate(include[MaxIncludeChars - 1]) ? MaxIncludeChars - 1 : MaxIncludeChars;
        return $"{compiler.Project} (Compile Include \"{include[..quoted]}\", the first {quoted} of its {include.Length} characters)";
    }
}