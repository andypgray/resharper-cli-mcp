using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Services;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Execution;

/// <summary>Pins what <see cref="LoggedCommandLine" /> masks and what it leaves as given.</summary>
public sealed class LoggedCommandLineTests
{
    /// <summary>A feed URL with the key in each place one can hold it: the user-info, the path and the query.</summary>
    private const string Source = "https://user:hunter2@feed.example.test/F/team/auth/hunter2/api/v3/index.json?sig=hunter2";

    [Fact]
    public void Of_NoSourceOption_ReturnsTheListItWasGiven()
    {
        string[] arguments = ["inspectcode", "/repo/App.sln", "--caches-home=/cache"];

        IReadOnlyList<string> logged = LoggedCommandLine.Of(arguments);

        logged.ShouldBeSameAs(arguments);
    }

    [Fact]
    public void Of_ASourceOption_MasksItsWholeValueAndLeavesTheRest()
    {
        IReadOnlyList<string> logged = LoggedCommandLine.Of(["inspectcode", "--source=" + Source, "--no-build"]);

        logged.ShouldBe(["inspectcode", "--source=***", "--no-build"]);
    }

    [Fact]
    public void Of_TheOptionTextInsideAnotherArgument_IsLeftAlone()
    {
        string[] arguments = ["--include=a--source=b"];

        IReadOnlyList<string> logged = LoggedCommandLine.Of(arguments);

        logged.ShouldBeSameAs(arguments);
    }

    [Fact]
    public void Of_TwoSourceOptions_MasksBoth()
    {
        IReadOnlyList<string> logged = LoggedCommandLine.Of(["--source=a", "x", "--source=b"]);

        logged.ShouldBe(["--source=***", "x", "--source=***"]);
    }

    // Rows are names because the builders' parameter types are internal and cannot appear in a public [Theory]
    // signature (CS0051).
    [Theory]
    [InlineData("inspectcode")]
    [InlineData("cleanupcode")]
    public void Of_TheArgumentsEachServiceBuildsForAConfigWithASource_CarryNoneOfItsValue(string subcommand)
    {
        ResolvedConfig config = Configs.With("/repo/App.sln", "/cache", extensionSource: Source);
        List<string> arguments = subcommand == "inspectcode"
            ? InspectService.BuildArguments(config, "/tmp/results.json", null, InspectSeverity.Warning)
            : CleanupService.BuildArguments(config, ["A.cs"], "Built-in: Reformat Code");
        arguments[0].ShouldBe(subcommand);
        arguments.ShouldContain("--source=" + Source);

        IReadOnlyList<string> logged = LoggedCommandLine.Of(arguments);

        logged.ShouldContain("--source=***");
        string.Join(" ", logged).ShouldNotContain("hunter2");
    }
}