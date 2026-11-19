namespace Zphil.ReSharperCli.Services;

/// <summary>
///     Defines the minimum severity for <c>resharper_inspect</c> to report.
/// </summary>
/// <remarks>
///     The member names are chosen so that <c>.ToString().ToUpperInvariant()</c> yields the <c>jb --severity</c>
///     CLI tokens (<c>SUGGESTION</c>, <c>WARNING</c>, <c>ERROR</c>); <see cref="InspectSeverityExtensions.ToJbToken" />
///     owns that mapping.
/// </remarks>
internal enum InspectSeverity
{
    /// <summary>Hints and style suggestions (jb <c>SUGGESTION</c>).</summary>
    Suggestion,

    /// <summary>Potential bugs and code smells (jb <c>WARNING</c>). The default.</summary>
    Warning,

    /// <summary>Compilation errors only (jb <c>ERROR</c>).</summary>
    Error
}

/// <summary>Spells an <see cref="InspectSeverity" /> as the token <c>jb</c>'s <c>--severity</c> takes.</summary>
internal static class InspectSeverityExtensions
{
    public static string ToJbToken(this InspectSeverity severity)
    {
        return severity.ToString().ToUpperInvariant();
    }
}