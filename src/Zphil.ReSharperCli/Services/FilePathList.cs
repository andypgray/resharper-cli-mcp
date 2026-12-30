using System.Diagnostics.CodeAnalysis;
using System.Text;
using Zphil.ReSharperCli.Execution;

namespace Zphil.ReSharperCli.Services;

/// <summary>
///     Normalizes the <c>files</c> argument and classifies its entries.
/// </summary>
/// <remarks>
///     <para>
///         A caller that joins several paths into one array element (<c>["a.cs, b.cs"]</c> rather than
///         <c>["a.cs", "b.cs"]</c>) makes a mistake the array parameter invites. Left joined at a comma, the
///         element fails differently in each tool: cleanup rejects it as a missing file, while inspect hands
///         it to <c>jb</c>, matches nothing, and can report "No issues found.", a false negative. Splitting the
///         element at the tool edge makes both work.
///     </para>
///     <para>
///         Splitting and translation apply at different depths. Splitting happens at the tool edge, before
///         validation, so the error names the fragment that is wrong. Replacing an entry with the spelling
///         <c>jb</c> matches (<see cref="ToIncludePattern" />, or <see cref="ToFilterIncludePattern" /> through a
///         solution filter) happens at the <c>--include</c> boundary, so the caller's own path is what cleanup
///         echoes back in its report. The split and <see cref="ThrowIfUnpassable" /> read that spelling to
///         judge an entry, and hand on the entry itself.
///     </para>
/// </remarks>
internal static class FilePathList
{
    private const string ParentAfterWildcard = "it has a \"..\" after a wildcard";
    private const string BackslashTurned = "a \"\\\" in its path would reach jb as \"/\"";
    private const string WildcardTailChanged = "what follows its first wildcard would not reach jb as written";
    private static readonly char[] Delimiters = [';', ','];

    /// <summary>
    ///     Whether the runtime decomposes a name, which in .NET's invariant globalization mode it returns as it is.
    /// </summary>
    private static readonly bool CanDecompose = "\u00e9".Normalize(NormalizationForm.FormD).Length == 2;

    /// <summary>
    ///     Splits any entry that joins several paths into separate entries, resolving relative fragments
    ///     against <paramref name="solutionDirectory" /> only to decide whether an entry is already a real
    ///     file.
    /// </summary>
    /// <remarks>
    ///     Returns <paramref name="files" /> itself when nothing needed splitting. An entry that names an
    ///     existing file is kept verbatim, so a legitimate <c>Foo,Bar.cs</c> on disk is never reinterpreted.
    ///     That guard is what makes this safe for the destructive tool: a split can only ever turn a call that
    ///     was guaranteed to fail into one that works. An entry that is nothing but delimiters is also kept
    ///     verbatim, so the validation that follows reports what the caller sent. An entry kept either way can
    ///     still hold <c>;</c>, which <see cref="ThrowIfUnpassable" /> refuses.
    ///     An absolute entry is kept verbatim as well where a directory it shares with the solution directory has
    ///     a delimiter in its name. A split would cut that name, and the pieces are paths the caller did not
    ///     write, which can name files that exist. Several paths joined into such an entry are not told apart:
    ///     <see cref="ThrowIfUnpassable" /> refuses it.
    /// </remarks>
    [return: NotNullIfNotNull(nameof(files))]
    public static IReadOnlyList<string>? Split(IReadOnlyList<string>? files, string solutionDirectory)
    {
        if (files is not { Count: > 0 }) return files;

        List<string>? split = null;
        for (var i = 0; i < files.Count; i++)
        {
            string entry = files[i];
            List<string>? fragments = SplitEntry(entry, solutionDirectory);

            if (fragments is null)
            {
                split?.Add(entry);
                continue;
            }

            split ??= [.. files.Take(i)];
            split.AddRange(fragments);
        }

        return split ?? files;
    }

    /// <summary>
    ///     Returns the absolute path <paramref name="entry" /> resolves to against
    ///     <paramref name="solutionDirectory" /> (an absolute entry ignores it).
    /// </summary>
    public static string Resolve(string entry, string solutionDirectory)
    {
        return Path.GetFullPath(entry, solutionDirectory);
    }

