using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Zphil.ReSharperCli.Formatting;

namespace Zphil.ReSharperCli.Execution;

/// <summary>
///     Spawns an external process directly (no shell), captures its output, and enforces a timeout by
///     killing the whole process tree.
/// </summary>
/// <remarks>
///     <para>
///         It logs the mechanics of a spawn (the command line, the wall clock, the exit code, a tree killed or
///         an output drain cut at the cap) at <c>Debug</c>, because this layer cannot tell one spawn from
///         another: a <c>jb inspectcode</c> the user is waiting on and a <c>jb inspectcode --version</c> probe
///         arrive here identically, and an <c>Information</c> line here would report the probe as a run. A tree
///         kill that fails is logged at <c>Warning</c> whichever spawn it was, since a process may be left
///         running.
///     </para>
///     <para>
///         <see cref="ChildProcessLifetime" /> owns the spawn itself, so that a child cannot outlive this
///         server. That can put a platform wrapper between the caller's command and the process, which splits
///         the two names a line can use: the "Starting" line takes the effective command, because its job is to
///         be reproducible by hand, and every other line and message takes the name the caller asked for, since
///         a Linux timeout reporting <c>'setpriv' timed out</c> would name a program the caller has never heard
///         of.
///     </para>
/// </remarks>
internal sealed class ProcessRunner(ChildProcessLifetime childLifetime, ILogger<ProcessRunner> logger) : IProcessRunner
{
    /// <summary>
    ///     The cap on the characters captured from each stream; past it the reader keeps draining but stops
    ///     appending.
    /// </summary>
    private const int MaxCapturedChars = 10 * 1024 * 1024;

    /// <summary>How much of a pipe is taken in one read.</summary>
    private const int ReadChunkChars = 8192;

    /// <summary>
    ///     The most of one line that is carried across chunk boundaries for a line observer: generous against
    ///     any real line (<c>jb</c>'s longest is a file path), and bounded so a stream that never emits a
    ///     newline cannot grow the carry to the size of its whole output.
    /// </summary>
    private const int MaxCarriedLineChars = 8192;

    /// <summary>
    ///     How long, after the kill of its tree, the process this started is given to exit before this gives
    ///     up on it and unwinds.
    /// </summary>
    /// <remarks>
    ///     The wait is for that one process, and the processes it started are not waited for. A cancelled run
    ///     holds its cache-generation lease until the wait ends or this runs out.
    /// </remarks>
    internal static readonly TimeSpan KilledTreeReapBudget = TimeSpan.FromSeconds(5);

