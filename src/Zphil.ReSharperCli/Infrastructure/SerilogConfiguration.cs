using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace Zphil.ReSharperCli.Infrastructure;

/// <summary>
///     Configures Serilog file logging: the record of what this server did, and of the crashes that cannot
///     reach the MCP client.
/// </summary>
/// <remarks>Nothing is written to stdout — that channel is reserved for MCP JSON-RPC.</remarks>
internal static class SerilogConfiguration
{
    // Internal so a test can render an event as the file sink does: the column order is a documented surface.
    internal const string OutputTemplate =
        "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff}] [{Level:u3}] [{SessionId}] [{ServerPid}] [{RunId}] [{SourceContext}] {Message:lj}{NewLine}{Exception}";

    /// <summary>Environment variable selecting the minimum log level (Serilog or Microsoft names accepted).</summary>
    internal const string LogLevelVariable = "RESHARPER_MCP_LOG_LEVEL";

    /// <summary>
    ///     The framework categories quieted to <see cref="LogEventLevel.Warning" />, matched as
    ///     <c>SourceContext</c> prefixes.
    /// </summary>
    /// <remarks>
    ///     Without them <c>Information</c> is mostly MCP SDK and Hosting chatter, and the lines this server writes
    ///     about its own caching are unfindable inside it. Quieting them is what makes <c>Information</c> mean
    ///     "something this server did", which is also why the lines the SDK would otherwise supply, the request
    ///     timing above all, have replacements of this server's own.
    /// </remarks>
    internal static readonly string[] QuietedCategories = ["ModelContextProtocol", "Microsoft.Hosting"];

    /// <summary>
    ///     Session id tagging every log entry, so an entry can be traced to the client session that started this
    ///     server when Claude Code supplied one.
    /// </summary>
    /// <remarks>
    ///     It does not separate processes, which <c>{ServerPid}</c> does: one client session can have several.
    /// </remarks>
    private static readonly (string Id, bool FromClient) Session = ResolveSession();

    /// <summary>
    ///     The daily-rolling log directory, or <see langword="null" /> where the platform names no absolute
    ///     local application data folder to hold it.
    /// </summary>
    private static readonly string? LogDirectory =
        LogDirectoryUnder(SpecialFolders.PathOf(Environment.SpecialFolder.LocalApplicationData));

    /// <summary>Gets the <c>{SessionId}</c> every line carries.</summary>
    private static string SessionId => Session.Id;

    /// <summary>
    ///     Gets a value indicating whether <see cref="SessionId" /> came from <c>CLAUDE_CODE_SESSION_ID</c>
    ///     rather than being invented here, which decides whether a log line can be traced back to a client
    ///     transcript at all.
    /// </summary>
    internal static bool SessionIdIsClientSupplied => Session.FromClient;

    /// <summary>
    ///     Creates the static <see cref="Log.Logger" /> over the file sink <see cref="WriteToLogFile" /> adds.
    /// </summary>
    /// <remarks>Call before any host building so crash handlers can use it immediately.</remarks>
    /// <returns>
    ///     The minimum level it resolved: the level in force, which a second parse elsewhere could contradict.
    /// </returns>
    public static LogEventLevel InitializeFileLogger()
    {
        // Through the seam rather than Environment.GetEnvironmentVariable, as the services read their
        // variables. Instantiated rather than injected because this runs before the host exists.
        LogEventLevel minimumLevel = ParseLogLevel(new SystemEnvironment().GetVariable(LogLevelVariable));

        LoggerConfiguration configuration = Configure(new LoggerConfiguration(), minimumLevel);
        Log.Logger = WriteToLogFile(configuration, LogDirectory).CreateLogger();

        return minimumLevel;
    }

    /// <summary>
    ///     Applies everything about the logger except the sink, kept apart from the file sink so the level
    ///     policy can be exercised against an in-memory one.
    /// </summary>
    /// <remarks>
    ///     Each of these adds its property only if absent, so the fixed-width <c>RunId</c> default fills the
    ///     column only for lines written outside a <see cref="RunIdScope" />. The scope wins whatever the order
    ///     here, because an open scope's properties reach an event before the root logger's enrichers run.
    ///     <c>ServerPid</c> is named apart from any message property, so no line's own value can take its column.
    /// </remarks>
    internal static LoggerConfiguration Configure(LoggerConfiguration configuration, LogEventLevel minimumLevel)
    {
        configuration
            .MinimumLevel.Is(minimumLevel)
            .Enrich.FromLogContext()
            .Enrich.WithProperty(RunIdScope.PropertyName, RunIdScope.OutsideARun)
            .Enrich.WithProperty("SessionId", SessionId)
            .Enrich.WithProperty("ServerPid", Environment.ProcessId)
            // An entry written through the static logger brings no source, and the crash handlers below are
            // what write through it, so the default names this class. A class logger's own source stands.
            .Enrich.WithProperty("SourceContext", typeof(SerilogConfiguration).FullName!);

        // Never below the level asked for: an override is here to quiet a category, so a server run at Error
        // must not have the frameworks alone talking at Warning.
        LogEventLevel frameworkLevel = minimumLevel > LogEventLevel.Warning ? minimumLevel : LogEventLevel.Warning;
        foreach (string category in QuietedCategories) configuration.MinimumLevel.Override(category, frameworkLevel);

        return configuration;
    }

