using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Execution;

/// <summary>
///     Pins the failure direction of <see cref="JbColdTombstone" />: a cache home it cannot address reads as
///     "reset", because a "no" permits refilling a cache the user asked to be rid of, and a write or a clear
///     that fails does not throw.
/// </summary>
public sealed class JbColdTombstoneTests : IDisposable
{
    private const string SolutionPath = "/repo/App.sln";

    private readonly string _cacheHome;
    private readonly FakeEnvironment _environment = new();

    public JbColdTombstoneTests()
    {
        _cacheHome = _environment.CreateTempDirectory();
    }

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Fact]
    public void WriteThenClear_IsTheWholeLifecycle()
    {
        JbColdTombstone.Exists(SolutionPath, _cacheHome, NullLogger.Instance).ShouldBeFalse();

        JbColdTombstone.Write(SolutionPath, _cacheHome, NullLogger.Instance);
        JbColdTombstone.Exists(SolutionPath, _cacheHome, NullLogger.Instance).ShouldBeTrue();

        JbColdTombstone.Clear(SolutionPath, _cacheHome, NullLogger.Instance);
        JbColdTombstone.Exists(SolutionPath, _cacheHome, NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public void Write_TwiceOverAndClearedWhenAbsent_AreBothOrdinary()
    {
        // Two resets in a row and a successful run with no reset behind it are both normal, so
        // neither end of the lifecycle may object to being repeated.
        Should.NotThrow(() => JbColdTombstone.Clear(SolutionPath, _cacheHome, NullLogger.Instance));
        JbColdTombstone.Write(SolutionPath, _cacheHome, NullLogger.Instance);
        Should.NotThrow(() => JbColdTombstone.Write(SolutionPath, _cacheHome, NullLogger.Instance));
        JbColdTombstone.Exists(SolutionPath, _cacheHome, NullLogger.Instance).ShouldBeTrue();
    }

    [Fact]
    public void Write_OneSolution_SaysNothingAboutAnother()
    {
        // The tombstone is per cache generation: resetting one checkout must not stop another being
        // seeded.
        JbColdTombstone.Write(SolutionPath, _cacheHome, NullLogger.Instance);

        JbColdTombstone.Exists("/repo/Other.sln", _cacheHome, NullLogger.Instance).ShouldBeFalse();
        JbColdTombstone.Exists(SolutionPath, _environment.CreateTempDirectory(), NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public void Exists_CacheHomeNoFileApiWillAccept_ReadsAsResetRatherThanThrowing()
    {
        // The safe degradation here is towards reset: a question that could not be answered must not
        // be read as permission to seed.
        string invalid = CacheHomes.UnaddressableCacheHome(_cacheHome);

        // Including the discharge, which runs at the end of a jb run that has already succeeded.
        Should.NotThrow(() => JbColdTombstone.Write(SolutionPath, invalid, NullLogger.Instance));
        JbColdTombstone.Exists(SolutionPath, invalid, NullLogger.Instance).ShouldBeTrue();
        Should.NotThrow(() => JbColdTombstone.Clear(SolutionPath, invalid, NullLogger.Instance));
    }

    [Fact]
    public void Write_CacheHomeThatCannotHoldIt_DoesNotThrow()
    {
        // A reset writes this before it deletes any generation, so a throw here would stop the reset with the
        // cache still in place.
        string blocked = CacheHomes.BlockedCacheHome(_environment);

        Should.NotThrow(() => JbColdTombstone.Write(SolutionPath, blocked, NullLogger.Instance));
    }
}