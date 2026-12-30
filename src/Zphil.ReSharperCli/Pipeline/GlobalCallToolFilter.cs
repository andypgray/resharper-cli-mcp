using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Zphil.ReSharperCli.Infrastructure;
using Zphil.ReSharperCli.Tools;

namespace Zphil.ReSharperCli.Pipeline;

/// <summary>
///     Turns tool-call exceptions into error results and truncates successful responses, so tool methods never
///     <c>try/catch</c>: they throw, and this filter shapes the outcome.
/// </summary>
internal static class GlobalCallToolFilter
{
    // The SDK's argument-marshalling layer wraps a coercer-thrown UserErrorException one or two
    // JsonExceptions deep; 8 is loose headroom against a pathological chain.
    private const int MaxExceptionChainDepth = 8;

    /// <summary>
    ///     Registers the filter around every <c>tools/call</c>.
    /// </summary>
    /// <remarks>
    ///     It is also where a call's <see cref="RunIdScope" /> opens, because this is the outermost frame that
    ///     knows a call has begun.
    /// </remarks>
    public static IMcpServerBuilder WithGlobalCallToolFilter(this IMcpServerBuilder builder)
    {
        return builder.WithRequestFilters(filters =>
        {
            filters.AddCallToolFilter(next => async (context, cancellationToken) =>
            {
                ILogger? logger = LoggerFor(context);
                using IDisposable? runScope = logger is null ? null : RunIdScope.Begin(logger);
                var elapsed = Stopwatch.StartNew();

                // Guarded because Describe builds its string eagerly, on every call, at a level the default
                // configuration drops.
                if (logger?.IsEnabled(LogLevel.Debug) == true)
                    logger.LogDebug(
                        "Tool {ToolName} called with {Arguments}",
                        context.Params.Name,
                        Describe(context.Params.Arguments));

                CallToolResult result;
                try
                {
                    // Reject unknown or missing argument keys before binding, against the tool the SDK matched;
                    // a call that matched none gets the SDK's protocol error, which passes through below. The
                    // guard's message is a UserErrorException, so it flows through the silent-user-error path.
                    if (context.MatchedPrimitive is McpServerTool tool
                        && UnknownParameterGuard.Validate(tool.ProtocolTool, context.Params.Arguments) is { } parameterError)
                        throw new UserErrorException(parameterError);

                    result = await next(context, cancellationToken);
                }
                catch (UserErrorException ex)
                {
                    // Expected user-facing error (bad input, missing solution, a failed jb run): surface
                    // the message, don't log it; a warning in the log is reserved for unexpected failures.
                    ReportCompletion(logger, context.Params.Name, elapsed, "a reported error");
                    return ErrorResult(ex.Message);
                }
                catch (McpProtocolException)
                {
                    // The SDK's own answer to a request it cannot serve, an unknown tool name among them. Its
                    // composed handler rethrows this type as a JSON-RPC error, so it passes through unshaped and
                    // with no warning here, as cancellation does; the SDK's session handler writes its own line.
                    // No UserErrorException hides inside one: the SDK builds every protocol error it throws
                    // without an inner exception.
                    ReportCompletion(logger, context.Params.Name, elapsed, "a protocol error");
                    throw;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Unwrapped so a coercer's message surfaces silently, as a directly thrown
                    // UserErrorException's would.
                    if (FindUserError(ex) is { } wrapped)
                    {
                        ReportCompletion(logger, context.Params.Name, elapsed, "a reported error");
                        return ErrorResult(wrapped.Message);
                    }

                    logger?.LogWarning(ex, "Tool '{ToolName}' failed", context.Params.Name);

                    ReportCompletion(logger, context.Params.Name, elapsed, "an unexpected failure");
                    return ErrorResult(ex.Message);
                }

                if (result.IsError is not true)
                {
                    int maxChars = ResponseTruncator.ComputeMaxChars(context.Server.Services?.GetService<IEnvironment>());
                    string hint = ResharperTools.TruncationHintFor(context.Params.Name);
                    foreach (ContentBlock contentBlock in result.Content)
                        if (contentBlock is TextContentBlock textBlock)
                        {
                            string before = textBlock.Text;
                            textBlock.Text = ResponseTruncator.TruncateIfNeeded(before, hint, maxChars);

                            ReportShaping(logger, before, textBlock.Text, maxChars);
                        }
                }

                ReportCompletion(logger, context.Params.Name, elapsed, result.IsError is true ? "an error result" : "a result");
                return result;
            });
        });
    }