    /// <summary>
    ///     Returns the log directory under a local application data folder, or <see langword="null" /> when
    ///     <paramref name="localApplicationData" /> is not an absolute path.
    /// </summary>
    /// <remarks>
    ///     A directory combined onto an empty or relative folder would be relative, and the file sink would
    ///     create it under the working directory: a log that can hold absolute paths, inside the client's
    ///     checkout.
    /// </remarks>
    internal static string? LogDirectoryUnder(string localApplicationData)
    {
        return Path.IsPathFullyQualified(localApplicationData)
            ? Path.Combine(localApplicationData, "Zphil.ReSharperCli", "logs")
            : null;
    }

    /// <summary>
    ///     Adds the daily rolling file sink under <paramref name="logDirectory" />, or no sink when it is
    ///     <see langword="null" />, in which case the server writes no log file.
    /// </summary>
    /// <remarks>
    ///     The directory is a parameter so that a test writes under its own. The sink creates a directory
    ///     that does not exist, which is what lets <see cref="SpecialFolders.PathOf" /> name a folder that
    ///     has none. The sink's own size limit stands and the file does not roll on size: Serilog.Sinks.File
    ///     8.0.0 documents a default of 1 GB, so once a day's file reaches it the events that follow that day
    ///     are not written, a crash record among them.
    /// </remarks>
    internal static LoggerConfiguration WriteToLogFile(LoggerConfiguration configuration, string? logDirectory)
    {
        if (logDirectory is null) return configuration;

        return configuration.WriteTo.File(
            Path.Combine(logDirectory, "resharper-cli-mcp-.log"),
            rollingInterval: RollingInterval.Day,
            // The limit counts files, not days: a day on which nothing is logged writes none, so the files
            // can span more days than their number. Sized to keep two weeks of logs with room to spare.
            retainedFileCountLimit: 31,
            // Concurrent server processes write to the same daily file (a shared mutex serialises
            // writes); the [{ServerPid}] field then tells their interleaved entries apart.
            shared: true,
            outputTemplate: OutputTemplate,
            // Invariant, so the timestamp and every value a line renders read the same on every machine:
            // under th-TH the current culture would write the year in the Buddhist calendar.
            formatProvider: CultureInfo.InvariantCulture);
    }

    /// <summary>Registers process-level crash handlers that log fatal errors and flush before exit.</summary>
    public static void RegisterCrashHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) Log.Fatal(ex, "Unhandled exception");

            Log.CloseAndFlush();
        };

        // Non-fatal: log but don't close the logger — the process continues running.
        TaskScheduler.UnobservedTaskException += (_, e) => Log.Error(e.Exception, "Unobserved task exception");
    }

    /// <summary>
    ///     Makes Serilog the host's <see cref="ILoggerFactory" />, so every <c>ILogger&lt;T&gt;</c> writes through
    ///     the static file logger.
    /// </summary>
    /// <remarks>
    ///     The parameterless <c>AddSerilog</c> registers a factory that forwards to no
    ///     <see cref="ILoggerProvider" />, so a provider or <c>AddFilter</c> rule added on
    ///     <c>builder.Logging</c> receives nothing, and <see cref="Configure" />'s overrides are the whole level
    ///     policy. The server writes no log to stderr.
    /// </remarks>
    public static void AddSerilogLogging(this HostApplicationBuilder builder)
    {
        builder.Services.AddSerilog();
    }

    /// <summary>
    ///     Parses a <see cref="LogLevelVariable" /> value into a Serilog level, accepting both
    ///     <see cref="LogLevel" /> and <see cref="LogEventLevel" /> names.
    /// </summary>
    /// <remarks>
    ///     Anything that is not one level name falls back to <see cref="LogEventLevel.Warning" />: null, blank,
    ///     an unknown word, a number, a comma-separated list.
    /// </remarks>
    internal static LogEventLevel ParseLogLevel(string? envValue)
    {
        if (EnumNames.TryParse(envValue, out LogLevel msLevel)) return LevelConvert.ToSerilogLevel(msLevel);

        if (EnumNames.TryParse(envValue, out LogEventLevel serilogLevel)) return serilogLevel;

        return LogEventLevel.Warning;
    }

    private static (string Id, bool FromClient) ResolveSession()
    {
        return Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID") is { Length: > 0 } claudeSession
            ? (claudeSession, true)
            : (Guid.NewGuid().ToString("N")[..8], false);
    }
}