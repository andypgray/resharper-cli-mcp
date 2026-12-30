using Zphil.ReSharperCli.Discovery;

namespace Zphil.ReSharperCli.Services;

/// <summary>
///     Represents the structured result of a successful <c>jb cleanupcode</c> run: the profile applied and one
///     <see cref="CleanupEntry" /> per requested <c>files</c> entry, in request order.
/// </summary>
/// <remarks>Data only, so it can be rendered at whatever <c>DetailLevel</c> fits the output budget.</remarks>
internal sealed record CleanupOutcome(string Profile, IReadOnlyList<CleanupEntry> Entries)
{
    /// <summary>
    ///     Gets what the reading for a second compiling project found over the entries this run rewrote or could
    ///     not hash.
    /// </summary>
    public SharedCompileFindings SharedCompile { get; init; } = SharedCompileFindings.None;
}

/// <summary>
///     Represents the entries of one cleanup that more than one project may compile, and how many entries the
///     reading could not answer for.
/// </summary>
/// <remarks>
///     <paramref name="NotChecked" /> counts each distinct wildcard entry, which only <c>jb</c> expands, and each
///     distinct entry the run rewrote or could not hash whose reading was not made or could not answer.
/// </remarks>
internal sealed record SharedCompileFindings(IReadOnlyList<SharedFile> Shared, int NotChecked)
{
    public static SharedCompileFindings None { get; } = new([], 0);

    /// <summary>
    ///     Gets the solution a caller's solution filter names, when the cleanup ran against one: the build that
    ///     compiles every project listed, which a build of the filter may not.
    /// </summary>
    public string? SolutionBehindFilter { get; init; }
}

/// <summary>
///     Represents one entry more than one project may compile: the path as the caller wrote it, what the run did
///     to it, and the projects.
/// </summary>
internal sealed record SharedFile(string Display, CleanupFileStatus Status, IReadOnlyList<MayCompile> Compilers);

/// <summary>
///     Represents one requested cleanup target: the path as the caller wrote it, plus what happened to it.
/// </summary>
internal sealed record CleanupEntry(string Display, CleanupFileStatus Status);

/// <summary>
///     Defines what cleanup did to a single requested entry, determined by hashing the file before and after.
/// </summary>
internal enum CleanupFileStatus
{
    /// <summary>A concrete file whose bytes differ after the run — cleanup rewrote it.</summary>
    Changed,

    /// <summary>A concrete file whose bytes are identical after the run — cleanup left it as-authored.</summary>
    Unchanged,

    /// <summary>
    ///     A concrete file whose before- or after-state could not be hashed (e.g. a transient lock); status
    ///     indeterminate.
    /// </summary>
    StatusUnknown,

    /// <summary>A wildcard pattern handed to jb unexpanded — not a single file, so not hashed.</summary>
    Pattern
}