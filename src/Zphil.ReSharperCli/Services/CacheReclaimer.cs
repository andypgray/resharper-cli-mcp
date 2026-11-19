using Microsoft.Extensions.Logging;
using Zphil.ReSharperCli.Execution;

namespace Zphil.ReSharperCli.Services;

/// <summary>
///     Reclaims the ReSharper cache generations of checkouts that are gone: a worktree, clone or copy deleted
///     with its cache still under the cache home, which nothing else removes unless a caller names the old path
///     to a cache reset.
/// </summary>
/// <remarks>
///     <para>
///         A generation's name carries a one-way hash, so the warm markers are the only record of which path
///         each belongs to, and a sweep reads those. Its candidates are therefore the generations a marker
///         attributes to a recorded path. A generation no run ever stamped, and one whose marker records no
///         path, are left to a caller that can name the path.
///     </para>
///     <para>
///         It deletes on <see cref="GoneCheckoutProof" /> and on nothing weaker, evaluated while holding the
///         <see cref="JbRunLock" /> lease of the path the marker records. What goes is every generation that
///         path's hash owns, forks included, as a reset of the path would drop: a fork left behind once its
///         marker is cleared is a directory nothing can attribute again.
///     </para>
///     <para>
///         It is speculative work and holds to the pre-warm's rules. It takes a lease without waiting and skips
///         a path whose lease is held. It enters <see cref="JbRunYield" /> as a speculative claimant, so it does
///         not start while a call the user is waiting on is in flight, and it stops before the next generation
///         once one arrives. Nothing it meets is thrown: every decline and failure is a log line.
///     </para>
///     <para>
///         The marker is how a sweep finds a path, so it is the last thing to go. Before the first delete its
///         generation name is withdrawn, which stops the directory being offered as a seeding donor while it is
///         part deleted. The marker itself is cleared only once every generation and every other sidecar of the
///         path is gone. A delete that fails, a sidecar that will not clear and a sweep stood down part way all
///         leave the marker, nameless and with its write time unchanged, for the next session's sweep to finish.
///     </para>
/// </remarks>
internal sealed class CacheReclaimer(JbRunLock runLock, JbRunYield runYield, ILogger<CacheReclaimer> logger)
{
    /// <summary>Environment variable that turns the reclaim off. Documented spelling: <c>off</c>.</summary>
    internal const string EnableVariable = "RESHARPER_MCP_CACHE_RECLAIM";

    /// <summary>
    ///     Reclaims the cache of every checkout under <paramref name="cacheHome" /> that is proved gone, and
    ///     returns once the cache home has been swept or a call the user is waiting on has stood the sweep down.
    /// </summary>
    /// <remarks>
    ///     Cancelling <paramref name="cancellationToken" /> ends the sweep the way a stand-down does: before the
    ///     next generation, with no exception.
    /// </remarks>
    public async Task SweepAsync(string cacheHome, CancellationToken cancellationToken)
    {
        using JbRunYield.SpeculativeRun? claim = runYield.TryEnterSpeculative(cancellationToken);
        if (claim is null) return;

        IReadOnlyList<(string Key, string MarkerPath)> markers = FindMarkers(cacheHome);

        var reclaimed = 0;
        var stoodDown = false;
        foreach ((string key, string markerPath) in markers)
        {
            if (claim.Token.IsCancellationRequested)
            {
                stoodDown = true;
                break;
            }

            if (await TryReclaimAsync(key, markerPath, cacheHome, claim.Token)) reclaimed++;
        }

        logger.LogDebug(
            "Cache reclaim sweep of {CacheHome} {SweepEnding}: {MarkerCount} warm marker(s) found, {ReclaimedCheckouts} checkout(s) reclaimed",
            cacheHome,
            stoodDown ? "stood down" : "finished",
            markers.Count,
            reclaimed);
    }

