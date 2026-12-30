using Microsoft.Extensions.Logging;
using Zphil.ReSharperCli.Infrastructure;

namespace Zphil.ReSharperCli.Discovery;

/// <summary>
///     Represents configuration that was dropped while resolving, in a form a tool can report rather than only
///     log.
/// </summary>
/// <remarks>
///     It fails no call and degrades one silently, which is why it is reported:
///     <see cref="MissingSettingsPath" /> means the settings file the user named was never applied, taking
///     inspection severities and cleanup profiles with it. A settings file that was found and could not be read
///     is not one of these; it is <see cref="ResolvedConfig.CleanupProfileFailure" />.
/// </remarks>
internal sealed record ConfigWarnings(string? MissingSettingsPath);

/// <summary>Represents everything needed to shell out to <c>jb</c>.</summary>
/// <remarks>
///     <paramref name="SolutionPath" /> and <paramref name="CacheHome" /> are always resolved absolute.
///     <paramref name="SolutionPath" /> is the solution whose cache generation <c>jb</c> opens and whose settings
///     it mounts. For a caller's solution filter, that is the solution the filter's <c>solution.path</c> names,
///     and <paramref name="SolutionFilterPath" /> is the filter, resolved absolute. A filter with no file on disk
///     leaves <paramref name="SolutionFilterPath" /> null, and the filter this server writes for a cleanup is not
///     carried here.
///     <paramref name="SettingsPathIsCustomLayer" /> says whether <paramref name="SettingsPath" /> rides
///     <c>jb</c>'s command line as <c>--settings</c>: true for any path but those of the solution's own
///     settings file and the global one, so a project's own <c>.csproj.DotSettings</c> is passed, and so is a
///     link to either of the two.
///     <paramref name="CleanupProfileFailure" /> is set when a settings file the profile lookup reached was
///     found and could not be read. <paramref name="CleanupProfile" /> is then null because it is unknown, not
///     because none is declared, so a cleanup that names no profile has nothing safe to run. <c>jb</c> reads the
///     settings file itself and can finish without what it could not read, so an inspection, and a cleanup that
///     names its profile, run and report the failure with their result. <paramref name="JbVersion" /> is what
///     the located <c>jb</c> reported itself as, and reaches no command line; it is nullable although
///     <see cref="JbInstallation.Version" /> is not, because "no build known" turns the staleness judgement
///     off.
/// </remarks>
internal sealed record ResolvedConfig(
    string SolutionPath,
    string? SettingsPath,
    bool SettingsPathIsCustomLayer,
    string? CleanupProfile,
    SettingsReadFailure? CleanupProfileFailure,
    string CacheHome,
    string? Extensions,
    string? ExtensionSource,
    string JbExecutablePath,
    ConfigWarnings Warnings,
    string? JbVersion = null,
    string? SolutionFilterPath = null)
{
    /// <summary>
    ///     Gets the file <c>jb</c> is run against: the caller's solution filter where there is one, and the
    ///     solution otherwise.
    /// </summary>
    public string TargetPath => SolutionFilterPath ?? SolutionPath;

    /// <summary>
    ///     Gets the directory holding the solution, the root a relative <c>files</c> entry resolves against.
    /// </summary>
    /// <remarks>
    ///     For a solution filter, the filter's own directory rather than the solution's, because that is where
    ///     <c>jb</c> anchors <c>--include</c>. Never null, because <see cref="TargetPath" /> is always absolute.
    ///     The directory exists for every config the analysis tools see; a config from
    ///     <see cref="ConfigResolver.ResolveForCacheResetAsync" /> may name the solution of a deleted checkout,
    ///     whose directory need not exist.
    /// </remarks>
    public string SolutionDirectory => Path.GetDirectoryName(TargetPath)!;
}

