using Zphil.ReSharperCli.Discovery;

namespace Zphil.ReSharperCli.Formatting;

/// <summary>
///     Renders the warnings a tool result must lead with when settings were dropped before the run or may have
///     been, each <c>""</c> when there is nothing to say.
/// </summary>
/// <remarks>
///     A warning describes configuration that was silently dropped rather than an error that failed the call,
///     which is why it cannot stay in the log: without it, a result produced under configuration the caller
///     did not choose looks authoritative, and an error naming a settings file the caller did not point at
///     gives no hint of why that file was read. A settings file carries inspection severities, code style and
///     cleanup profiles, so neither warning is specific to one tool. Each is closed by a blank line, so it reads
///     as a preamble rather than as the first line of the result.
/// </remarks>
internal static class ConfigWarningBanner
{
    /// <summary>Returns the warning for a <c>JB_SETTINGS_PATH</c> that names no file.</summary>
    public static string For(ConfigWarnings warnings)
    {
        if (warnings.MissingSettingsPath is not { } path) return "";

        return $"WARNING: JB_SETTINGS_PATH is set to \"{PathOnOneLine(path)}\" but no such file exists, so the ReSharper "
               + "settings it names were not applied to this run.\n\n";
    }

    /// <summary>Returns the warning for a settings file that was found and could not be read.</summary>
    /// <remarks>
    ///     <c>jb</c> reads the file itself, and exits 0 without the settings it could not read (observed
    ///     2026-12-30 with <c>jb</c> 2026.3.0, for a malformed file, a locked one and a link whose target is
    ///     gone). The text claims less than that, because <paramref name="failure" /> is this server's read and
    ///     not <c>jb</c>'s: <c>jb</c> applied the entries ahead of the cut in a file cut short, and may be able to
    ///     read a file this server could not.
    /// </remarks>
    public static string ForUnreadSettings(SettingsReadFailure? failure)
    {
        if (failure is null) return "";

        return $"WARNING: This server could not read the ReSharper settings file \"{PathOnOneLine(failure.Path)}\" "
               + $"({SingleLine(failure.Reason)}), so some or all of the settings that file declares may be missing "
               + "from this result.\n\n";
    }

    /// <summary>
    ///     Flattens a reason onto one line: it can be an exception message, and an embedded newline would make
    ///     the rest of it read as body text.
    /// </summary>
    internal static string SingleLine(string reason)
    {
        return reason.ReplaceLineEndings(" ").Trim();
    }

    /// <summary>
    ///     Flattens a path onto one line, as <see cref="SingleLine" /> does a reason, and keeps a space at either
    ///     end: it can be part of the name, and without it the warning would name another file.
    /// </summary>
    private static string PathOnOneLine(string path)
    {
        return path.ReplaceLineEndings(" ");
    }
}