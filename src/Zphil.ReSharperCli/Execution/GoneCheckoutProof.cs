namespace Zphil.ReSharperCli.Execution;

/// <summary>
///     Defines what <see cref="GoneCheckoutProof" /> concluded about the checkout a warm marker records:
///     <see cref="Gone" />, or the reason it could not be proved gone.
/// </summary>
internal enum GoneCheckoutVerdict
{
    /// <summary>
    ///     The solution file and its directory are absent, the nearest surviving ancestor lists something, no
    ///     spelling of the path reaches the first missing directory, and that directory is not where a removable
    ///     volume mounts.
    /// </summary>
    Gone,

    /// <summary>The marker records no solution path, so there is no checkout to look for.</summary>
    NoPathRecorded,

    /// <summary>
    ///     The recorded path is not fully qualified on this operating system: another operating system wrote
    ///     it, and resolving it here would look somewhere it never named.
    /// </summary>
    PathNotFullyQualified,

    /// <summary>
    ///     The recorded path does not derive the key in the marker's own file name, or derives none, so nothing
    ///     binds the path to the marker it was read from.
    /// </summary>
    KeyMismatch,

    /// <summary>The marker's write time cannot be read, or lies in the future.</summary>
    MarkerDateUnusable,

    /// <summary>The marker was last stamped within <see cref="GoneCheckoutProof.Grace" />.</summary>
    MarkerWithinGrace,

    /// <summary>The solution file is still there: a working checkout.</summary>
    SolutionFilePresent,

    /// <summary>
    ///     The solution file is absent and its directory is not: a checkout whose solution moved or was
    ///     renamed, which is not a checkout that is gone.
    /// </summary>
    SolutionDirectoryPresent,

    /// <summary>
    ///     No directory above the solution exists, the shape of an unmounted drive or a disconnected share.
    /// </summary>
    NoSurvivingAncestor,

    /// <summary>A directory the proof has to list, under any spelling of the path, cannot be listed.</summary>
    AncestorUnreadable,

    /// <summary>
    ///     The nearest surviving ancestor lists nothing, the shape of a mount point with nothing mounted on it.
    /// </summary>
    AncestorEmpty,

    /// <summary>
    ///     Some spelling of the path, compared without regard to case, reaches the first missing directory, or
    ///     reaches an entry on the way that is not a directory it can list: another checkout sharing this path's
    ///     cache generation, or something a stat could not reach.
    /// </summary>
    ChildListed,

    /// <summary>
    ///     Everything else reads as gone, and the first missing directory is where a removable volume mounts:
    ///     an unmounted volume and a deleted checkout leave the same listing there.
    /// </summary>
    VolumeNotMounted
}

/// <summary>
///     Represents a fully qualified directory that removable volumes mount under, and the deepest level below it
///     at which a mount point is created on mount and removed on unmount.
/// </summary>
internal readonly record struct VolumeRoot(string Location, int MountDepth);

/// <summary>
///     Decides whether the checkout a warm marker records is gone, on evidence strong enough to delete its
///     cache without being asked.
/// </summary>
/// <remarks>
///     <para>
///         A missing solution file proves nothing: an unmounted drive, a disconnected share and a directory
///         this process may not read all make a file that is there look absent. So absence is read from a
///         directory listing and never from a failed stat. The nearest ancestor of the solution that still
///         exists must list at least one entry, and none of them may carry the name of the missing child.
///         A volume that is not mounted has no such ancestor or an empty one, or has lost its mount point from
///         under a directory in <see cref="VolumeRoots" />, and each of those declines.
///     </para>
///     <para>
///         Names are compared without regard to case on every operating system, because <c>jb</c> hashes the
///         lower-cased path: two checkouts whose paths differ only in case share one cache generation, and on
///         a case-sensitive filesystem one of them can be gone while the other is in use. So the path is
///         walked from its root under every spelling that exists, and a checkout is gone only when none of
///         them reaches the first missing directory.
///     </para>
///     <para>
///         Everything is read at the moment of the call and nothing is remembered, so a caller that deletes on
///         the verdict evaluates it while holding the <see cref="JbRunLock" /> lease of the path it names.
///     </para>
///     <para>
///         One limit is accepted: a cache home shared between machines or containers holds markers for paths
///         that exist on another machine, and a path that is absent here with its parent present reads as
///         gone. The cost is that machine's next run starting cold or seeded.
///     </para>
///     <para>
///         A second limit is accepted: a mount outside <see cref="VolumeRoots" /> that removes its own mount
///         point when it goes lists as a deleted checkout does and reads as gone, at the same cost.
///     </para>
///     <para>
///         A third limit is accepted: a live checkout whose solution file has the gone one's name, and whose
///         path collides with the gone one's in <c>jb</c>'s 32-bit hash, shares its generation. The walk above
///         protects only a case variant, so the generation is deleted while the live checkout uses it, at
///         the same cost.
///     </para>
/// </remarks>
internal static class GoneCheckoutProof
{
    /// <summary>
    ///     How long after its warm marker was last stamped a checkout's cache is left alone, whatever the
    ///     filesystem says.
    /// </summary>
    /// <remarks>
    ///     Long enough that a cache just built stays a seeding donor for the worktree created next, and that a
    ///     checkout whose directory is being moved or re-created is back before its cache is judged.
    /// </remarks>
    internal static readonly TimeSpan Grace = TimeSpan.FromHours(24);