    /// <inheritdoc />
    public async Task<ProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Action<string>? onOutputLine = null)
    {
        // Before anything is started: without this, a caller that cancelled on its way here would have a
        // child forked only to be tree-killed and reaped.
        cancellationToken.ThrowIfCancellationRequested();

        SpawnCommand command = childLifetime.Rewrite(fileName, arguments);

        ProcessStartInfo startInfo = new()
        {
            FileName = command.FileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (string argument in command.Arguments) startInfo.ArgumentList.Add(argument);

        using Process process = new();
        process.StartInfo = startInfo;

        logger.LogDebug("Starting {FileName} {Arguments}", command.FileName, LoggedCommandLine.Of(command.Arguments));
        var elapsed = Stopwatch.StartNew();

        // A missing executable throws Win32Exception here, and it propagates, as IProcessRunner documents.
        childLifetime.Start(process, command.Wrapped);

        // Close our end of stdin at once, so the child reads EOF from its own pipe rather than inheriting the
        // MCP server's JSON-RPC stdin handle and blocking a reader on it.
        process.StandardInput.Close();

        // Cancelled wherever this call gives up on its readers: at the cap, which is how they hand back what they
        // read, and by the finally below on every way out, so a process the child started that still holds a pipe
        // cannot keep a reader, and all it captured, alive past the call. Deliberately left undisposed: it owns no
        // timer and no links, and a reader can still be holding its token after this method has thrown.
        CancellationTokenSource readerCut = new();

        // Drain both pipes concurrently and immediately so a chatty child never blocks on a full buffer.
        Task<string> standardOutputTask = ReadCappedAsync(process.StandardOutput, readerCut.Token, onOutputLine);
        Task<string> standardErrorTask = ReadCappedAsync(process.StandardError, readerCut.Token);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Read once, before the kill and the reap: read after them, a caller cancelling while a capped
                // run's process is waited for would turn the cap into a cancellation.
                bool cancelledByCaller = cancellationToken.IsCancellationRequested;
                string reason = cancelledByCaller ? "cancelled by its caller" : $"the {DurationFormatter.Format(timeout)} cap";

                Exception? killFailure = TryKillTree(process);

                // A brief wait for the process this started, so that it is reaped and the pipe readers can reach
                // EOF. Its descendants are not waited for, and one that holds a pipe open keeps a reader from
                // EOF until the finally below cuts it.
                try
                {
                    await process.WaitForExitAsync(CancellationToken.None).WaitAsync(KilledTreeReapBudget).ConfigureAwait(false);
                }
                catch
                {
                    // The reap itself timed out or faulted; nothing more we can usefully do.
                }

                if (killFailure is null)
                    logger.LogDebug(
                        "Killed the {FileName} process tree after {ElapsedMs} ms — {Reason}",
                        fileName,
                        elapsed.ElapsedMilliseconds,
                        reason);
                else
                    logger.LogWarning(
                        killFailure,
                        "Could not kill the whole {FileName} process tree after {ElapsedMs} ms — {Reason}; a process it started may still be running",
                        fileName,
                        elapsed.ElapsedMilliseconds,
                        reason);

                // External cancellation (the caller's token) propagates as a normal OperationCanceledException.
                if (cancelledByCaller) throw;

                // Not a ProcessTimeoutException: that type reads as a run that was stopped, so a pre-warm could
                // start beside a process that may still be running.
                if (killFailure is not null)
                    throw new ProcessKillFailedException(
                        $"'{fileName}' timed out after {DurationFormatter.Format(timeout)}, and its process tree could not be killed: a process it started may still be running.",
                        killFailure);

                throw new ProcessTimeoutException($"'{fileName}' timed out after {DurationFormatter.Format(timeout)}.");
            }

            // The process has exited and its exit code is final. Bound the pipe drain by the still-armed
            // timeout so a leaked grandchild holding a pipe open can't hang the call past `timeout`. At the cap the
            // readers are cut, and each hands back what it read before then; a caller cancelling still cancels the
            // call.
            try
            {
                await Task.WhenAll(standardOutputTask, standardErrorTask).WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await readerCut.CancelAsync().ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested) throw;

                logger.LogDebug(
                    "{FileName} exited, but a process it started still held its output open at the {Cap} cap; keeping what was read before it",
                    fileName,
                    DurationFormatter.Format(timeout));
            }

            string standardOutput = await standardOutputTask.ConfigureAwait(false);
            string standardError = await standardErrorTask.ConfigureAwait(false);

            logger.LogDebug(
                "{FileName} exited with code {ExitCode} after {ElapsedMs} ms",
                fileName,
                process.ExitCode,
                elapsed.ElapsedMilliseconds);

            return new ProcessResult(process.ExitCode, standardOutput, standardError);
        }
        finally
        {
            // On the kill path this runs after the reap, so the lines that arrive during it still count towards a
            // timeout's message.
            await readerCut.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Reads a redirected stream until EOF or until <paramref name="cut" /> is cancelled, keeping at most
    ///     <see cref="MaxCapturedChars" /> characters but draining the rest so the child process never blocks on
    ///     a full pipe, and returns what was kept either way.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         When <paramref name="onLine" /> is given, each complete line is handed to it as it arrives: the
    ///         same stream, observed in flight as well as captured.
    ///     </para>
    ///     <para>
    ///         A cut is the call giving up on a pipe that a process the child started still holds, at the cap or
    ///         as the call throws, and it leaves two edges. Up to one <see cref="StreamReader" /> buffer (about
    ///         4&#160;KB) can still be lost: a read that fills that buffer reads again within the same call, and the
    ///         characters it has decoded but not yet returned are dropped at the cut. And after a cut nothing
    ///         drains the pipe, so a descendant that keeps writing blocks once the pipe fills, until the read end
    ///         is finalized.
    ///     </para>
    /// </remarks>
    private async Task<string> ReadCappedAsync(StreamReader reader, CancellationToken cut, Action<string>? onLine = null)
    {
        StringBuilder builder = new();
        var buffer = new char[ReadChunkChars];

        // Only allocated when someone is watching, so the ordinary capture-only read allocates nothing extra.
        StringBuilder? carry = onLine is null ? null : new StringBuilder();

        try
        {
            int read;

            // The token normally cancels the blocked pipe read itself: Windows aborts it with CancelSynchronousIo,
            // and on Unix the read is a socket receive that takes the token. WaitAsync is the backstop, so the
            // loop still leaves at the cut if that cancellation lands late.
            while ((read = await reader.ReadAsync(buffer.AsMemory(), cut).AsTask().WaitAsync(cut).ConfigureAwait(false)) > 0)
            {
                int remaining = MaxCapturedChars - builder.Length;
                if (remaining > 0) builder.Append(buffer, 0, Math.Min(read, remaining));

                if (carry is not null) EmitLines(buffer.AsSpan(0, read), carry, onLine!);
            }
        }
        catch (IOException)
        {
            // The pipe was torn down (e.g. the process was killed on timeout); return what we captured.
        }
        catch (OperationCanceledException) when (cut.IsCancellationRequested)
        {
            // The call gave up on the pipe; return what we captured.
        }

        // A last line with no newline after it is still a line: the shape a killed process tends to leave, and
        // at a cut possibly only the part of one that arrived before it.
        if (carry is { Length: > 0 }) EmitLine(carry, onLine!);

        return builder.ToString();
    }

    /// <summary>
    ///     Splits <paramref name="chunk" /> on newlines, emitting each complete line and leaving the remainder
    ///     in <paramref name="carry" /> for the next chunk.
    /// </summary>
    private void EmitLines(ReadOnlySpan<char> chunk, StringBuilder carry, Action<string> onLine)
    {
        while (true)
        {
            int newline = chunk.IndexOf('\n');
            if (newline < 0) break;

            Append(carry, chunk[..newline]);
            EmitLine(carry, onLine);
            chunk = chunk[(newline + 1)..];
        }

        Append(carry, chunk);
    }

    /// <summary>
    ///     Hands what has been carried so far to <paramref name="onLine" /> as one line, and resets the carry.
    /// </summary>
    /// <remarks>
    ///     <c>jb</c> writes CRLF, so the trailing carriage return is dropped here rather than left for every
    ///     consumer to trim, and off the carry before materializing, since trimming the string instead would
    ///     recopy every line on a stream where every line ends in one.
    /// </remarks>
    private void EmitLine(StringBuilder carry, Action<string> onLine)
    {
        if (carry.Length > 0 && carry[^1] == '\r') carry.Length--;

        var line = carry.ToString();
        carry.Clear();

        try
        {
            onLine(line);
        }
        catch (Exception exception)
        {
            // This runs on the loop that keeps the child from blocking on a full pipe, so a throwing observer
            // must not be able to stop the drain. Debug because an observer is required never to throw (see
            // IProcessRunner.RunAsync), which makes anything here a defect rather than an expected state.
            logger.LogDebug(exception, "An output-line observer threw while draining a child process; the drain continues");
        }
    }

    /// <summary>
    ///     Adds <paramref name="text" /> to the carried line, stopping at <see cref="MaxCarriedLineChars" />.
    /// </summary>
    /// <remarks>
    ///     Past the bound the rest of that line is dropped, and the next newline resynchronises.
    /// </remarks>
    private static void Append(StringBuilder carry, ReadOnlySpan<char> text)
    {
        int room = MaxCarriedLineChars - carry.Length;
        if (room <= 0) return;

        carry.Append(text.Length <= room ? text : text[..room]);
    }

    /// <summary>
    ///     Kills the process tree, and returns the failure when it could not, or <see langword="null" /> when
    ///     it did.
    /// </summary>
    /// <remarks>
    ///     <see cref="Process.Kill(bool)" /> throws when it could not end the whole tree. Returned rather than
    ///     thrown, so that the caller still waits for the process it started and reports the cap or the
    ///     cancellation the run ended on.
    /// </remarks>
    private static Exception? TryKillTree(Process process)
    {
        try
        {
            process.Kill(true);
        }
        catch (InvalidOperationException)
        {
            // The process already exited between the timeout firing and this kill — nothing to do.
        }
        catch (Exception exception)
        {
            return exception;
        }

        return null;
    }
}