    /// <summary>
    ///     Reads every warm marker under the cache home before any is acted on, since a reclaim deletes markers
    ///     and an enumeration must not run over a directory being changed under it.
    /// </summary>
    private IReadOnlyList<(string Key, string MarkerPath)> FindMarkers(string cacheHome)
    {
        try
        {
            return JbWarmMarker.FindAll(cacheHome).ToList();
        }
        catch (Exception exception) when (FilesystemFailure.Covers(exception))
        {
            logger.LogDebug(exception, "Could not read the warm markers under cache home {CacheHome}; nothing is reclaimed", cacheHome);
            return [];
        }
    }

    /// <summary>
    ///     Judges one marker and, where its checkout is proved gone, drops that checkout's cache. Returns whether
    ///     nothing of the checkout is left under the cache home.
    /// </summary>
    private async Task<bool> TryReclaimAsync(
        string key,
        string markerPath,
        string cacheHome,
        CancellationToken standDown)
    {
        // Unlocked, and only to avoid taking the lease of a checkout that is in use. Nothing is deleted on
        // this reading.
        MarkerReading unlocked = Read(markerPath, cacheHome);
        GoneCheckoutVerdict? screenedOut = GoneCheckoutProof.ScreenOut(unlocked.SolutionPath, key, cacheHome, unlocked.Age);
        if (screenedOut is not null || unlocked.SolutionPath is not { } candidatePath)
        {
            LeftAlone(markerPath, screenedOut ?? GoneCheckoutVerdict.NoPathRecorded, unlocked.SolutionPath);
            return false;
        }

        using IDisposable? lease = runLock.TryAcquire(candidatePath, cacheHome);
        if (lease is null)
        {
            logger.LogDebug(
                "Left the ReSharper cache of {RecordedPath} alone: its cache generation is in use, so whether the checkout is gone was not judged",
                candidatePath);

            return false;
        }

        // The marker is read again and the whole proof evaluated inside the lease, so the delete acts on a
        // reading no run can have changed: a run against this path queues on the lease held here. The key
        // check keeps the second reading on the path the lease was taken for.
        MarkerReading reading = Read(markerPath, cacheHome);
        GoneCheckoutVerdict verdict = GoneCheckoutProof.Evaluate(reading.SolutionPath, key, cacheHome, reading.Age);
        if (verdict != GoneCheckoutVerdict.Gone || reading.SolutionPath is not { } solutionPath)
        {
            LeftAlone(markerPath, verdict, reading.SolutionPath);
            return false;
        }

        return await DropAsync(solutionPath, cacheHome, standDown);
    }

    /// <summary>
    ///     Drops every generation <paramref name="solutionPath" /> owns and then its sidecars, for a caller
    ///     holding its lease with the proof in hand.
    /// </summary>
    private async Task<bool> DropAsync(string solutionPath, string cacheHome, CancellationToken standDown)
    {
        IReadOnlyList<JbCacheGeneration> owned;
        try
        {
            owned = JbCacheGenerations.FindFor(cacheHome, solutionPath).Owned;
        }
        catch (Exception exception) when (FilesystemFailure.Covers(exception))
        {
            logger.LogDebug(exception, "Could not read cache home {CacheHome} to reclaim the cache of {RecordedPath}", cacheHome, solutionPath);
            return false;
        }

        if (!JbWarmMarker.WithdrawGenerationName(solutionPath, cacheHome, logger)) return false;

        List<string> dropped = [];
        List<CacheResetFailure> failures = [];
        var stoodDown = false;
        foreach (JbCacheGeneration generation in owned)
        {
            // Before each generation, forks included: a call the user is waiting on is running a whole-solution
            // analysis, and a delete of hundreds of megabytes beside it is work nobody asked for.
            if (standDown.IsCancellationRequested)
            {
                stoodDown = true;
                break;
            }

            // Uncancellable on purpose: the token would only cut the retry wait short, and the stand-down is
            // honoured above, between generations.
            CacheResetFailure? failure = await CacheGenerationDeleter.TryDeleteAsync(generation, CancellationToken.None);

            if (failure is null)
                dropped.Add(generation.Name);
            else
                failures.Add(failure);
        }

        bool nothingLeft = !stoodDown && failures.Count == 0 && TryForget(solutionPath, cacheHome);

        Report(solutionPath, owned.Count, dropped, failures, stoodDown, nothingLeft);
        return nothingLeft;
    }

