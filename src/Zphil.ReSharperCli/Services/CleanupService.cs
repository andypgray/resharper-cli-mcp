using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Formatting;

namespace Zphil.ReSharperCli.Services;

/// <summary>
///     Runs <c>jb cleanupcode</c> in place over the given files with a named profile, and classifies what
///     changed by hashing each concrete file before and after the run.
/// </summary>
/// <remarks>
///     A non-zero exit (an unknown profile, say, or an <c>--include</c> set that matched nothing) surfaces from
///     <see cref="JbRunner" /> and is restated as a failed pass by <see cref="FailedPassMessage" />.
/// </remarks>
internal sealed class CleanupService(JbRunner jbRunner, CleanupFilter cleanupFilter, ILogger<CleanupService> logger)
{
    /// <summary>The profile applied when the caller does not specify one.</summary>
    public const string DefaultProfile = "Built-in: Full Cleanup";

    /// <summary>
    ///     The <c>jb</c> subcommand this service runs, which <see cref="JbRunner" /> tells apart by name.
    /// </summary>
    internal const string Subcommand = "cleanupcode";

    /// <summary>
    ///     The built-in profile that reformats and leaves usings alone, which the build-first note names as its cure
    ///     and is not raised for.
    /// </summary>
    internal const string UsingsKeptProfile = "Built-in: Reformat Code";

    /// <summary>
    ///     Cleans up <paramref name="files" /> in <paramref name="config" />'s solution with
    ///     <paramref name="profile" />, and classifies what changed.
    /// </summary>
    public async Task<CleanupOutcome> RunAsync(
        ResolvedConfig config,
        IReadOnlyList<string> files,
        string? profile,
        CancellationToken cancellationToken,
        Action<string>? onProgress = null)
    {
        // An unspecified profile resolves to the solution's own declared profile before the built-in
        // default, so a repo that narrowed its cleanup gets that narrowing on every call — including the
        // calls of an agent that does not know the profile exists. A blank argument reads as unspecified,
        // matching how a blank declared profile reads. Resolved here rather than by the caller so every
        // entry into cleanup gets the same chain, and the profile this run reports is the one it used.
        string resolvedProfile = CleanupProfileReader.Normalize(profile) ?? DeclaredProfileOrDefault(config);

        // This tool mutates files in place, so verify concrete paths exist before invoking jb — a typo
        // should fail fast and name the offending path, not silently clean up nothing.
        string solutionDirectory = config.SolutionDirectory;
        List<string> missing = FilePathList.FindMissing(files, solutionDirectory);
        if (missing.Count > 0)
            throw new UserErrorException(
                $"The following files were not found (relative to the solution root \"{solutionDirectory}\", or absolute):\n"
                + string.Join("\n", missing.Select(file => $"  - {file}")));

        // Through a caller's filter jb matches no ../ path, and the whole-path pattern that would reach the
        // file can also match another one, which a cleanup would rewrite unasked. So the entry is refused.
        if (config.SolutionFilterPath is { } callersFilter)
        {
            List<string> outside = files.Where(entry => FilePathList.LeavesDirectory(entry, solutionDirectory)).ToList();
            if (outside.Count > 0)
                throw new UserErrorException(OutsideTheFilterMessage(callersFilter, config.SolutionPath, outside));

            FilePathList.ThrowIfRespeltInexactly(files, callersFilter);
        }

        // The missing-file check's own answer, so each entry that check held to naming a file is hashed and
        // classified as one. Index-aligned with files, as the hashes are.
        List<bool> wildcards = files.Select(entry => FilePathList.IsWildcard(entry, solutionDirectory)).ToList();

        // Index-aligned with files rather than a dictionary: duplicate entries and case-insensitive Windows
        // paths would collide, and the displayed entry must stay aligned. Wildcards get no snapshot, since jb
        // expands them and they are never a single file.
        // Taken before the run queues, so a file that another cleanup rewrites during the wait is classified as
        // changed by this run as well.
        var beforeHashes = new List<byte[]?>(files.Count);
        for (var i = 0; i < files.Count; i++)
            beforeHashes.Add(wildcards[i] ? null : HashFile(FilePathList.Resolve(files[i], solutionDirectory)));

        // After validation, which Decide relies on. config keeps naming the solution the files resolve against: a
        // filter changes only what jb loads and how --include has to spell the files.
        // Decided before the run queues too: the project files are not read again when the wait ends, so a
        // reference added to one during it is not in the filter.
        CleanupScope scope = cleanupFilter.Decide(config, files);
        SolutionFilterPlan? filter = scope.Filter;
        bool throughCallersFilter = config.SolutionFilterPath is not null;
        List<string> patterns = IncludePatterns(files, solutionDirectory, filter is not null, throughCallersFilter);
        List<string> arguments = BuildArguments(config, patterns, resolvedProfile, filter?.Path);

        try
        {
            await jbRunner.RunAsync(config, arguments, cancellationToken, onProgress, scope);
        }
        catch (JbExitCodeException exception)
        {
            throw new UserErrorException(FailedPassMessage(exception, patterns), exception);
        }

        // jb has exited (ProcessRunner awaits WaitForExitAsync), so the files are settled for re-hashing.
        var entries = new List<CleanupEntry>(files.Count);
        for (var i = 0; i < files.Count; i++)
            entries.Add(new CleanupEntry(files[i], Classify(files[i], wildcards[i], beforeHashes[i], solutionDirectory)));

        // Debug: this is already in the response, and its interest to the log is the ratio over time rather
        // than any one call. A profile that stopped matching anything shows up here as pass after pass
        // rewriting nothing, which a caller reading only the response takes for "nothing needed changing".
        logger.LogDebug(
            "jb cleanupcode with profile {CleanupProfile} rewrote {ChangedCount} of {RequestedCount} requested entries",
            resolvedProfile,
            entries.Count(entry => entry.Status == CleanupFileStatus.Changed),
            files.Count);

        return new CleanupOutcome(resolvedProfile, entries)
        {
            SharedCompile = ReadSharedCompile(config, resolvedProfile, entries)
        };
    }

