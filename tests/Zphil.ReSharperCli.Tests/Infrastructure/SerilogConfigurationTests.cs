using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Infrastructure;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace Zphil.ReSharperCli.Tests.Infrastructure;

/// <summary>
///     Pins the level policy of the file log, driven through the real
///     <see cref="SerilogConfiguration.Configure" /> against an in-memory sink,
///     <see cref="SerilogConfiguration.ParseLogLevel" />, and the factory registration
///     <see cref="SerilogConfiguration.AddSerilogLogging" /> makes.
/// </summary>
/// <remarks>
///     <para>
///         Two claims pinned here fail silently when broken, and nothing else pins them. One is that the
///         <see cref="SerilogConfiguration.QuietedCategories" /> are quieted: a filter that does not take effect
///         is indistinguishable from a log that was always this noisy. The other is that an open
///         <see cref="RunIdScope" />'s id reaches the <c>{RunId}</c> column: lost, it would leave every line in the
///         file the same <c>----</c>, with the column still present and still looking right.
///     </para>
///     <para>
///         Driven through <see cref="SerilogLoggerFactory" /> rather than by pushing onto Serilog's
///         <c>LogContext</c> directly, because that is the path production takes: the scope is opened on an
///         <c>ILogger</c>, and it reaches the output template through the Serilog provider's own enricher.
///         Pushing by hand would test an arrangement no code here uses.
///     </para>
/// </remarks>
public sealed class SerilogConfigurationTests
{
    [Theory]
    // Microsoft.Extensions.Logging names map through LevelConvert.
    [InlineData("Information", LogEventLevel.Information)]
    [InlineData("Trace", LogEventLevel.Verbose)]
    [InlineData("Critical", LogEventLevel.Fatal)]
    // Serilog names are accepted directly.
    [InlineData("Verbose", LogEventLevel.Verbose)]
    [InlineData("Fatal", LogEventLevel.Fatal)]
    // Case-insensitive.
    [InlineData("eRRoR", LogEventLevel.Error)]
    // Unrecognised input falls back to Warning, including a numeric string, which would otherwise bind to an
    // undefined enum value.
    [InlineData("99", LogEventLevel.Warning)]
    [InlineData("nonsense", LogEventLevel.Warning)]
    [InlineData("", LogEventLevel.Warning)]
    [InlineData("   ", LogEventLevel.Warning)]
    [InlineData(null, LogEventLevel.Warning)]
    // A list or a number is not a level name: Enum.TryParse would read these as Fatal, Verbose and Debug.
    [InlineData("Debug,Error", LogEventLevel.Warning)]
    [InlineData("0", LogEventLevel.Warning)]
    [InlineData("+1", LogEventLevel.Warning)]
    // Surrounding white space is ignored.
    [InlineData(" Debug ", LogEventLevel.Debug)]
    public void ParseLogLevel_MapsKnownNamesAndFallsBackToWarning(string? envValue, LogEventLevel expected)
    {
        LogEventLevel level = SerilogConfiguration.ParseLogLevel(envValue);

        level.ShouldBe(expected);
    }

    /// <summary>A category from each quieted framework, spelled as the SDK and Hosting emit them.</summary>
    [Theory]
    [InlineData("ModelContextProtocol.Server.McpServer")]
    [InlineData("Microsoft.Hosting.Lifetime")]
    public void FrameworkCategory_BelowWarning_IsDropped(string category)
    {
        CollectingSink sink = new();
        using SerilogLoggerFactory factory = Factory(sink, LogEventLevel.Debug);
        ILogger logger = factory.CreateLogger(category);

        logger.LogInformation("chatter");
        logger.LogDebug("more chatter");
        logger.LogWarning("something actually wrong");

        // The warning survives, because a framework failure is still a failure.
        sink.Events.Select(entry => entry.Level).ShouldBe([LogEventLevel.Warning]);
    }

    [Fact]
    public void ServerCategory_AtInformation_Survives()
    {
        // The policy that drops framework chatter has to keep this, or it is silence, not a policy.
        CollectingSink sink = new();
        using SerilogLoggerFactory factory = Factory(sink, LogEventLevel.Information);
        ILogger logger = factory.CreateLogger("Zphil.ReSharperCli.Services.JbRunner");

        logger.LogInformation("jb inspectcode starting");

        sink.Events.ShouldHaveSingleItem().Level.ShouldBe(LogEventLevel.Information);
    }