    /// <summary>
    ///     Returns the spelling of <paramref name="entry" /> that <c>jb</c>'s <c>--include</c> can match:
    ///     relative to <paramref name="solutionDirectory" /> where it has a relative form, and forward-slashed.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         It never throws, and the entry need not have been validated or even split: it can be several paths
    ///         joined, or one the path APIs refuse. A refused entry is returned as it is written, so that the
    ///         validation that reads this spelling reports it, and a call that validation let through does not
    ///         fail here.
    ///     </para>
    ///     <para>
    ///         <c>--include</c> takes "a set of relative paths" and wildcards, per <c>jb</c>'s own help text,
    ///         and matches them against the solution model rather than against the disk, so an absolute entry on
    ///         the solution's own volume is an Ant pattern that matches nothing. Both subcommands refuse one, in
    ///         ways that vary by release: <c>cleanupcode</c> exits 3 with "No items were found to cleanup", while
    ///         <c>inspectcode</c> exited 0 and reported no issues at all, a silent false negative, through
    ///         2026.1, and exits 3 with "No files to inspect were found." in 2026.2 and 2026.3. Both tools document an
    ///         absolute path as accepted, so this translation is what makes that true rather than a new
    ///         restriction.
    ///     </para>
    ///     <para>
    ///         Fully qualified rather than rooted: on Windows a drive-relative <c>/src/Foo.cs</c> is already the
    ///         relative form <c>jb</c> wants, and relativising it would turn it into <c>../src/Foo.cs</c>. An
    ///         entry outside the solution directory becomes a <c>../</c> form, which is still the relative path
    ///         <c>jb</c> asked for (projects above the solution file are a legitimate layout).
    ///     </para>
    ///     <para>
    ///         An entry on another volume has no relative form, so <see cref="Path.GetRelativePath" /> leaves it
    ///         absolute, and there both subcommands match that spelling, wildcards included, for a file of a
    ///         project on that volume and for one a project links from it (observed 2026-12-30 with <c>jb</c>
    ///         2026.3.0). <see cref="ToFilterIncludePattern" />'s spelling matches such a file too, and with it
    ///         any other loaded file whose path ends with the same segments.
    ///     </para>
    /// </remarks>
    public static string ToIncludePattern(string entry, string solutionDirectory)
    {
        try
        {
            if (!Path.IsPathFullyQualified(entry)) return entry;

            string relative = Path.GetRelativePath(solutionDirectory, entry);
            return relative.Replace('\\', '/');
        }
        catch (Exception exception) when (FilesystemFailure.Covers(exception))
        {
            // The same entries ResolvesToExistingFile answers false for. An entry past the operating system's
            // path limit surfaces from Windows as PathTooLongException, an IOException.
            return entry;
        }
    }

    /// <summary>
    ///     Returns the spelling of <paramref name="entry" /> that <c>jb</c>'s <c>--include</c> matches through a
    ///     solution filter stored outside the solution's directory: <c>**/</c> and then the absolute path without
    ///     its root, forward-slashed.
    /// </summary>
    /// <remarks>
    ///     Through such a filter <c>jb</c> matches neither a path relative to the solution nor a <c>../</c> path
    ///     relative to the filter, while <c>**/</c> followed by the whole path matches the file. It is an Ant
    ///     pattern, so it also matches any other loaded file whose path ends with the same segments, which takes a
    ///     copy of the whole path below another root or deeper in the tree. The root is left out so that one
    ///     spelling serves a drive letter, a UNC share and <c>/</c> alike. For the server's own filter the entry
    ///     names a file, as every entry does by the time that filter is chosen;
    ///     <see cref="ToCallerFilterIncludePattern" /> passes only an entry that has resolved.
    ///     A <c>;</c> anywhere in that path is in the pattern, which the <c>--include</c> join refuses. A wildcard
    ///     character anywhere in that path is in the pattern too, which is why <c>CleanupFilter</c> writes no
    ///     filter below a directory that has one in its path.
    /// </remarks>
    public static string ToFilterIncludePattern(string entry, string solutionDirectory)
    {
        string resolved = Resolve(entry, solutionDirectory);
        string belowRoot = BelowRoot(resolved);

        return "**/" + belowRoot.Replace('\\', '/');
    }

    /// <summary>
    ///     Determines whether the whole-path pattern <see cref="ToFilterIncludePattern" /> gives the resolved
    ///     <paramref name="path" /> turns a backslash that is part of a name into a slash.
    /// </summary>
    /// <remarks>
    ///     On Windows a backslash is a separator, and the pattern names the same path. Elsewhere it is part of a
    ///     name, and the pattern names another path.
    /// </remarks>
    internal static bool WholePathTurnsABackslash(string path, char directorySeparator)
    {
        // directorySeparator is a parameter for the reason WhyInexact gives.
        return directorySeparator != '\\' && path.Contains('\\');
    }

    /// <summary>
    ///     Determines whether <paramref name="entry" />, resolved against <paramref name="directory" />, is
    ///     outside it: above it, beside it, or on another volume.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         It never throws. An entry the path APIs refuse answers <see langword="false" />, and so does Windows'
    ///         drive-relative form, rooted and not fully qualified: <see cref="ToIncludePattern" /> returns both as
    ///         they are written. The answer is about the directory alone. An entry inside it can still be one that a
    ///         run through a caller's filter refuses (<see cref="WhyInexact" />).
    ///     </para>
    ///     <para>
    ///         A relative entry that climbs out through <c>..</c> and back is inside only where it comes back by
    ///         the directory's own spelling. <see cref="Path.GetRelativePath" /> ignores case on Windows and macOS,
    ///         and in a case-sensitive directory there <c>../Team</c> beside <c>team</c> is another directory,
    ///         whose file a relative spelling would trade for one of this directory's.
    ///     </para>
    ///     <para>
    ///         For an absolute entry on Windows and macOS, letter case does not change the answer, since
    ///         <see cref="Path.GetRelativePath" /> ignores case there: one below the directory is inside, and one
    ///         beside it outside, however either spells the directories they share.
    ///         <see cref="ThrowIfUnpassable" /> refuses one that is inside where nothing shows the two spellings
    ///         of a shared directory to be one directory.
    ///     </para>
    /// </remarks>
    public static bool LeavesDirectory(string entry, string directory)
    {
        try
        {
            if (Path.IsPathRooted(entry) && !Path.IsPathFullyQualified(entry)) return false;

            string resolved = Path.TrimEndingDirectorySeparator(Resolve(entry, directory));
            string fromDirectory = Path.GetRelativePath(directory, resolved);
            if (Path.IsPathRooted(fromDirectory) || StartsWithParent(fromDirectory)) return true;

            return HasParentSegment(entry)
                   && !string.Equals(Resolve(fromDirectory, directory), resolved, StringComparison.Ordinal);
        }
        catch (Exception exception) when (FilesystemFailure.Covers(exception))
        {
            return false;
        }
    }

