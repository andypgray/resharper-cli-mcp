using System.Reflection;
using NSubstitute;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Services;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;
using Zphil.ReSharperCli.Tools;

namespace Zphil.ReSharperCli.Tests.Services;

public sealed class InspectServiceArgumentTests
{
    private const string CacheHome = "/cache";
    private const string OutputFile = "/tmp/out/results.json";
    private const string SolutionPath = "/sln/App.sln";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void BuildArguments_MinimalConfig_ProducesExactFixedOrder()
    {
        List<string> arguments = InspectService.BuildArguments(Configs.Bare(SolutionPath, CacheHome), OutputFile, null, InspectSeverity.Warning);

        arguments.ShouldBe(
        [
            "inspectcode",
            "/sln/App.sln",
            "-o=/tmp/out/results.json",
            "--severity=WARNING",
            "--swea",
            "--no-build",
            "--absolute-paths",
            "--caches-home=/cache"
        ]);
    }

    [Fact]
    public void BuildArguments_AllOptionsPresent_AppendsInPinnedOrder()
    {
        // The settings file is one jb cannot discover, which is the only shape that earns --settings.
        List<string> arguments = InspectService.BuildArguments(
            Configs.With(SolutionPath, CacheHome, "/team/Shared.DotSettings", true, "Cfg.Ext", "cfg-source"),
            OutputFile,
            ["src/A.cs", "src/B.cs"],
            InspectSeverity.Error);

        // --include precedes the shared config tail (jb is flag-order-insensitive, so the order is
        // this server's choice).
        arguments.ShouldBe(
        [
            "inspectcode",
            "/sln/App.sln",
            "-o=/tmp/out/results.json",
            "--severity=ERROR",
            "--swea",
            "--no-build",
            "--absolute-paths",
            "--include=src/A.cs;src/B.cs",
            "--caches-home=/cache",
            "--settings=/team/Shared.DotSettings",
            "-x=Cfg.Ext",
            "--source=cfg-source"
        ]);
    }

    [Fact]
    public void BuildArguments_CallersFilter_RunsJbAgainstTheFilter()
    {
        List<string> arguments = InspectService.BuildArguments(
            Configs.With(SolutionPath, CacheHome, solutionFilterPath: "/sln/Team.slnf"), OutputFile, null, InspectSeverity.Warning);

        arguments.ShouldBe(
        [
            "inspectcode",
            "/sln/Team.slnf",
            "-o=/tmp/out/results.json",
            "--severity=WARNING",
            "--swea",
            "--no-build",
            "--absolute-paths",
            "--caches-home=/cache"
        ]);
    }

    [Fact]
    public void BuildArguments_FileOutsideACallersFilter_AnchorsTheIncludeOnTheWholePath()
    {
        // jb matches no ../ path through a filter.
        string root = Path.GetPathRoot(Path.GetTempPath())!;
        string solution = Path.Combine(root, "repo", "App.slnx");
        string filter = Path.Combine(root, "filters", "Team.slnf");
        string file = Path.Combine(root, "repo", "A", "Foo.cs");

        List<string> arguments = InspectService.BuildArguments(
            Configs.With(solution, CacheHome, solutionFilterPath: filter), OutputFile, [file], InspectSeverity.Warning);

        arguments.ShouldContain("--include=**/repo/A/Foo.cs");
    }

    [Fact]
    public void BuildArguments_EntryThatClimbsOutOfACallersFilterAndBack_IsSpeltBelowIt()
    {
        string root = Path.GetPathRoot(Path.GetTempPath())!;
        string solution = Path.Combine(root, "repo", "App.slnx");
        string filter = Path.Combine(root, "repo", "filters", "Team.slnf");

        List<string> arguments = InspectService.BuildArguments(
            Configs.With(solution, CacheHome, solutionFilterPath: filter), OutputFile, ["../filters/src/A.cs"], InspectSeverity.Warning);

        arguments.ShouldContain("--include=src/A.cs");
    }

