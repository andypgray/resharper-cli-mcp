using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Execution;

/// <summary>
///     Pins both halves of <see cref="JbRunLock" />: the in-process semaphore that keeps concurrent calls
///     inside one server ordered, and the lock file that does the same across server processes, since two
///     sessions are two processes.
/// </summary>
/// <remarks>
///     The cross-process half is stood in for by these tests opening the lock file themselves with
///     <see cref="FileShare.None" />, which is what another holder's handle looks like to the OS.
/// </remarks>
public sealed class JbRunLockTests : IDisposable
{
    private const string SolutionPath = "/repo/App.sln";

    /// <summary>A wait cap short enough that a test can hit it, standing in for the shipped default.</summary>
    private static readonly TimeSpan ShortWait = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);

    private readonly string _cacheHome;
    private readonly FakeEnvironment _environment = new();

    public JbRunLockTests()
    {
        _cacheHome = _environment.CreateTempDirectory();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Theory]
    [InlineData(true)]
    // Over a cache home the lock file cannot be opened in, the in-process semaphore is the only thing that can
    // hold the second caller off; with the file there, the first caller's exclusive handle does it either way.
    [InlineData(false)]
    public async Task AcquireAsync_SecondCallerInSameProcess_WaitsUntilTheFirstReleases(bool lockFileUsable)
    {
        JbRunLock runLock = JbRunners.Lock();
        string cacheHome = lockFileUsable ? _cacheHome : CacheHomes.BlockedCacheHome(_environment);
        using IDisposable first = await runLock.AcquireAsync(SolutionPath, cacheHome, Ct);

        Task<IDisposable> second = runLock.AcquireAsync(SolutionPath, cacheHome, Ct);

        await second.ShouldBeAdmittedOnlyAfter(first, TimeSpan.FromMilliseconds(200), Generous, Ct);
    }

    [Fact]
    public async Task AcquireAsync_LockFileHeldByAnotherProcess_WaitsUntilThatHandleCloses()
    {
        // A handle taken outside this JbRunLock instance, standing in for another server process.
        // Without the file half of the lock this test fails: the in-process semaphore is uncontended here.
        JbRunLock runLock = JbRunners.Lock();
        await using FileStream otherProcess = OpenLockFileExclusively();

        Task<IDisposable> queued = runLock.AcquireAsync(SolutionPath, _cacheHome, Ct);

        await queued.ShouldBeAdmittedOnlyAfter(otherProcess, TimeSpan.FromMilliseconds(400), Generous, Ct);
    }

    [Fact]
    public async Task AcquireAsync_DifferentSolutionsInOneCacheHome_DoNotBlockEachOther()
    {
        // The lock is per cache generation, not per server: unrelated solutions pass it uncontended.
        JbRunLock runLock = JbRunners.Lock(ShortWait);
        using IDisposable first = await runLock.AcquireAsync("/repo/One.sln", _cacheHome, Ct);
        var waited = Stopwatch.StartNew();

        using IDisposable second = await runLock.AcquireAsync("/repo/Two.sln", _cacheHome, Ct);

        // No wait at all; had they shared a lock, this would have thrown at the cap instead.
        waited.Elapsed.ShouldBeLessThan(ShortWait);
    }

    [Fact]
    public async Task AcquireAsync_OneSolutionAcrossDifferentCacheHomes_DoNotBlockEachOther()
    {
        // The same solution analysed into two cache homes has two generations, so no contention.
        JbRunLock runLock = JbRunners.Lock(ShortWait);
        string otherCacheHome = _environment.CreateTempDirectory();
        using IDisposable first = await runLock.AcquireAsync(SolutionPath, _cacheHome, Ct);
        var waited = Stopwatch.StartNew();

        using IDisposable second = await runLock.AcquireAsync(SolutionPath, otherCacheHome, Ct);

        waited.Elapsed.ShouldBeLessThan(ShortWait);
    }

    [Fact]
    public async Task AcquireAsync_WaitCapExceeded_ThrowsUserErrorNamingTheSolution()
    {
        // A holder that never releases.
        JbRunLock runLock = JbRunners.Lock(ShortWait);
        await using FileStream otherProcess = OpenLockFileExclusively();

        var exception = await Should.ThrowAsync<UserErrorException>(() => runLock.AcquireAsync(SolutionPath, _cacheHome, Ct));

        // Running anyway is the bug, so the caller is told what it waited for and to retry. The holder may be
        // a reset, which runs no jb, so no part of the message says that a jb run has the cache.
        exception.Message.ShouldStartWith($"Gave up waiting for the ReSharper cache for \"{SolutionPath}\" after 1 second.\n");
        exception.Message.ShouldContain("Retry");
        exception.Message.ShouldContain("an inspect, a cleanup, a reset or its own pre-warm");
        exception.Message.ShouldNotContain("jb run");
        exception.Message.ShouldContain("Nothing inside this server holds it");
        exception.Message.ShouldNotContain("this server's own work");
    }

    [Fact]
    public async Task AcquireAsync_WaitCapExceededBehindThisProcess_NamesThisServerAsTheHolder()
    {
        // The holder went through this lock, so the second caller's wait ends at the in-process gate and
        // never reaches the lock file.
        JbRunLock runLock = JbRunners.Lock(ShortWait);
        using IDisposable held = await runLock.AcquireAsync(SolutionPath, _cacheHome, Ct);

        var exception = await Should.ThrowAsync<UserErrorException>(() => runLock.AcquireAsync(SolutionPath, _cacheHome, Ct));

        exception.Message.ShouldStartWith($"Gave up waiting for the ReSharper cache for \"{SolutionPath}\" after 1 second.\n");
        exception.Message.ShouldContain("The holder is this server's own work on that cache");
        exception.Message.ShouldNotContain("jb run");
        exception.Message.ShouldNotContain("Nothing inside this server holds it");
    }

    [Fact]
    public async Task AcquireAsync_AfterANotableWaitOnTheLockFile_LogsTheWaitWithoutNamingAJbRun()
    {
        // The holder is known only by a file that would not open, so the line gives the length of the
        // wait and leaves the holder unnamed.
        CapturingLoggerProvider logs = new();
        JbRunLock runLock = JbRunners.Lock(Generous, Logs.Capturing(logs));

        await AcquireBehindAnotherProcessAsync(runLock, JbRunLock.NotableWait + TimeSpan.FromMilliseconds(200), Ct);

        LogEntry waited = logs.ShouldHaveSingleLineWith("LockScope");
        waited.Level.ShouldBe(LogLevel.Information);
        waited.Message.ShouldEndWith($"for the ReSharper cache generation of {SolutionPath} before taking its lock (cross-process)");
    }

    [Fact]
    public async Task AcquireAsync_CancelledBehindTheLockFile_LeavesTheFileFreeOnceItsHolderLetsGo()
    {
        // The queued caller and the stand-in for its holder both end on the token, and neither may keep the
        // file: a handle left behind would hold off the next caller for this solution.
        using var cancelling = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        Task queued = AcquireBehindAnotherProcessAsync(JbRunners.Lock(Generous), Generous, cancelling.Token);
        await cancelling.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => queued);

        Should.NotThrow(() => OpenLockFileExclusively().Dispose());
    }

    [Fact]
    public async Task AcquireAsync_CacheHomeCannotBeCreated_DegradesInsteadOfFailingTheRun()
    {
        // The lock is an optimisation, never a dependency: the jb run must still go ahead
        // without it.
        JbRunLock runLock = JbRunners.Lock(ShortWait);
        string blocked = CacheHomes.BlockedCacheHome(_environment);

        IDisposable degraded = await runLock.AcquireAsync(SolutionPath, blocked, Ct).WaitAsync(Generous, Ct);
        degraded.Dispose();

        // And the degraded handle still releases, so it cannot wedge the next call either.
        var waited = Stopwatch.StartNew();
        using IDisposable next = await runLock.AcquireAsync(SolutionPath, blocked, Ct);
        waited.Elapsed.ShouldBeLessThan(ShortWait);
    }

    [Fact]
    public async Task AcquireAsync_LockFilePathUnusable_DegradesInsteadOfFailingTheRun()
    {
        // A *directory* sitting where the lock file goes: the cache home is fine, so the run gets
        // that far, but the file can never be opened. Still not a reason to fail a jb run.
        JbRunLock runLock = JbRunners.Lock(ShortWait);
        Directory.CreateDirectory(LockFilePath());
        var waited = Stopwatch.StartNew();

        using IDisposable acquired = await runLock.AcquireAsync(SolutionPath, _cacheHome, Ct);

        // It degraded at once rather than retrying to the cap.
        waited.Elapsed.ShouldBeLessThan(ShortWait);
    }

    [Fact]
    public async Task AcquireAsync_CacheHomeIsNotAValidPath_DegradesInsteadOfFailingTheRun()
    {
        // A cache home no path API will accept, so even the lock's key cannot be derived.
        JbRunLock runLock = JbRunners.Lock(ShortWait);
        string invalid = CacheHomes.UnaddressableCacheHome(_cacheHome);
        var waited = Stopwatch.StartNew();

        using IDisposable acquired = await runLock.AcquireAsync(SolutionPath, invalid, Ct);

        // The whole lock is skipped at once rather than retried to the cap; jb gets to run and
        // decide for itself.
        waited.Elapsed.ShouldBeLessThan(ShortWait);
    }

    [Fact]
    public async Task AcquireAsync_PreviousHolderDiedWithoutReleasing_DoesNotDeadlock()
    {
        // A raw handle abandoned the way a crashed or tree-killed process abandons one: no orderly
        // release, no cleanup.
        JbRunLock runLock = JbRunners.Lock(ShortWait);
        SafeFileHandle crashed = File.OpenHandle(LockFilePath(), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        crashed.Dispose();
        var waited = Stopwatch.StartNew();

        using IDisposable acquired = await runLock.AcquireAsync(SolutionPath, _cacheHome, Ct);

        // No wait, and the leftover zero-byte lock file is harmless.
        waited.Elapsed.ShouldBeLessThan(ShortWait);
        File.Exists(LockFilePath()).ShouldBeTrue();
    }

    [Fact]
    public async Task Dispose_CalledTwice_DoesNotAdmitAnExtraCaller()
    {
        // An over-release would let a second jb onto the cache while the first still holds it.
        JbRunLock runLock = JbRunners.Lock(ShortWait);
        IDisposable first = await runLock.AcquireAsync(SolutionPath, _cacheHome, Ct);
        first.Dispose();
        first.Dispose();

        using IDisposable second = await runLock.AcquireAsync(SolutionPath, _cacheHome, Ct);
        Task<IDisposable> third = runLock.AcquireAsync(SolutionPath, _cacheHome, Ct);

        // The third caller queues behind the live holder and gives up at the cap.
        await Should.ThrowAsync<UserErrorException>(() => third);
    }

    [Fact]
    public async Task TryAcquire_LockFileHeldByAnotherProcess_SkipsWithoutWaiting()
    {
        // The full production wait cap on purpose. If the zero-wait were a shorter promise rather
        // than structural, this test would hang instead of failing, which is the distinction worth pinning.
        JbRunLock runLock = JbRunners.Lock();
        await using FileStream otherProcess = OpenLockFileExclusively();
        var waited = Stopwatch.StartNew();

        IDisposable? lease = runLock.TryAcquire(SolutionPath, _cacheHome);

        lease.ShouldBeNull();
        waited.Elapsed.ShouldBeLessThan(ShortWait);
    }

    [Fact]
    public async Task TryAcquire_WhileACallerInThisProcessHoldsTheLease_SkipsWithoutWaiting()
    {
        // The in-process half: the speculative caller never queues behind a real one.
        JbRunLock runLock = JbRunners.Lock();
        using IDisposable foreground = await runLock.AcquireAsync(SolutionPath, _cacheHome, Ct);
        var waited = Stopwatch.StartNew();

        IDisposable? lease = runLock.TryAcquire(SolutionPath, _cacheHome);

        lease.ShouldBeNull();
        waited.Elapsed.ShouldBeLessThan(ShortWait);
    }

    [Fact]
    public void TryAcquire_Granted_HoldsBothHalvesUntilDisposed()
    {
        JbRunLock runLock = JbRunners.Lock();

        using IDisposable? lease = runLock.TryAcquire(SolutionPath, _cacheHome);

        // A lease that did not take the *file* would let another server process onto the cache
        // generation, which is the failure this lock exists to prevent.
        lease.ShouldNotBeNull();
        Should.Throw<IOException>(() => OpenLockFileExclusively().Dispose());
        // The release is what the next line checks; the using owns the lease only if a line before it throws.
        // ReSharper disable once DisposeOnUsingVariable
        lease.Dispose();
        OpenLockFileExclusively().Dispose();
    }

    [Fact]
    public async Task TryAcquire_OnceDisposed_ReadmitsAForegroundCaller()
    {
        JbRunLock runLock = JbRunners.Lock(ShortWait);
        IDisposable? lease = runLock.TryAcquire(SolutionPath, _cacheHome);
        lease.ShouldNotBeNull();
        lease.Dispose();
        var waited = Stopwatch.StartNew();

        using IDisposable foreground = await runLock.AcquireAsync(SolutionPath, _cacheHome, Ct);

        waited.Elapsed.ShouldBeLessThan(ShortWait);
    }

    [Fact]
    public async Task TryAcquire_CacheHomeCannotBeCreated_SkipsInsteadOfDegrading()
    {
        // AcquireAsync degrades here and runs anyway, because a call the user asked for outranks
        // the optimisation; a speculative run has no such claim, and running it unserialized would fork the
        // cold cache the lock exists to prevent.
        JbRunLock runLock = JbRunners.Lock(ShortWait);
        string blocked = CacheHomes.BlockedCacheHome(_environment);

        IDisposable? lease = runLock.TryAcquire(SolutionPath, blocked);

        // And the gate it took on the way to that decision is handed back.
        lease.ShouldBeNull();
        using IDisposable foreground = await runLock.AcquireAsync(SolutionPath, blocked, Ct).WaitAsync(Generous, Ct);
    }

    [Fact]
    public void TryAcquire_CacheHomeIsNotAValidPath_SkipsInsteadOfDegrading()
    {
        // A cache home no path API will accept, so even the lock's key cannot be derived.
        JbRunLock runLock = JbRunners.Lock(ShortWait);

        runLock.TryAcquire(SolutionPath, CacheHomes.UnaddressableCacheHome(_cacheHome)).ShouldBeNull();
    }

    [Fact]
    public async Task TryAcquire_ThatCouldNotProveExclusivity_StillLetsTheNextCallerIn()
    {
        // A *directory* sitting where the lock file goes: the cache home is fine, the file can never
        // be opened. TryAcquire skips rather than degrades, as it does for a cache home that cannot be created,
        // and this is also the gate-leak guard: TryAcquire takes the in-process semaphore, then finds it cannot
        // open the lock file and *returns* null rather than throwing, so a release-on-throw does not cover it. A
        // leak here would be paid by a real call: it would queue against nothing, burn the whole wait cap, and
        // fail with a contention error naming a holder that never existed.
        JbRunLock runLock = JbRunners.Lock(ShortWait);
        Directory.CreateDirectory(LockFilePath());
        runLock.TryAcquire(SolutionPath, _cacheHome).ShouldBeNull();
        var waited = Stopwatch.StartNew();

        using IDisposable foreground = await runLock.AcquireAsync(SolutionPath, _cacheHome, Ct);

        waited.Elapsed.ShouldBeLessThan(ShortWait);
    }

    [Fact]
    public async Task TryAcquireByKeyAsync_TheSameGenerationAsAPathedCaller_ContendsWithIt()
    {
        // The key-addressed entry point exists for a caller holding only a cache home and a sidecar
        // file name. If it did not land on the same lock file as the pathed ones, it would serialize against
        // nothing and copy from a generation a live jb was writing. Only the file half shows here: this entry
        // point answers null whenever the file half is unusable, so the shared gate cannot be observed through it.
        JbRunLock runLock = JbRunners.Lock(ShortWait);
        using IDisposable pathed = await runLock.AcquireAsync(SolutionPath, _cacheHome, Ct);

        IDisposable? byKey = await runLock.TryAcquireByKeyAsync(
            _cacheHome, JbSidecar.ComputeKey(SolutionPath, _cacheHome), ShortWait, Ct);

        byKey.ShouldBeNull();
    }

    [Fact]
    public async Task TryAcquireByKeyAsync_HeldByAnotherProcess_GivesUpWithinItsPatienceInsteadOfThrowing()
    {
        // The production wait cap on the lock, and a short patience for this acquire: a caller that
        // already holds another lease must not be able to sit on it for the run cap, and must not fail either.
        JbRunLock runLock = JbRunners.Lock();
        await using FileStream otherProcess = OpenLockFileExclusively();
        var waited = Stopwatch.StartNew();

        IDisposable? lease = await runLock.TryAcquireByKeyAsync(
            _cacheHome, JbSidecar.ComputeKey(SolutionPath, _cacheHome), TimeSpan.FromMilliseconds(300), Ct);

        lease.ShouldBeNull();
        waited.Elapsed.ShouldBeLessThan(Generous);
    }

    [Fact]
    public async Task TryAcquireByKeyAsync_ReleasedPartWayThroughThePatience_TakesIt()
    {
        // The reason it waits at all rather than trying once: a donor is normally free within a
        // moment, and the run it was busy with is what made it worth copying.
        JbRunLock runLock = JbRunners.Lock();
        // The release mid-patience is the scenario, and it is awaited below before the using disposes the stream,
        // which owns the handle only if the release never runs.
        await using FileStream otherProcess = OpenLockFileExclusively();
        // ReSharper disable AccessToDisposedClosure, DisposeOnUsingVariable
        Task release = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
            await otherProcess.DisposeAsync();
        }, Ct);
        // ReSharper restore AccessToDisposedClosure, DisposeOnUsingVariable

        using IDisposable? lease = await runLock.TryAcquireByKeyAsync(
            _cacheHome, JbSidecar.ComputeKey(SolutionPath, _cacheHome), Generous, Ct);

        await release;
        lease.ShouldNotBeNull();
    }

    [Fact]
    public async Task TryAcquireByKeyAsync_ThatCouldNotProveExclusivity_StillLetsTheNextCallerIn()
    {
        // The gate-leak guard, in the form this entry point can fail in: the cache home is usable,
        // the lock file can never be opened, and the answer is a return rather than a throw.
        JbRunLock runLock = JbRunners.Lock(ShortWait);
        Directory.CreateDirectory(LockFilePath());
        string key = JbSidecar.ComputeKey(SolutionPath, _cacheHome);
        (await runLock.TryAcquireByKeyAsync(_cacheHome, key, ShortWait, Ct)).ShouldBeNull();
        var waited = Stopwatch.StartNew();

        using IDisposable foreground = await runLock.AcquireAsync(SolutionPath, _cacheHome, Ct);

        waited.Elapsed.ShouldBeLessThan(ShortWait);
    }

    [Fact]
    public async Task TryAcquireByKeyAsync_CancelledWhileItWaitsOnTheLockFile_GivesTheGateBack()
    {
        // The gate-leak guard for the way out that is a throw. The gate is free and the lock file is
        // not, so the call comes back at its first wait, the retry delay, holding the gate; it is cancelled there.
        JbRunLock runLock = JbRunners.Lock(ShortWait);
        string key = JbSidecar.ComputeKey(SolutionPath, _cacheHome);
        TimeSpan patience = TimeSpan.FromSeconds(2);
        using var cancelling = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await using (OpenLockFileExclusively())
        {
            Task<IDisposable?> polling = runLock.TryAcquireByKeyAsync(_cacheHome, key, patience, cancelling.Token);
            await cancelling.CancelAsync();

            await Should.ThrowAsync<OperationCanceledException>(() => polling);
        }

        // With the other holder gone, only a gate the cancelled caller kept can refuse the next one.
        using IDisposable? next = runLock.TryAcquire(SolutionPath, _cacheHome);
        next.ShouldNotBeNull("the cancelled caller kept the in-process gate, so no later caller of this generation can take it");
    }

    [Fact]
    public async Task TryAcquireByKeyAsync_CacheHomeIsNotAValidPath_SkipsInsteadOfThrowing()
    {
        // A cache home no path API will accept. This runs on the way into a copy nobody asked for,
        // so there is nothing here worth failing a call over.
        JbRunLock runLock = JbRunners.Lock(ShortWait);

        (await runLock.TryAcquireByKeyAsync(CacheHomes.UnaddressableCacheHome(_cacheHome), "abc123", ShortWait, Ct)).ShouldBeNull();
    }

    /// <summary>
    ///     Takes the lock from behind another server process that holds its file for <paramref name="heldFor" />,
    ///     and releases it again.
    /// </summary>
    /// <remarks>
    ///     A cancelled wait keeps the file held until the queued caller has ended, so that caller cannot be
    ///     granted a lease nothing here would dispose.
    /// </remarks>
    private async Task AcquireBehindAnotherProcessAsync(JbRunLock runLock, TimeSpan heldFor, CancellationToken cancellationToken)
    {
        await using FileStream otherProcess = OpenLockFileExclusively();

        Task<IDisposable> queued = runLock.AcquireAsync(SolutionPath, _cacheHome, cancellationToken);
        await Task.WhenAny(queued, Task.Delay(heldFor, cancellationToken));

        // Let go here because the queued caller cannot be granted before it; the using covers a cancelled wait.
        // ReSharper disable once DisposeOnUsingVariable
        if (!cancellationToken.IsCancellationRequested) await otherProcess.DisposeAsync();
        (await queued).Dispose();
    }

    private string LockFilePath()
    {
        return CacheHomes.RunLockPathFor(_cacheHome, SolutionPath);
    }

    /// <summary>Holds the lock file the way another server process would: exclusively, until disposed.</summary>
    private FileStream OpenLockFileExclusively()
    {
        return CacheHomes.HoldLockFile(_cacheHome, SolutionPath);
    }
}