    /// <summary>
    ///     Clears the sidecars of a path whose generations are all gone, the marker last, and reports whether
    ///     every one of them went.
    /// </summary>
    /// <remarks>
    ///     Each clear swallows its failure, so each is confirmed by looking for the file afterwards. The cost
    ///     record and the tombstone are confirmed absent before the marker is cleared: a marker cleared over a
    ///     sidecar that stayed would leave a file no sweep can find again, and a tombstone left at a path with no
    ///     checkout would deny the seeding to whatever is created there next. A marker that stays is the case
    ///     the next sweep finishes, so it is not reported as nothing left.
    /// </remarks>
    private bool TryForget(string solutionPath, string cacheHome)
    {
        JbCostRecord.Clear(solutionPath, cacheHome, logger);
        JbColdTombstone.Clear(solutionPath, cacheHome, logger);

        bool sidecarsLeft = File.Exists(JbCostRecord.PathFor(solutionPath, cacheHome))
                            || File.Exists(JbColdTombstone.PathFor(solutionPath, cacheHome));
        if (sidecarsLeft) return false;

        JbWarmMarker.Clear(solutionPath, cacheHome, logger);
        return !File.Exists(JbWarmMarker.PathFor(solutionPath, cacheHome));
    }

    /// <summary>Logs what one reclaim did.</summary>
    /// <remarks>
    ///     <c>Information</c> where a generation was deleted or would not delete: a reclaim spawns no <c>jb</c>
    ///     and reports through no tool call, so this line is the only record of why a directory left the cache
    ///     home. A path whose generations were already deleted by hand has only records to clear, and that
    ///     stays at <c>Debug</c>.
    /// </remarks>
    private void Report(
        string solutionPath,
        int ownedCount,
        List<string> dropped,
        List<CacheResetFailure> failures,
        bool stoodDown,
        bool nothingLeft)
    {
        string completion = Completion(stoodDown, nothingLeft);

        if (dropped.Count == 0 && failures.Count == 0)
        {
            logger.LogDebug(
                "The checkout at {RecordedPath} is gone and {OwnedCount} cache generation(s) of it are on disk; none was deleted: {Completion}",
                solutionPath,
                ownedCount,
                completion);

            return;
        }

        logger.LogInformation(
            "Reclaimed the ReSharper cache of {ReclaimedPath}, a checkout that is gone: "
            + "dropped {ReclaimedCount} generation(s) {Reclaimed}, {FailureCount} could not be deleted {Failures}; {Completion}",
            solutionPath,
            dropped.Count,
            dropped,
            failures.Count,
            failures.Select(failure => $"{failure.Name}: {failure.Reason}").ToList(),
            completion);
    }

    private static string Completion(bool stoodDown, bool nothingLeft)
    {
        if (nothingLeft) return "nothing of it is left under the cache home";

        return stoodDown
            ? "stood down for a call the user is waiting on, and the next session's sweep finishes it"
            : "the next session's sweep finishes it";
    }

    /// <summary>Logs that a marker's cache was left where it was, and the verdict that left it.</summary>
    private void LeftAlone(string markerPath, GoneCheckoutVerdict verdict, string? recordedPath)
    {
        logger.LogDebug(
            "Left the ReSharper cache recorded by warm marker {MarkerFile} alone: {Verdict} for {RecordedPath}",
            Path.GetFileName(markerPath),
            verdict,
            recordedPath ?? "no recorded path");
    }

    /// <summary>Reads the two facts of a marker the proof takes: the path it records and its age.</summary>
    private MarkerReading Read(string markerPath, string cacheHome)
    {
        WarmMarkerContent content = JbWarmMarker.TryReadMarker(markerPath, cacheHome, logger);
        return new MarkerReading(content.SolutionPath, JbWarmMarker.AgeOfMarker(markerPath, logger));
    }

    private readonly record struct MarkerReading(string? SolutionPath, TimeSpan? Age);
}