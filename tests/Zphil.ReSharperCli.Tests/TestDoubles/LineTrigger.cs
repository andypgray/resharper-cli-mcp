using Microsoft.Extensions.Logging;

namespace Zphil.ReSharperCli.Tests.TestDoubles;

/// <summary>
///     Runs <paramref name="action" /> inside the call that logs a line starting with
///     <paramref name="lineStart" />, so a test can act at a known point of the code that logs it.
/// </summary>
internal sealed class LineTrigger(string lineStart, Action action) : ILoggerProvider, ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        return null;
    }

    public bool IsEnabled(LogLevel logLevel)
    {
        return true;
    }

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        string line = formatter(state, exception);
        if (line.StartsWith(lineStart, StringComparison.Ordinal)) action();
    }

    public ILogger CreateLogger(string categoryName)
    {
        return this;
    }

    public void Dispose()
    {
    }
}