    /// <summary>
    ///     Returns the spelling of <paramref name="entry" /> that an inspection through a caller's solution
    ///     filter in <paramref name="filterDirectory" /> hands <c>jb</c>'s <c>--include</c>:
    ///     <see cref="ToIncludePattern" />'s for an entry at or below that directory, and
    ///     <see cref="ToFilterIncludePattern" />'s for one outside it.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <c>jb</c> matches <c>--include</c> from the filter's own directory and matches no <c>../</c> path
    ///         through a filter, so an entry <see cref="LeavesDirectory" /> finds outside is spelt by its whole
    ///         path. An entry at or below the directory keeps the relative spelling, the one measured for a
    ///         filter beside its solution, and one that gets there through <c>..</c> is respelt without it.
    ///     </para>
    ///     <para>
    ///         Where the whole-path spelling also matches another loaded file, an inspection reports that file
    ///         too. A cleanup through a caller's filter never sends that spelling: <c>CleanupService</c> refuses
    ///         the entry.
    ///     </para>
    ///     <para>
    ///         It never throws: an entry <see cref="LeavesDirectory" /> finds outside has resolved once, so
    ///         <see cref="ToFilterIncludePattern" /> resolves it again, and one the path APIs refuse is returned
    ///         as it is written, as <see cref="ToIncludePattern" /> returns it.
    ///     </para>
    /// </remarks>
    public static string ToCallerFilterIncludePattern(string entry, string filterDirectory)
    {
        if (LeavesDirectory(entry, filterDirectory)) return ToFilterIncludePattern(entry, filterDirectory);
        if (!HasParentSegment(entry)) return ToIncludePattern(entry, filterDirectory);

        try
        {
            string resolved = Resolve(entry, filterDirectory);
            return ToIncludePattern(resolved, filterDirectory);
        }
        catch (Exception exception) when (FilesystemFailure.Covers(exception))
        {
            return entry;
        }
    }

    /// <summary>
    ///     Returns the spelling of <paramref name="entry" /> that a run through no filter of this server's hands
    ///     <c>jb</c>: <see cref="ToCallerFilterIncludePattern" />'s when <paramref name="throughCallersFilter" /> is
    ///     set, where <paramref name="directory" /> is the filter's, and otherwise <see cref="ToIncludePattern" />'s.
    /// </summary>
    public static string IncludePatternFor(string entry, string directory, bool throughCallersFilter)
    {
        return throughCallersFilter
            ? ToCallerFilterIncludePattern(entry, directory)
            : ToIncludePattern(entry, directory);
    }

    /// <summary>
    ///     Throws a <see cref="UserErrorException" /> listing the entries of <paramref name="files" /> that their
    ///     pattern through <paramref name="callersFilter" /> does not carry over (<see cref="WhyInexact" />), if
    ///     there are any.
    /// </summary>
    /// <remarks>
    ///     The message says that nothing was inspected or cleaned up, so it must be called before a run.
    /// </remarks>
    internal static void ThrowIfRespeltInexactly(IReadOnlyList<string> files, string callersFilter)
    {
        string filterDirectory = Path.GetDirectoryName(callersFilter)!;
        List<string> refused = [];
        foreach (string entry in files)
            if (WhyInexact(entry, filterDirectory, Path.DirectorySeparatorChar) is { } reason)
                refused.Add($"  - {entry} ({reason})");

        if (refused.Count == 0) return;

        throw new UserErrorException(
            $"The following files entries cannot be passed to jb exactly through the solution filter \"{callersFilter}\":\n"
            + string.Join("\n", refused)
            + "\njb could match files they do not name, so nothing was inspected or cleaned up. Rewrite those entries or leave them out.");
    }

    /// <summary>
    ///     Returns why the pattern <see cref="ToCallerFilterIncludePattern" /> gives
    ///     <paramref name="entry" /> does not say what the entry says, or <see langword="null" /> where it carries
    ///     the entry over. A <c>..</c> after a wildcard is a reason however the entry is spelt.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         That member resolves an entry it respells. Resolving takes a wildcard away together with the
    ///         directory a <c>..</c> after it leaves, and on Windows it drops a dot at the end of a name. The
    ///         backslashes of the result become slashes, which off Windows turns one name into two. A <c>;</c>
    ///         is judged in the pattern and not in the entry, since the filter's own path is not in a pattern for
    ///         a file below it.
    ///     </para>
    ///     <para>
    ///         An entry passed as it is written is judged on its <c>;</c> and on a <c>..</c> after a wildcard. It is
    ///         also the only kind the path APIs can refuse, so the entry resolved here resolves.
    ///     </para>
    ///     <para>
    ///         <see langword="null" /> does not mean that the pattern matches nothing else: an inspection accepts
    ///         the other files a whole-path pattern can match (<see cref="ToFilterIncludePattern" />).
    ///     </para>
    /// </remarks>
    internal static string? WhyInexact(string entry, string filterDirectory, char directorySeparator)
    {
        // directorySeparator is a parameter so that the rule for a system on which a name can hold a backslash is
        // tested on every system.
        string pattern = ToCallerFilterIncludePattern(entry, filterDirectory);
        if (pattern.Contains(';')) return "jb reads \";\" as the separator between patterns";

        // Ahead of the return for an entry passed as it is written, which a drive-relative one is.
        string[] tail = FromFirstWildcard(entry, directorySeparator);
        if (tail.Contains("..")) return ParentAfterWildcard;
        if (pattern == entry) return null;

        // "." is the filter's directory itself, which holds no name of the entry's.
        string resolved = Resolve(entry, filterDirectory).Replace(directorySeparator, '/');
        string path = pattern.StartsWith("**/", StringComparison.Ordinal) ? pattern[3..] : pattern;
        if (path != "." && !resolved.EndsWith(path, StringComparison.Ordinal))
            return BackslashTurned;

        return EndsAsWritten(pattern, tail) ? null : WildcardTailChanged;
    }

