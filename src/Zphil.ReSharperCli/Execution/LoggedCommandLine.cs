namespace Zphil.ReSharperCli.Execution;

/// <summary>
///     Spells a spawn's arguments as the log shows them: as given, with the value of <c>jb</c>'s NuGet source
///     option masked.
/// </summary>
/// <remarks>
///     A feed URL can carry a credential in its user-info, in its query, or in its path, as a
///     pre-authenticated feed URL does. No part of the value is safe to keep by rule, so the whole value
///     is masked. The line stays reproducible by hand, because the value is the operator's own
///     <c>JB_EXTENSION_SOURCE</c>.
/// </remarks>
internal static class LoggedCommandLine
{
    /// <summary>What precedes the NuGet source on <c>jb</c>'s command line.</summary>
    internal const string SourceOption = "--source=";

    /// <summary>What the log shows in place of the source.</summary>
    internal const string Mask = "***";

    /// <summary>
    ///     Returns <paramref name="arguments" /> with the value of each source option replaced by
    ///     <see cref="Mask" />, or <paramref name="arguments" /> itself when it holds none.
    /// </summary>
    public static IReadOnlyList<string> Of(IReadOnlyList<string> arguments)
    {
        string[]? masked = null;
        for (var i = 0; i < arguments.Count; i++)
        {
            if (!arguments[i].StartsWith(SourceOption, StringComparison.Ordinal)) continue;

            masked ??= [.. arguments];
            masked[i] = SourceOption + Mask;
        }

        return masked ?? arguments;
    }
}