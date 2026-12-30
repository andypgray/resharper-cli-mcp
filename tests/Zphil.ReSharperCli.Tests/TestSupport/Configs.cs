using Zphil.ReSharperCli.Discovery;

namespace Zphil.ReSharperCli.Tests.TestSupport;

/// <summary>
///     Builds the <see cref="ResolvedConfig" /> for tests that enter below <c>ConfigResolver</c>: a solution
///     path and a cache home carrying meaning, every optional axis absent unless named, and <c>jb</c> resolved
///     by bare name.
/// </summary>
internal static class Configs
{
    /// <summary>
    ///     Builds a config with every optional axis absent. <paramref name="jbVersion" /> defaults to none,
    ///     the off switch for everything keyed by it, so a test that does not care about builds need not name
    ///     one.
    /// </summary>
    public static ResolvedConfig Bare(string solutionPath, string cacheHome, string? jbVersion = null)
    {
        return With(solutionPath, cacheHome, jbVersion: jbVersion);
    }

    /// <summary>
    ///     Builds the <see cref="Bare" /> config with the settings, extension and caller's filter axes named.
    /// </summary>
    public static ResolvedConfig With(
        string solutionPath,
        string cacheHome,
        string? settings = null,
        bool settingsIsCustomLayer = false,
        string? extensions = null,
        string? extensionSource = null,
        string? jbVersion = null,
        string? solutionFilterPath = null)
    {
        return new ResolvedConfig(
            solutionPath,
            settings,
            settingsIsCustomLayer,
            null,
            null,
            cacheHome,
            extensions,
            extensionSource,
            "jb",
            new ConfigWarnings(null),
            jbVersion,
            solutionFilterPath);
    }
}