    /// <summary>
    ///     Returns why the pattern <see cref="ToIncludePattern" /> gives <paramref name="entry" /> on a run against
    ///     the solution does not say what the entry says, or <see langword="null" /> where it carries the entry
    ///     over.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         An entry passed as it is written carries over, as a relative one is. Any other is an absolute
    ///         entry that was resolved, with its backslashes made slashes, which off Windows turns one name into
    ///         two.
    ///     </para>
    ///     <para>
    ///         Where the pattern still holds a wildcard, the entry is held to the rule <see cref="WhyInexact" />
    ///         applies: no <c>..</c> after a wildcard, and its segments from the first wildcard on at the end of
    ///         the pattern, which on Windows a name ending in a dot is not. A segment that holds a wildcard
    ///         character counts wherever it is in the entry, so a <c>..</c> after a bracket in the name of a
    ///         directory the entry shares with the solution directory is a reason too.
    ///     </para>
    ///     <para>
    ///         A pattern that holds no wildcard names one file, which <see cref="FindMissing" /> checks against the
    ///         disk, so a wildcard that a <c>..</c> takes out of the entry is no reason.
    ///     </para>
    /// </remarks>
    internal static string? WhyRespeltInexactly(string entry, string solutionDirectory, char directorySeparator)
    {
        // directorySeparator is a parameter for the reason WhyInexact gives.
        string pattern = ToIncludePattern(entry, solutionDirectory);
        if (pattern == entry) return null;

        // The pattern differs from the entry, so the entry resolved once and resolves here.
        string relative = Path.GetRelativePath(solutionDirectory, entry);
        if (directorySeparator != '\\' && relative.Contains('\\')) return BackslashTurned;

        if (!HoldsWildcard(pattern)) return null;

        string[] tail = FromFirstWildcard(entry, directorySeparator);
        if (tail.Contains("..")) return ParentAfterWildcard;

        string below = BelowTheClimb(pattern);
        return EndsAsWritten(below, tail) ? null : WildcardTailChanged;
    }

    /// <summary>
    ///     Returns the refusal for the fully qualified <paramref name="entry" /> where it spells a directory it
    ///     shares with <paramref name="directory" /> in another letter case and nothing shows the two spellings
    ///     to be one directory, or <see langword="null" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <see cref="Path.GetRelativePath" /> ignores case on Windows and macOS, where a directory can keep
    ///         names that differ only in case apart: one marked case-sensitive on Windows, or any on a
    ///         case-sensitive macOS volume. There the absolute path of <c>team/A.cs</c>, given for a solution in
    ///         <c>Team</c>, reaches <c>jb</c> as <c>A.cs</c>, which is the solution's own file.
    ///     </para>
    ///     <para>
    ///         So each shared directory the entry spells differently is looked for in the directory above it,
    ///         taken by <paramref name="directory" />'s spelling. The two spellings are one directory where that
    ///         directory lists one name that matches either without regard to case or Unicode normalization and
    ///         finds a directory under both. More than one such name, none, a listing that fails, and a
    ///         spelling under which no directory is found are each a refusal: a directory that keeps case apart
    ///         lists one name where only one of the two exists. Where the comparison is ordinal, as on Linux, no
    ///         shared directory is spelt differently and nothing is read. The root is left out, as
    ///         <see cref="LeadsBack" /> leaves it out.
    ///     </para>
    ///     <para>
    ///         Normalization counts because APFS finds a name under any of its normalization forms and lists it
    ///         in the form it was created with, on a case-sensitive volume too. Two directories whose names
    ///         differ in case and in form are then both found. NTFS keeps the forms apart, so a Windows
    ///         directory that holds one name in two forms is refused even where it ignores case.
    ///     </para>
    ///     <para>
    ///         A listed name is compared with both spellings, since the decomposed forms of a case pair need not
    ///         be one: U+1E60 is the upper case of U+1E9B, and they decompose to S and to long s, each with a
    ///         dot. Two directories, one found under each spelling, are each listed under a form of that
    ///         spelling, so both are counted whatever the letters.
    ///     </para>
    ///     <para>
    ///         With <paramref name="canDecompose" /> unset the names are compared as they are, and a listed name
    ///         that does not match is a refusal unless it and both spellings are ASCII, since no ASCII name is a
    ///         form of another.
    ///     </para>
    ///     <para>
    ///         The entry must have a pattern that differs from it, which means it and
    ///         <paramref name="directory" /> have resolved once.
    ///     </para>
    /// </remarks>
    internal static string? SharedDirectoryRefusal(
        string entry,
        string directory,
        Func<string, IEnumerable<string>> listNames,
        Func<string, bool> directoryExists,
        bool canDecompose)
    {
        // listNames and directoryExists are parameters so that the rule for a directory that keeps two spellings
        // apart is tested on a filesystem that keeps one, and canDecompose so that the rule for .NET's invariant
        // globalization mode is tested outside it.
        string written = Resolve(entry, directory);
        string relative = Path.GetRelativePath(directory, written);

        // Another volume: the pattern is the entry's own path, and no directory is shared.
        if (Path.IsPathRooted(relative)) return null;

        string own = Path.GetFullPath(directory);
        string[] ownNames = Names(own);
        string[] writtenNames = Names(written);
        string[] relativeSegments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        int climbs = relativeSegments.TakeWhile(segment => segment == "..").Count();
        int shared = Math.Min(ownNames.Length - climbs, writtenNames.Length);

        string parent = Path.GetPathRoot(own)!;
        for (var i = 0; i < shared; i++)
        {
            string ownName = ownNames[i];
            string writtenName = writtenNames[i];
            string sharedDirectory = Path.Combine(parent, ownName);

            if (!string.Equals(ownName, writtenName, StringComparison.Ordinal)
                && WhyNotOneDirectory(parent, ownName, writtenName, listNames, directoryExists, canDecompose) is { } why)
                return $"The files entry \"{entry}\" spells \"{sharedDirectory}\", a directory it shares with "
                       + $"\"{directory}\", as \"{writtenName}\", and {why}. The pattern jb would be given is relative "
                       + $"to \"{directory}\", so it could name files the entry does not. Nothing was inspected or "
                       + $"cleaned up. Spell that directory as \"{directory}\" spells it, or leave the entry out.";

            parent = sharedDirectory;
        }

        return null;
    }