    [Fact]
    public void FrameworkOverride_NeverTalksBelowTheLevelAskedFor()
    {
        // An override is there to quiet a category. Pinned at Error because that is where a fixed
        // Warning override would invert the policy and leave the frameworks the only thing still talking.
        CollectingSink sink = new();
        using SerilogLoggerFactory factory = Factory(sink, LogEventLevel.Error);
        ILogger logger = factory.CreateLogger("ModelContextProtocol.Server.McpServer");

        logger.LogWarning("a warning nobody asked to see");

        sink.Events.ShouldBeEmpty();
    }

    [Fact]
    public void RunIdColumn_OutsideAnyRun_RendersTheFixedWidthDefault()
    {
        CollectingSink sink = new();
        using SerilogLoggerFactory factory = Factory(sink, LogEventLevel.Information);
        ILogger logger = factory.CreateLogger("Zphil.ReSharperCli.Infrastructure.ServerLifecycle");

        // A startup line belongs to no run.
        logger.LogInformation("started");

        RunIdOf(sink.Events.ShouldHaveSingleItem()).ShouldBe(RunIdScope.OutsideARun);
    }

    [Fact]
    public void RunIdColumn_InsideARunScope_CarriesTheRunIdRatherThanTheDefault()
    {
        CollectingSink sink = new();
        using SerilogLoggerFactory factory = Factory(sink, LogEventLevel.Information);
        ILogger opener = factory.CreateLogger("Zphil.ReSharperCli.Pipeline.GlobalCallToolFilter");

        // A second category, because a scope opened on one logger exists to tag the lines other classes write
        // further down the call.
        ILogger downstream = factory.CreateLogger("Zphil.ReSharperCli.Services.JbRunner");

        string inside;
        using (RunIdScope.Begin(opener))
        {
            downstream.LogInformation("jb inspectcode starting");
            inside = RunIdOf(sink.Events.ShouldHaveSingleItem());
        }

        downstream.LogInformation("after the scope closed");

        // The scope wins inside, and the default is back once it closes.
        inside.ShouldNotBe(RunIdScope.OutsideARun);
        inside.Length.ShouldBe(RunIdScope.OutsideARun.Length);
        sink.Events.Select(RunIdOf).ShouldBe([inside, RunIdScope.OutsideARun]);
    }

    [Fact]
    public void AddSerilogLogging_MakesSerilogTheWholeFactory_WithNoProviderBesideIt()
    {
        // The factory is resolved and never logged through, so the static Log.Logger is untouched.
        HostApplicationBuilder builder = ServerHostBuilder.Create();
        builder.AddSerilogLogging();

        using ServiceProvider services = builder.Services.BuildServiceProvider();

        // A provider registered beside Serilog's factory would receive nothing, so its presence is a
        // log that looks configured and never writes a line.
        services.GetRequiredService<ILoggerFactory>().ShouldBeOfType<SerilogLoggerFactory>();
        services.GetServices<ILoggerProvider>().ShouldBeEmpty();
    }

    [Fact]
    public void QuietedCategories_AreTheTwoFrameworksThisServerRidesOn()
    {
        // A third framework added to the graph must be a deliberate decision here rather than a
        // surprise in the log, and dropping one of these silently re-floods it.
        SerilogConfiguration.QuietedCategories.ShouldBe(["ModelContextProtocol", "Microsoft.Hosting"]);
    }

    /// <summary>
    ///     Builds the production logger arrangement: <see cref="SerilogConfiguration.Configure" /> plus a sink.
    /// </summary>
    private static SerilogLoggerFactory Factory(CollectingSink sink, LogEventLevel minimumLevel)
    {
        Logger logger = SerilogConfiguration
            .Configure(new LoggerConfiguration(), minimumLevel)
            .WriteTo.Sink(sink)
            .CreateLogger();

        return new SerilogLoggerFactory(logger, true);
    }

    private static string RunIdOf(LogEvent entry)
    {
        return entry.Properties[RunIdScope.PropertyName].ToString().Trim('"');
    }

    /// <summary>Keeps every event that reached the sink, so a test can assert on what the policy let through.</summary>
    private sealed class CollectingSink : ILogEventSink
    {
        private readonly List<LogEvent> _events = [];

        public IReadOnlyList<LogEvent> Events
        {
            get
            {
                lock (_events)
                {
                    return _events.ToList();
                }
            }
        }

        public void Emit(LogEvent logEvent)
        {
            lock (_events)
            {
                _events.Add(logEvent);
            }
        }
    }
}