    /// <summary>
    ///     Reads, for each entry this run rewrote or could not hash, whether more than one project may compile it.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Made after the run and whether or not it went through a filter: <c>jb</c> cleans a file as one
    ///         project sees it with any set of projects loaded, so the answer does not depend on the filter's
    ///         decision. For a solution filter the projects are those of the solution it named when the run
    ///         started, since a build of that solution compiles all of them. The filter is the caller's file and
    ///         may have changed while <c>jb</c> ran, so it is not read again. A file named twice, or under two
    ///         spellings, is read and counted once.
    ///     </para>
    ///     <para>
    ///         The files are rewritten by now, so a reading that fails must not turn a completed cleanup into a
    ///         reported error: the failure is logged as a warning, and each entry it left unanswered is counted as
    ///         not checked, as is an entry whose solution or projects could not be read.
    ///     </para>
    /// </remarks>
    private SharedCompileFindings ReadSharedCompile(
        ResolvedConfig config,
        string profile,
        IReadOnlyList<CleanupEntry> entries)
    {
        if (profile == UsingsKeptProfile) return SharedCompileFindings.None;

        // A named file resolves without throwing, since it was resolved to be hashed before the run.
        List<CleanupEntry> rewritten = entries
            .Where(entry => entry.Status is CleanupFileStatus.Changed or CleanupFileStatus.StatusUnknown)
            .DistinctBy(entry => FilePathList.Resolve(entry.Display, config.SolutionDirectory), SolutionModel.PathComparer)
            .ToList();
        if (rewritten.Count == 0) return SharedCompileFindings.None;

        // Counted by the entry as it is written: a wildcard resolves to no one file.
        int patterns = entries
            .Where(entry => entry.Status == CleanupFileStatus.Pattern)
            .Select(entry => entry.Display)
            .Distinct(StringComparer.Ordinal)
            .Count();

        List<SharedFile> shared = [];
        var answered = 0;
        string? firstUnread = null;
        string solutionPath = config.SolutionPath;
        string? behindFilter = config.SolutionFilterPath is null ? null : solutionPath;
        try
        {
            ModelReading<IReadOnlyList<SolutionProject>> solution = SolutionModel.ReadProjects(solutionPath);
            if (solution.Value is not { } projects)
            {
                firstUnread = solution.Declined;
            }
            else
            {
                ProjectReadings readings = new(Path.GetDirectoryName(solutionPath)!);
                foreach (CleanupEntry entry in rewritten)
                {
                    string file = FilePathList.Resolve(entry.Display, config.SolutionDirectory);
                    SecondCompilerReading reading = CompileOwnership.SecondCompiler(projects, file, readings);
                    if (reading.NotRead is { } reason)
                    {
                        firstUnread ??= reason;
                        continue;
                    }

                    answered++;
                    if (reading.Shared is { } compilers) shared.Add(new SharedFile(entry.Display, entry.Status, compilers));
                }
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Could not read which projects may compile the files the cleanup of {SolutionPath} rewrote; each one not yet answered is counted as not checked",
                config.SolutionPath);

            firstUnread ??= exception.Message;
        }

        int unread = rewritten.Count - answered;
        logger.LogDebug(
            "Of {RewrittenCount} rewritten entries, {SharedCount} may be compiled by more than one project and {UnreadCount} could not be read ({FirstUnread})",
            rewritten.Count,
            shared.Count,
            unread,
            firstUnread);

        return new SharedCompileFindings(shared, patterns + unread) { SolutionBehindFilter = behindFilter };
    }

