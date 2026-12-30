using Zphil.ReSharperCli.Execution;

namespace Zphil.ReSharperCli.Services;

/// <summary>
///     Deletes one cache generation directory for a caller holding its <see cref="JbRunLock" /> lease, with a
///     short bounded retry, and returns what stopped it rather than throwing.
/// </summary>
internal static class CacheGenerationDeleter
{
    /// <summary>
    ///     How many times to try one generation before reporting it; <see cref="RetryDelay" /> is the gap
    ///     between attempts.
    /// </summary>
    /// <remarks>
    ///     <see cref="ProcessRunner" /> waits only a bounded time for the <c>jb</c> it killed and not at all for
    ///     the processes that <c>jb</c> started, and then rethrows anyway, so a caller that cancelled a pre-warm
    ///     can be handed the lease while any of them is still alive holding memory-mapped cache files.
    ///     Those handles go within a moment or they do not go
    ///     at all, so a few hundred milliseconds turns the common case into a clean drop while an undeletable
    ///     directory still reaches the report in well under a second.
    /// </remarks>
    private const int Attempts = 3;

    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>
    ///     Deletes <paramref name="generation" />, giving a process that is on its way out a moment to let go.
    /// </summary>
    /// <remarks>
    ///     A recursive delete is idempotent after a partial failure (whatever came off stays off), so a retry
    ///     resumes rather than starting over. <paramref name="cancellationToken" /> ends the wait between
    ///     attempts and nothing else: a recursive delete under way runs to its end.
    /// </remarks>
    /// <returns>The failure the last attempt met, or <see langword="null" /> once the directory is gone.</returns>
    internal static async Task<CacheResetFailure?> TryDeleteAsync(
        JbCacheGeneration generation,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1;; attempt++)
        {
            try
            {
                Directory.Delete(generation.FullPath, true);
                return null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == Attempts) return new CacheResetFailure(generation.Name, exception.Message);
            }

            await Task.Delay(RetryDelay, cancellationToken);
        }
    }
}