using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Formatting;

namespace Zphil.ReSharperCli.Services;

/// <summary>
///     Represents a <c>jb</c> run that exited non-zero, carrying the code it exited with.
/// </summary>
/// <remarks>
///     A distinct type so a caller can recognise this failure and restate it with knowledge
///     <see cref="JbRunner" /> does not have. Catch this type rather than <see cref="UserErrorException" />:
///     the timeout path throws the base type too, and its message must reach the caller unchanged, because a
///     cleanup killed at the cap may have rewritten files and cannot claim otherwise.
/// </remarks>
internal sealed class JbExitCodeException(string message, int exitCode, string standardErrorTail)
    : UserErrorException(message)
{
    /// <summary>Gets the code <c>jb</c> exited with, which is never zero.</summary>
    public int ExitCode { get; } = exitCode;

    /// <summary>
    ///     Gets the tail of the run's standard error, already bounded by
    ///     <see cref="JbRunner.StandardErrorTail" />, so a caller restating the failure quotes what this
    ///     message quotes rather than re-trimming it.
    /// </summary>
    public string StandardErrorTail { get; } = standardErrorTail;
}

/// <summary>
///     Runs every <c>jb</c> analysis this server starts: it takes the run slot and the cross-process
///     <see cref="JbRunLock" /> for the solution's cache generation, spawns <c>jb</c> under the run timeout,
///     and turns a non-zero exit into a <see cref="JbExitCodeException" /> quoting the tail of standard error.
/// </summary>
/// <remarks>
///     <para>
///         Every subcommand opens the same cache generation, so the slot, the lock and the cache seeding are
///         taken on this spawn path rather than by each service. <see cref="SpawnAsync" /> is the only place a
///         <c>jb</c> run starts, and a new entry point has to reach it rather than spawn its own. The version
///         probe <see cref="JbLocator" /> makes is not a run, and goes to the process runner directly.
///     </para>
///     <para>
///         <paramref name="runTimeout" /> caps one run's wall clock, after which its process tree is killed,
///         and the same value bounds <see cref="JbRunLock" />'s wait. Queue time is outside it: the cap is armed
///         inside <see cref="ProcessRunner" />, which starts only once the lock is held, so a call that waited
///         for another run still gets its own full budget.
///     </para>
///     <para>
///         <see cref="CacheTransplanter" /> seeds the cache between holding the generation's lease and
///         starting <c>jb</c>, the only moment at which the directory is known to be nobody else's and not yet
///         open.
///     </para>
///     <para>
///         <paramref name="heartbeatInterval" /> sets how often a run in flight reports itself, defaulting to
///         <see cref="JbRunProgress.HeartbeatInterval" />. It is a parameter so an integration test driving the
///         whole pipeline need not wait a production interval for a second beat.
///     </para>
/// </remarks>
internal sealed class JbRunner(
    IProcessRunner processRunner,
    JbRunLock runLock,
    JbRunYield runYield,
    JbRunSlot runSlot,
    CacheTransplanter transplanter,
    TimeSpan runTimeout,
    ILogger<JbRunner> logger,
    TimeSpan? heartbeatInterval = null)
{
    private const int StandardErrorTailLength = 2000;

    /// <summary>How each entry point names itself in a run's opening line.</summary>
    private const string ForACall = "for a call";

    private const string Speculative = "speculative";

    /// <summary>What a <c>cleanupcode</c> killed at the cap cannot rule out, in every cache state.</summary>
    private const string RewrittenWarning =
        "Files this run reached before it was stopped may already have been rewritten. Build before relying on them: "
        + "a stopped run does not report which of them more than one project compiles.";

    /// <summary>
    ///     What a run that loaded the whole solution is told about narrowing <c>files</c>, where nothing in
    ///     <c>files</c> made it load the whole solution.
    /// </summary>
    private const string ScopingCannotHelp =
        "Scoping the next call with `files` will not help — jb analyses the whole solution whatever the report is narrowed to.";

    /// <summary>
    ///     Where a variable this server reads once at startup is set, and what makes a new value take effect.
    /// </summary>
    private const string InEnvBlockThenRestart = "in this server's env block in your MCP client config, then restart the server.";

    /// <summary>
    ///     Whether this server session has already said that <c>jb</c>'s cache-generation naming no longer
    ///     matches what <see cref="JbSolutionCacheHash" /> reproduces.
    /// </summary>
    /// <remarks>
    ///     Drift describes this machine's <c>jb</c>, not one run, so it is said once rather than on every
    ///     successful run. An instance field, which is why the latch lives here rather than beside the static
    ///     marker it describes: one instance serves one server session, so "once" is scoped to the session whose
    ///     log the warning lands in, where a static latch would let the first session in a process hosting
    ///     several absorb the warning for the rest.
    /// </remarks>
    private int _driftWarned;

    /// <summary>
    ///     Raised when a call the user made hits the run cap, carrying the configuration that run used.
    /// </summary>
    /// <remarks>
    ///     That moment, an idle user and usually a part-built cache, is when speculative work is worth most, and
    ///     only this class sees it. Never raised from <see cref="TryRunAsync" />: a pass re-armed by its own timeout
    ///     would warm, hit the cap and re-arm for the life of the process. The <see cref="ResolvedConfig" />
    ///     travels with it so a listener warms the solution that failed, not whatever the server's working
    ///     directory resolves to (a different solution whenever a client points the server at a worktree), and
    ///     pays no resolution of its own.
    /// </remarks>
    internal event Action<ResolvedConfig>? ForegroundRunTimedOut;

    /// <summary>
    ///     Runs <c>jb</c> for a call the user made, with <paramref name="arguments" /> (whose first entry is the
    ///     subcommand) against the solution in <paramref name="config" />, and returns its result for the
    ///     caller's own post-checks.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Queues for the run slot and the lock, and throws on a non-zero exit or at the run cap.
    ///         <paramref name="onProgress" /> receives the run's advance as rendered lines while it runs: plain
    ///         strings, so no MCP type reaches this layer.
    ///     </para>
    ///     <para>
    ///         <paramref name="scope" /> is the filter's decision for a cleanup. Where it chose a filter, which
    ///         <paramref name="arguments" /> must name in place of the solution, the slot, the lock, the seeding and
    ///         the cache state still key off the solution, because <c>jb</c> opens the cache generation of the
    ///         solution a filter names. The filter is written once that lease is held, the one lease its path
    ///         belongs to (<see cref="CleanupFilter.PathFor" />). A caller's filter, which
    ///         <paramref name="config" /> carries, is keyed the same way and is likewise a run through a filter for
    ///         the warm marker.
    ///     </para>
    ///     <para>
    ///         Where <paramref name="scope" /> chose no filter, it is read only to word the timed-out message of a
    ///         cold run (<see cref="ScopingAdvice" />).
    ///     </para>
    /// </remarks>
    public async Task<ProcessResult> RunAsync(
        ResolvedConfig config,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        Action<string>? onProgress = null,
        CleanupScope? scope = null)
    {
        SolutionFilterPlan? filter = scope?.Filter;
        var timedOut = false;
        try
        {
            // Armed before either queue rather than at the spawn: the waits for the slot and then for JbRunLock,
            // bounded by the run cap, can last a whole run with no jb in existence to stream, and the caller
            // still needs to hear from it. Its opening phase is the slot wait, the first thing this call does.
            await using JbRunProgress? progress = JbRunProgress.Reporting(
                arguments[0],
                config.SolutionPath,
                runTimeout,
                onProgress,
                logger,
                JbRunPhase.Turn,
                heartbeatInterval);

            // Entered before queueing, not after: a call arriving during a cold pre-warm would otherwise pay the
            // whole queue wait and then its own full run, which is strictly worse than never pre-warming.
            using IDisposable foreground = runYield.EnterForeground();

            // Timed here rather than read back from the lock: the run line reports what this call waited, the
            // slot wait included, which is where standing a pre-warm down costs the wait for its killed jb.
            var queued = Stopwatch.StartNew();

            // The claim, the slot and the lease are scoped inside this try so all three are released before the
            // finally below announces a timeout: announced while any is still held, the re-armed pass would
            // settle as a skip and buy nothing, silently. Disposal runs in reverse declaration order, so the
            // lease goes first, then the slot, then the claim.
            //
            // Slot before lock, never the other way round: the lock's lease is cross-process, and holding it
            // while waiting on a resource local to this process would make another session queue behind our
            // own fan-out. The transplant runs inside both.
            using IDisposable slot = await runSlot.TakeAsync(arguments[0], config.SolutionPath, cancellationToken);

            progress?.Queued();
            using IDisposable runLease = await runLock.AcquireAsync(config.SolutionPath, config.CacheHome, cancellationToken);
            TimeSpan queueWait = queued.Elapsed;

            if (FilterRetargeted(config) is { } retargeted) throw new UserErrorException(retargeted);

            if (filter is not null) WriteFilter(filter);

            progress?.Seeding();
            bool seeded = await transplanter.TryTransplantAsync(config, cancellationToken);

            bool throughFilter = filter is not null || config.SolutionFilterPath is not null;

            // Read here rather than inside the spawn, and after the transplant decision: this is the state jb
            // is about to open, and it is quoted both by the run line inside the spawn and by the timeout
            // message outside it.
            JbCacheState cache = JbCacheState.Read(
                config.SolutionPath, config.CacheHome, seeded, config.JbVersion, throughFilter ? null : arguments[0], logger);

            ProcessResult result;
            try
            {
                CompletedSpawn spawn = await SpawnAsync(
                    config, arguments, queueWait, ForACall, cache, throughFilter, progress, cancellationToken);
                result = spawn.Result;
            }
            catch (ProcessTimeoutException exception)
            {
                timedOut = true;
                throw new UserErrorException(TimedOutMessage(arguments[0], progress?.FilesSeen ?? 0, cache, scope), exception);
            }

            if (result.ExitCode != 0)
            {
                string tail = StandardErrorTail(result.StandardError);
                throw new JbExitCodeException(
                    $"jb {arguments[0]} exited with code {result.ExitCode}.\n{tail}", result.ExitCode, tail);
            }

            return result;
        }
        finally
        {
            if (timedOut) AnnounceTimeout(config);
        }
    }

    /// <summary>
    ///     Runs <c>jb</c> speculatively: only if no real call is in flight in this process, only if the cache
    ///     generation is free right now, and only until a real call wants it.
    /// </summary>
    /// <remarks>
    ///     No ending here is an error, so it returns which one it was rather than a result or a throw.
    /// </remarks>
    public async Task<SpeculativeRunOutcome> TryRunAsync(
        ResolvedConfig config,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        // Claimed before the lease is taken: the claim is what a caller the user is waiting on cancels, and
        // no claim means one is already in flight.
        using JbRunYield.SpeculativeRun? speculative = runYield.TryEnterSpeculative(cancellationToken);
        if (speculative is null) return SpeculativeRunOutcome.NotStarted;

        try
        {
            // Skip rather than queue, at the slot as at the lock. Holding the slot is what makes a call on
            // another solution, which cancels this pass, wait out the reap of the killed jb instead of
            // running beside it.
            using IDisposable? slot = runSlot.TryTake(arguments[0], config.SolutionPath);
            if (slot is null)
            {
                logger.LogDebug(
                    "Skipping speculative work on {SolutionPath}: another jb run of this server is already in flight",
                    config.SolutionPath);

                return SpeculativeRunOutcome.NotStarted;
            }

            using IDisposable? runLease = runLock.TryAcquire(config.SolutionPath, config.CacheHome);
            if (runLease is null)
            {
                logger.LogDebug(
                    "Skipping speculative work on {SolutionPath}: its ReSharper cache generation is already in use",
                    config.SolutionPath);

                return SpeculativeRunOutcome.NotStarted;
            }

            if (FilterRetargeted(config) is { } retargeted)
            {
                logger.LogDebug("Skipping speculative work on {SolutionPath}: {Reason}", config.SolutionPath, retargeted);

                return SpeculativeRunOutcome.NotStarted;
            }

            bool seeded = await transplanter.TryTransplantAsync(config, speculative.Token);

            // A pass stood down during the transplant ends here: without this check it would read the cache
            // state and write an opening line for a run that ProcessRunner, handed a cancelled token, does
            // not start.
            speculative.Token.ThrowIfCancellationRequested();

            bool throughFilter = config.SolutionFilterPath is not null;
            JbCacheState cache = JbCacheState.Read(
                config.SolutionPath, config.CacheHome, seeded, config.JbVersion, throughFilter ? null : arguments[0], logger);

            // Zero queue wait: TryAcquire does not wait, so a lease in hand was uncontended. No progress
            // reporter: nobody is waiting on this run.
            CompletedSpawn spawn = await SpawnAsync(
                config, arguments, TimeSpan.Zero, Speculative, cache, throughFilter, null, speculative.Token);

            if (spawn.Result.ExitCode != 0) return SpeculativeRunOutcome.Failed;

            return spawn.LeftCacheWarm ? SpeculativeRunOutcome.Completed : SpeculativeRunOutcome.Partial;
        }
        catch (ProcessTimeoutException)
        {
            // Not a failure: ProcessRunner raises this only after killing the tree at the cap, while a jb that
            // decided something went wrong exits non-zero above. The cap protects a call the user is waiting on
            // from a stuck jb, and a cold solution big enough to exceed it is the one pre-warming exists for. A
            // jb ran until the cap and the marker is as it was, so this is not NotStarted either.
            return SpeculativeRunOutcome.Capped;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A caller the user is waiting on took over. ProcessRunner surfaces that and our own caller's
            // cancellation identically, as an OCE on the token it was handed, so this filter is the only
            // discriminator.
            return SpeculativeRunOutcome.StoodDown;
        }
    }

    /// <summary>
    ///     Returns why a caller's solution filter can no longer be run under the lease taken for
    ///     <paramref name="config" />, or <see langword="null" /> when it still names that solution or the
    ///     config carries no caller's filter.
    /// </summary>
    /// <remarks>
    ///     A lease is taken on what was read before it, and the filter is the caller's file, which nothing here
    ///     locks. Read again once the lease is held, the solution it names is compared by the lease's own key.
    ///     <c>jb</c> reads the file once more after this, so an edit made in that last interval is not seen.
    /// </remarks>
    private static string? FilterRetargeted(ResolvedConfig config)
    {
        if (config.SolutionFilterPath is not { } filterPath) return null;

        string named;
        try
        {
            named = SolutionFilterFile.ReadSolutionPath(filterPath);
        }
        catch (UserErrorException exception)
        {
            return exception.Message;
        }

        string leased = JbSidecar.ComputeKey(config.SolutionPath, config.CacheHome);
        if (JbSidecar.ComputeKey(named, config.CacheHome) == leased) return null;

        return $"The solution filter \"{filterPath}\" changed while this call waited: it named the solution "
               + $"\"{config.SolutionPath}\" and names \"{named}\". Call again.";
    }

    /// <summary>
    ///     Spawns <c>jb</c>, logging the run's opening line before it starts and a line for however it ends.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A clean exit, and only a clean exit, records what the run cost under its subcommand and the band
    ///         it started in, unless no run is comparable with it. A clean exit of a run against the solution
    ///         itself, an inspection or a solution-wide cleanup, also stamps the warm marker and clears any cold
    ///         tombstone a reset left: the run analysed the whole solution into this generation, so the cache it
    ///         leaves is the solution's own. A run through a solution filter (<paramref name="throughFilter" />),
    ///         the server's own or a caller's, loads some of the projects and builds their share of the same
    ///         generation, so it does both only where <see cref="KeptWarm" /> finds that it kept a warm cache warm.
    ///         Otherwise it does neither, and <see cref="StopNamingADonor" /> settles the marker that is there. A run
    ///         killed at the cap or one that exited non-zero reaches none of them.
    ///     </para>
    ///     <para>
    ///         The opening line is written before the spawn because the cache state and queue wait it carries
    ///         predict the duration about to follow and are unrecoverable afterwards. It is logged here rather
    ///         than in <see cref="ProcessRunner" />, which cannot tell a run from a version probe.
    ///     </para>
    /// </remarks>
    private async Task<CompletedSpawn> SpawnAsync(
        ResolvedConfig config,
        IReadOnlyList<string> arguments,
        TimeSpan queueWait,
        string runKind,
        JbCacheState cache,
        bool throughFilter,
        JbRunProgress? progress,
        CancellationToken cancellationToken)
    {
        string subcommand = arguments[0];

        // The same reading the opening line leads with, and for the same reason: it is what predicts the
        // minutes about to follow, and jb prints nothing for the opening stretch of them.
        progress?.Spawning(cache.Summary);

        logger.LogInformation(
            "jb {Subcommand} starting on {SolutionPath} ({RunKind}): {CacheState}, queued {QueueWaitMs} ms",
            subcommand,
            config.SolutionPath,
            runKind,
            cache.Summary,
            (long)queueWait.TotalMilliseconds);

        // Guarded because it is the one reading here that walks the whole tree, and the tree is hundreds of
        // megabytes.
        if (logger.IsEnabled(LogLevel.Debug) && cache.TryMeasure(config.CacheHome) is { } measured)
            logger.LogDebug(
                "Its cache generations hold {CacheBytes} bytes across {CacheFiles} files",
                measured.Bytes,
                measured.Files);

        var elapsed = Stopwatch.StartNew();
        ProcessResult result;
        try
        {
            Action<string>? onOutputLine = progress is null ? null : progress.OnOutputLine;

            result = await processRunner.RunAsync(
                config.JbExecutablePath, arguments, runTimeout, cancellationToken, onOutputLine);
        }
        catch (ProcessTimeoutException)
        {
            // How far it had got survives nowhere else, so the line names the count where the sweep jb was
            // in had counted a file. A run with no reporter counts none, cleanupcode names no file a reporter
            // can count, and the count starts again with each sweep, so a zero is no reading of where jb was
            // and that line says it has no count. Neither line carries CacheState or ExitCode, the properties
            // that mark the opening and exit lines, so a cap reads as neither of those.
            int filesSeen = progress?.FilesSeen ?? 0;
            string cap = DurationFormatter.Format(runTimeout);

            if (filesSeen > 0)
                logger.LogInformation(
                    "jb {Subcommand} was killed at the {RunCap} cap after {ElapsedMs} ms, having reached {FilesSeen} file(s)",
                    subcommand,
                    cap,
                    elapsed.ElapsedMilliseconds,
                    filesSeen);
            else
                logger.LogInformation(
                    "jb {Subcommand} was killed at the {RunCap} cap after {ElapsedMs} ms, with no file count on record",
                    subcommand,
                    cap,
                    elapsed.ElapsedMilliseconds);

            throw;
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation(
                "jb {Subcommand} was cancelled after {ElapsedMs} ms", subcommand, elapsed.ElapsedMilliseconds);

            throw;
        }

        logger.LogInformation(
            "jb {Subcommand} exited with code {ExitCode} after {ElapsedMs} ms",
            subcommand,
            result.ExitCode,
            elapsed.ElapsedMilliseconds);

        if (result.ExitCode != 0) return new CompletedSpawn(result, false);

        if (throughFilter)
        {
            JbCacheState left = JbCacheState.Read(
                config.SolutionPath, config.CacheHome, false, config.JbVersion, null, logger);

            // A clean exit that left no directory this server recognises is the drift a stamp would report.
            if (left.Generations is { Count: 0 }) WarnOnceAboutUnrecognisedNaming(config);

            // Read after the run, which wrote no marker: the lease keeps every other writer out.
            string markerPath = JbWarmMarker.PathFor(config.SolutionPath, config.CacheHome);
            string? namedGeneration = JbWarmMarker.TryReadMarker(markerPath, config.CacheHome, logger).GenerationName;

            if (!KeptWarm(cache, left, namedGeneration))
            {
                StopNamingADonor(config);

                logger.LogDebug(
                    "jb {Subcommand} ran through a solution filter over a cache it did not find warm and leave unchanged, so it stamps no warm marker for {SolutionPath}",
                    subcommand,
                    config.SolutionPath);

                return new CompletedSpawn(result, false);
            }
        }

        // The build is stamped alongside the generation: this run is what left the cache warm, so it is the
        // one thing that can say which jb warmed it, and the next run compares its own against it.
        StampOutcome stamped = JbWarmMarker.Stamp(config.SolutionPath, config.CacheHome, logger, config.JbVersion);
        if (stamped == StampOutcome.NoGenerationMatched) WarnOnceAboutUnrecognisedNaming(config);

        JbColdTombstone.Clear(config.SolutionPath, config.CacheHome, logger);

        // Keyed by the band the run started in, not the one it leaves: a transplant-fired run records what a
        // seeded run costs, not what the warm cache it has become would. The stopwatch is armed after the lease
        // and the transplant, so the queue wait is outside this figure, which is what makes it comparable to the
        // elapsed time a progress line names.
        if (cache is { CostBand: { } band, ComparableRun: { } comparableRun })
            JbCostRecord.Stamp(config.SolutionPath, config.CacheHome, comparableRun, band, elapsed.Elapsed, logger);

        return new CompletedSpawn(result, true);
    }

    /// <summary>
    ///     Determines whether a run through a filter kept a warm cache warm: the cache was warm when the run
    ///     started, no reset was on record, the marker names a generation, and the generations on disk are the
    ///     ones it started with.
    /// </summary>
    /// <remarks>
    ///     A nameless marker reads as warm by its age and build alone, whether a reset, a reclaim or an earlier
    ///     run through a filter withdrew the name, and a generation that appeared during the run is a fork the run
    ///     built cold, which a stamp would name as the newest. So each is its own refusal. A cache home that
    ///     cannot be read on either side is not known to be warm.
    /// </remarks>
    private static bool KeptWarm(JbCacheState found, JbCacheState left, string? namedGeneration)
    {
        if (found.Kind != JbCacheKind.Warm || found.ResetRecorded || namedGeneration is null) return false;
        if (found.Generations is not { } before || left.Generations is not { } after) return false;

        return before.Count == after.Count && !after.Except(before, StringComparer.Ordinal).Any();
    }

    /// <summary>
    ///     Stops the warm marker naming a generation a run through a filter did not keep warm, so that a partly
    ///     analysed one is offered to no checkout as a donor: withdraws the name, and deletes a marker that cannot
    ///     be rewritten.
    /// </summary>
    /// <remarks>
    ///     A withdrawn name keeps the marker's build and write time, so the cache still reads as warm, or as
    ///     another build's, and is not replaced by seeding. A deleted marker leaves the generation unmarked, which
    ///     names no donor either. A marker that can be neither rewritten nor deleted still names the generation to
    ///     the siblings of the build it records, and this server can do nothing more about it, so it warns.
    /// </remarks>
    private void StopNamingADonor(ResolvedConfig config)
    {
        if (JbWarmMarker.WithdrawGenerationName(config.SolutionPath, config.CacheHome, logger)) return;
        if (JbWarmMarker.TryRetire(config.SolutionPath, config.CacheHome, logger)) return;

        logger.LogWarning(
            "The jb warm marker for solution {SolutionPath} in cache home {CacheHome} could be neither rewritten nor deleted after a run through a solution filter, "
            + "so it may still name a cache generation that run part built as a seeding donor; resharper_reset_cache drops it once the marker can be changed",
            config.SolutionPath,
            config.CacheHome);
    }

    /// <summary>
    ///     Warns, once per session, that a run succeeded without leaving a directory this server can recognise
    ///     as its cache generation.
    /// </summary>
    /// <remarks>
    ///     That means <c>jb</c>'s naming has moved away from what <see cref="JbSolutionCacheHash" /> reproduces.
    ///     Nothing breaks (every feature reading the name stops finding one), but it is the only signal that the
    ///     derivation has gone stale, so it is a warning rather than a debug line.
    /// </remarks>
    private void WarnOnceAboutUnrecognisedNaming(ResolvedConfig config)
    {
        if (Interlocked.Exchange(ref _driftWarned, 1) != 0) return;

        logger.LogWarning(
            "A jb run against solution {SolutionPath} succeeded but left no cache generation directory matching its computed hash under {CacheHome}; "
            + "features that need to name a cache generation are disabled for this server",
            config.SolutionPath,
            config.CacheHome);
    }

    /// <summary>Writes the filter a cleanup runs through, under the lease the caller holds.</summary>
    /// <remarks>
    ///     A failure ends the call before any <c>jb</c> starts, naming the switch that takes the filter out of
    ///     the path altogether, since nothing about a retry would change a directory that cannot be written.
    /// </remarks>
    private void WriteFilter(SolutionFilterPlan filter)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filter.Path)!);
            File.WriteAllText(filter.Path, filter.Content);
        }
        catch (Exception exception) when (FilesystemFailure.Covers(exception))
        {
            // Logged here because the fault is in this server's own temp directory, not the caller's input,
            // and the call filter writes nothing for a UserErrorException.
            logger.LogWarning(exception, "Could not write the solution filter {FilterPath}; the cleanup ends before jb starts", filter.Path);

            throw new UserErrorException(
                $"Could not write the solution filter this cleanup runs through to \"{filter.Path}\" "
                + $"({ConfigWarningBanner.SingleLine(exception.Message)}). To clean up through the whole solution "
                + $"instead, set {CleanupFilter.EnableVariable}=off "
                + InEnvBlockThenRestart,
                exception);
        }

        logger.LogDebug("Wrote the solution filter {FilterPath}", filter.Path);
    }

    /// <summary>
    ///     Composes what a foreground caller is told when its run hits the cap.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Composed here rather than left to <see cref="ProcessRunner" />, which knows neither that the cap
    ///         is this server's nor the variable that moves it.
    ///     </para>
    ///     <para>
    ///         The cause and the remedy depend on the <paramref name="cache" /> state the run opened. Any state
    ///         but warm is read as the cold first run, which a retry resumes, and is told what
    ///         <see cref="ScopingAdvice" /> returns for <paramref name="scope" />. A warm run was building no cache,
    ///         so it is promised no resumption: a warm <c>inspectcode</c> is a whole-solution analysis that outgrew
    ///         the cap, which only raising the cap cures, while a warm <c>cleanupcode</c>'s time grows with the
    ///         files it rewrites, so narrowing them is the first remedy.
    ///         Every <c>cleanupcode</c> is warned that files may already be rewritten, whatever the cache state:
    ///         a cold run analyses before it rewrites, but nothing here knows which side of that the cap fell on.
    ///     </para>
    ///     <para>
    ///         <paramref name="filesSeen" /> is how many files <c>jb</c> had reported reaching, zero when nothing
    ///         said. That a retry resumes rather than starting over is the one claim here this server cannot
    ///         verify, so the count is offered as evidence for it and withheld when there is none, which is always
    ///         the case for <c>cleanupcode</c>, whose per-file output nothing here can count. It is spelled by
    ///         <see cref="RunProgressFormatter.Files" />, so it reads as it did on the progress line the caller
    ///         just watched.
    ///     </para>
    ///     <para>
    ///         <paramref name="cache" /> also supplies how long the last comparable run of this solution took,
    ///         which turns the cap into evidence for or against raising it. The figure is left out when no
    ///         comparable run has finished, which a warm state never has.
    ///     </para>
    /// </remarks>
    private string TimedOutMessage(string subcommand, int filesSeen, JbCacheState cache, CleanupScope? scope)
    {
        string cap = $"jb {subcommand} timed out after {DurationFormatter.Format(runTimeout)} and was stopped.\n"
                     + $"That cap is this server's, not jb's own: raise it by setting {JbRunTimeout.Variable} (in seconds) "
                     + InEnvBlockThenRestart
                     + "\n";

        if (cache.Kind == JbCacheKind.Warm)
            return subcommand == CleanupService.Subcommand
                ? cap
                  + "The ReSharper cache was warm, so this was not the slow first run. A cleanup's time grows with the "
                  + "number of files it rewrites, so narrow `files` to the ones that changed, or split them across "
                  + "several calls, before raising the cap. "
                  + RewrittenWarning
                : cap
                  + "The ReSharper cache was warm, so this was not the slow first run: a warm analysis of this "
                  + "solution takes longer than the cap, and raising the cap is the fix. "
                  + ScopingCannotHelp;

        string reached = filesSeen > 0
            ? $"jb had reached {RunProgressFormatter.Files(filesSeen)} by the time it was stopped, and the cache keeps that work, so a "
              + "retry resumes from there rather than starting over."
            : "The cache keeps most of what this run built, so a retry resumes rather than starting over.";

        string recorded = cache.QuotableCost is { } quotable
            ? $"The last {JbCostRecord.Label(quotable.Band)} run of this solution took {DurationFormatter.Format(quotable.Cost)}. "
            : string.Empty;

        string rewritten = subcommand == CleanupService.Subcommand
            ? " " + RewrittenWarning
            : string.Empty;

        return cap
               + "A run that long is almost always a cold ReSharper cache. "
               + recorded
               + ScopingAdvice(scope)
               + reached
               + rewritten;
    }

    /// <summary>
    ///     Returns what a cold run is told about narrowing the next call, with its trailing space, or nothing.
    /// </summary>
    /// <remarks>
    ///     A run through this server's own filter loaded only its files' projects and what those reference, directly
    ///     or not, so it is told nothing. Any other run with no reason on record is an inspection. For
    ///     <see cref="SolutionWideCause.Unread" /> the message stops at the reason, since what a narrower call would
    ///     load is not known.
    ///     A message that says scoping will not help speaks to loading, which is almost all of a cold run's time. A
    ///     cold cleanup whose cap fell while it was rewriting a large batch could be shortened by naming fewer
    ///     files, and nothing here can tell that run from one stopped while loading, as
    ///     <see cref="TimedOutMessage" /> says of the files already rewritten. The message claims the common case,
    ///     and that limit is accepted.
    /// </remarks>
    private static string ScopingAdvice(CleanupScope? scope)
    {
        if (scope?.Filter is not null) return string.Empty;
        if (scope?.SolutionWideBecause is not { } reason) return ScopingCannotHelp + " ";

        var because = $"This cleanup loaded the whole solution because {ConfigWarningBanner.SingleLine(reason)}. ";
        return scope.Cause switch
        {
            SolutionWideCause.SolutionFilter =>
                "This cleanup ran against a solution filter and loaded every project it selects, so scoping the next call with `files` will not help. ",
            SolutionWideCause.Wildcard => because + "A call that names its files can load only their projects and the projects those reference. ",
            SolutionWideCause.File => because + "A call without that file can load only its files' projects and the projects those reference. ",
            SolutionWideCause.EveryProject => because + "A call whose files' projects and their references are fewer projects can load only those. ",
            SolutionWideCause.Unread => because,
            _ => because + ScopingCannotHelp + " "
        };
    }

    /// <summary>
    ///     Tells whoever is listening that a foreground run ran out of budget.
    /// </summary>
    /// <remarks>
    ///     Swallows anything a subscriber throws: this fires while the <see cref="UserErrorException" />
    ///     carrying <see cref="TimedOutMessage" /> is unwinding, and a throwing listener would replace the one
    ///     message that tells the user whose cap it was with an unrelated failure.
    /// </remarks>
    private void AnnounceTimeout(ResolvedConfig config)
    {
        try
        {
            ForegroundRunTimedOut?.Invoke(config);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "A listener for the run-timed-out signal threw; the timeout itself is still reported to the caller");
        }
    }

    /// <summary>
    ///     Appends the config-derived options every <c>jb</c> subcommand takes, in one place.
    /// </summary>
    /// <remarks>
    ///     Every subcommand must pass identical configuration to open the same cache generation, so the options
    ///     are appended here once. The optional values are null-or-meaningful by <c>ConfigResolver</c>'s
    ///     contract, so presence is a null check, except <c>--settings</c>, which is left out for the
    ///     solution's own settings file and the global one: it mounts a Custom layer above the whole stack, so
    ///     passing either would demote every project's own <c>.csproj.DotSettings</c> rather than change nothing.
    /// </remarks>
    internal static void AppendConfigArguments(List<string> arguments, ResolvedConfig config)
    {
        arguments.Add($"--caches-home={config.CacheHome}");

        if (config.SettingsPathIsCustomLayer) arguments.Add($"--settings={config.SettingsPath}");

        if (config.Extensions is not null) arguments.Add($"-x={config.Extensions}");

        if (config.ExtensionSource is not null) arguments.Add($"{LoggedCommandLine.SourceOption}{config.ExtensionSource}");
    }

    /// <summary>
    ///     Builds the <c>--include</c> argument: one argument joining the patterns with <c>;</c>, each spelt by
    ///     <see cref="FilePathList.IncludePatternFor" />.
    /// </summary>
    internal static string IncludeArgument(IReadOnlyList<string> files, string solutionDirectory, bool throughCallersFilter)
    {
        IEnumerable<string> patterns = files.Select(file => FilePathList.IncludePatternFor(file, solutionDirectory, throughCallersFilter));
        return IncludeArgument(patterns);
    }

    /// <summary>
    ///     Builds the <c>--include</c> argument over <paramref name="patterns" />, each already spelt for <c>jb</c>.
    /// </summary>
    /// <remarks>
    ///     <c>jb</c> reads <c>;</c> as the separator, so a pattern that holds one would reach it as several.
    ///     Such a pattern throws a <see cref="UserErrorException" />, whichever spelling produced it. The
    ///     message says no run was started, so the argument must be built before the run.
    /// </remarks>
    internal static string IncludeArgument(IEnumerable<string> patterns)
    {
        List<string> joined = patterns.ToList();
        string? holdsSeparator = joined.FirstOrDefault(pattern => pattern.Contains(';'));
        if (holdsSeparator is not null)
            throw new UserErrorException(
                $"The --include pattern \"{holdsSeparator}\" holds \";\", which jb reads as the separator between "
                + "include patterns, so it cannot reach jb as one pattern. No jb run was started.");

        return $"--include={string.Join(";", joined)}";
    }

    /// <summary>
    ///     Returns the last <see cref="StandardErrorTailLength" /> characters of
    ///     <paramref name="standardError" />, trailing whitespace trimmed, or one fewer where that cut would fall
    ///     between the halves of a surrogate pair: enough of a failed run's output to diagnose it without
    ///     flooding the response.
    /// </summary>
    /// <remarks>
    ///     Tolerates the null a defaulted <see cref="ProcessResult" /> carries: the paths that quote a tail exist
    ///     to report a failure, not to add one.
    /// </remarks>
    internal static string StandardErrorTail(string? standardError)
    {
        string trimmed = standardError?.TrimEnd() ?? string.Empty;
        if (trimmed.Length <= StandardErrorTailLength) return trimmed;

        // A cut between the halves of a surrogate pair would start the tail on half a character, so it moves to
        // after the pair.
        int start = trimmed.Length - StandardErrorTailLength;
        if (char.IsHighSurrogate(trimmed[start - 1]) && char.IsLowSurrogate(trimmed[start])) start++;

        return trimmed[start..];
    }

    /// <summary>
    ///     Represents the result of a <c>jb</c> that exited, and whether the run left the cache generation warm:
    ///     <paramref name="LeftCacheWarm" /> is true only where the run reached the warm marker's stamp.
    /// </summary>
    private sealed record CompletedSpawn(ProcessResult Result, bool LeftCacheWarm);
}