    /// <summary>
    ///     Returns why nothing shows <paramref name="ownName" /> and <paramref name="writtenName" /> to be one
    ///     directory of <paramref name="parent" />, or <see langword="null" /> where they are.
    /// </summary>
    private static string? WhyNotOneDirectory(
        string parent,
        string ownName,
        string writtenName,
        Func<string, IEnumerable<string>> listNames,
        Func<string, bool> directoryExists,
        bool canDecompose)
    {
        string[] names;
        try
        {
            // Read to the end here, since a listing can fail part of the way through.
            names = [.. listNames(parent)];
        }
        catch (Exception exception) when (FilesystemFailure.Covers(exception))
        {
            return $"\"{parent}\" could not be listed, so nothing shows the two spellings are one directory";
        }

        ILookup<bool, string> byMatch = names.ToLookup(name => MatchesInSomeForm(name, ownName, canDecompose) || MatchesInSomeForm(name, writtenName, canDecompose));
        int listed = byMatch[true].Count();
        if (listed > 1)
            return $"\"{parent}\" lists {listed} names that match it without regard to case or Unicode normalization, so the two spellings can be two directories";

        string? notCompared = canDecompose
            ? null
            : byMatch[false].FirstOrDefault(name => !Ascii.IsValid(ownName + writtenName + name));
        if (notCompared is not null)
            return $"\"{parent}\" lists \"{notCompared}\", and .NET's invariant globalization mode cannot tell whether "
                   + "that is another form of the same name, so nothing shows the two spellings are one directory";

        if (listed == 0)
            return $"\"{parent}\" does not list that directory, so nothing shows the two spellings are one directory";

        // A directory that keeps case apart lists the one name and finds nothing under the other spelling.
        string[] spellings = [ownName, writtenName];
        foreach (string spelling in spellings)
        {
            string spelt = Path.Combine(parent, spelling);
            if (!directoryExists(spelt))
                return $"\"{spelt}\" is not found as a directory, so nothing shows the two spellings are one directory";
        }

        return null;
    }

