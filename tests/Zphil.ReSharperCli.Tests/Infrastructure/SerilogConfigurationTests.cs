using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;
using Serilog.Formatting.Display;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Infrastructure;
using Zphil.ReSharperCli.Tests.TestDoubles;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace Zphil.ReSharperCli.Tests.Infrastructure;

/// <summary>
///     Pins the level policy of the file log, driven through the real
///     <see cref="SerilogConfiguration.Configure" /> against an in-memory sink,
///     <see cref="SerilogConfiguration.ParseLogLevel" />, where the log file goes, and the factory registration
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
    public void OutputTemplate_OpensAnEntryWithTheColumnsInTheOrderTheSetupGuideGives()
    {
        // Two server processes can share a session id and a daily file, and each counts its runs from 0001,
        // so the pid column is what tells their entries apart.
        CollectingSink sink = new();
        using SerilogLoggerFactory factory = Factory(sink, LogEventLevel.Information);
        factory.CreateLogger("Zphil.ReSharperCli.Services.JbRunner").LogInformation("jb inspectcode starting");
        LogEvent entry = sink.Events.ShouldHaveSingleItem();
        var session = entry.Properties["SessionId"].ShouldBeOfType<ScalarValue>().Value.ShouldBeOfType<string>();

        // Rendered as the file sink renders it: the same template under the same culture.
        MessageTemplateTextFormatter formatter = new(SerilogConfiguration.OutputTemplate, CultureInfo.InvariantCulture);
        using StringWriter rendered = new();
        formatter.Format(entry, rendered);

        var timestamp = entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        rendered.ToString().ShouldBe(
            $"[{timestamp}] [INF] [{session}] [{Environment.ProcessId}] [{RunIdScope.OutsideARun}] "
            + $"[Zphil.ReSharperCli.Services.JbRunner] jb inspectcode starting{Environment.NewLine}");
    }

    [Fact]
    public void SourceColumn_NamesTheBootstrapOnARootLoggerEntry_AndTheClassOnItsOwn()
    {
        // The crash handlers write through the root logger, which attaches no source, and a class logger
        // brings its own, which the default must not replace.
        CollectingSink sink = new();
        Logger root = Root(sink, LogEventLevel.Information);
        using SerilogLoggerFactory factory = new(root, true);

        root.Fatal(new InvalidOperationException("boom"), "Unhandled exception");
        factory.CreateLogger("Zphil.ReSharperCli.Services.JbRunner").LogInformation("jb inspectcode starting");

        sink.Events.Select(SourceOf).ShouldBe(
            [typeof(SerilogConfiguration).FullName!, "Zphil.ReSharperCli.Services.JbRunner"]);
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

    [Theory]
    [InlineData("")]
    [InlineData("relative/data")]
    public void LogDirectoryUnder_AFolderThatIsNotAbsolute_NamesNoDirectory(string folder)
    {
        SerilogConfiguration.LogDirectoryUnder(folder).ShouldBeNull();
    }

    [Fact]
    public void LogDirectoryUnder_AnAbsoluteFolder_IsTheProductLogsDirectoryUnderIt()
    {
        using FakeEnvironment environment = new();
        string folder = environment.CreateTempDirectory();

        SerilogConfiguration.LogDirectoryUnder(folder).ShouldBe(Path.Combine(folder, "Zphil.ReSharperCli", "logs"));
    }

    [Fact]
    public void WriteToLogFile_ADirectoryThatDoesNotExist_CreatesItAndWritesTheDailyFile()
    {
        // A folder is named whether or not its directory exists, so the sink has to be what creates it.
        using FakeEnvironment environment = new();
        string logDirectory = Path.Combine(environment.CreateTempDirectory(), "missing", "logs");
        LoggerConfiguration configuration = SerilogConfiguration.Configure(new LoggerConfiguration(), LogEventLevel.Warning);

        using (Logger logger = SerilogConfiguration.WriteToLogFile(configuration, logDirectory).CreateLogger())
        {
            logger.Warning("the one line");
        }

        string file = Directory.GetFiles(logDirectory).ShouldHaveSingleItem();
        Path.GetFileName(file).ShouldStartWith("resharper-cli-mcp-");
        File.ReadAllText(file).ShouldContain("the one line");
    }

    [Fact]
    public void WriteToLogFile_NoDirectory_LeavesTheLoggerUsable()
    {
        CollectingSink sink = new();
        LoggerConfiguration configuration = SerilogConfiguration
            .Configure(new LoggerConfiguration(), LogEventLevel.Warning)
            .WriteTo.Sink(sink);

        using (Logger logger = SerilogConfiguration.WriteToLogFile(configuration, null).CreateLogger())
        {
            logger.Warning("the one line");
        }

        sink.Events.ShouldHaveSingleItem();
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
        return new SerilogLoggerFactory(Root(sink, minimumLevel), true);
    }

    /// <summary>Builds the root logger alone, which is what Serilog's static logger is in production.</summary>
    private static Logger Root(CollectingSink sink, LogEventLevel minimumLevel)
    {
        return SerilogConfiguration
            .Configure(new LoggerConfiguration(), minimumLevel)
            .WriteTo.Sink(sink)
            .CreateLogger();
    }

    private static string SourceOf(LogEvent entry)
    {
        return entry.Properties.TryGetValue("SourceContext", out LogEventPropertyValue? source)
            ? source.ToString().Trim('"')
            : "(none)";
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