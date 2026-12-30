using System.Globalization;

namespace Zphil.ReSharperCli.Formatting;

/// <summary>
///     Composes the file <c>resharper_inspect</c> writes when a caller asks for a report: a short provenance
///     header, any <see cref="ConfigWarningBanner" /> warning about the settings, then the
///     <see cref="IssueMarkdownFormatter" /> rendering at <see cref="DetailLevel.Full" />.
/// </summary>
/// <remarks>
///     <para>
///         The header lives here rather than in <see cref="IssueMarkdownFormatter" />, whose output is pinned at
///         every level and must render byte-for-byte without it. A report is read later, often by another agent,
///         and <c>Found N issue(s) across M file(s)</c> alone does not say which solution, at which severity, or
///         over which scope.
///     </para>
///     <para>
///         The timestamp is passed in, so this stays a pure function of its arguments. It is written in the
///         invariant culture, because the current one would give a Buddhist-calendar year under th-TH and a
///         <c>.</c> time separator under da-DK. Output uses <c>\n</c> line endings only.
///     </para>
/// </remarks>
internal static class InspectReportDocument
{
    /// <summary>
    ///     Composes the document. <paramref name="missingScope" /> is the entries of
    ///     <paramref name="scope" /> the caller found to name no file before the run, which the header leaves
    ///     out of the scope and lists on a line of their own. <paramref name="settingsWarning" /> is the
    ///     <see cref="ConfigWarningBanner" /> text the response led with, written between the header and the
    ///     listing because the file is read without that response.
    /// </summary>
    public static string Compose(
        string fullListing,
        string solutionPath,
        string severity,
        IReadOnlyList<string>? scope,
        IReadOnlyList<string> missingScope,
        DateTimeOffset generatedAt,
        string settingsWarning = "")
    {
        HashSet<string> missing = new(missingScope, StringComparer.Ordinal);
        IReadOnlyList<string> requested = scope ?? [];
        List<string> named = requested.Where(entry => !missing.Contains(entry)).Select(OnOneLine).ToList();
        List<string> namedNoFile = requested.Where(missing.Contains).Select(OnOneLine).ToList();

        List<string> header =
        [
            "# ReSharper inspection report",
            "",
            $"- Solution: {solutionPath}",
            $"- Minimum severity: {severity}",
            $"- Scope: {DescribeScope(requested, named)}"
        ];

        if (namedNoFile.Count > 0)
        {
            IEnumerable<string> quoted = namedNoFile.Select(entry => $"\"{entry}\"");
            header.Add($"- Named no file before the run: {string.Join(", ", quoted)}");
        }

        header.Add($"- Generated: {generatedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC");
        header.Add("");
        header.Add("");

        return string.Join("\n", header) + settingsWarning + fullListing;
    }

    /// <summary>
    ///     Describes what the run was narrowed to, spelled as the caller gave it, less the entries found to
    ///     name no file.
    /// </summary>
    /// <remarks>
    ///     A scan of everything says so rather than leaving the line blank, because "no scope" and "scope not
    ///     recorded" read the same on an empty value. A scope whose entries all named no file says that too:
    ///     left blank or read as the whole solution, it would put a clean result over a scope that named
    ///     nothing. The entries are joined with a comma and a space and are not quoted, so one whose name holds
    ///     that pair reads as two.
    /// </remarks>
    private static string DescribeScope(IReadOnlyList<string> requested, IReadOnlyList<string> named)
    {
        if (requested.Count == 0) return "whole solution";

        return named.Count > 0 ? string.Join(", ", named) : "none of the files entries named a file before the run";
    }

    /// <summary>
    ///     Spells <paramref name="entry" /> with a carriage return as <c>{CR}</c> and a line feed as
    ///     <c>{LF}</c>, so that an entry holding either stays on its header line.
    /// </summary>
    /// <remarks>
    ///     Braces rather than a backslash escape, which a Windows path such as <c>src\new.cs</c> already
    ///     spells. The header is for a reader, not a parser: an entry holding the text <c>{LF}</c> itself
    ///     reads as one holding a line feed there.
    /// </remarks>
    private static string OnOneLine(string entry)
    {
        return entry.Replace("\r", "{CR}").Replace("\n", "{LF}");
    }
}