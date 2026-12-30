using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Discovery;

public sealed class ConfigResolverTests : IDisposable
{
    private readonly FakeEnvironment _environment = new();
    private readonly IProcessRunner _processRunner = Substitute.For<IProcessRunner>();
    private readonly ConfigResolver _resolver;

    public ConfigResolverTests()
    {
        _processRunner
            .AnyRunOf("jb")
            .Returns(JbStubs.VersionProbeAnswer);
        _resolver = new ConfigResolver(
            new JbLocator(_processRunner, _environment, NullLogger<JbLocator>.Instance),
            _environment,
            NullLogger<ConfigResolver>.Instance);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Fact]
    public async Task ResolveAsync_SolutionOverrideExists_UsesResolvedOverride()
    {
        // The relative form, resolved against the working directory; an absolute override would come
        // back unchanged whether or not it was resolved.
        string overridePath = _environment.PlantSolution("Explicit.sln");

        ResolvedConfig config = await _resolver.ResolveAsync("Explicit.sln", Ct);

        config.SolutionPath.ShouldBe(overridePath);
    }

    [Fact]
    public async Task ResolveAsync_SolutionOverrideMissing_ThrowsExactMessage()
    {
        string missing = Path.Combine(_environment.CurrentDirectory, "Nope.sln");

        var exception = await Should.ThrowAsync<UserErrorException>(() => _resolver.ResolveAsync(missing, Ct));

        exception.Message.ShouldBe($"Specified solution path \"{missing}\" does not exist.");
    }

    [Fact]
    public async Task ResolveForCacheResetAsync_SolutionOverrideMissing_ResolvesTheFullPathAnyway()
    {
        // The path a worktree had before it was removed. Its cache generation is still on disk and
        // is still addressed by the hash of this string, so a reset has to be able to reach it. The relative
        // form is resolved against the working directory as a run resolves it, so what gets hashed is what a
        // run of that checkout would have hashed.
        string missing = Path.Combine(_environment.CurrentDirectory, "Removed.sln");

        ResolvedConfig config = await _resolver.ResolveForCacheResetAsync("Removed.sln", Ct);

        config.SolutionPath.ShouldBe(Path.GetFullPath(missing));
        File.Exists(config.SolutionPath).ShouldBeFalse();
    }

    [Fact]
    public async Task ResolveForCacheResetAsync_SolutionOverrideExists_IsUnchanged()
    {
        // The ordinary reset. Accepting a missing file must not change what it does when the file
        // is there.
        string overridePath = _environment.PlantSolution("Explicit.sln");

        ResolvedConfig config = await _resolver.ResolveForCacheResetAsync(overridePath, Ct);

        config.SolutionPath.ShouldBe(Path.GetFullPath(overridePath));
    }

    [Fact]
    public async Task ResolveForCacheResetAsync_JbSolutionPathEnvMissing_StillThrows()
    {
        // Only the explicit argument is relaxed. An environment variable pointing at a file that is
        // not there is a misconfigured server rather than a reclaim someone asked for, and reading it as one
        // would have a reset silently address a cache nobody named.
        string missing = Path.Combine(_environment.CurrentDirectory, "Ghost.sln");
        _environment.SetVariable("JB_SOLUTION_PATH", missing);

        var exception = await Should.ThrowAsync<UserErrorException>(() => _resolver.ResolveForCacheResetAsync(null, Ct));

        exception.Message.ShouldBe($"JB_SOLUTION_PATH is set to \"{missing}\" but the file does not exist.");
    }

    [Fact]
    public async Task ResolveForCacheResetAsync_NoSolutionAnywhere_StillThrows()
    {
        // Discovery cannot conjure a path out of an empty directory, so there is nothing for the
        // relaxed branch to relax.
        await Should.ThrowAsync<UserErrorException>(() => _resolver.ResolveForCacheResetAsync(null, Ct));
    }

    [Fact]
    public async Task ResolveAsync_JbSolutionPathEnvExists_UsesIt()
    {
        string sln = _environment.CreateCheckout("Env.sln");
        _environment.SetVariable("JB_SOLUTION_PATH", sln);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SolutionPath.ShouldBe(Path.GetFullPath(sln));
    }

    [Fact]
    public async Task ResolveAsync_JbSolutionPathEnvSetButMissing_ThrowsExactMessage()
    {
        string missing = Path.Combine(_environment.CurrentDirectory, "Ghost.sln");
        _environment.SetVariable("JB_SOLUTION_PATH", missing);

        var exception = await Should.ThrowAsync<UserErrorException>(() => _resolver.ResolveAsync(null, Ct));

        exception.Message.ShouldBe($"JB_SOLUTION_PATH is set to \"{missing}\" but the file does not exist.");
    }

    [Theory]
    [InlineData("Only.sln")]
    [InlineData("Modern.slnx")]
    public async Task ResolveAsync_SingleSolutionInCurrentDirectory_UsesIt(string fileName)
    {
        string planted = _environment.PlantSolution(fileName);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SolutionPath.ShouldBe(planted);
    }

    [Fact]
    public async Task ResolveAsync_NoSolutionInCurrentDirectory_ThrowsWithHint()
    {
        var exception = await Should.ThrowAsync<UserErrorException>(() => _resolver.ResolveAsync(null, Ct));

        exception.Message.ShouldBe(
            $"No .sln or .slnx file found in \"{_environment.CurrentDirectory}\".\n"
            + "Set the JB_SOLUTION_PATH environment variable to the full path of your solution file.");
    }

