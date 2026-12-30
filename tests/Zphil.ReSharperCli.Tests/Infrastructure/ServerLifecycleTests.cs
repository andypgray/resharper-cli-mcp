using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Serilog.Events;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Infrastructure;
using Zphil.ReSharperCli.Services;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Infrastructure;

/// <summary>
///     Pins the two lines that bracket a server process, and the fields the first of them exists for.
/// </summary>
/// <remarks>
///     The assertion is that the cap reported is the cap the composition root resolved, not only that a line
///     was written.
/// </remarks>
public sealed class ServerLifecycleTests : IDisposable
{
    private readonly FakeEnvironment _environment = new();
    private readonly CapturingLoggerProvider _logs = new();

    private ChildProcessLifetime? _childLifetime;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _childLifetime?.Dispose();
        _environment.Dispose();
    }

    [Fact]
    public async Task StartAsync_ReportsTheConfigurationTheProcessIsActuallyRunningUnder()
    {
        // Arrange — a cap that is neither the default nor a round number, and a level that is not the
        // fallback, so a line that reported either default instead would fail rather than coincide.
        string cacheHome = _environment.CreateTempDirectory();
        _environment.SetVariable("JB_CACHE_HOME", cacheHome);
        TimeSpan cap = TimeSpan.FromSeconds(937);

        // Act
        await Lifecycle(cap, LogEventLevel.Information).StartAsync(Ct);

        // Assert
        LogEntry started = _logs.ShouldHaveSingleLineWith("ProcessId");
        started.Level.ShouldBe(LogLevel.Information);
        started.Property("Version").ShouldBe(ServerVersion.Informational);
        started.Property("ProcessId").ShouldBe(Environment.ProcessId);
        started.Property("WorkingDirectory").ShouldBe(_environment.CurrentDirectory);
        started.Property("CacheHome").ShouldBe(cacheHome);
        started.Property("RunCap").ShouldBe("15 minutes 37 seconds");
        started.Property("PreWarm").ShouldBe("on");
        started.Property("CacheReclaim").ShouldBe("on");
        started.Property("LogLevel").ShouldBe(LogEventLevel.Information);
    }

    [Fact]
    public async Task StartAsync_NoCacheHomeToResolve_StartsAndSaysSo()
    {
        // Every call that needs the cache is refused, and a server that will not start says less than one
        // whose startup line names the cause.
        _environment.HomeDirectory = string.Empty;

        await Lifecycle().StartAsync(Ct);

        _logs.ShouldHaveSingleLineWith("CacheHome").Property("CacheHome").ShouldBe("none (no home directory, JB_CACHE_HOME unset)");
    }

    [Fact]
    public async Task StartAsync_ReportsTheOrphanGuardThisPlatformActuallyGot()
    {
        // Asserted against the lifetime the fingerprint was built over rather than a literal, since
        // the answer is a property of the platform. What is pinned is that the line reports the guarantee in
        // force: a job object that failed to create leaves a server behaving like one with no guard,
        // and this field is the only place that difference is ever visible.
        ServerLifecycle lifecycle = Lifecycle();

        await lifecycle.StartAsync(Ct);

        _logs.ShouldHaveSingleLineWith("OrphanGuard").Property("OrphanGuard").ShouldBe(_childLifetime!.Guarantee);
    }

    [Theory]
    // The reason a following call is cold, which is also why a disabled pass's own outcome stays at Debug.
    [InlineData(CacheWarmer.EnableVariable, "PreWarm", "CacheReclaim")]
    // The reason a deleted checkout's cache is still on disk.
    [InlineData(CacheReclaimer.EnableVariable, "CacheReclaim", "PreWarm")]
    public async Task StartAsync_ASwitchTurnedOff_SaysSoRatherThanLeavingItToBeInferred(
        string variable, string reportedAs, string otherSwitch)
    {
        // The startup line is the only place either switch's position appears.
        _environment.SetVariable(variable, "off");

        await Lifecycle().StartAsync(Ct);

        // Each field reads its own variable, so the other stays on.
        LogEntry started = _logs.ShouldHaveSingleLineWith(reportedAs);
        started.Property(reportedAs).ShouldBe("off");
        started.Property(otherSwitch).ShouldBe("on");
    }

    [Fact]
    public async Task StopAsync_ReportsHowLongTheProcessRan()
    {
        ServerLifecycle lifecycle = Lifecycle();
        await lifecycle.StartAsync(Ct);

        await lifecycle.StopAsync(Ct);

        // The replacement for the quieted Hosting shutdown lines, and the bracket that makes a
        // session's span readable at a glance.
        LogEntry stopping = _logs.ShouldHaveSingleLineWith("Uptime");
        stopping.Level.ShouldBe(LogLevel.Information);
        stopping.Property("Uptime").ShouldNotBeNull();
    }

    [Fact]
    public async Task StartAndStop_OpenNoRunScope()
    {
        // Startup and shutdown happen outside any tool call or pre-warm pass, so neither line may carry a run id.
        ServerLifecycle lifecycle = Lifecycle();

        await lifecycle.StartAsync(Ct);
        await lifecycle.StopAsync(Ct);

        // Lines were written, so the claim below is about them rather than about an empty capture.
        _logs.Entries.ShouldNotBeEmpty();
        _logs.Entries.ShouldAllBe(entry => entry.ScopeValue(RunIdScope.PropertyName) == null);
    }

    private ServerLifecycle Lifecycle(TimeSpan? cap = null, LogEventLevel logLevel = LogEventLevel.Warning)
    {
        // A JbLocator that is never probed: the fingerprint reads the cache home, which needs no jb.
        JbLocator locator = new(Substitute.For<IProcessRunner>(), _environment, NullLogger<JbLocator>.Instance);
        ConfigResolver resolver = new(locator, _environment, NullLogger<ConfigResolver>.Instance);

        // Kept so the assertion can compare against the guarantee this instance resolved. Over the fake
        // environment rather than the real one on purpose: the fingerprint has to report whatever the
        // lifetime it was handed says, not whatever the machine happens to offer.
        _childLifetime = new ChildProcessLifetime(_environment, NullLogger<ChildProcessLifetime>.Instance);

        return new ServerLifecycle(
            resolver,
            _environment,
            _childLifetime,
            cap ?? JbRunTimeout.Default,
            logLevel,
            Logs.For<ServerLifecycle>(_logs));
    }
}