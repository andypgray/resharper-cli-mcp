namespace Zphil.ReSharperCli.Services;

/// <summary>
///     Defines how the last cache pre-warm pass ended.
/// </summary>
/// <remarks>
///     None of these is an error: a pre-warm that did not happen leaves the session where it would have been
///     without the feature.
/// </remarks>
internal enum WarmUpOutcome
{
    /// <summary>No pass has been attempted yet — no client has connected, or one never will.</summary>
    NotRun,

    /// <summary>Turned off by the environment.</summary>
    Disabled,

    /// <summary>
    ///     Nothing to warm: no <c>jb</c>, no solution a call with no <c>solutionPath</c> would find, or no cache
    ///     home to warm it in.
    /// </summary>
    NoTarget,

    /// <summary>
    ///     The warm marker is recent enough for the pass to skip the solution: a run that succeeded that
    ///     recently is taken to have left a warm-up nothing to add. A marker another <c>jb</c> build stamped
    ///     is not enough, because <c>jb</c> rebuilds a cache another build wrote.
    /// </summary>
    AlreadyWarm,

    /// <summary>
    ///     The pre-warm stood aside without starting <c>jb</c>, rather than fork a cold cache generation: a call
    ///     the user was waiting on was already in flight, the run slot was taken, or the generation was held.
    ///     These are one outcome because they are one decision, that the cache belongs to whoever needs it, and
    ///     none of them cost anything.
    /// </summary>
    Skipped,

    /// <summary>The pre-warm ran <c>jb</c> to a clean exit; the cache generation is warm.</summary>
    Warmed,

    /// <summary>
    ///     The pre-warm ran <c>jb</c> to a clean exit through a solution filter, which loads some of the
    ///     solution's projects, over a cache it did not find warm and leave unchanged. It stamps no warm
    ///     marker, so the pass does not make the cache read as warm.
    /// </summary>
    Partial,

    /// <summary>
    ///     The pass ran out the whole run cap and its <c>jb</c> was killed. The run stamps no warm marker, so
    ///     the next call is treated as warm only where a marker was already there, the case
    ///     <see cref="SpeculativeRunOutcome.Capped" /> gives. On a large cold solution the generation is
    ///     usually substantially further along than it was: the normal shape of a pre-warm there, and why it
    ///     is not a <see cref="Skipped" />.
    /// </summary>
    Capped,

    /// <summary>
    ///     <c>jb</c> exited non-zero, or the pre-warm threw. The session pays the cold cost it would have paid
    ///     without one.
    /// </summary>
    Failed,

    /// <summary>
    ///     The pass was cancelled from outside, before <c>jb</c> started or while it ran: the server shut down,
    ///     or a caller the user was waiting on took the cache generation back.
    /// </summary>
    Cancelled
}