    /// <summary>
    ///     Where removable volumes mount, with the mount point removed again on unmount.
    /// </summary>
    /// <remarks>
    ///     macOS mounts at <c>/Volumes/&lt;name&gt;</c>. Linux desktops mount at <c>/media/&lt;label&gt;</c>,
    ///     <c>/media/&lt;user&gt;/&lt;label&gt;</c> or <c>/run/media/&lt;user&gt;/&lt;label&gt;</c>. A directory
    ///     missing at those levels, or one of these directories itself missing, is no evidence of a deleted
    ///     checkout. One list serves every operating system: no fully qualified Windows path has one of these
    ///     as a prefix, and declining a path under another system's root costs a cache left in place.
    /// </remarks>
    internal static readonly IReadOnlyList<VolumeRoot> VolumeRoots =
        [new("/Volumes", 1), new("/media", 2), new("/run/media", 2)];

    /// <summary>
    ///     Evaluates the whole proof for one marker: what it records, how old it is, and what the filesystem
    ///     lists where its checkout was.
    /// </summary>
    /// <param name="recordedPath">The solution path the marker records, or <see langword="null" /> for none.</param>
    /// <param name="markerKey">The key in the marker's own file name.</param>
    /// <param name="cacheHome">The cache home the marker was found in.</param>
    /// <param name="markerAge">
    ///     The marker's age by the write time its file carries, or <see langword="null" /> when that cannot be
    ///     read.
    /// </param>
    /// <param name="volumeRoots">
    ///     The directories removable volumes mount under, or <see langword="null" /> for
    ///     <see cref="VolumeRoots" />.
    /// </param>
    internal static GoneCheckoutVerdict Evaluate(
        string? recordedPath,
        string markerKey,
        string cacheHome,
        TimeSpan? markerAge,
        // A seam: a parameter so a test can stand a temp directory in for a root no test may write under.
        IReadOnlyList<VolumeRoot>? volumeRoots = null)
    {
        if (ScreenOut(recordedPath, markerKey, cacheHome, markerAge) is { } screenedOut) return screenedOut;

        return recordedPath is null
            ? GoneCheckoutVerdict.NoPathRecorded
            : ReadListing(recordedPath, volumeRoots ?? VolumeRoots);
    }

    /// <summary>
    ///     Returns the reason a marker is not worth taking a lease to evaluate, or <see langword="null" /> when
    ///     only the directory listing can settle it.
    /// </summary>
    /// <remarks>
    ///     The half of the proof that reads nothing but the marker and one stat. It exists so that a sweep takes
    ///     no lease on a checkout whose solution file is still there; passing it proves nothing, and only
    ///     <see cref="Evaluate" /> answers <see cref="GoneCheckoutVerdict.Gone" />.
    /// </remarks>
    internal static GoneCheckoutVerdict? ScreenOut(
        string? recordedPath,
        string markerKey,
        string cacheHome,
        TimeSpan? markerAge)
    {
        if (recordedPath is null) return GoneCheckoutVerdict.NoPathRecorded;

        if (!Path.IsPathFullyQualified(recordedPath)) return GoneCheckoutVerdict.PathNotFullyQualified;

        if (!DerivesKey(recordedPath, cacheHome, markerKey)) return GoneCheckoutVerdict.KeyMismatch;

        if (markerAge is not { } age || age < TimeSpan.Zero) return GoneCheckoutVerdict.MarkerDateUnusable;

        if (age < Grace) return GoneCheckoutVerdict.MarkerWithinGrace;

        if (File.Exists(recordedPath)) return GoneCheckoutVerdict.SolutionFilePresent;

        return null;
    }

    /// <summary>
    ///     Determines whether <paramref name="recordedPath" /> derives <paramref name="markerKey" />, the key
    ///     every sidecar of that path is named by.
    /// </summary>
    /// <remarks>
    ///     A path no path API accepts derives no key and so matches none.
    /// </remarks>
    private static bool DerivesKey(string recordedPath, string cacheHome, string markerKey)
    {
        try
        {
            return string.Equals(JbSidecar.ComputeKey(recordedPath, cacheHome), markerKey, StringComparison.Ordinal);
        }
        catch (Exception exception) when (FilesystemFailure.Covers(exception))
        {
            return false;
        }
    }