    [Fact]
    public async Task ResolveAsync_DirectoryNamedLikeSolutionAlongsideRealSolution_ResolvesTheRealFile()
    {
        string real = _environment.PlantSolution("App.sln");
        Directory.CreateDirectory(Path.Combine(_environment.CurrentDirectory, "Fake.sln"));

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SolutionPath.ShouldBe(real);
    }

    [Fact]
    public async Task ResolveAsync_MultipleSolutionsInCurrentDirectory_ThrowsListingNamesNotPaths()
    {
        _environment.PlantSolution("Alpha.sln");
        _environment.PlantSolution("Beta.slnx");

        var exception = await Should.ThrowAsync<UserErrorException>(() => _resolver.ResolveAsync(null, Ct));

        exception.Message.ShouldContain("Multiple solution files found in");
        exception.Message.ShouldContain("Alpha.sln");
        exception.Message.ShouldContain("Beta.slnx");
        exception.Message.ShouldContain("Set the JB_SOLUTION_PATH environment variable to specify which one to use.");
        exception.Message.ShouldNotContain(Path.Combine(_environment.CurrentDirectory, "Alpha.sln"));
    }

    [Fact]
    public async Task ResolveAsync_SolutionOnlyInParentDirectory_StillThrows()
    {
        string parentSolution = _environment.CreateCheckout("Parent.sln");
        string parent = Path.GetDirectoryName(parentSolution)!;
        string child = Path.Combine(parent, "child");
        Directory.CreateDirectory(child);
        _environment.CurrentDirectory = child;

        var exception = await Should.ThrowAsync<UserErrorException>(() => _resolver.ResolveAsync(null, Ct));

        exception.Message.ShouldContain("No .sln or .slnx file found in");
    }

    // The working directory spelled from itself: as it is, with a dot segment to collapse, and as its parent.
    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    public async Task ResolveAsync_WorkingDirectoryInPluginRoot_RefusesTheSolutionThere(string rootFromWorkingDirectory)
    {
        _environment.PlantSolution("Plugin.slnx");
        _environment.SetVariable("PLUGIN_ROOT", Path.Combine(_environment.CurrentDirectory, rootFromWorkingDirectory));

        var exception = await Should.ThrowAsync<UserErrorException>(() => _resolver.ResolveAsync(null, Ct));

        exception.Message.ShouldBe(PluginDirectoryRefusal());
    }

    [Fact]
    public async Task ResolveAsync_RelativeOverrideInPluginRoot_IsRefusedThoughItNamesAFile()
    {
        _environment.PlantSolution("Plugin.slnx");
        _environment.SetVariable("PLUGIN_ROOT", _environment.CurrentDirectory);

        var exception = await Should.ThrowAsync<UserErrorException>(() => _resolver.ResolveAsync("Plugin.slnx", Ct));

        exception.Message.ShouldBe(PluginDirectoryRefusal());
    }

    [Fact]
    public async Task ResolveAsync_RelativeSolutionVariableInPluginRoot_IsRefusedThoughItNamesAFile()
    {
        _environment.PlantSolution("Plugin.slnx");
        _environment.SetVariable("PLUGIN_ROOT", _environment.CurrentDirectory);
        _environment.SetVariable("JB_SOLUTION_PATH", "Plugin.slnx");

        var exception = await Should.ThrowAsync<UserErrorException>(() => _resolver.ResolveAsync(null, Ct));

        exception.Message.ShouldBe(PluginDirectoryRefusal());
    }

    [Fact]
    public async Task ResolveAsync_AbsoluteOverrideInPluginRoot_UsesIt()
    {
        string project = _environment.CreateCheckout("Project.sln");
        _environment.PlantSolution("Plugin.slnx");
        _environment.SetVariable("PLUGIN_ROOT", _environment.CurrentDirectory);

        ResolvedConfig config = await _resolver.ResolveAsync(project, Ct);

        config.SolutionPath.ShouldBe(project);
    }

    [Fact]
    public async Task ResolveAsync_AbsoluteSolutionVariableInPluginRoot_UsesIt()
    {
        string project = _environment.CreateCheckout("Project.sln");
        _environment.PlantSolution("Plugin.slnx");
        _environment.SetVariable("PLUGIN_ROOT", _environment.CurrentDirectory);
        _environment.SetVariable("JB_SOLUTION_PATH", project);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SolutionPath.ShouldBe(project);
    }

    [Fact]
    public async Task ResolveAsync_RelativeOverrideOverAnAbsoluteVariableInPluginRoot_IsRefused()
    {
        _environment.PlantSolution("Plugin.slnx");
        _environment.SetVariable("PLUGIN_ROOT", _environment.CurrentDirectory);
        _environment.SetVariable("JB_SOLUTION_PATH", _environment.CreateCheckout("Project.sln"));

        var exception = await Should.ThrowAsync<UserErrorException>(() => _resolver.ResolveAsync("Plugin.slnx", Ct));

        exception.Message.ShouldBe(PluginDirectoryRefusal());
    }