    [Theory]
    [InlineData("../filters/Missing*/../**/*.cs", "it has a \"..\" after a wildcard")]
    // Drive-relative on Windows, where it is passed as it is written, and absolute elsewhere.
    [InlineData("/src/*/../A.cs", "it has a \"..\" after a wildcard")]
    [InlineData("../filters/A.cs;Missing.cs", "jb reads \";\" as the separator between patterns")]
    [InlineData("A.cs;Missing.cs", "jb reads \";\" as the separator between patterns")]
    public void BuildArguments_EntryACallersFilterCannotCarryExactly_IsRefused(string entry, string reason)
    {
        string root = Path.GetPathRoot(Path.GetTempPath())!;
        string solution = Path.Combine(root, "repo", "App.slnx");
        string filter = Path.Combine(root, "repo", "filters", "Team.slnf");
        ResolvedConfig config = Configs.With(solution, CacheHome, solutionFilterPath: filter);

        var exception = Should.Throw<UserErrorException>(() => InspectService.BuildArguments(
            config, OutputFile, ["src/A.cs", entry], InspectSeverity.Warning));

        exception.Message.ShouldBe(
            $"The following files entries cannot be passed to jb exactly through the solution filter \"{filter}\":\n"
            + $"  - {entry} ({reason})\n"
            + "jb could match files they do not name, so nothing was inspected or cleaned up. Rewrite those entries or leave them out.");
    }

    [Fact]
    public void BuildArguments_WildcardBeforeAParentSegmentWithoutACallersFilter_IsPassedAsWritten()
    {
        // Against the solution itself a relative entry is not respelt, so there is nothing to refuse.
        List<string> arguments = InspectService.BuildArguments(
            Configs.Bare(SolutionPath, CacheHome), OutputFile, ["Missing*/../**/*.cs"], InspectSeverity.Warning);

        arguments.ShouldContain("--include=Missing*/../**/*.cs");
    }

    [Fact]
    public void BuildArguments_FileBelowACallersFilter_StaysRelative()
    {
        string root = Path.GetPathRoot(Path.GetTempPath())!;
        string solution = Path.Combine(root, "repo", "App.slnx");
        string filter = Path.Combine(root, "repo", "Team.slnf");
        string file = Path.Combine(root, "repo", "A", "Foo.cs");

        List<string> arguments = InspectService.BuildArguments(
            Configs.With(solution, CacheHome, solutionFilterPath: filter), OutputFile, [file], InspectSeverity.Warning);

        arguments.ShouldContain("--include=A/Foo.cs");
    }

    [Fact]
    public void BuildArguments_EmptyFiles_OmitsIncludeFlag()
    {
        List<string> arguments = InspectService.BuildArguments(Configs.Bare(SolutionPath, CacheHome), OutputFile, [], InspectSeverity.Warning);

        arguments.ShouldNotContain(argument => argument.StartsWith("--include", StringComparison.Ordinal));
    }

    [Fact]
    public void WarmUpSeverity_IsTheResharperInspectDefault()
    {
        // Read the tool's own declared default rather than restating it, so lowering or raising
        // that default fails here instead of silently leaving the pre-warm on the old one.
        ParameterInfo severityParameter = typeof(ResharperTools)
            .GetMethod(nameof(ResharperTools.InspectAsync))!
            .GetParameters()
            .Single(parameter => parameter.Name == "severity");
        var toolDefault = (InspectSeverity)severityParameter.DefaultValue!;

        // This is the pin that keeps a pre-warm warming the generation a real call opens. If the
        // argument lists diverge, the pre-warm warms a cache nothing reads, and nothing says so.
        InspectService.WarmUpSeverity.ShouldBe(toolDefault);
    }

    [Fact]
    public async Task WarmCacheAsync_BuildsWhatADefaultSolutionWideInspectBuilds()
    {
        using FakeEnvironment environment = new();
        ResolvedConfig config = Configs.With(
            SolutionPath, environment.CreateTempDirectory(), "/team/Shared.DotSettings", true, "Cfg.Ext", "cfg-source");
        var processRunner = Substitute.For<IProcessRunner>();
        IReadOnlyList<string>? captured = null;
        processRunner
            .AnyRun()
            .Returns(call =>
            {
                captured = call.Arguments();
                return JbStubs.Success;
            });
        InspectService service = new(JbRunners.Create(processRunner));

        await service.WarmCacheAsync(config, Ct);

        // Element for element, modulo the throwaway output path, so the warm-up cannot drift into
        // opening a different cache generation from the one a real call opens.
        captured.ShouldNotBeNull();
        string outputFile = JbStubs.OutputPathOf(captured).ShouldNotBeNull();
        captured.ShouldBe(InspectService.BuildArguments(config, outputFile, null, InspectService.WarmUpSeverity));
        captured.ShouldNotContain(argument => argument.StartsWith("--include", StringComparison.Ordinal));
    }
}