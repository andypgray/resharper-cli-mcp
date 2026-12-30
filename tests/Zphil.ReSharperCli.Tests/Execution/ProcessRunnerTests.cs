using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Infrastructure;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Execution;

/// <summary>Exercises <see cref="ProcessRunner" /> against real OS processes.</summary>
/// <remarks>
///     Every case runs through a real <see cref="ChildProcessLifetime" /> over the real environment, so on Linux
///     every spawn is wrapped in <c>setpriv</c>. That is deliberate, because the timeout and missing-executable
///     cases guard what the wrapper promises: a command that cannot be resolved is left alone, and a message
///     about a run names the program its caller asked for. A lifetime built over an empty <c>PATH</c> would
///     guard neither.
/// </remarks>
public sealed class ProcessRunnerTests : IDisposable
{
    private static readonly TimeSpan GenerousTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     The orphan-drain case's cap: the parent's whole budget to start, write a line to each pipe, launch its
    ///     orphan and exit. The call returns at this cap however quickly the parent went, so it is also how long
    ///     the case takes.
    /// </summary>
    /// <remarks>
    ///     Several times the parent's worst start-to-exit time measured on a heavily loaded Windows machine; not
    ///     measured on Linux.
    /// </remarks>
    private static readonly TimeSpan ParentStartBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     How long the orphan holds both pipes: several budgets, so a call that waited for it cannot pass for
    ///     one that returned at the cap.
    /// </summary>
    private static readonly TimeSpan OrphanHoldsPipeFor = ParentStartBudget * 4;

    /// <summary>
    ///     How early a timer can fire against the stopwatch: the system clock's tick, with room to spare.
    /// </summary>
    private static readonly TimeSpan TimerSlack = TimeSpan.FromMilliseconds(500);

    private readonly ChildProcessLifetime _lifetime = new(new SystemEnvironment(), NullLogger<ChildProcessLifetime>.Instance);

    /// <summary>Holds the files children print back, deleted whole with the fixture.</summary>
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("resharper-cli-lines-");

    public static bool OnWindows => OperatingSystem.IsWindows();

    public void Dispose()
    {
        _lifetime.Dispose();

        try
        {
            _scratch.Delete(true);
        }
        catch
        {
            // Best-effort: a leftover temp directory is not worth failing a green run over.
        }
    }