/// <summary>
///     Resolves the <see cref="ResolvedConfig" /> for a request: verifies <c>jb</c> is installed, then
///     locates the solution, settings, declared cleanup profile, cache home, and extension defaults from
///     overrides, environment variables, and the current directory.
/// </summary>
/// <remarks>
///     Uncached apart from the <c>jb</c> probe <see cref="JbLocator" /> caches, so a settings file added or
///     edited mid-session takes effect on the next call instead of after a client restart; the configuration
///     guide relies on that when it has an agent declare a cleanup profile. What is re-read on each call is
///     cheap beside the <c>jb</c> run that follows: a directory enumeration, a few existence checks and a
///     small XML read.
/// </remarks>
internal sealed class ConfigResolver(JbLocator jbLocator, IEnvironment environment, ILogger<ConfigResolver> logger)
{
    /// <summary>What a log line reports as the cache home where <see cref="ResolveCacheHome" /> finds none.</summary>
    internal const string NoCacheHome = "none (no home directory, JB_CACHE_HOME unset)";

    private const string NoCacheHomeMessage =
        "No home directory found, so the ReSharper cache has no default location.\n"
        + "Set the JB_CACHE_HOME environment variable to the directory the cache should use.";

    public Task<ResolvedConfig> ResolveAsync(string? solutionPathOverride, CancellationToken cancellationToken)
    {
        return ResolveAsync(solutionPathOverride, false, cancellationToken);
    }

    /// <summary>
    ///     Resolves the same configuration for a cache reset, which addresses cache directories by the hash of
    ///     the solution path and so needs the path rather than the file.
    /// </summary>
    /// <remarks>
    ///     An explicit <paramref name="solutionPathOverride" /> naming no existing file resolves anyway, which
    ///     is what lets the cache a deleted worktree or clone left behind be named and reclaimed. Only that
    ///     branch is relaxed. <c>JB_SOLUTION_PATH</c> pointing at a file that is not there is a misconfigured
    ///     server, and working-directory discovery cannot conjure a path out of nothing, so both still fail.
    ///     <c>jb</c> is still located first, so every tool asks the same of an installation. A solution filter that
    ///     exists is read, because the cache is that of the solution it names, and one that cannot be followed fails
    ///     the call. A filter with no file on disk is addressed by its own path.
    /// </remarks>
    public Task<ResolvedConfig> ResolveForCacheResetAsync(string? solutionPathOverride, CancellationToken cancellationToken)
    {
        return ResolveAsync(solutionPathOverride, true, cancellationToken);
    }

    private async Task<ResolvedConfig> ResolveAsync(
        string? solutionPathOverride,
        bool overrideMayBeMissing,
        CancellationToken cancellationToken)
    {
        // jb first, then the solution: a missing toolchain surfaces before any solution-discovery error.
        JbInstallation installation = await jbLocator.LocateAsync(cancellationToken);
        SolutionResolution solution = ResolveSolutionPath(solutionPathOverride, overrideMayBeMissing);

        // jb opens the cache generation, and mounts the settings, of the solution a filter names, so the cache
        // identity and the settings chain both anchor there. A filter that is not on disk cannot be followed:
        // only a reset resolves one, and it addresses the cache by the path it was given.
        bool isFilter = SolutionFilterFile.IsFilter(solution.Path);
        bool goneFilter = isFilter && overrideMayBeMissing && !File.Exists(solution.Path);
        string? filterPath = isFilter && !goneFilter ? solution.Path : null;
        string solutionPath = filterPath is null ? solution.Path : SolutionFilterFile.ReadSolutionPath(filterPath);
        SettingsResolution settings = ResolveSettingsPath(solutionPath);
        DeclaredCleanupProfile declaredProfile = ReadDeclaredProfile(settings);
        string cacheHome = ResolveCacheHome() ?? throw new UserErrorException(NoCacheHomeMessage);

        ResolvedConfig config = new(
            solutionPath,
            settings.Path,
            settings.IsCustomLayer,
            declaredProfile.Name,
            declaredProfile.Failure,
            cacheHome,
            EmptyToNull(environment.GetVariable("JB_EXTENSIONS")),
            EmptyToNull(environment.GetVariable("JB_EXTENSION_SOURCE")),
            installation.ExecutablePath,
            new ConfigWarnings(settings.MissingEnvPath),
            installation.Version,
            filterPath);

        Report(config, solution.Source);

        return config;
    }

