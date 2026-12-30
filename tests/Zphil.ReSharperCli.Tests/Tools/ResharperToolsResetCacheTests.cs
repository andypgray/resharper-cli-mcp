using NSubstitute;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;
using Zphil.ReSharperCli.Tools;

namespace Zphil.ReSharperCli.Tests.Tools;

/// <summary>
///     Drives <see cref="ResharperTools.ResetCacheAsync" /> end to end over the faked process and environment
///     seams, with the config and service graph real.
/// </summary>
public sealed class ResharperToolsResetCacheTests : IDisposable
{
    private readonly string _cacheHome;
    private readonly FakeEnvironment _environment = new();
    private readonly IProcessRunner _processRunner = Substitute.For<IProcessRunner>();
    private readonly string _solutionPath;

    public ResharperToolsResetCacheTests()
    {
        _cacheHome = _environment.CreateTempDirectory();
        _environment.SetVariable("JB_CACHE_HOME", _cacheHome);
        _solutionPath = _environment.PlantSolution("App.sln");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Fact]
    public async Task ResetCacheAsync_SolutionWithACachedGeneration_DropsItAndReportsTheColdNextCall()
    {
        // End to end through the tool method, discovery included.
        string ours = CacheHomes.PlantGenerationFor(_cacheHome, _solutionPath);
        CacheHomes.PlantGeneration(_cacheHome, "_Other.99.00");
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        string result = await tools.ResetCacheAsync(cancellationToken: Ct);

        result.ShouldContain("Dropped 1 ReSharper cache generation(s)");
        result.ShouldContain($"  - {Path.GetFileName(ours)}");
        result.ShouldEndWith("rebuilds the cache from cold, which can take minutes.");
        Directory.Exists(ours).ShouldBeFalse();
        Directory.Exists(Path.Combine(_cacheHome, "_Other.99.00")).ShouldBeTrue();
    }

    [Fact]
    public async Task ResetCacheAsync_SolutionPathThatNoLongerExists_ReclaimsItsGenerations()
    {
        // A worktree deleted with its cache still on disk, which nothing else can name: the
        // generation is addressed by the hash of the path, and every other tool refuses a path with no file
        // on it. The live checkout's own generation sits in the same cache home under a name differing only
        // in the hash, so this also pins that the reclaim stays inside the path it was given.
        string removed = _environment.CreateSolutionPath("App.sln");
        string theirs = CacheHomes.PlantGenerationFor(_cacheHome, removed);
        string live = CacheHomes.PlantGenerationFor(_cacheHome, _solutionPath);
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        string result = await tools.ResetCacheAsync(removed, cancellationToken: Ct);

        // Dropped, the live checkout's left alone, and no promise about a next call that nobody can
        // make.
        result.ShouldContain($"  - {Path.GetFileName(theirs)}");
        result.ShouldEndWith("seeded from a sibling checkout where one is warm.");
        Directory.Exists(theirs).ShouldBeFalse();
        Directory.Exists(live).ShouldBeTrue();
    }

    [Fact]
    public async Task ResetCacheAsync_SolutionFilter_DropsTheCacheOfTheSolutionItNames()
    {
        // jb opens the generation of the solution a filter names, so that is the cache a caller working
        // through the filter means.
        string ours = CacheHomes.PlantGenerationFor(_cacheHome, _solutionPath);
        string filter = SolutionFiles.PlantFilter(_environment.CreateTempDirectory(), _solutionPath);
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        string result = await tools.ResetCacheAsync(filter, cancellationToken: Ct);

        result.ShouldContain($"Dropped 1 ReSharper cache generation(s) for \"{_solutionPath}\"");
        Directory.Exists(ours).ShouldBeFalse();
    }

    [Fact]
    public async Task ResetCacheAsync_SolutionFilterThatIsGone_SaysToPassTheSolutionAndDropsNothing()
    {
        // The solution's file name differs from the filter's only in its extension, so its generation is on the
        // left-alone list.
        string theirs = CacheHomes.PlantGenerationFor(_cacheHome, _solutionPath);
        string gone = _environment.CreateSolutionPath("App.slnf");
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        string result = await tools.ResetCacheAsync(gone, cancellationToken: Ct);

        result.ShouldContain(
            "Nothing to drop. A solution filter that no longer exists cannot be followed to its solution, and a "
            + "cache is filed under the solution: call this tool again with solutionPath set to the solution the "
            + "filter named.\nLeft 1 generation(s) alone");
        result.ShouldContain($"  - {Path.GetFileName(theirs)}");
        Directory.Exists(theirs).ShouldBeTrue();
    }

    [Fact]
    public async Task ResetCacheAsync_SolutionFilterThatIsGoneWithAGenerationOfItsOwn_DropsThatAndStillSaysToPassTheSolution()
    {
        // A generation filed under the filter's own path is one jb never opens through the filter, so dropping
        // it leaves the cache the caller means where it was.
        string gone = _environment.CreateSolutionPath("App.slnf");
        string filtersOwn = CacheHomes.PlantGenerationFor(_cacheHome, gone);
        string solutions = CacheHomes.PlantGenerationFor(_cacheHome, _solutionPath);
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        string result = await tools.ResetCacheAsync(gone, cancellationToken: Ct);

        result.ShouldEndWith("call this tool again with solutionPath set to the solution the filter named.");
        Directory.Exists(filtersOwn).ShouldBeFalse();
        Directory.Exists(solutions).ShouldBeTrue();
    }

    [Fact]
    public async Task ResetCacheAsync_RunsNoJbBeyondTheVersionProbe()
    {
        // A reset is a directory delete, not an analysis. Spending a cold jb run here would double
        // the cost of the situation the tool exists to get out of.
        JbStubs.AnswerAsHealthyJb(_processRunner);
        ResharperTools tools = Tools();

        await tools.ResetCacheAsync(cancellationToken: Ct);

        // The version probe (which is itself an "inspectcode" invocation) and nothing else.
        await _processRunner.Received(1).AnyRunWith(args => args != null && JbStubs.IsVersionProbe(args));
        await _processRunner.DidNotReceive().AnyRunWith(args => args != null && !JbStubs.IsVersionProbe(args));
    }

    /// <summary>Builds the tool methods over this class's environment and process runner.</summary>
    private ResharperTools Tools()
    {
        return ToolHarness.Build(_processRunner, _environment);
    }
}