    [Fact]
    public async Task ResolveAsync_AbsoluteOverrideOverARelativeVariableInPluginRoot_UsesTheOverride()
    {
        string project = _environment.CreateCheckout("Project.sln");
        _environment.PlantSolution("Plugin.slnx");
        _environment.SetVariable("PLUGIN_ROOT", _environment.CurrentDirectory);
        _environment.SetVariable("JB_SOLUTION_PATH", "Plugin.slnx");

        ResolvedConfig config = await _resolver.ResolveAsync(project, Ct);

        config.SolutionPath.ShouldBe(project);
    }

    [Fact]
    public async Task ResolveAsync_PluginRootBelowTheWorkingDirectory_DiscoversTheSolution()
    {
        string planted = _environment.PlantSolution("App.sln");
        _environment.SetVariable("PLUGIN_ROOT", Path.Combine(_environment.CurrentDirectory, "plugin"));

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SolutionPath.ShouldBe(planted);
    }

    [Fact]
    public async Task ResolveAsync_PluginRootSharingOnlyANamePrefix_DiscoversTheSolution()
    {
        string planted = _environment.PlantSolution("App.sln");
        _environment.SetVariable("PLUGIN_ROOT", _environment.CurrentDirectory[..^1]);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SolutionPath.ShouldBe(planted);
    }

    [Fact]
    public async Task ResolveAsync_EmptyPluginRoot_DiscoversTheSolution()
    {
        string planted = _environment.PlantSolution("App.sln");
        _environment.SetVariable("PLUGIN_ROOT", string.Empty);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SolutionPath.ShouldBe(planted);
    }