    /// <summary>
    ///     Builds the <c>jb cleanupcode</c> argument list over <paramref name="includePatterns" />, already spelt
    ///     for <c>jb</c>, against <paramref name="filterPath" /> when there is one, and otherwise the caller's
    ///     filter or the solution. Order is pinned by tests.
    /// </summary>
    internal static List<string> BuildArguments(
        ResolvedConfig config,
        IReadOnlyList<string> includePatterns,
        string profile,
        string? filterPath = null)
    {
        List<string> arguments =
        [
            Subcommand,
            filterPath ?? config.TargetPath,
            $"--profile={profile}",
            "--no-build",
            JbRunner.IncludeArgument(includePatterns)
        ];

        JbRunner.AppendConfigArguments(arguments, config);

        return arguments;
    }

    private static string OutsideTheFilterMessage(string filterPath, string solutionPath, IReadOnlyList<string> outside)
    {
        return $"resharper_cleanup cannot name the following files to jb exactly through the solution filter \"{filterPath}\", "
               + "because, as they are spelt, they are outside its directory:\n"
               + string.Join("\n", outside.Select(file => $"  - {file}"))
               + $"\nPass the solution \"{solutionPath}\" as solutionPath instead, or use a filter stored at or above the files.";
    }

    /// <summary>
    ///     Returns each of <paramref name="files" /> spelt the way <c>jb</c>'s <c>--include</c> matches it: by
    ///     <see cref="FilePathList.ToIncludePattern" /> for a solution-wide run, anchored on the whole path when
    ///     <paramref name="throughServersFilter" /> is set, since the server's own filter lives in another
    ///     directory, and relative to the filter's directory when <paramref name="throughCallersFilter" /> is.
    /// </summary>
    /// <remarks>
    ///     <see cref="FilePathList.ToCallerFilterIncludePattern" /> spells an entry outside a caller's filter by its
    ///     whole path, and none reaches it from here: <see cref="RunAsync" /> has refused every such entry.
    /// </remarks>
    internal static List<string> IncludePatterns(
        IReadOnlyList<string> files,
        string solutionDirectory,
        bool throughServersFilter,
        bool throughCallersFilter)
    {
        return files
            .Select(entry => throughServersFilter
                ? FilePathList.ToFilterIncludePattern(entry, solutionDirectory)
                : FilePathList.IncludePatternFor(entry, solutionDirectory, throughCallersFilter))
            .ToList();
    }

