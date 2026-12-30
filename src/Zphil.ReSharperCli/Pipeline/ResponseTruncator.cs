using System.Globalization;
using Zphil.ReSharperCli.Formatting;
using Zphil.ReSharperCli.Infrastructure;

namespace Zphil.ReSharperCli.Pipeline;

/// <summary>
///     Caps a tool response's character count so a large inspection result can't exhaust the client's
///     context window.
/// </summary>
/// <remarks>
///     It is the last-resort backstop: a response rendered through <see cref="ProgressiveRenderer" /> is cut
///     here only when even its smallest rendering overflows.
/// </remarks>
internal static class ResponseTruncator
{
    /// <summary>The client-set token budget this server's output must fit inside.</summary>
    internal const string MaxTokensVariable = "MAX_MCP_OUTPUT_TOKENS";

    private const int DefaultMaxChars = 25_000;
    private const double CharsPerToken = 2.5;

    // The floor under a body budget once a prefix is deducted, itself capped by the budget being deducted
    // from. Only a pathological MAX_MCP_OUTPUT_TOKENS reaches it; it exists so the deduction can never hand
    // ProgressiveRenderer a negative limit to print.
    private const int MinimumBodyChars = 500;

    /// <summary>
    ///     Resolves the character cap from the MCP client's <c>MAX_MCP_OUTPUT_TOKENS</c> budget.
    /// </summary>
    /// <remarks>
    ///     Falls back to <see cref="DefaultMaxChars" /> when the value is unset, not an integer, or not positive.
    /// </remarks>
    internal static int ComputeMaxChars(string? maxMcpOutputTokens)
    {
        if (int.TryParse(maxMcpOutputTokens, out int tokens) && tokens > 0) return (int)(tokens * CharsPerToken);

        return DefaultMaxChars;
    }

    /// <summary>
    ///     Resolves the character cap from <see cref="MaxTokensVariable" /> in <paramref name="environment" />.
    /// </summary>
    internal static int ComputeMaxChars(IEnvironment? environment)
    {
        return ComputeMaxChars(environment?.GetVariable(MaxTokensVariable));
    }

    /// <summary>
    ///     Returns the budget left for the rendered body when <paramref name="prefix" /> is prepended to it.
    /// </summary>
    /// <remarks>
    ///     Charging a prefix to the budget before rendering is what puts it outside
    ///     <see cref="ProgressiveRenderer" />'s reduction ladder: it survives every step down to <c>Minimal</c>
    ///     while the total still fits, so <see cref="TruncateIfNeeded" /> is no likelier to bite than without it.
    /// </remarks>
    internal static int BudgetForBody(int maxChars, string prefix)
    {
        // The floor is itself capped at maxChars, so an empty prefix returns the budget untouched: a result
        // with nothing to warn about must render byte-for-byte as if no banner existed.
        int floor = Math.Min(maxChars, MinimumBodyChars);
        return Math.Max(maxChars - prefix.Length, floor);
    }

    /// <summary>
    ///     Returns <paramref name="text" /> unchanged when it fits within <paramref name="maxChars" />;
    ///     otherwise returns a truncated copy with a "RESPONSE TRUNCATED" footer, the two together within
    ///     <paramref name="maxChars" /> wherever the footer alone fits.
    /// </summary>
    /// <remarks>
    ///     The footer closes with <paramref name="hint" /> when one is given: the domain's own word on the cut,
    ///     which this generic backstop cannot know itself. A budget smaller than the footer returns the footer
    ///     with none of the text, and that response is longer than the budget.
    /// </remarks>
    public static string TruncateIfNeeded(string text, string hint, int maxChars)
    {
        if (text.Length <= maxChars) return text;

        // The cut leaves room for the widest footer this response can get, the one that omits all of it, so the
        // footer lands inside the budget with the text it follows.
        int reserve = Footer(text.Length, maxChars, text.Length, hint).Length;
        int keep = Math.Max(maxChars - reserve, 0);

        // The newline at the cut is not kept, so one directly after the room still fits.
        int cutPoint = text.LastIndexOf('\n', keep);
        if (cutPoint <= 0) cutPoint = keep;

        // A cut between the halves of a surrogate pair would end the kept text on half a character, so it moves
        // to before the pair.
        if (cutPoint > 0 && char.IsHighSurrogate(text[cutPoint - 1]) && char.IsLowSurrogate(text[cutPoint])) cutPoint--;

        string truncated = text[..cutPoint];
        int droppedChars = text.Length - cutPoint;

        return truncated + Footer(text.Length, maxChars, droppedChars, hint);
    }

    /// <summary>Renders the footer, led by the blank line that separates it from the text it follows.</summary>
    private static string Footer(int length, int maxChars, int droppedChars, string hint)
    {
        string suffix = hint.Length > 0 ? $" {hint}" : "";

        return string.Create(
            CultureInfo.InvariantCulture,
            $"\n\n--- RESPONSE TRUNCATED ---\nOutput was {length:N0} characters, limit is {maxChars:N0} ({droppedChars:N0} characters omitted).\nThe results above are incomplete.{suffix}");
    }
}