    /// <summary>
    ///     Determines whether <paramref name="name" /> and <paramref name="spelling" /> are the same without regard to
    ///     case and, with <paramref name="canDecompose" /> set, to Unicode normalization.
    /// </summary>
    private static bool MatchesInSomeForm(string name, string spelling, bool canDecompose)
    {
        return canDecompose
            ? string.Equals(Decomposed(name), Decomposed(spelling), StringComparison.OrdinalIgnoreCase)
            : string.Equals(name, spelling, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Returns <paramref name="name" /> with each character that has a canonical decomposition decomposed, or
    ///     as it is where it is not valid Unicode.
    /// </summary>
    /// <remarks>
    ///     The composed form would not do: some letters have a composed character in one case only, such as j
    ///     with a caron.
    /// </remarks>
    private static string Decomposed(string name)
    {
        try
        {
            return name.Normalize(NormalizationForm.FormD);
        }
        catch (ArgumentException)
        {
            // NTFS stores half of a surrogate pair.
            return name;
        }
    }

    /// <summary>Returns the names <paramref name="directory" /> lists.</summary>
    private static IEnumerable<string> ListNames(string directory)
    {
        return new DirectoryInfo(directory).EnumerateFileSystemInfos().Select(listed => listed.Name);
    }

    /// <summary>Returns the names of <paramref name="path" /> below its root, in order.</summary>
    private static string[] Names(string path)
    {
        return BelowRoot(path).Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    ///     Returns <paramref name="pattern" /> without the <c>..</c> segments it starts with.
    /// </summary>
    private static string BelowTheClimb(string pattern)
    {
        string[] segments = pattern.Split('/');
        int climbs = segments.TakeWhile(segment => segment == "..").Count();
        return string.Join('/', segments.Skip(climbs));
    }

    /// <summary>
    ///     Returns the segments of <paramref name="entry" /> from the first one that holds a wildcard, or none where
    ///     no segment does.
    /// </summary>
    private static string[] FromFirstWildcard(string entry, char directorySeparator)
    {
        string[] segments = entry.Split('/', directorySeparator);
        int first = Array.FindIndex(segments, HoldsWildcard);
        return first < 0 ? [] : segments[first..];
    }

    /// <summary>
    ///     Determines whether <paramref name="pattern" /> ends with <paramref name="tail" />, an entry's segments
    ///     from its first wildcard on, or there are none.
    /// </summary>
    /// <remarks>
    ///     The pattern can also be the shorter of the two: a directory the filter is in can have a bracket in its
    ///     name, which reads as a wildcard and is not in the pattern.
    /// </remarks>
    private static bool EndsAsWritten(string pattern, string[] tail)
    {
        if (tail.Length == 0) return true;

        IEnumerable<string> names = tail.Where(segment => segment is not ("" or "."));
        string written = "/" + string.Join("/", names);
        string given = "/" + pattern.TrimEnd('/');
        return given.EndsWith(written, StringComparison.Ordinal) || written.EndsWith(given, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Determines whether <paramref name="entry" /> is relative and has a <c>..</c> among its segments.
    /// </summary>
    private static bool HasParentSegment(string entry)
    {
        if (Path.IsPathRooted(entry)) return false;

        string[] segments = entry.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return segments.Contains("..");
    }

    /// <summary>
    ///     Determines whether the first segment of <paramref name="relativePath" /> is <c>..</c>, which the first
    ///     two characters of a name such as <c>..cache</c> are not.
    /// </summary>
    private static bool StartsWithParent(string relativePath)
    {
        if (!relativePath.StartsWith("..", StringComparison.Ordinal)) return false;

        return relativePath.Length == 2
               || relativePath[2] == Path.DirectorySeparatorChar
               || relativePath[2] == Path.AltDirectorySeparatorChar;
    }

    /// <summary>
    ///     Determines whether <paramref name="text" /> holds a wildcard character: <c>*</c>, <c>?</c> or <c>[</c>.
    /// </summary>
    /// <remarks>
    ///     It reads the one string, so it answers for a path segment, a directory's path or a pattern. Whether a
    ///     <c>files</c> entry is a wildcard is <see cref="IsWildcard" />'s question.
    /// </remarks>
    public static bool HoldsWildcard(string text)
    {
        return text.AsSpan().IndexOfAny('*', '?', '[') >= 0;
    }

    /// <summary>
    ///     Determines whether a <c>files</c> entry is a wildcard, left for <c>jb</c> to expand and never checked
    ///     as a single file: both the entry and its include pattern hold a wildcard character. The pattern read
    ///     is the one <see cref="ToIncludePattern" /> spells, or
    ///     <see cref="ToCallerFilterIncludePattern" />'s where <paramref name="throughCallersFilter" /> is set.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A bracket in the name of a directory an absolute entry shares with the solution directory is not
    ///         in the pattern <see cref="ToIncludePattern" /> spells, and asks jb for nothing. The whole-path
    ///         pattern <see cref="ToCallerFilterIncludePattern" /> gives an entry outside a caller's filter keeps
    ///         it, and jb can match that to other files. The same pattern can hold a bracket the entry was not
    ///         written with, and such an entry names one file.
    ///     </para>
    ///     <para>
    ///         An inspection sets <paramref name="throughCallersFilter" /> when it runs through a caller's
    ///         filter. A cleanup does not, whatever spelling its run then sends: it refuses an entry outside the
    ///         filter's directory whether or not the entry is missing. One limit follows. A relative entry that
    ///         leaves that directory and comes back by a name with a bracket is taken for a wildcard, so a
    ///         cleanup neither reports it missing nor hashes it.
    ///     </para>
    ///     <para>
    ///         An entry that is no wildcard here is one <see cref="FindMissing" /> checks against the disk for the
    ///         same arguments, so past that check it names a file that exists. It never throws, since neither
    ///         spelling does.
    ///     </para>
    /// </remarks>
    public static bool IsWildcard(string entry, string solutionDirectory, bool throughCallersFilter = false)
    {
        if (!HoldsWildcard(entry)) return false;

        string pattern = IncludePatternFor(entry, solutionDirectory, throughCallersFilter);
        return HoldsWildcard(pattern);
    }

    /// <summary>
    ///     Returns the entries in <paramref name="files" /> that do not resolve to an existing file.
    /// </summary>
    /// <remarks>
    ///     A wildcard, as <see cref="IsWildcard" /> finds one for the same
    ///     <paramref name="throughCallersFilter" />, is left for jb to expand and is never reported. Any other
    ///     entry is resolved against <paramref name="solutionDirectory" /> (an absolute entry ignores it). A blank
    ///     entry is reported as missing rather than throwing, so the caller is told which entry it could not use:
    ///     <see cref="ResolvesToExistingFile" /> catches what <see cref="Path.GetFullPath(string,string)" /> raises
    ///     on the empty string and answers false.
    /// </remarks>
    public static List<string> FindMissing(IReadOnlyList<string> files, string solutionDirectory, bool throughCallersFilter = false)
    {
        List<string> missing = [];
        foreach (string entry in files)
        {
            if (IsWildcard(entry, solutionDirectory, throughCallersFilter)) continue;

            if (!ResolvesToExistingFile(entry, solutionDirectory)) missing.Add(entry);
        }

        return missing;
    }

    /// <summary>
    ///     Throws a <see cref="UserErrorException" /> naming the first of <paramref name="entries" /> that cannot
    ///     reach <c>jb</c> as one include pattern that says what the entry says.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <c>jb</c> reads <c>;</c> as the separator between include patterns, and the patterns are joined
    ///         with it, so a pattern holding one reaches <c>jb</c> as several: a cleanup of a file named
    ///         <c>A.cs;B.cs</c> would be a request to rewrite <c>A.cs</c> and <c>B.cs</c>. <see cref="Split" />
    ///         keeps such an entry whole when it names a file that exists or holds nothing but delimiters. The
    ///         <c>;</c> is looked for in the pattern <see cref="ToIncludePattern" /> spells, not in the entry:
    ///         an absolute entry on the solution's own volume reaches <c>jb</c> relative to the solution
    ///         directory, without whatever that directory's own path holds.
    ///     </para>
    ///     <para>
    ///         An entry <see cref="Split" /> keeps whole for a directory it shares with the solution directory is
    ///         refused as well, unless it names a file that exists or its pattern holds no delimiter and leads back
    ///         to it (<see cref="LeadsBack" />). It can be several paths joined, or one whose pattern would match
    ///         files it does not name.
    ///     </para>
    ///     <para>
    ///         With <paramref name="throughCallersFilter" /> set, any other <c>;</c> is left to
    ///         <see cref="ThrowIfRespeltInexactly" />, which reads the spelling a run through a caller's
    ///         filter sends: <see cref="ToCallerFilterIncludePattern" /> respells an entry that leaves the
    ///         filter's directory and comes back, and the directory it came back through is not in the pattern.
    ///     </para>
    ///     <para>
    ///         A NUL cannot be carried on a command line, which process creation takes as NUL-terminated text.
    ///         A wildcard entry is not resolved against the disk, so a NUL in one is caught here. Length is not
    ///         checked: an entry that takes the command line past the operating system's limit is not refused,
    ///         an inspection that lists it as missing still sends it, and the run fails at process creation.
    ///     </para>
    ///     <para>
    ///         On a run against the solution an absolute entry is refused as well where its pattern does not say
    ///         what the entry says (<see cref="WhyRespeltInexactly" />). With
    ///         <paramref name="throughCallersFilter" /> set that is left to
    ///         <see cref="ThrowIfRespeltInexactly" />, which reads the spelling such a run sends.
    ///     </para>
    ///     <para>
    ///         An absolute entry given relative to <paramref name="solutionDirectory" /> is refused where it spells
    ///         a directory the two share in another letter case and nothing shows the two spellings to be one
    ///         directory (<see cref="SharedDirectoryRefusal" />). An entry outside a caller's filter is not given
    ///         relative to the filter's directory, so it is not judged.
    ///     </para>
    ///     <para>
    ///         The message says that nothing was inspected or cleaned up, so it must be called before a run.
    ///         The spelling read here is the solution-wide one. A pattern spelt any other way is held to the same
    ///         rule where the <c>--include</c> argument is joined.
    ///     </para>
    /// </remarks>
    public static void ThrowIfUnpassable(IReadOnlyList<string>? entries, string solutionDirectory, bool throughCallersFilter)
    {
        if (entries is null) return;

        foreach (string entry in entries)
        {
            if (entry.Contains('\0'))
            {
                string shown = entry.Replace("\0", "\\0");
                throw new UserErrorException(
                    $"The files entry \"{shown}\" holds a NUL character, which cannot be passed on jb's command "
                    + "line. Nothing was inspected or cleaned up.");
            }

            string pattern = ToIncludePattern(entry, solutionDirectory);
            if (SharesADelimiterDirectory(entry, pattern, solutionDirectory)
                && !ResolvesToExistingFile(entry, solutionDirectory)
                && !CarriesOver(entry, pattern, solutionDirectory))
                throw new UserErrorException(
                    $"The files entry \"{entry}\" holds \";\" or \",\" in the name of a directory it shares with "
                    + $"\"{solutionDirectory}\", and the pattern jb would be given for it, \"{pattern}\", may not name "
                    + "the same files. Nothing was inspected or cleaned up. If the entry joins several paths, pass each "
                    + "as an entry of its own. If it is one path, rewrite it or leave it out, and do not respell it as a "
                    + "relative path that holds \";\" or \",\", which would be split.");

            if (!throughCallersFilter && pattern.Contains(';'))
                throw new UserErrorException(
                    $"The files entry \"{entry}\" still holds \";\" after joined paths were split. jb reads \";\" "
                    + "as the separator between include patterns, so the entry cannot reach it as one pattern. "
                    + "Nothing was inspected or cleaned up.");

            if (!throughCallersFilter && WhyRespeltInexactly(entry, solutionDirectory, Path.DirectorySeparatorChar) is { } reason)
                throw new UserErrorException(
                    $"The files entry \"{entry}\" cannot be passed to jb exactly ({reason}): the pattern jb would be "
                    + $"given for it, \"{pattern}\", could match files it does not name. Nothing was inspected or "
                    + "cleaned up. Rewrite the entry or leave it out.");

            // An entry outside a caller's filter is not given relative to the filter's directory.
            if (pattern != entry
                && !(throughCallersFilter && LeavesDirectory(entry, solutionDirectory))
                && SharedDirectoryRefusal(entry, solutionDirectory, ListNames, Directory.Exists, CanDecompose) is { } refusal)
                throw new UserErrorException(refusal);
        }
    }

    /// <summary>
    ///     Determines whether <paramref name="entry" /> names a file that exists, per <see cref="Resolve" />.
    /// </summary>
    public static bool ResolvesToExistingFile(string entry, string solutionDirectory)
    {
        try
        {
            return File.Exists(Resolve(entry, solutionDirectory));
        }
        catch (Exception exception) when (FilesystemFailure.Covers(exception))
        {
            // A path Path.GetFullPath rejects outright names no file — an embedded null as an
            // ArgumentException, an entry past the operating system's path limit as PathTooLongException.
            return false;
        }
    }

    /// <summary>
    ///     Returns the fragments <paramref name="entry" /> splits into, or <see langword="null" /> when it must
    ///     be kept verbatim.
    /// </summary>
    private static List<string>? SplitEntry(string entry, string solutionDirectory)
    {
        if (entry.AsSpan().IndexOfAny(Delimiters) < 0) return null;
        if (ResolvesToExistingFile(entry, solutionDirectory)) return null;

        string pattern = ToIncludePattern(entry, solutionDirectory);
        if (SharesADelimiterDirectory(entry, pattern, solutionDirectory)) return null;

        List<string> fragments =
        [
            .. entry.Split(Delimiters)
                .Select(fragment => fragment.Trim())
                .Where(fragment => fragment.Length > 0)
        ];

        return fragments.Count > 0 ? fragments : null;
    }

    /// <summary>
    ///     Determines whether <paramref name="entry" />, whose <see cref="ToIncludePattern" /> spelling is
    ///     <paramref name="pattern" />, is an absolute path that shares with <paramref name="solutionDirectory" /> a
    ///     directory that has a delimiter in its name.
    /// </summary>
    /// <remarks>
    ///     The pattern of such an entry is without the shared directories, so it holds fewer delimiters than the
    ///     entry resolved. The entry is not counted as it is written, because resolving a <c>..</c> can take a
    ///     delimiter away too: the one between two joined paths, where the second climbs out of its first
    ///     directory.
    /// </remarks>
    private static bool SharesADelimiterDirectory(string entry, string pattern, string solutionDirectory)
    {
        // A relative entry comes back as it is written, and so does one the path APIs refuse to resolve.
        if (pattern == entry) return false;

        string resolved = Resolve(entry, solutionDirectory);
        return resolved.Count(Delimiters.Contains) > pattern.Count(Delimiters.Contains);
    }

    /// <summary>
    ///     Determines whether <paramref name="pattern" />, the one <see cref="ToIncludePattern" /> gives the
    ///     absolute <paramref name="entry" />, is one path that names what the entry names.
    /// </summary>
    private static bool CarriesOver(string entry, string pattern, string solutionDirectory)
    {
        if (pattern.AsSpan().IndexOfAny(Delimiters) >= 0) return false;

        try
        {
            string leadsTo = Resolve(pattern, solutionDirectory);
            return LeadsBack(entry, leadsTo, Path.DirectorySeparatorChar);
        }
        catch (Exception exception) when (FilesystemFailure.Covers(exception))
        {
            // Joined to the solution directory again, the pattern can be past the operating system's path limit
            // where the entry was not.
            return false;
        }
    }

    /// <summary>
    ///     Determines whether <paramref name="leadsTo" />, the path an entry's pattern resolves to, is
    ///     <paramref name="entry" /> as it is written, less what changes nothing in it: a <c>.</c>, a doubled or
    ///     trailing separator, and a name a <c>..</c> leaves again.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Resolving an entry can change what it names. A <c>..</c> after a wildcard takes away part of what the
    ///         wildcard asks for, and one after a name with a delimiter can take away the end of one joined path
    ///         and the start of the next, so neither leads back. On Windows a dot at the end of a name goes, and
    ///         on Windows and macOS <see cref="Path.GetRelativePath" /> takes a directory whose name differs in case
    ///         for the solution's own. Off Windows a backslash in a name becomes a slash.
    ///     </para>
    ///     <para>
    ///         The root is left out of the comparison, since a drive letter in either case is one drive.
    ///     </para>
    /// </remarks>
    internal static bool LeadsBack(string entry, string leadsTo, char directorySeparator)
    {
        // directorySeparator is a parameter so that the rule for a system on which a name can hold a backslash is
        // tested on every system.
        List<string> names = [];
        foreach (string segment in BelowRoot(entry).Split('/', directorySeparator))
        {
            if (segment is "" or ".") continue;

            if (segment != "..")
            {
                names.Add(segment);
                continue;
            }

            if (names.Count == 0) continue;
            if (names.Exists(HoldsWildcard) || names[^1].AsSpan().IndexOfAny(Delimiters) >= 0) return false;

            names.RemoveAt(names.Count - 1);
        }

        IEnumerable<string> reached = BelowRoot(leadsTo).Split('/', directorySeparator).Where(segment => segment.Length > 0);
        return reached.SequenceEqual(names, StringComparer.Ordinal);
    }

    /// <summary>
    ///     Returns <paramref name="path" /> without its root and the separators that follow it.
    /// </summary>
    private static string BelowRoot(string path)
    {
        string root = Path.GetPathRoot(path) ?? string.Empty;
        return path[root.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}