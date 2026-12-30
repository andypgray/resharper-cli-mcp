using System.Text.Json;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Documentation;

/// <summary>
///     Pins every file that names the release version to the csproj <c>&lt;Version&gt;</c>, the single number
///     behind them all.
/// </summary>
/// <remarks>
///     <c>release.yml</c> re-checks the same set when a tag is pushed, so a site that has drifted fails here
///     rather than at the release. A dnx pin and its manifest <c>version</c> move together: the pin decides what
///     a new install runs, and only a changed manifest <c>version</c> carries the pin to an existing one.
/// </remarks>
public sealed class VersionSiteTests
{
    private const string PackageId = "Zphil.ReSharperCli";
    private const string PinPrefix = $"{PackageId}@";

    private const string RegistryRationale =
        "mcp-publisher publishes this file as-is, so a field that does not follow the csproj <Version> "
        + "registers a version that is not this release. release.yml fails the tag when they disagree.";

    private const string PluginRationale =
        "Claude Code ships an installed plugin an update only when the manifest version changes, so a "
        + "version that does not follow the csproj <Version> strands existing installs on an older pin.";

    private const string GeminiRationale =
        "gemini-extension.json declares the extension's own version, which is what the gallery and the "
        + "CLI report for an installed extension. One that does not follow the csproj <Version> names a "
        + "release this is not.";

    private const string CursorRationale =
        "cursor.directory's importer substitutes \"1.0.0\" when a manifest declares no version, so this "
        + "field is the only thing standing between the listing and a version this project has not shipped "
        + "since its first release. A stale one is the same defect, quieter.";

    private const string AgentPluginRationale =
        "Codex reports the root manifest's version for an installed plugin and names its cache directory after "
        + "it, and reads a manifest that declares none as 1.0.0. One that does not follow the csproj <Version> "
        + "names a release this is not.";

    private const string McpbRationale =
        "The bundle's own version is what Claude Desktop reports for an installed extension and what it "
        + "compares a newer download against, and mcpb/pack.sh names the archive from the csproj. A field "
        + "that does not follow the csproj <Version> ships a file called one version declaring another.";

    /// <summary>Gets each manifest that starts the server by fetching it from NuGet.</summary>
    /// <remarks>The Claude Desktop bundle's manifest is not one: it starts the server it carries.</remarks>
    public static TheoryData<string> NuGetLaunchers => new(".claude-plugin/plugin.json", "mcp.json", "gemini-extension.json");

    [Theory]
    [InlineData(".mcp/server.json", "/version", RegistryRationale)]
    [InlineData(".mcp/server.json", "/packages/0/version", RegistryRationale)]
    [InlineData(".claude-plugin/plugin.json", "/version", PluginRationale)]
    [InlineData("plugin.json", "/version", AgentPluginRationale)]
    [InlineData(".cursor-plugin/plugin.json", "/version", CursorRationale)]
    [InlineData("gemini-extension.json", "/version", GeminiRationale)]
    [InlineData("mcpb/manifest.json", "/version", McpbRationale)]
    public void ManifestVersionField_MatchesTheCsprojVersion(string manifestPath, string jsonPointer, string because)
    {
        string declaredVersion = ShouldDeclareCsprojVersion();

        string? version = RepoManifest.ReadString(manifestPath, jsonPointer);

        version.ShouldBe(declaredVersion, because);
    }

    [Theory]
    [MemberData(nameof(NuGetLaunchers))]
    public void DnxLauncher_PinsThePackageToTheCsprojVersion(string manifestPath)
    {
        string declaredVersion = ShouldDeclareCsprojVersion();
        JsonElement servers = RepoManifest.Read(manifestPath, "/mcpServers");

        string? pinnedArgument = LauncherArguments(servers)
            .FirstOrDefault(argument => argument.StartsWith(PinPrefix, StringComparison.Ordinal));

        string pin = pinnedArgument.ShouldNotBeNull(
            $"{manifestPath} must name the package as '{PinPrefix}<version>' in a launcher's args. A bare "
            + $"'{PackageId}' resolves whatever NuGet holds at launch time, so the commit a user installs "
            + "from stops determining the server code.");
        pin[PinPrefix.Length..].ShouldBe(
            declaredVersion,
            $"The dnx pin in {manifestPath} is a version site: it rolls with the csproj <Version>, and "
            + "release.yml fails the tag when it has not.");
    }

    /// <summary>
    ///     Asserts the csproj declares a <c>&lt;Version&gt;</c>, the one number every site here is measured
    ///     against, and returns it.
    /// </summary>
    private static string ShouldDeclareCsprojVersion()
    {
        return ProductCsprojAssertions.ShouldDeclareCsprojElement(
            "Version", "The csproj must declare a <Version> for the version sites to agree with.");
    }

    /// <summary>Returns every string in every server's <c>args</c> array.</summary>
    /// <remarks>
    ///     Enumerating the servers rather than naming the <c>resharper</c> key means renaming that key cannot make
    ///     the assertions above vacuous.
    /// </remarks>
    private static IEnumerable<string> LauncherArguments(JsonElement servers)
    {
        foreach (JsonProperty server in servers.EnumerateObject())
        {
            if (!server.Value.TryGetProperty("args", out JsonElement arguments))
                continue;

            foreach (JsonElement argument in arguments.EnumerateArray())
                if (argument.GetString() is { } text)
                    yield return text;
        }
    }
}