    [Fact]
    public async Task ResolveAsync_AdjacentDotSettingsExists_IsPreferred()
    {
        // The shared layer is planted too, so there is something for the adjacent file to be preferred
        // over.
        _environment.PlantSolution("App.sln");
        string adjacent = DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, string.Empty);
        WriteSharedGlobalSettings();

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SettingsPath.ShouldBe(adjacent);
    }

    [Fact]
    public async Task ResolveAsync_OnlySharedSettingsExist_UsesSharedSettings()
    {
        _environment.PlantSolution("App.sln");
        string sharedSettings = WriteSharedGlobalSettings();

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SettingsPath.ShouldBe(sharedSettings);
    }

    [Fact]
    public async Task ResolveAsync_NoSettingsAnywhere_ResolvesNullSettingsAndNullProfile()
    {
        _environment.PlantSolution("App.sln");

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SettingsPath.ShouldBeNull();
        config.SettingsPathIsCustomLayer.ShouldBeFalse();
        config.CleanupProfile.ShouldBeNull();
    }

    // The custom-layer split, for the tests that follow: jb mounts the adjacent {solution}.DotSettings
    // (SolutionShared) and the shared GlobalSettingsStorage.DotSettings (GlobalAll) itself, so naming either as
    // --settings would not be a no-op: a Custom layer sits above the project layers, and every
    // {project}.csproj.DotSettings in the solution would silently stop applying. Only a JB_SETTINGS_PATH outside
    // those two earns the flag.

    [Fact]
    public async Task ResolveAsync_JbSettingsPathNamesAFileJbCannotDiscover_UsesItAsACustomLayer()
    {
        // An adjacent file is planted too, so the env path has a layer below it to outrank.
        _environment.PlantSolution("App.sln");
        DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, string.Empty);
        string settings = SolutionFiles.Plant(_environment.CreateTempDirectory(), "Custom.DotSettings");
        _environment.SetVariable("JB_SETTINGS_PATH", settings);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        // The top of the settings chain, and the one case --settings exists for: jb has no way to
        // find this file on its own.
        config.SettingsPath.ShouldBe(Path.GetFullPath(settings));
        config.SettingsPathIsCustomLayer.ShouldBeTrue();
    }

    [Fact]
    public async Task ResolveAsync_AdjacentDotSettings_IsNotACustomLayer()
    {
        _environment.PlantSolution("App.sln");
        DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, string.Empty);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SettingsPath.ShouldNotBeNull();
        config.SettingsPathIsCustomLayer.ShouldBeFalse();
    }

    [Fact]
    public async Task ResolveAsync_SharedGlobalSettings_IsNotACustomLayer()
    {
        _environment.PlantSolution("App.sln");
        WriteSharedGlobalSettings();

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        // The worse instance of the same demotion: a personal, machine-wide IDE preference
        // mounted above a repo's checked-in project settings.
        config.SettingsPath.ShouldNotBeNull();
        config.SettingsPathIsCustomLayer.ShouldBeFalse();
    }

    [Fact]
    public async Task ResolveAsync_JbSettingsPathNamesTheAdjacentDotSettings_IsNotACustomLayer()
    {
        // Hardening: what the env var names is what jb would discover anyway, so passing it
        // as --settings would demote the project layers as the discovered branch would.
        _environment.PlantSolution("App.sln");
        string adjacent = DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, string.Empty);
        _environment.SetVariable("JB_SETTINGS_PATH", adjacent);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SettingsPath.ShouldBe(adjacent);
        config.SettingsPathIsCustomLayer.ShouldBeFalse();
    }

    [Fact]
    public async Task ResolveAsync_JbSettingsPathNamesTheSharedGlobalSettings_IsNotACustomLayer()
    {
        _environment.PlantSolution("App.sln");
        string sharedSettings = WriteSharedGlobalSettings();
        _environment.SetVariable("JB_SETTINGS_PATH", sharedSettings);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SettingsPath.ShouldBe(sharedSettings);
        config.SettingsPathIsCustomLayer.ShouldBeFalse();
    }

    [Fact]
    public async Task ResolveAsync_RelativeHome_FindsNoSharedSettingsUnderIt()
    {
        _environment.PlantSolution("App.sln");
        _environment.SetVariable("JB_CACHE_HOME", _environment.CreateTempDirectory());
        string shared = WriteSharedGlobalSettings();
        // The product resolves a relative path against the process's own working directory, so the relative
        // home is spelled from there.
        string relativeHome = Path.GetRelativePath(Directory.GetCurrentDirectory(), _environment.HomeDirectory);
        Assert.SkipWhen(
            Path.IsPathFullyQualified(relativeHome),
            "The temp root shares no root with the working directory, so no relative spelling reaches it.");
        string relativeShared = Path.Combine(relativeHome, Path.GetRelativePath(_environment.HomeDirectory, shared));
        File.Exists(relativeShared).ShouldBeTrue();
        _environment.HomeDirectory = relativeHome;

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SettingsPath.ShouldBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative-home")]
    public async Task ResolveAsync_NoAbsoluteHomeButAnAbsoluteAppData_StillFindsTheSharedSettings(string home)
    {
        // Windows places the shared settings by the roaming application-data folder, so a missing home says
        // nothing about them.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "APPDATA places the shared settings on Windows alone.");
        _environment.PlantSolution("App.sln");
        _environment.HomeDirectory = home;
        _environment.SetVariable("JB_CACHE_HOME", _environment.CreateTempDirectory());
        _environment.SetVariable("APPDATA", _environment.CreateTempDirectory());
        string shared = WriteSharedGlobalSettings();

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SettingsPath.ShouldBe(shared);
    }

    [Fact]
    public async Task ResolveAsync_NoAbsoluteHomeAndJbSettingsPathNamesTheAppDataSharedSettings_IsNotACustomLayer()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "APPDATA places the shared settings on Windows alone.");
        _environment.PlantSolution("App.sln");
        _environment.HomeDirectory = string.Empty;
        _environment.SetVariable("JB_CACHE_HOME", _environment.CreateTempDirectory());
        _environment.SetVariable("APPDATA", _environment.CreateTempDirectory());
        string shared = WriteSharedGlobalSettings();
        _environment.SetVariable("JB_SETTINGS_PATH", shared);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        // jb mounts this file itself, so naming it must not demote the project layers.
        config.SettingsPath.ShouldBe(shared);
        config.SettingsPathIsCustomLayer.ShouldBeFalse();
    }

    [Fact]
    public async Task ResolveAsync_RelativeAppData_FindsNoSharedSettingsUnderIt()
    {
        // The home is absolute here, so only the finished path shows that the lookup would be relative.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "APPDATA places the shared settings on Windows alone.");
        _environment.PlantSolution("App.sln");
        string appData = _environment.CreateTempDirectory();
        _environment.SetVariable("APPDATA", appData);
        string shared = WriteSharedGlobalSettings();
        string relativeAppData = Path.GetRelativePath(Directory.GetCurrentDirectory(), appData);
        Assert.SkipWhen(
            Path.IsPathFullyQualified(relativeAppData),
            "The temp root shares no root with the working directory, so no relative spelling reaches it.");
        string relativeShared = Path.Combine(relativeAppData, Path.GetRelativePath(appData, shared));
        File.Exists(relativeShared).ShouldBeTrue();
        _environment.SetVariable("APPDATA", relativeAppData);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SettingsPath.ShouldBeNull();
    }

    [Fact]
    public async Task ResolveAsync_NoAbsoluteHome_AJbSettingsPathFileIsACustomLayer()
    {
        // With no global settings path to compare against, the named file is still one jb cannot find itself.
        _environment.PlantSolution("App.sln");
        _environment.HomeDirectory = string.Empty;
        _environment.SetVariable("JB_CACHE_HOME", _environment.CreateTempDirectory());
        string settings = SolutionFiles.Plant(_environment.CreateTempDirectory(), "Custom.DotSettings");
        _environment.SetVariable("JB_SETTINGS_PATH", settings);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SettingsPath.ShouldBe(settings);
        config.SettingsPathIsCustomLayer.ShouldBeTrue();
    }

    [Fact]
    public async Task ResolveAsync_SettingsDeclareSilentCleanupProfile_ResolvesIt()
    {
        _environment.PlantSolution("App.sln");
        DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Declaring("House: Keep Named Arguments"));

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.CleanupProfile.ShouldBe("House: Keep Named Arguments");
    }

    [Fact]
    public async Task ResolveAsync_SettingsDeclareProfileBehindAnIllegalComment_StillResolvesIt()
    {
        // A comment containing `--` is illegal XML but ReSharper and jb read the file happily, so rejecting it
        // here would record a read failure, and a cleanup that names no profile would be refused whenever its
        // profile lookup reads this file.
        _environment.PlantSolution("App.sln");
        DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.DeclaringBehindIllegalComment("House: Keep Named Arguments"));

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.CleanupProfile.ShouldBe("House: Keep Named Arguments");
        config.CleanupProfileFailure.ShouldBeNull(); // recovered, so there is nothing to refuse on
    }

    [Fact]
    public async Task ResolveAsync_SettingsPathContainsUriMetaCharacters_StillReadsTheProfile()
    {
        // '%' and '#' are URI metacharacters and legal in a path. Reading the settings file
        // through a stream keeps them a non-issue; this pins that, so a switch to a URI-resolving overload
        // cannot lose a declared profile on some platform.
        string awkwardDirectory = Path.Combine(_environment.CreateTempDirectory(), "100%#done");
        Directory.CreateDirectory(awkwardDirectory);
        _environment.CurrentDirectory = awkwardDirectory;
        _environment.PlantSolution("App.sln");
        DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Declaring("House: Keep Named Arguments"));

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.CleanupProfile.ShouldBe("House: Keep Named Arguments");
    }

    [Fact]
    public async Task ResolveAsync_UnparseableSettingsFile_ResolvesNullProfileAndRecordsTheReadFailure()
    {
        // Resolution never fails on a settings file this server cannot parse: inspection reads no profile, and
        // jb reads the file itself. The failure is carried so a cleanup that names no profile can refuse on it.
        _environment.PlantSolution("App.sln");
        DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Unparseable());

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.CleanupProfile.ShouldBeNull();
        config.SettingsPath.ShouldNotBeNull(); // jb reads the file itself and has its own opinion of it
        config.Warnings.ShouldNotBeNull();
        config.CleanupProfileFailure.ShouldNotBeNull();
        config.CleanupProfileFailure.Path.ShouldBe(config.SettingsPath);
        config.Warnings.MissingSettingsPath.ShouldBeNull();
    }

    [Fact]
    public async Task ResolveAsync_JbSettingsPathEnvMissing_WarnsAndFallsThroughToNull()
    {
        _environment.PlantSolution("App.sln");
        string missing = Path.Combine(_environment.CurrentDirectory, "missing.DotSettings");
        _environment.SetVariable("JB_SETTINGS_PATH", missing);

        // A bad settings path never throws.
        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        // The value as set, matching the log line and what the user has to go and fix.
        config.SettingsPath.ShouldBeNull();
        config.Warnings.ShouldBe(new ConfigWarnings(missing));
        config.CleanupProfileFailure.ShouldBeNull();
    }

    [Fact]
    public async Task ResolveAsync_JbSettingsPathEnvMissingButAdjacentSettingsExist_StillWarnsAboutTheEnvPath()
    {
        // A bad env path does not stop the chain, so the run is configured by a file the user did
        // not name. Silently substituting one settings file for another is still worth saying out loud.
        _environment.PlantSolution("App.sln");
        string adjacent = DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Declaring("House: Keep Named Arguments"));
        string missing = Path.Combine(_environment.CurrentDirectory, "missing.DotSettings");
        _environment.SetVariable("JB_SETTINGS_PATH", missing);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SettingsPath.ShouldBe(adjacent);
        config.CleanupProfile.ShouldBe("House: Keep Named Arguments");
        config.Warnings.ShouldNotBeNull();
        config.Warnings.MissingSettingsPath.ShouldBe(missing);
    }

    [Fact]
    public async Task ResolveAsync_EverythingResolvesCleanly_RecordsNoWarnings()
    {
        _environment.PlantSolution("App.sln");
        DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Declaring("House: Keep Named Arguments"));

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        // The ordinary case must stay silent; a banner on every call would train an agent to skip it.
        config.Warnings.ShouldBe(new ConfigWarnings(null));
        config.CleanupProfileFailure.ShouldBeNull();
    }

    // The default profile's lookup below a JB_SETTINGS_PATH file. A file is "none" (well formed, declaring no
    // profile), "broken" (past parsing), or the profile name it declares; null is no file; an env of "adjacent"
    // points the variable at the solution's own settings file.
    [Theory]
    [InlineData("none", "House: Keep Named Arguments", null, "House: Keep Named Arguments", null)]
    [InlineData("Env: Narrow", "House: Keep Named Arguments", null, "Env: Narrow", null)]
    [InlineData("broken", "House: Keep Named Arguments", null, null, "env")]
    [InlineData("none", "broken", null, null, "adjacent")]
    [InlineData("none", null, "House: Keep Named Arguments", "House: Keep Named Arguments", null)]
    [InlineData("none", "none", "House: Keep Named Arguments", null, null)]
    [InlineData("adjacent", "none", "House: Keep Named Arguments", null, null)]
    [InlineData("none", null, null, null, null)]
    public async Task ResolveAsync_JbSettingsPathFile_DefersToTheDiscoveredFileOnlyForAProfileItDoesNotDeclare(
        string env,
        string? adjacent,
        string? shared,
        string? expectedProfile,
        string? expectedFailureAt)
    {
        _environment.PlantSolution("App.sln");
        string? adjacentPath = adjacent is null
            ? null
            : DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, SettingsContent(adjacent));
        if (shared is not null) WriteSharedGlobalSettings(SettingsContent(shared));
        string envPath = env == "adjacent"
            ? adjacentPath.ShouldNotBeNull()
            : SolutionFiles.Plant(_environment.CreateTempDirectory(), "Custom.DotSettings", SettingsContent(env));
        _environment.SetVariable("JB_SETTINGS_PATH", envPath);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        // The file jb is handed never moves: only the profile lookup reads further.
        config.SettingsPath.ShouldBe(envPath);
        config.CleanupProfile.ShouldBe(expectedProfile);
        string? expectedFailurePath = expectedFailureAt switch
        {
            "env" => envPath,
            "adjacent" => adjacentPath,
            _ => null
        };
        string? failurePath = config.CleanupProfileFailure?.Path;
        failurePath.ShouldBe(expectedFailurePath);
    }

    private static string SettingsContent(string kind)
    {
        return kind switch
        {
            "none" => DotSettingsFixtures.SettingSeverity("RedundantCast", "DO_NOT_SHOW"),
            "broken" => DotSettingsFixtures.Unparseable(),
            _ => DotSettingsFixtures.Declaring(kind)
        };
    }

    // A solution filter: jb mounts the settings of the solution the filter names, never a file beside the
    // filter, so the chain follows solution.path. Each filter whose settings are read sits in a directory of its
    // own, so a lookup anchored on the filter would find nothing.

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveAsync_SolutionFilterArgument_ReadsSettingsAndProfileFromTheSolutionItNames(bool absoluteSolutionPath)
    {
        string solution = _environment.PlantSolution("App.sln");
        string adjacent = DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Declaring("House: Keep Named Arguments"));
        string filterDirectory = _environment.CreateTempDirectory();
        string written = absoluteSolutionPath ? solution : Path.GetRelativePath(filterDirectory, solution);
        string filter = SolutionFiles.PlantFilter(filterDirectory, written);

        ResolvedConfig config = await _resolver.ResolveAsync(filter, Ct);

        // The cache identity is the named solution's, while the filter stays what jb is handed and the root
        // files resolve against.
        config.SolutionPath.ShouldBe(solution);
        config.SolutionFilterPath.ShouldBe(filter);
        config.TargetPath.ShouldBe(filter);
        config.SolutionDirectory.ShouldBe(filterDirectory);
        config.SettingsPath.ShouldBe(adjacent);
        config.SettingsPathIsCustomLayer.ShouldBeFalse();
        config.CleanupProfile.ShouldBe("House: Keep Named Arguments");
    }

    [Fact]
    public async Task ResolveAsync_SolutionFilterInJbSolutionPath_ReadsTheProfileFromTheSolutionItNames()
    {
        string solution = _environment.PlantSolution("App.sln");
        DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Declaring("House: Keep Named Arguments"));
        string filter = SolutionFiles.PlantFilter(_environment.CreateTempDirectory(), solution);
        _environment.SetVariable("JB_SOLUTION_PATH", filter);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SolutionPath.ShouldBe(solution);
        config.SolutionFilterPath.ShouldBe(filter);
        config.TargetPath.ShouldBe(filter);
        config.CleanupProfile.ShouldBe("House: Keep Named Arguments");
    }

    [Fact]
    public async Task ResolveAsync_PlainSolution_NamesNoFilterAndTargetsTheSolution()
    {
        string solution = _environment.PlantSolution("App.sln");

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SolutionFilterPath.ShouldBeNull();
        config.TargetPath.ShouldBe(solution);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResolveAsync_WithOrWithoutASolutionFilter_LogsTheSolutionAndWhatItIsRunThrough(bool throughFilter)
    {
        string solution = _environment.PlantSolution("App.sln");
        string filter = SolutionFiles.PlantFilter(_environment.CreateTempDirectory(), solution);
        using CapturingLoggerProvider logs = new();
        ConfigResolver resolver = new(
            new JbLocator(_processRunner, _environment, NullLogger<JbLocator>.Instance),
            _environment,
            Logs.For<ConfigResolver>(logs));

        await resolver.ResolveAsync(throughFilter ? filter : solution, Ct);

        LogEntry line = logs.ShouldHaveSingleLineWith("SolutionSource");
        line.Property("SolutionPath").ShouldBe(solution);
        line.Property("SolutionFilterPath").ShouldBe(throughFilter ? filter : "no solution filter");
    }

    [Fact]
    public async Task ResolveAsync_JbSettingsPathNamesTheFilteredSolutionsDotSettings_IsNotACustomLayer()
    {
        // jb mounts this file itself through the filter, so naming it as --settings would demote every
        // project layer, as it would for the solution passed directly.
        string solution = _environment.PlantSolution("App.sln");
        string adjacent = DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, string.Empty);
        _environment.SetVariable("JB_SETTINGS_PATH", adjacent);
        string filter = SolutionFiles.PlantFilter(_environment.CreateTempDirectory(), solution);

        ResolvedConfig config = await _resolver.ResolveAsync(filter, Ct);

        config.SettingsPath.ShouldBe(adjacent);
        config.SettingsPathIsCustomLayer.ShouldBeFalse();
    }

    [Fact]
    public async Task ResolveAsync_SolutionFilterNamesAMissingSolution_ThrowsNamingBoth()
    {
        string filter = SolutionFiles.PlantFilter(_environment.CreateTempDirectory(), "Gone.sln");
        string resolved = Path.Combine(Path.GetDirectoryName(filter)!, "Gone.sln");

        var exception = await Should.ThrowAsync<UserErrorException>(() => _resolver.ResolveAsync(filter, Ct));

        exception.Message.ShouldBe(
            $"The solution filter \"{filter}\" names the solution \"Gone.sln\", which does not exist (resolved to \"{resolved}\").");
    }

    [Fact]
    public async Task ResolveAsync_SolutionFilterNamesAnInvalidPath_ThrowsNamingBoth()
    {
        string filter = SolutionFiles.PlantFilter(_environment.CreateTempDirectory(), "Gone\0.sln");

        var exception = await Should.ThrowAsync<UserErrorException>(() => _resolver.ResolveAsync(filter, Ct));

        Exception rejection = exception.InnerException.ShouldBeAssignableTo<ArgumentException>().ShouldNotBeNull();
        exception.Message.ShouldBe(
            $"The solution filter \"{filter}\" names the solution \"Gone\0.sln\", which is not a valid path: {rejection.Message}");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{ "solution": { "projects": [] } }""")]
    [InlineData("""{ "solution": "App.sln" }""")]
    public async Task ResolveAsync_SolutionFilterWithoutASolutionPath_ThrowsNamingTheFilter(string content)
    {
        string filter = SolutionFiles.Plant(_environment.CreateTempDirectory(), "Broken.slnf", content);

        var exception = await Should.ThrowAsync<UserErrorException>(() => _resolver.ResolveAsync(filter, Ct));

        exception.Message.ShouldStartWith($"The solution filter \"{filter}\" ");
    }

    [Fact]
    public async Task ResolveForCacheResetAsync_SolutionFilterThatIsGone_ResolvesAnyway()
    {
        // A filter with no file names no solution, so its own path is the only identity left to resolve.
        string missing = Path.Combine(_environment.CreateTempDirectory(), "Removed.slnf");

        ResolvedConfig config = await _resolver.ResolveForCacheResetAsync(missing, Ct);

        config.SolutionPath.ShouldBe(missing);
        config.SolutionFilterPath.ShouldBeNull();
    }

    [Fact]
    public async Task ResolveForCacheResetAsync_SolutionFilterThatExists_AddressesTheCacheOfTheSolutionItNames()
    {
        string solution = _environment.PlantSolution("App.sln");
        string filter = SolutionFiles.PlantFilter(_environment.CreateTempDirectory(), solution);

        ResolvedConfig config = await _resolver.ResolveForCacheResetAsync(filter, Ct);

        config.SolutionPath.ShouldBe(solution);
        config.SolutionFilterPath.ShouldBe(filter);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{ "solution": { "path": "Gone.sln", "projects": [] } }""")]
    // JSON that parses, holding an escaped half of a surrogate pair, which fails only when the string is read.
    [InlineData("""{ "solution": { "path": "\uD800.sln", "projects": [] } }""")]
    public async Task ResolveForCacheResetAsync_SolutionFilterThatCannotBeFollowed_FailsNamingTheFilter(string content)
    {
        // Resolved anyway, the reset would look under the filter's own path and report nothing to drop for a
        // cache that is there.
        string filter = SolutionFiles.Plant(_environment.CreateTempDirectory(), "Broken.slnf", content);

        var exception = await Should.ThrowAsync<UserErrorException>(() => _resolver.ResolveForCacheResetAsync(filter, Ct));

        exception.Message.ShouldStartWith($"The solution filter \"{filter}\" ");
    }

    [Fact]
    public async Task ResolveAsync_SolutionFilterBesideASolution_IsNotDiscovered()
    {
        // A filter is a view of a solution, not a second one, so it must not make discovery ambiguous.
        string solution = _environment.PlantSolution("App.slnx");
        SolutionFiles.PlantFilter(_environment.CurrentDirectory, solution);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.SolutionPath.ShouldBe(solution);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")] // empty is treated as unset, not as the current directory
    public async Task ResolveAsync_JbCacheHomeUnsetOrEmpty_DefaultsToDotJbCacheUnderHome(string? value)
    {
        _environment.PlantSolution("App.sln");
        _environment.SetVariable("JB_CACHE_HOME", value);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.CacheHome.ShouldBe(Path.Combine(_environment.HomeDirectory, ".jb-cache"));
    }

    [Fact]
    public async Task ResolveAsync_JbCacheHomeEnvSet_UsesIt()
    {
        _environment.PlantSolution("App.sln");
        string cache = _environment.CreateTempDirectory();
        _environment.SetVariable("JB_CACHE_HOME", cache);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.CacheHome.ShouldBe(cache);
    }

    [Fact]
    public async Task ResolveAsync_JbCacheHomeEnvRelative_IsAnchoredUnderCurrentDirectory()
    {
        _environment.PlantSolution("App.sln");
        _environment.SetVariable("JB_CACHE_HOME", "relative-cache");

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.CacheHome.ShouldBe(Path.Combine(_environment.CurrentDirectory, "relative-cache"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative-home")]
    public async Task ResolveAsync_NoAbsoluteHomeAndNoJbCacheHome_RefusesNamingTheVariable(string home)
    {
        // A default built on such a home would be a relative path, and the cache, with every delete a reset
        // makes in it, would land under the working directory.
        _environment.PlantSolution("App.sln");
        _environment.HomeDirectory = home;

        var exception = await Should.ThrowAsync<UserErrorException>(() => _resolver.ResolveAsync(null, Ct));

        exception.Message.ShouldBe(
            "No home directory found, so the ReSharper cache has no default location.\n"
            + "Set the JB_CACHE_HOME environment variable to the directory the cache should use.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative-home")]
    public void ResolveCacheHome_NoAbsoluteHomeAndNoJbCacheHome_IsNull(string home)
    {
        // The startup line and the reclaim step read this without a config, and neither may fail on it.
        _environment.HomeDirectory = home;

        _resolver.ResolveCacheHome().ShouldBeNull();
    }

    [Fact]
    public async Task ResolveAsync_NoAbsoluteHomeButJbCacheHomeSet_UsesTheVariable()
    {
        _environment.PlantSolution("App.sln");
        _environment.HomeDirectory = string.Empty;
        string cache = _environment.CreateTempDirectory();
        _environment.SetVariable("JB_CACHE_HOME", cache);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.CacheHome.ShouldBe(cache);
    }

    [Fact]
    public async Task ResolveAsync_ProbedJbReportsAVersion_CarriesItOnTheConfig()
    {
        // The probe already parses it, and a run stamps it into the warm marker, so a cache another
        // build wrote can be told from one this build can resume.
        _environment.PlantSolution("App.sln");

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.JbVersion.ShouldBe(JbStubs.Version);
    }

    [Fact]
    public async Task ResolveAsync_JbExtensionsEmptyString_ResolvesToNull()
    {
        _environment.PlantSolution("App.sln");
        _environment.SetVariable("JB_EXTENSIONS", string.Empty);

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.Extensions.ShouldBeNull();
    }

    [Fact]
    public async Task ResolveAsync_JbExtensionsAndSourceSet_UsesValues()
    {
        _environment.PlantSolution("App.sln");
        _environment.SetVariable("JB_EXTENSIONS", "Foo.Plugin;Bar.Plugin");
        _environment.SetVariable("JB_EXTENSION_SOURCE", "https://example.test/nuget");

        ResolvedConfig config = await _resolver.ResolveAsync(null, Ct);

        config.Extensions.ShouldBe("Foo.Plugin;Bar.Plugin");
        config.ExtensionSource.ShouldBe("https://example.test/nuget");
    }

    [Fact]
    public async Task ResolveAsync_SettingsWrittenAfterAnEarlierResolve_AreSeenOnTheNextCall()
    {
        // The reason the resolver holds no cache. An agent that declares a cleanup profile
        // mid-session, as the configuration guide tells it to, must not keep getting Full Cleanup, the rewrite
        // the profile was defined to prevent, until the client restarts the server.
        _environment.PlantSolution("App.sln");
        ResolvedConfig before = await _resolver.ResolveAsync(null, Ct);
        before.CleanupProfile.ShouldBeNull();

        string adjacent = DotSettingsFixtures.PlantBeside(_environment.CurrentDirectory, DotSettingsFixtures.Declaring("House: Keep Named Arguments"));

        ResolvedConfig after = await _resolver.ResolveAsync(null, Ct);

        after.CleanupProfile.ShouldBe("House: Keep Named Arguments");
        after.SettingsPath.ShouldBe(adjacent);
    }

    [Fact]
    public async Task ResolveAsync_CalledRepeatedly_ProbesJbOnlyOnce()
    {
        // Resolving fresh every call must not mean re-probing jb. That probe is the one expensive
        // step, and JbLocator caches it until jb's files change; the rest is a directory enumeration and a
        // small XML read.
        _environment.PlantSolution("App.sln");

        await _resolver.ResolveAsync(null, Ct);
        await _resolver.ResolveAsync(null, Ct);
        await _resolver.ResolveAsync(null, Ct);

        await _processRunner.Received(1).AnyRunOf("jb");
    }

    [Fact]
    public async Task ResolveAsync_DifferentCurrentDirectory_ResolvesTheOtherSolution()
    {
        string firstSolution = _environment.PlantSolution("First.sln");
        ResolvedConfig first = await _resolver.ResolveAsync(null, Ct);

        string secondSolution = _environment.CreateCheckout("Second.sln");
        _environment.CurrentDirectory = Path.GetDirectoryName(secondSolution)!;

        ResolvedConfig second = await _resolver.ResolveAsync(null, Ct);

        first.SolutionPath.ShouldBe(firstSolution);
        second.SolutionPath.ShouldBe(secondSolution);
    }

    private string WriteSharedGlobalSettings(string content = "")
    {
        return SolutionFiles.Plant(ExpectedSharedSettingsDirectory(), "GlobalSettingsStorage.DotSettings", content);
    }

    private string ExpectedSharedSettingsDirectory()
    {
        string home = _environment.HomeDirectory;

        if (OperatingSystem.IsWindows())
        {
            string appData = _environment.GetVariable("APPDATA") ?? Path.Combine(home, "AppData", "Roaming");
            return Path.Combine(appData, "JetBrains", "Shared", "vAny");
        }

        if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "Application Support", "JetBrains", "Shared", "vAny");

        return Path.Combine(home, ".local", "share", "JetBrains", "Shared", "vAny");
    }

    /// <summary>Returns the refusal a server gets that runs in its plugin's own directory.</summary>
    private string PluginDirectoryRefusal()
    {
        return $"The server was started in its plugin's own directory (\"{_environment.CurrentDirectory}\"), not in your project, "
               + "so it cannot discover a solution or resolve a relative path to one.\n"
               + "Pass the absolute path of your .sln or .slnx as solutionPath on every call.";
    }
}