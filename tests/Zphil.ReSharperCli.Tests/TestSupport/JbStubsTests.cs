using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Tests.TestDoubles;

namespace Zphil.ReSharperCli.Tests.TestSupport;

/// <summary>Pins which cache generation a stubbed <c>jb</c> run leaves behind.</summary>
public sealed class JbStubsTests : IDisposable
{
    private readonly string _cacheHome;
    private readonly FakeEnvironment _environment = new();

    public JbStubsTests()
    {
        _cacheHome = _environment.CreateTempDirectory();
    }

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Fact]
    public void Succeed_ARunAgainstASolution_LeavesThatSolutionsGeneration()
    {
        string solution = _environment.CreateCheckout("App.sln");

        JbStubs.Succeed(RunAgainst(solution));

        List<string> afterASolutionRun = GenerationNames();
        afterASolutionRun.ShouldBe([JbSolutionCacheHash.FirstGenerationDirectoryName(solution)]);
    }

    [Fact]
    public void Succeed_ARunThroughAFilterBelowItsSolution_LeavesTheGenerationOfTheSolutionItNames()
    {
        // The filter names its solution as a saved filter does, relative to its own directory.
        string solution = _environment.CreateCheckout("App.sln");
        string filters = Path.Combine(Path.GetDirectoryName(solution)!, "filters");
        string filter = SolutionFiles.PlantFilter(filters, Path.Combine("..", "App.sln"), "Team.slnf");

        JbStubs.Succeed(RunAgainst(filter));

        List<string> afterAFilterRun = GenerationNames();
        afterAFilterRun.ShouldBe([JbSolutionCacheHash.FirstGenerationDirectoryName(solution)]);
    }

    [Fact]
    public void Succeed_ARunThroughAFilterWhoseSolutionIsMissing_ThrowsNamingTheFilterAndLeavesNothing()
    {
        string filter = SolutionFiles.PlantFilter(_environment.CreateTempDirectory(), "Gone.sln", "Team.slnf");

        var thrown = Should.Throw<InvalidOperationException>(() => JbStubs.Succeed(RunAgainst(filter)));

        thrown.Message.ShouldStartWith($"The stubbed jb was asked to succeed on the solution filter \"{filter}\"");
        List<string> afterTheThrow = GenerationNames();
        afterTheThrow.ShouldBeEmpty();
    }

    private string[] RunAgainst(string target)
    {
        return ["inspectcode", target, $"--caches-home={_cacheHome}"];
    }

    private List<string> GenerationNames()
    {
        return Directory.GetDirectories(_cacheHome).Select(directory => Path.GetFileName(directory)).ToList();
    }
}