    /// <summary>
    ///     Returns where a solution's ReSharper caches live for this server process: <c>JB_CACHE_HOME</c> if
    ///     set, else <c>~/.jb-cache</c>, else <see langword="null" /> where the home directory is not an
    ///     absolute path.
    /// </summary>
    /// <remarks>
    ///     Readable without resolving a whole config, which can mean probing for <c>jb</c>, for up to a timeout per
    ///     candidate. A path combined onto an empty home would be relative, and the cache, with every delete a
    ///     reset or a reclaim makes in it, would land under the working directory.
    /// </remarks>
    internal string? ResolveCacheHome()
    {
        string? cacheHome = EmptyToNull(environment.GetVariable("JB_CACHE_HOME"));
        if (cacheHome is not null) return Path.GetFullPath(cacheHome, environment.CurrentDirectory);

        string home = environment.HomeDirectory;
        return Path.IsPathFullyQualified(home) ? Path.Combine(home, ".jb-cache") : null;
    }

    /// <summary>Logs what this call resolved and how.</summary>
    /// <remarks>
    ///     One line per call, at <c>Information</c>, because every axis on it changes what <c>jb</c> is asked
    ///     to do and none of them is visible from outside: above all which solution source won, and whether
    ///     <c>--settings</c> mounts a Custom layer above the whole stack.
    /// </remarks>
    private void Report(ResolvedConfig config, string solutionSource)
    {
        logger.LogInformation(
            "Resolved solution {SolutionPath} ({SolutionSource}), run through {SolutionFilterPath}, against jb {JbVersion} at {JbPath}, cache home {CacheHome}, "
            + "settings {SettingsPath} ({SettingsLayer}), extensions {Extensions}",
            config.SolutionPath,
            solutionSource,
            config.SolutionFilterPath ?? "no solution filter",
            config.JbVersion,
            config.JbExecutablePath,
            config.CacheHome,
            config.SettingsPath ?? "none found",
            config.SettingsPathIsCustomLayer ? "passed as --settings, mounting a Custom layer" : "left for jb to mount itself",
            config.Extensions ?? "none");
    }

    private SolutionResolution ResolveSolutionPath(string? solutionPathOverride, bool overrideMayBeMissing)
    {
        string? envPath = EmptyToNull(environment.GetVariable("JB_SOLUTION_PATH"));

        // An Agent Plugins host starts the server in the plugin's directory or in one below it, and the plugin is
        // a copy of this repository. A path resolved from there, or a solution discovered there, is this server's
        // own solution, and a run against it would read as a run against the caller's.
        string? namedPath = solutionPathOverride ?? envPath;
        if (!Path.IsPathFullyQualified(namedPath ?? string.Empty) && RunsInPluginDirectory())
            throw new UserErrorException(
                $"The server was started in its plugin's own directory (\"{environment.CurrentDirectory}\"), not in your project, "
                + "so it cannot discover a solution or resolve a relative path to one.\n"
                + "Pass the absolute path of your .sln or .slnx as solutionPath on every call.");

        if (solutionPathOverride is not null)
        {
            // Resolved against the working directory on both branches, so the string a reclaim hashes is the
            // string a run of that checkout would have hashed.
            string resolved = Path.GetFullPath(solutionPathOverride, environment.CurrentDirectory);
            if (File.Exists(resolved)) return new SolutionResolution(resolved, "from the solutionPath argument");

            if (!overrideMayBeMissing) throw new UserErrorException($"Specified solution path \"{solutionPathOverride}\" does not exist.");

            return new SolutionResolution(resolved, "from the solutionPath argument, which names no existing file");
        }

        if (envPath is not null)
        {
            string resolved = Path.GetFullPath(envPath, environment.CurrentDirectory);
            if (!File.Exists(resolved)) throw new UserErrorException($"JB_SOLUTION_PATH is set to \"{envPath}\" but the file does not exist.");

            return new SolutionResolution(resolved, "from JB_SOLUTION_PATH");
        }

        return new SolutionResolution(DiscoverSolutionInCurrentDirectory(), "discovered in the working directory");
    }

