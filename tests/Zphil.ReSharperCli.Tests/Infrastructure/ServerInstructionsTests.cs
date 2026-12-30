using System.Text;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Infrastructure;
using Zphil.ReSharperCli.Resources;
using Zphil.ReSharperCli.Services;

namespace Zphil.ReSharperCli.Tests.Infrastructure;

/// <summary>Guards the embedded <c>server-instructions.md</c> resource.</summary>
/// <remarks>
///     A rename of the file or its manifest resource id would otherwise surface only as a runtime failure when
///     a client connects; these load-time assertions turn it into a test failure instead. They also pin what
///     the text may carry: instructions ride verbatim in every session's system prompt whether or not a tool
///     is ever called, while tool schemas and resources load on demand, so anything that can live in a schema
///     or a guide must not live here.
/// </remarks>
public sealed class ServerInstructionsTests
{
    [Fact]
    public void Text_StaysWithinTheResidentTokenBudget()
    {
        // The tightest cap among the clients: Codex keeps 1,000 bytes of the instructions of a server installed
        // as a plugin (measured 2026-12-30 with codex-cli 0.177.4), and the cut would drop the tail, guide
        // signposts included. Claude Code cuts at 2,048 characters before 2.1.296 and at 4,096 from it. Only
        // cross-tool routing that no single schema can state belongs here.
        Encoding.UTF8.GetByteCount(ServerInstructions.Text).ShouldBeLessThanOrEqualTo(1000);
    }

    [Fact]
    public void Text_NamesTheConditionTheBuildFirstNoteReports()
    {
        // The sentence that sends an agent to the note names what the note reports, a file that may be compiled
        // twice, which is a superset of the files that are.
        ServerInstructions.Text.ShouldContain("the NOTE marks a result with a file more than one project may compile.");
    }

    [Fact]
    public void Text_SignpostsBothGuideResources()
    {
        // The detailed config and setup models live in on-demand resources; the instructions only point at
        // them. Guard both URIs so a signpost can't be silently dropped, breaking on-demand discovery.
        ServerInstructions.Text.ShouldContain(ResharperResources.ConfigurationGuideUri);
        ServerInstructions.Text.ShouldContain(ResharperResources.SetupGuideUri);
    }

    [Fact]
    public void Text_CarriesNoLegalDisclaimer()
    {
        // The unofficial-wrapper notice has required homes, which RespectfulWrappingTests pins; the
        // always-resident instructions are not one, since there it costs every session tokens no agent can act
        // on.
        ServerInstructions.Text.ShouldNotContain("affiliated");
    }

    [Fact]
    public void Text_PublishesNoSeverityEnumValues()
    {
        // severity's legal values already travel in the tool schema's enum array, which the client fetches
        // on demand. Restating them here would pay for them in every session. Ordinal comparison, so
        // lowercase prose ("raise the severity") cannot false-trip this guard.
        foreach (string value in Enum.GetNames<InspectSeverity>())
            ServerInstructions.Text.Contains(value, StringComparison.Ordinal)
                .ShouldBeFalse($"Instructions restate the severity value \"{value}\"; the schema enum already carries it.");
    }
}