    /// <summary>
    ///     Returns the verdict on a solution file already found absent, from what the filesystem lists where its
    ///     checkout was.
    /// </summary>
    private static GoneCheckoutVerdict ReadListing(string solutionPath, IReadOnlyList<VolumeRoot> volumeRoots)
    {
        string? solutionDirectory = Path.GetDirectoryName(solutionPath);
        if (solutionDirectory is null) return GoneCheckoutVerdict.NoSurvivingAncestor;

        if (Directory.Exists(solutionDirectory)) return GoneCheckoutVerdict.SolutionDirectoryPresent;

        string? ancestor = Path.GetDirectoryName(solutionDirectory);
        while (ancestor is not null && !Directory.Exists(ancestor)) ancestor = Path.GetDirectoryName(ancestor);

        if (ancestor is null) return GoneCheckoutVerdict.NoSurvivingAncestor;

        if (ListsNothing(ancestor) is { } unlisted) return unlisted;

        string root = Path.GetPathRoot(solutionPath)!;
        string[] names = Components(solutionPath, root);
        int firstMissing = Components(ancestor, root).Length;

        GoneCheckoutVerdict spellings = ReadSpellings(root, names, firstMissing);
        if (spellings != GoneCheckoutVerdict.Gone) return spellings;

        return IsWhereAVolumeMounts(root, names, firstMissing, volumeRoots)
            ? GoneCheckoutVerdict.VolumeNotMounted
            : GoneCheckoutVerdict.Gone;
    }

    /// <summary>
    ///     Determines whether the directory at <paramref name="firstMissing" /> sits where a removable volume
    ///     mounts: under one of <paramref name="volumeRoots" />, no deeper than its mount depth.
    /// </summary>
    /// <remarks>
    ///     A missing directory above the mount depth counts too, the volume root itself included, since nothing
    ///     below it can be mounted either. Names are compared without regard to case, as the walk compares
    ///     them, which can only decline more often.
    /// </remarks>
    private static bool IsWhereAVolumeMounts(
        string root,
        string[] names,
        int firstMissing,
        IReadOnlyList<VolumeRoot> volumeRoots)
    {
        foreach (VolumeRoot volumeRoot in volumeRoots)
        {
            string? volumeRootRoot = Path.GetPathRoot(volumeRoot.Location);
            if (volumeRootRoot is null || !string.Equals(volumeRootRoot, root, StringComparison.OrdinalIgnoreCase))
                continue;

            string[] rootNames = Components(volumeRoot.Location, volumeRootRoot);
            if (firstMissing >= rootNames.Length + volumeRoot.MountDepth) continue;

            IEnumerable<string> prefix = names.Take(rootNames.Length);
            if (rootNames.SequenceEqual(prefix, StringComparer.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>
    ///     Returns why <paramref name="ancestor" /> is no evidence of absence, or <see langword="null" /> when it
    ///     lists at least one entry.
    /// </summary>
    /// <remarks>
    ///     An empty listing is what a mount point with nothing mounted on it gives, so it declines.
    /// </remarks>
    private static GoneCheckoutVerdict? ListsNothing(string ancestor)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(ancestor).Any() ? null : GoneCheckoutVerdict.AncestorEmpty;
        }
        catch (Exception exception) when (FilesystemFailure.Covers(exception))
        {
            return GoneCheckoutVerdict.AncestorUnreadable;
        }
    }

    /// <summary>
    ///     Walks every spelling of the path from <paramref name="root" />, comparing each name without regard to
    ///     case, and reports whether one reaches the name at <paramref name="firstMissing" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Every directory whose name matches is listed in turn. A matching entry that is not a directory it
    ///         can list, or any match at <paramref name="firstMissing" />, declines: the first is something a stat
    ///         could not reach, and the second is another spelling of the missing directory.
    ///     </para>
    ///     <para>
    ///         Folding with <see cref="StringComparison.OrdinalIgnoreCase" /> matches every pair the hash's ASCII
    ///         fold matches and more, so it can only decline more often.
    ///     </para>
    /// </remarks>
    private static GoneCheckoutVerdict ReadSpellings(string root, string[] names, int firstMissing)
    {
        List<string> spellings = [root];

        for (var depth = 0; depth <= firstMissing; depth++)
        {
            List<string> next = [];

            foreach (string directory in spellings)
            {
                IEnumerable<string> entries;
                try
                {
                    entries = Directory.EnumerateFileSystemEntries(directory).ToList();
                }
                catch (Exception exception) when (FilesystemFailure.Covers(exception))
                {
                    return GoneCheckoutVerdict.AncestorUnreadable;
                }

                foreach (string entry in entries)
                {
                    if (!string.Equals(Path.GetFileName(entry), names[depth], StringComparison.OrdinalIgnoreCase)) continue;

                    if (depth == firstMissing || !Directory.Exists(entry)) return GoneCheckoutVerdict.ChildListed;

                    next.Add(entry);
                }
            }

            // The path's own ancestors are among the matches at every depth above the first missing one, so none
            // means one was removed during the walk.
            if (next.Count == 0 && depth < firstMissing) return GoneCheckoutVerdict.NoSurvivingAncestor;

            spellings = next;
        }

        return GoneCheckoutVerdict.Gone;
    }

    /// <summary>Splits <paramref name="path" /> below <paramref name="root" /> into its names, in order.</summary>
    private static string[] Components(string path, string root)
    {
        return path[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
    }
}