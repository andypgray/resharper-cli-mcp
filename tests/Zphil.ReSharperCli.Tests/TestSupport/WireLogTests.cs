using System.Text;
using Shouldly;
using Xunit;

namespace Zphil.ReSharperCli.Tests.TestSupport;

/// <summary>
///     Provides the negative control for <see cref="WireLog" />: proof that it reports the violation it exists
///     to report, which no green run against a correct server can give.
/// </summary>
/// <remarks>
///     Synthetic frames, no transport and no timing, so this is the deterministic half of the contract
///     <c>ProgressSinkIntegrationTests</c> asserts.
/// </remarks>
public sealed class WireLogTests
{
    private const string ToolResultFrame =
        """{"jsonrpc":"2.0","id":2,"result":{"content":[{"type":"text","text":"No issues found."}],"isError":false}}""";

    /// <summary>A response with no <c>content</c>, which the anchor must not settle on.</summary>
    private const string InitializeResultFrame =
        """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-06-18","capabilities":{},"serverInfo":{"name":"resharper-cli-mcp"}}}""";

    [Fact]
    public void Frames_BeatsWrittenBeforeTheResult_PutsEveryOneOfThemBeforeIt()
    {
        // The shape a correct run leaves on the wire.
        WireLog log = new();
        Write(log, ProgressFrame(1));
        Write(log, ProgressFrame(2));
        Write(log, ToolResultFrame);

        double?[] counted = [1, 2];
        log.ProgressValues.ShouldBe(counted);
        log.LastProgressIndex.ShouldBeLessThan(log.ToolResultIndex);
    }

    [Fact]
    public void Frames_ABeatWrittenAfterTheResult_PutsItAfter()
    {
        // The bug the wire exists to catch: a beat against a request already answered. The client cannot see
        // this one at all, because its handler registration is gone by the time it lands.
        WireLog log = new();
        Write(log, ProgressFrame(1));
        Write(log, ToolResultFrame);
        Write(log, ProgressFrame(2));

        log.LastProgressIndex.ShouldBeGreaterThan(log.ToolResultIndex);
    }

    [Fact]
    public void Frames_AFrameWithNoNewlineYet_IsNotReadUntilItArrives()
    {
        // A send caught between its JSON and its terminator, which is the only torn read a reader of
        // this stream can take. Dropping the trailing partial line is what makes it harmless.
        WireLog log = new();
        Write(log, ProgressFrame(1));
        log.Append(Encoding.UTF8.GetBytes(ToolResultFrame));

        log.Frames.ShouldHaveSingleItem();
        log.ToolResultIndex.ShouldBe(-1);

        log.Append("\n"u8);

        log.Frames.Count.ShouldBe(2);
        log.ToolResultIndex.ShouldBe(1);
    }

    [Fact]
    public void ToolResultIndex_AResponseCarryingNoContent_IsNotMistakenForTheResult()
    {
        // The handshake response precedes everything and carries no `content`.
        WireLog log = new();
        Write(log, InitializeResultFrame);
        Write(log, ProgressFrame(1));
        Write(log, ToolResultFrame);

        log.ToolResultIndex.ShouldBe(2);
        log.LastProgressIndex.ShouldBeLessThan(log.ToolResultIndex);
    }

    [Fact]
    public void Frames_AnEmptyLog_ReadsAsNoFramesAtAll()
    {
        WireLog log = new();

        log.Frames.ShouldBeEmpty();
        log.LastProgressIndex.ShouldBe(-1);
        log.ToolResultIndex.ShouldBe(-1);
    }

    /// <summary>
    ///     Writes <paramref name="frame" /> in the server's own two writes: the UTF-8 JSON, then the terminator.
    /// </summary>
    private static void Write(WireLog log, string frame)
    {
        log.Append(Encoding.UTF8.GetBytes(frame));
        log.Append("\n"u8);
    }

    /// <summary>Returns a progress notification frame carrying <paramref name="counter" />.</summary>
    /// <remarks>
    ///     Three <c>$</c>, because the frame's own trailing <c>}}</c> is content rather than an interpolation.
    /// </remarks>
    private static string ProgressFrame(int counter)
    {
        return
            $$$"""{"jsonrpc":"2.0","method":"notifications/progress","params":{"progressToken":1,"progress":{{{counter}}},"message":"beat {{{counter}}}"}}""";
    }
}