    /// <summary>
    ///     Returns the profile a call that names none runs with: the one the settings declare, else
    ///     <see cref="DefaultProfile" />.
    /// </summary>
    /// <remarks>
    ///     Throws when a settings file was found and could not be read. The profile it declares is unknown, and
    ///     <see cref="DefaultProfile" /> is the broadest built-in profile, so running it could rewrite the code
    ///     a declared profile exists to protect. The message leads with the <see cref="ConfigWarningBanner" />,
    ///     because the file it names can be one resolution fell through to past a missing
    ///     <c>JB_SETTINGS_PATH</c>, and the error is the whole result.
    /// </remarks>
    private static string DeclaredProfileOrDefault(ResolvedConfig config)
    {
        if (config.CleanupProfileFailure is not { } failure) return config.CleanupProfile ?? DefaultProfile;

        throw new UserErrorException(
            ConfigWarningBanner.For(config.Warnings)
            + $"Could not read the ReSharper settings file \"{failure.Path}\" "
            + $"({ConfigWarningBanner.SingleLine(failure.Reason)}), so the cleanup profile it may declare is "
            + "unknown. No file was cleaned up. Repair the file, or pass the profile argument to name the "
            + "profile to run.");
    }

    /// <summary>
    ///     Restates a non-zero <c>jb cleanupcode</c> exit in cleanup's own terms.
    /// </summary>
    /// <remarks>
    ///     The failure it exists for reads as a success: <c>jb</c> exits 3 with "No items were found to
    ///     cleanup", and an agent that has just made a run of edits reads that tail as "nothing needed changing"
    ///     and moves on. Only this class knows the caller named specific files and got none of them, so only
    ///     this class can say so, and it lists the patterns <c>jb</c> was given (translated, unlike the report's
    ///     own entries) because that spelling is the thing the caller cannot see.
    /// </remarks>
    private static string FailedPassMessage(JbExitCodeException failure, IReadOnlyList<string> patterns)
    {
        // Unbounded, as the missing-files error is: a caller that named the files is owed every one of them.
        IEnumerable<string> lines = patterns.Select(pattern => $"  - {pattern}");
        string listed = string.Join("\n", lines);

        string reported = failure.StandardErrorTail.Length > 0
            ? $"jb reported: {failure.StandardErrorTail}\n"
            : string.Empty;

        return $"jb cleanupcode exited with code {failure.ExitCode}. No file was cleaned up — treat this as a "
               + "failed pass, not as \"nothing needed changing\".\n"
               + reported
               + $"The {patterns.Count} --include pattern(s) it was given:\n"
               + listed
               + "\njb matches --include against the files that belong to a project in the solution. A file "
               + "that is on disk but in no project matches nothing.";
    }

    /// <summary>
    ///     Classifies one requested entry: a pattern where <paramref name="isWildcard" /> is set, and otherwise
    ///     by its hash after the run against <paramref name="beforeHash" />.
    /// </summary>
    private static CleanupFileStatus Classify(string entry, bool isWildcard, byte[]? beforeHash, string solutionDirectory)
    {
        if (isWildcard) return CleanupFileStatus.Pattern;

        byte[]? afterHash = HashFile(FilePathList.Resolve(entry, solutionDirectory));
        if (beforeHash is null || afterHash is null) return CleanupFileStatus.StatusUnknown;

        return beforeHash.AsSpan().SequenceEqual(afterHash)
            ? CleanupFileStatus.Unchanged
            : CleanupFileStatus.Changed;
    }

    /// <summary>
    ///     Returns the SHA-256 of the file's content, or <see langword="null" /> if it cannot be read.
    /// </summary>
    /// <remarks>
    ///     A content hash, because <c>(length, mtime)</c> false-positives on a touch-with-identical-content and
    ///     false-negatives on a same-length edit, while holding the raw bytes would pin every before-buffer
    ///     across a jb run that can last minutes. Never throws: classification is observability only, and a
    ///     transient lock (AV/indexer) or a file jb deleted must not turn a completed cleanup into a reported
    ///     error. It can block: the read is synchronous and takes no cancellation token, so an entry that names
    ///     a FIFO, or a link to a device that never ends, holds the call here, where no run cap applies.
    /// </remarks>
    private static byte[]? HashFile(string resolvedPath)
    {
        try
        {
            using FileStream stream = File.OpenRead(resolvedPath);
            return SHA256.HashData(stream);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}