    /// <summary>
    ///     Returns the logger this filter writes through, or <see langword="null" /> when the host has no
    ///     logging at all.
    /// </summary>
    /// <remarks>
    ///     Resolved per call from the request's own provider, the only route available to a filter registered
    ///     as a delegate.
    /// </remarks>
    private static ILogger? LoggerFor(RequestContext<CallToolRequestParams> context)
    {
        return context.Server.Services?.GetService<ILoggerFactory>()?.CreateLogger(typeof(GlobalCallToolFilter));
    }

    /// <summary>
    ///     Logs the envelope's closing line: which tool, how it ended, and how long the whole call took.
    /// </summary>
    /// <remarks>
    ///     At <c>Debug</c>, as the level policy has it — the caching events inside the call are what
    ///     <c>Information</c> is for. It stands in for the SDK's own <c>request handler completed in Nms</c>
    ///     line, which the quieted framework categories suppress.
    /// </remarks>
    private static void ReportCompletion(ILogger? logger, string toolName, Stopwatch elapsed, string outcome)
    {
        logger?.LogDebug(
            "Tool {ToolName} returned {Outcome} after {ElapsedMs} ms", toolName, outcome, elapsed.ElapsedMilliseconds);
    }

    /// <summary>
    ///     Logs whether the last-resort truncator bit, and by how much.
    /// </summary>
    /// <remarks>
    ///     Silent when it did not: the rendering ladder having already fitted the response is the ordinary
    ///     case, and the interesting event is the one where even <c>Minimal</c> overflowed. The texts are
    ///     compared rather than their lengths, because a cut response can be as long as the one it replaces.
    /// </remarks>
    private static void ReportShaping(ILogger? logger, string before, string after, int maxChars)
    {
        if (before == after) return;

        logger?.LogDebug(
            "Truncated the response from {BeforeChars} to {AfterChars} characters against a {MaxChars} character budget",
            before.Length,
            after.Length,
            maxChars);
    }

    /// <summary>
    ///     Describes the shape of the arguments a call arrived with, without their values: which keys, and how
    ///     many entries in each array.
    /// </summary>
    /// <remarks>
    ///     String content is never printed, whatever its key — this line runs ahead of binding, so every value
    ///     is unvalidated caller input and any of them can carry a path. Vouching for kinds rather than key
    ///     names is what keeps "no caller path in the log" true for parameters this filter has never heard of.
    /// </remarks>
    private static string Describe(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null or { Count: 0 }) return "no arguments";

        List<string> parts = [];
        foreach ((string key, JsonElement value) in arguments)
            parts.Add(value.ValueKind == JsonValueKind.Array
                ? $"{key}=[{value.GetArrayLength()} entries]"
                : $"{key}={Scalar(value)}");

        return string.Join(", ", parts);
    }

    /// <summary>Formats one scalar argument as the envelope reports it: its presence, or its non-string kind.</summary>
    private static string Scalar(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) return "given";

        return value.ValueKind == JsonValueKind.Null ? "null" : value.ValueKind.ToString();
    }

    private static CallToolResult ErrorResult(string message)
    {
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = message }],
            IsError = true
        };
    }

    /// <summary>
    ///     Finds the <see cref="UserErrorException" /> the SDK's argument binder buried inside
    ///     <c>JsonException</c>(s), searching up to <see cref="MaxExceptionChainDepth" /> inner exceptions deep.
    /// </summary>
    private static UserErrorException? FindUserError(Exception? ex)
    {
        for (var depth = 0; ex is not null && depth < MaxExceptionChainDepth; depth++)
        {
            if (ex is UserErrorException user) return user;
            ex = ex.InnerException;
        }

        return null;
    }
}