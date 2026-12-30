using System.Globalization;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Infrastructure;
using Zphil.ReSharperCli.Resources;
using Zphil.ReSharperCli.Services;
using Zphil.ReSharperCli.Tests.TestSupport;
using Zphil.ReSharperCli.Tools;

namespace Zphil.ReSharperCli.Tests.Resources;

/// <summary>
///     Pins <see cref="ResharperResources" />' two MCP resources, <c>resharper://guides/configuration</c> and
///     <c>resharper://guides/setup</c>.
/// </summary>
/// <remarks>
///     Reading each guide back as the same text the resource method returns is also the load-time guard: a
///     rename of an embedded <c>.md</c> or its manifest id fails the read rather than surfacing only when a
///     client reads it. The anchors are asserted against each guide directly, on stable phrases rather than the
///     whole blob, so wording can evolve while the two-axes/editorconfig/DotSettings spec and the setup facts
///     cannot silently drift.
/// </remarks>
public sealed class ResharperResourcesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(ResharperResources.ConfigurationGuideUri, ResharperResources.ConfigurationGuideName)]
    [InlineData(ResharperResources.SetupGuideUri, ResharperResources.SetupGuideName)]
    public async Task ListResources_AdvertisesTheGuideAsADirectResource(string uri, string name)
    {
        await using McpPipelineHarness harness = await McpPipelineHarness.StartAsync(Ct);

        // resources/list carries only direct resources; a URI with no {param} must land here.
        IList<McpClientResource> resources = await harness.Client.ListResourcesAsync(cancellationToken: Ct);

        resources.Select(resource => (resource.Uri, resource.Name)).ShouldContain((uri, name));
    }

    [Theory]
    [InlineData(ResharperResources.ConfigurationGuideUri)]
    [InlineData(ResharperResources.SetupGuideUri)]
    public async Task ReadResource_ServesTheGuideAsOneMarkdownText(string uri)
    {
        await using McpPipelineHarness harness = await McpPipelineHarness.StartAsync(Ct);
        string expected = GuideAt(uri);

        ReadResourceResult result = await harness.Client.ReadResourceAsync(uri, cancellationToken: Ct);

        // A string-returning resource method maps to one TextResourceContents.
        var contents = result.Contents.ShouldHaveSingleItem().ShouldBeOfType<TextResourceContents>();
        contents.MimeType.ShouldBe("text/markdown");
        contents.Text.ShouldBe(expected);
    }

    [Fact]
    public void ConfigurationGuide_CarriesItsLoadBearingAnchors()
    {
        string text = ResharperResources.ConfigurationGuide();

        text.ShouldContain("but cleanup still changes my code"); // inspect-axis suppression that does NOT stop cleanup
        text.ShouldContain("with no neutral \"leave alone\" value"); // the binary argument-style gotcha
        text.ShouldContain("applies `.editorconfig` from the source tree, with no flag"); // jb honors it by itself
        text.ShouldContain("InspectionSeverities"); // the DotSettings severity key shape
        text.ShouldContain("resharper_cleanup"); // the style axis
        text.ShouldContain(ResharperResources.SetupGuideUri); // the onward cross-link to the setup guide
        text.ShouldContain("@formatter:off"); // the fence that holds against a formatting revert
        text.ShouldContain("extracting it to a local"); // the other one: change the shape, nothing to revert
    }

    [Fact]
    public void SetupGuide_CarriesItsLoadBearingAnchors()
    {
        string text = ResharperResources.SetupGuide();

        text.ShouldContain("JetBrains.ReSharper.GlobalTools"); // the install command for the missing jb
        text.ShouldContain("without a restart"); // a jb updated in place is picked up by the next call
        text.ShouldContain("no parent walk"); // solution discovery is top-level only

        // The run-cap numbers, derived from their owner rather than restated: the guide is the caps' only
        // agent-facing home, so a change to JbRunTimeout that skips the guide must fail here, not ship a
        // document asserting the wrong cap.
        text.ShouldContain($"capped at **{(int)JbRunTimeout.Default.TotalMinutes} minutes**");
        text.ShouldContain($"default `{(int)JbRunTimeout.Default.TotalSeconds}`");
        text.ShouldContain(
            $"Clamped to {(int)JbRunTimeout.Floor.TotalSeconds}…{JbRunTimeout.Ceiling.TotalSeconds.ToString("N0", CultureInfo.InvariantCulture)}");

        text.ShouldContain("Only one `jb` at a time may use a solution's cache"); // why a concurrent call waits
        text.ShouldContain("25,000"); // the output cap when the client sets no budget
        text.ShouldContain("DETAIL REDUCED"); // the marker an agent sees on an over-budget result

        // The other way out of the budget, and the retention that decides how long the path it hands back
        // stays good — derived from its owner, so lengthening the window cannot leave the guide behind.
        text.ShouldContain("`report=Markdown`");
        text.ShouldContain($"{(int)InspectReportWriter.RetentionPeriod.TotalDays} days old");
        text.ShouldContain("No timer deletes it"); // the next write attempt tries to prune expired reports
        text.ShouldContain("just before it writes a new one, whether or not that write then succeeds");

        // The other half of that pair: asking for a level rather than overflowing into one, the cap-not-pin
        // rule, and the composition that answers the survey-a-legacy-solution case in one call.
        text.ShouldContain("pass `detail`");
        text.ShouldContain("Rendered at the requested detail level"); // the note's own lead, quoted
        text.ShouldContain("`detail=Minimal report=Markdown`");

        text.ShouldContain("CSharpErrors"); // the rule that identifies a stale solution-wide index
        text.ShouldContain("`jb` does not restore them"); // and the cheaper origin, which a reset makes worse
        text.ShouldContain(ResharperTools.ResetCacheToolName); // and the tool that clears it
        text.ShouldContain("keys a cache generation by the solution's **absolute path**"); // why a worktree starts cold

        // The reclaim of a deleted checkout's cache: that a missing file is not what proves it gone, the grace
        // derived from its owner so that moving it cannot leave the guide behind, and the startup field that
        // names the switch's position.
        text.ShouldContain("A missing solution file is not the proof");
        text.ShouldContain($"at least {(int)GoneCheckoutProof.Grace.TotalHours} hours ago");
        text.ShouldContain("`cache reclaim`");

        text.ShouldContain("Running `jb` yourself"); // a jb the server never spawned is outside the queue
        text.ShouldContain("the result carries a `NOTE` that says to build"); // for a file two projects may compile

        // The other way a fork appears, a client killing the server outright, and the values the startup line
        // can report for it, derived from their owner so a renamed guarantee cannot leave the guide describing
        // a field nobody will find in a log.
        text.ShouldContain(ChildProcessLifetime.KillOnJobClose);
        text.ShouldContain(ChildProcessLifetime.ParentDeathSignalled);
        text.ShouldContain("orphan guard");

        text.ShouldContain(ResharperResources.ConfigurationGuideUri); // the onward cross-link

        text.ShouldContain("adds no `--settings`"); // the two JB_SETTINGS_PATH values that are not a Custom layer
        text.ShouldContain("including one `jb` also finds itself"); // a project's own file is not one of the two

        // Where a reset is not honoured: its record is a file, which can fail to be written or looked up.
        text.ShouldContain("where that record could not be written");
        text.ShouldContain("`false`, `0`, `no` and `disabled` do the same"); // the switches' other spellings of off

        // The log section, which is the only place the level policy is stated for a reader: that raising to
        // Information buys the cache story, and that the frameworks are held down so it is findable.
        text.ShouldContain("held at `Warning`");
        text.ShouldContain(RunIdScope.OutsideARun); // the run column on a line belonging to no run
        text.ShouldContain("`[timestamp] [level] [session] [pid] [run] [source] message`"); // an entry's columns
    }

    // What a warm marker's date and path stand for: the run that last stamped it, which need not be the last
    // run to succeed, because a run through a solution filter can succeed and stamp nothing.
    [Theory]
    [InlineData("the run that last stamped its marker did so")] // the run the reclaim's grace is counted from
    [InlineData("a filtered cleanup can succeed without stamping the marker")]
    [InlineData("the run that last stamped it recorded its solution path")] // what a left-alone entry names
    public void SetupGuide_StatesAWarmMarkerByTheRunThatLastStampedIt(string anchor)
    {
        ResharperResources.SetupGuide().ShouldContain(anchor);
    }

    // The variables that configure the server, hardcoded because the product spells these in several
    // places with no single list to reflect over, so a variable added to the product needs a row here too.
    // MAX_MCP_OUTPUT_TOKENS is set by the MCP client rather than the user, and still needs documenting because
    // it is what caps a truncated result. PLUGIN_ROOT is set by a plugin host, and decides whether a call that
    // names no solution can find one.
    [Theory]
    [InlineData("JB_SOLUTION_PATH")]
    [InlineData("JB_SETTINGS_PATH")]
    [InlineData("JB_CACHE_HOME")]
    [InlineData("JB_EXTENSIONS")]
    [InlineData("JB_EXTENSION_SOURCE")]
    [InlineData("RESHARPER_MCP_TIMEOUT_SECS")]
    [InlineData("RESHARPER_MCP_PREWARM")]
    [InlineData("RESHARPER_MCP_CACHE_RECLAIM")]
    [InlineData("RESHARPER_MCP_CLEANUP_FILTER")]
    [InlineData("RESHARPER_MCP_LOG_LEVEL")]
    [InlineData("MAX_MCP_OUTPUT_TOKENS")]
    [InlineData("PLUGIN_ROOT")]
    public void SetupGuide_DocumentsEveryEnvironmentVariable(string variable)
    {
        // The always-resident server instructions name no variable, so the setup guide is the one
        // agent-facing place that documents every one of them.
        ResharperResources.SetupGuide().ShouldContain(variable);
    }

    /// <summary>Calls the resource method behind <paramref name="uri" /> directly and returns its text.</summary>
    private static string GuideAt(string uri)
    {
        return uri switch
        {
            ResharperResources.ConfigurationGuideUri => ResharperResources.ConfigurationGuide(),
            ResharperResources.SetupGuideUri => ResharperResources.SetupGuide(),
            _ => throw new ArgumentOutOfRangeException(nameof(uri), uri, "No guide is served at this URI.")
        };
    }
}