    [Fact]
    public async Task RunAsync_SuccessfulCommand_ReturnsZeroExitAndCapturesStdout()
    {
        ProcessRunner runner = Runner();

        ProcessResult result = await runner.RunAsync("dotnet", ["--version"], GenerousTimeout, TestContext.Current.CancellationToken);

        result.ExitCode.ShouldBe(0);
        result.StandardOutput.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task RunAsync_NonZeroExit_ReturnsExitCodeWithoutThrowing()
    {
        ProcessRunner runner = Runner();
        (string fileName, string[] arguments) = ExitWithCodeCommand(7);

        ProcessResult result = await runner.RunAsync(fileName, arguments, GenerousTimeout, TestContext.Current.CancellationToken);

        result.ExitCode.ShouldBe(7);
    }

    [Fact]
    public async Task RunAsync_ASourceArgument_ReachesTheChildWholeAndTheLogMasked()
    {
        // The key is in each place a feed URL can hold one: the user-info, the path and the query.
        const string source = "https://user:hunter2@feed.example.test/F/team/auth/hunter2/api/v3/index.json?sig=hunter2";
        CapturingLoggerProvider logs = new();
        ProcessRunner runner = new(_lifetime, Logs.For<ProcessRunner>(logs));
        (string fileName, string[] arguments) = EchoCommand("--source=" + source);

        ProcessResult result = await runner.RunAsync(fileName, arguments, GenerousTimeout, TestContext.Current.CancellationToken);

        result.StandardOutput.ShouldContain("--source=" + source);
        LogEntry starting = logs.ShouldHaveSingleLineWith("Arguments");
        var logged = starting.Property("Arguments").ShouldBeAssignableTo<IReadOnlyList<string>>();
        logged.ShouldNotBeNull();
        logged.ShouldContain("--source=***");
        string.Join(" ", logged).ShouldNotContain("hunter2");
        starting.Message.ShouldNotContain("hunter2");
    }

    [Fact]
    public async Task RunAsync_ProcessExceedsTimeout_ThrowsProcessTimeoutException()
    {
        ProcessRunner runner = Runner();
        (string fileName, string[] arguments) = SleepThirtySecondsCommand();

        // The distinct type is what lets the caller that chose the timeout recognise its own cap and
        // restate it; a plain UserErrorException would leave the mechanical message as the last word.
        var exception = await Should.ThrowAsync<ProcessTimeoutException>(() => runner.RunAsync(fileName, arguments, TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));

        // The name is the caller's, not the platform wrapper's: on Linux this spawn is setpriv, and
        // a message saying so would name a program nothing above here has ever heard of.
        exception.ShouldBeAssignableTo<UserErrorException>();
        exception.Message.ShouldContain("timed out after 2 seconds");
        exception.Message.ShouldContain(fileName);
    }

    [Fact]
    public async Task RunAsync_OrphanHoldsBothPipes_ReturnsAtTheCapWithWhatWasWrittenBeforeIt()
    {
        // The parent writes a line to each pipe and exits at once, leaving a background child holding
        // both pipes open past the cap. The drain after the exit is bounded by the same cap, so the call returns
        // at the cap rather than blocking until EOF, and still carries what the parent wrote before it.
        ProcessRunner runner = Runner();
        const string writtenToStandardOutput = "written-to-stdout-before-the-cap";
        const string writtenToStandardError = "written-to-stderr-before-the-cap";
        (string fileName, string[] arguments) = OrphanHoldingBothPipesCommand(
            OrphanHoldsPipeFor, writtenToStandardOutput, writtenToStandardError);
        var stopwatch = Stopwatch.StartNew();

        Task<ProcessResult> running = runner.RunAsync(
            fileName, arguments, ParentStartBudget, TestContext.Current.CancellationToken);
        await Should.NotThrowAsync(
            running, "the parent did not start and exit inside its budget: a slow start, not a drain hang");
        stopwatch.Stop();

        // Both pipes are awaited together, so the timing cannot say which of them was held; each
        // pipe's own line is what shows its drain kept what was read before the cap.
        ProcessResult result = await running;
        result.ExitCode.ShouldBe(0);
        result.StandardOutput.ShouldContain(
            writtenToStandardOutput,
            "the drain cut at the cap threw away what its reader had already read from standard output");
        result.StandardError.ShouldContain(
            writtenToStandardError,
            "the drain cut at the cap threw away what its reader had already read from standard error");
        stopwatch.Elapsed.ShouldBeGreaterThanOrEqualTo(
            ParentStartBudget - TimerSlack,
            "returned before the cap, so nothing held either pipe and the bounded drain was never exercised");
        stopwatch.Elapsed.ShouldBeLessThan(
            OrphanHoldsPipeFor - TimeSpan.FromSeconds(5),
            "waited for the orphan to let go of the pipe rather than returning at the cap");
    }

    [Fact]
    public async Task RunAsync_WithALineObserver_HandsOverEachLineWithoutItsCarriageReturn()
    {
        // Three CRLF lines from a real child over a real pipe, because what this is testing is chunk
        // boundaries and line endings, and a fake stream would supply neither.
        ProcessRunner runner = Runner();
        List<string> lines = [];
        (string fileName, string[] arguments) = PrintLinesCommand(["Analyzing files", "Analyzing A.cs", "Analyzing B.cs"]);

        ProcessResult result = await runner.RunAsync(
            fileName, arguments, GenerousTimeout, TestContext.Current.CancellationToken, lines.Add);

        result.ExitCode.ShouldBe(0);
        lines.ShouldBe(["Analyzing files", "Analyzing A.cs", "Analyzing B.cs"]);
    }

    [Fact]
    public async Task RunAsync_WithALineObserver_StillCapturesTheWholeOutput()
    {
        // Observing must not consume: a failed run's message quotes the captured text.
        ProcessRunner runner = Runner();
        (string fileName, string[] arguments) = PrintLinesCommand(["first", "second"]);

        ProcessResult result = await runner.RunAsync(
            fileName, arguments, GenerousTimeout, TestContext.Current.CancellationToken, _ => { });

        result.StandardOutput.ShouldContain("first");
        result.StandardOutput.ShouldContain("second");
    }

    [Fact]
    public async Task RunAsync_ALineLongerThanOneRead_ArrivesWholeRatherThanInPieces()
    {
        // Reads come off the pipe ProcessRunner.ReadChunkChars at a time and the payload is longer
        // than one read, so the line is guaranteed to straddle a boundary. Without the carry, the observer would
        // see the line's tail handed over as a line of its own.
        ProcessRunner runner = Runner();
        var payload = new string('x', 9000);
        (string fileName, string[] arguments) = PrintLinesCommand([$"Analyzing {payload}", "Analyzing B.cs"]);
        List<string> lines = [];

        await runner.RunAsync(fileName, arguments, GenerousTimeout, TestContext.Current.CancellationToken, lines.Add);

        // The long line is cut at ProcessRunner.MaxCarriedLineChars (a stream with no newline at all
        // must not grow the carry without limit), but it is still one line: a tail handed over as a line of its
        // own carries no prefix.
        lines.Select(line => line.StartsWith("Analyzing ", StringComparison.Ordinal)).ShouldBe([true, true]);
        lines[0].Length.ShouldBeGreaterThan(8000);
        lines[1].ShouldBe("Analyzing B.cs");
    }

    [Fact]
    public async Task RunAsync_AnObserverThatThrows_DoesNotStopTheRunOrTheDrain()
    {
        // The observer runs on the loop that keeps the child from blocking on a full pipe, so a
        // throw there must not be able to wedge or fail the run.
        ProcessRunner runner = Runner();
        (string fileName, string[] arguments) = PrintLinesCommand(["first", "second"]);

        ProcessResult result = await runner.RunAsync(
            fileName,
            arguments,
            GenerousTimeout,
            TestContext.Current.CancellationToken,
            _ => throw new InvalidOperationException("the client went away"));

        result.ExitCode.ShouldBe(0);
        result.StandardOutput.ShouldContain("second");
    }

    [Fact]
    public async Task RunAsync_MissingExecutable_ThrowsWin32Exception()
    {
        ProcessRunner runner = Runner();

        // Unchanged by the wrapper, which declines a command it cannot resolve, so a missing
        // executable still throws the way it does unwrapped.
        await Should.ThrowAsync<Win32Exception>(() => runner.RunAsync("this-executable-does-not-exist-9f3a1c", [], GenerousTimeout, TestContext.Current.CancellationToken));
    }

    [Fact(Skip = "The job object is a Windows primitive.", SkipUnless = nameof(OnWindows))]
    public async Task RunAsync_OnWindows_BindsTheChildToTheJobThatDiesWithThisServer()
    {
        // Its own lifetime, because the line naming the binding is written by the lifetime rather
        // than by the runner.
        CapturingLoggerProvider logs = new();
        using ChildProcessLifetime lifetime = new(new SystemEnvironment(), Logs.For<ChildProcessLifetime>(logs));
        ProcessRunner runner = new(lifetime, NullLogger<ProcessRunner>.Instance);
        (string fileName, string[] arguments) = ExitWithCodeCommand(0);

        await runner.RunAsync(fileName, arguments, GenerousTimeout, TestContext.Current.CancellationToken);

        // A child bound to the job dies with this server however it dies. Without the line, the one
        // question a field log cannot answer is whether a particular spawn was covered.
        LogEntry spawned = logs.ShouldHaveSingleLineWith("OrphanGuard");
        spawned.Property("OrphanGuard").ShouldBe(ChildProcessLifetime.KillOnJobClose);
        spawned.Property("ChildFileName").ShouldBe(fileName);
    }

    private ProcessRunner Runner()
    {
        return new ProcessRunner(_lifetime, NullLogger<ProcessRunner>.Instance);
    }

    private static (string FileName, string[] Arguments) ExitWithCodeCommand(int code)
    {
        return OperatingSystem.IsWindows()
            ? ("cmd", ["/c", $"exit {code}"])
            : ("sh", ["-c", $"exit {code}"]);
    }

    /// <summary>
    ///     Returns a command whose child prints <paramref name="text" />, which must hold no space and no
    ///     character <c>cmd</c> gives a meaning to.
    /// </summary>
    private static (string FileName, string[] Arguments) EchoCommand(string text)
    {
        return OperatingSystem.IsWindows() ? ("cmd", ["/c", "echo", text]) : ("echo", [text]);
    }

    private static (string FileName, string[] Arguments) SleepThirtySecondsCommand()
    {
        return OperatingSystem.IsWindows()
            ? ("ping", ["-n", "30", "127.0.0.1"])
            : ("sleep", ["30"]);
    }

    /// <summary>
    ///     Returns a parent command that writes <paramref name="standardOutputLine" /> to standard output and
    ///     <paramref name="standardErrorLine" /> to standard error, then exits at once, leaving a child that holds
    ///     both pipes open for <paramref name="holdFor" />.
    /// </summary>
    /// <remarks>
    ///     <c>ping</c> waits a second between echoes, so <c>n</c> echoes take <c>n - 1</c> seconds; <c>/d</c>
    ///     keeps a machine's AutoRun commands out of the parent's start budget. The lines go through <c>echo</c>, so
    ///     each has to be plain ASCII ending in a letter: <c>cmd</c> reads a digit before <c>&gt;&amp;2</c> as the
    ///     handle being redirected, and gives <c>% ^ ! "</c> meanings of their own. The <c>cmd</c> line arrives as
    ///     one quoted argument, and <c>/c</c> strips those outer quotes because <c>&amp;</c> and <c>&gt;</c> sit
    ///     inside them, so all three commands run.
    /// </remarks>
    private static (string FileName, string[] Arguments) OrphanHoldingBothPipesCommand(
        TimeSpan holdFor,
        string standardOutputLine,
        string standardErrorLine)
    {
        var seconds = (int)holdFor.TotalSeconds;

        return OperatingSystem.IsWindows()
            ? ("cmd", ["/d", "/c", $"echo {standardOutputLine}& echo {standardErrorLine}>&2& start /b ping -n {seconds + 1} 127.0.0.1"])
            : ("sh", ["-c", $"echo {standardOutputLine}; echo {standardErrorLine} >&2; sleep {seconds} & exit 0"]);
    }

    /// <summary>
    ///     Returns a command whose child writes <paramref name="lines" /> to standard output, CRLF-terminated, by
    ///     printing a file this test wrote.
    /// </summary>
    /// <remarks>
    ///     A file rather than a chain of <c>echo</c>s, because <c>echo</c> would defeat the line cases:
    ///     <c>cmd</c>'s command line is capped at about 8,191 characters, the length a line has to exceed to
    ///     straddle a read; and <c>echo x &amp; echo y</c> emits the space before the separator, so the child would
    ///     not write what the test asked for. CRLF on every platform is deliberate: it is what <c>jb</c> writes,
    ///     and it makes the carriage-return trim an assertion on every platform rather than on Windows alone.
    /// </remarks>
    private (string FileName, string[] Arguments) PrintLinesCommand(IReadOnlyList<string> lines)
    {
        string path = Path.Combine(_scratch.FullName, $"{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, string.Concat(lines.Select(line => line + "\r\n")));

        return OperatingSystem.IsWindows() ? ("cmd", ["/c", "type", path]) : ("cat", [path]);
    }
}