    /// <summary>
    ///     Determines whether the working directory is the one <c>PLUGIN_ROOT</c> names, or is below it. A plugin
    ///     host sets the variable for each server it starts.
    /// </summary>
    /// <remarks>
    ///     The two are compared as text with no symbolic link followed. The Agent Plugins specification has the
    ///     host resolve the links in <c>PLUGIN_ROOT</c>; one that leaves a link in it reads as another directory.
    /// </remarks>
    private bool RunsInPluginDirectory()
    {
        string? pluginRoot = EmptyToNull(environment.GetVariable("PLUGIN_ROOT"));
        if (pluginRoot is null) return false;

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pluginRoot, environment.CurrentDirectory));
        string workingDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(environment.CurrentDirectory));
        return SolutionModel.PathComparer.Equals(root, workingDirectory) || SolutionModel.Contains(root, workingDirectory);
    }

    private string DiscoverSolutionInCurrentDirectory()
    {
        string currentDirectory = environment.CurrentDirectory;

        // Top-level files only — no parent walk, and a directory named "Foo.sln" must not match.
        List<string> solutionNames = Directory.EnumerateFiles(currentDirectory)
            .Select(Path.GetFileName)
            .Where(IsSolutionFileName)
            .Select(name => name!)
            .ToList();

        if (solutionNames.Count == 1) return Path.GetFullPath(Path.Combine(currentDirectory, solutionNames[0]));

        if (solutionNames.Count == 0)
            throw new UserErrorException(
                $"No .sln or .slnx file found in \"{currentDirectory}\".\n"
                + "Set the JB_SOLUTION_PATH environment variable to the full path of your solution file.");

        throw new UserErrorException(
            $"Multiple solution files found in \"{currentDirectory}\": {string.Join(", ", solutionNames)}.\n"
            + "Set the JB_SOLUTION_PATH environment variable to specify which one to use.");
    }

    private SettingsResolution ResolveSettingsPath(string solutionPath)
    {
        string? missingEnvPath = null;

        string? envPath = environment.GetVariable("JB_SETTINGS_PATH");
        if (!string.IsNullOrEmpty(envPath))
        {
            string resolved = Path.GetFullPath(envPath, environment.CurrentDirectory);
            if (File.Exists(resolved))
            {
                bool isCustomLayer = !JbMountsItself(resolved, solutionPath);
                return new SettingsResolution(resolved, null, isCustomLayer, DiscoverSettingsPath(solutionPath));
            }

            // Never throw on a bad settings path — warn and fall through to the other sources. Recorded as
            // well as logged: it silently drops both configuration axes, so the caller has to be told.
            logger.LogWarning("JB_SETTINGS_PATH is set to \"{EnvPath}\" but the file does not exist. Skipping.", envPath);
            missingEnvPath = envPath;
        }

        return new SettingsResolution(DiscoverSettingsPath(solutionPath), missingEnvPath, false, null);
    }

    /// <summary>
    ///     Returns the first settings file that exists among those <c>jb</c> mounts itself: the solution's
    ///     adjacent <c>{solution}.DotSettings</c>, then the shared <c>GlobalSettingsStorage.DotSettings</c>.
    /// </summary>
    private string? DiscoverSettingsPath(string solutionPath)
    {
        string solutionSettings = solutionPath + ".DotSettings";
        if (File.Exists(solutionSettings)) return solutionSettings;

        string? globalSettings = GlobalSettingsPath();
        return globalSettings is not null && File.Exists(globalSettings) ? globalSettings : null;
    }

    /// <summary>Reads the cleanup profile a call that names none runs with.</summary>
    /// <remarks>
    ///     A <c>JB_SETTINGS_PATH</c> file that declares none defers to the file the chain lands on without the
    ///     variable, because <c>jb</c> applies the named file together with the solution's settings rather than
    ///     in place of them. A file that cannot be read ends the lookup with its failure: what it declares is
    ///     unknown, so no other file answers for it.
    /// </remarks>
    private DeclaredCleanupProfile ReadDeclaredProfile(SettingsResolution settings)
    {
        DeclaredCleanupProfile declared = CleanupProfileReader.Read(settings.Path, logger);
        if (settings.ProfileFallbackPath is not { } fallbackPath) return declared;
        if (declared.Name is not null || declared.Failure is not null) return declared;

        // Debug: the read costs the call nothing, and the log is the one place the source of a default
        // profile shows.
        logger.LogDebug(
            "JB_SETTINGS_PATH file {SettingsPath} declares no cleanup profile, so the default is read from {FallbackPath}",
            settings.Path,
            fallbackPath);

        return CleanupProfileReader.Read(fallbackPath, logger);
    }

    /// <summary>
    ///     Determines whether <c>jb</c> mounts this settings file itself, as its SolutionShared or GlobalAll
    ///     layer.
    /// </summary>
    /// <remarks>
    ///     Naming such a file with <c>--settings</c> does not add it; it re-mounts it as a Custom layer above
    ///     the project layers, so a <c>{project}.csproj.DotSettings</c> the solution relies on stops applying.
    ///     Only the <c>JB_SETTINGS_PATH</c> branch can land outside those layers, which is the one case
    ///     <c>--settings</c> exists for.
    /// </remarks>
    private bool JbMountsItself(string settingsPath, string solutionPath)
    {
        if (PathsEqual(settingsPath, solutionPath + ".DotSettings")) return true;

        return GlobalSettingsPath() is { } globalSettings && PathsEqual(settingsPath, globalSettings);
    }

    /// <summary>
    ///     Determines whether two settings paths name the same file, by <see cref="SolutionModel.PathComparer" />.
    /// </summary>
    /// <remarks>
    ///     Both operands are already absolute and normalized. A symlinked or 8.3-form spelling, or a
    ///     case-insensitive filesystem the operating system key misreads, defeats equality and falls back to
    ///     passing <c>--settings</c>.
    /// </remarks>
    private static bool PathsEqual(string left, string right)
    {
        return SolutionModel.PathComparer.Equals(left, right);
    }

    /// <summary>
    ///     Returns the shared global settings file's path, or <see langword="null" /> where that path is not
    ///     absolute: a home directory, or on Windows the roaming application-data folder, that is empty or relative.
    /// </summary>
    /// <remarks>
    ///     A relative path would be looked up under the working directory, and a file the checkout holds
    ///     there would be read as the user's global settings.
    /// </remarks>
    private string? GlobalSettingsPath()
    {
        string path = Path.Combine(SharedSettingsDirectory(), "GlobalSettingsStorage.DotSettings");
        return Path.IsPathFullyQualified(path) ? path : null;
    }

    private string SharedSettingsDirectory()
    {
        string home = environment.HomeDirectory;

        if (OperatingSystem.IsWindows())
        {
            string appData = environment.GetVariable("APPDATA") ?? Path.Combine(home, "AppData", "Roaming");
            return Path.Combine(appData, "JetBrains", "Shared", "vAny");
        }

        if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "Application Support", "JetBrains", "Shared", "vAny");

        return Path.Combine(home, ".local", "share", "JetBrains", "Shared", "vAny");
    }

    private static bool IsSolutionFileName(string? name)
    {
        return name is not null
               && (name.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
                   || name.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase));
    }

    private static string? EmptyToNull(string? value)
    {
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>
    ///     Represents the solution this call landed on, and which source supplied it.
    /// </summary>
    /// <remarks>
    ///     The source is carried for the log alone, so it stays here rather than joining
    ///     <see cref="ResolvedConfig" />.
    /// </remarks>
    private sealed record SolutionResolution(string Path, string Source);

    /// <summary>
    ///     Represents the settings file the chain landed on, plus the <c>JB_SETTINGS_PATH</c> value that named
    ///     a file that does not exist.
    /// </summary>
    /// <remarks>
    ///     Both travel together because a bad env path does not stop the chain: it can fall through to an
    ///     adjacent or shared settings file, and the caller is owed the warning either way.
    ///     <see cref="IsCustomLayer" /> can be true only for the env branch, since the others land on files
    ///     <c>jb</c> mounts itself. <see cref="ProfileFallbackPath" /> is the file the chain lands on without
    ///     the variable, set only when the variable supplied <see cref="Path" />. It can be that same file, since
    ///     two spellings cannot be compared to say whether they are one file. A first read that finds no declared
    ///     profile is then followed by a second read of that file, which answers with what the file holds by then.
    /// </remarks>
    private sealed record SettingsResolution(string? Path, string? MissingEnvPath, bool IsCustomLayer, string? ProfileFallbackPath);
}