using System.Text.Json;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Documentation;

/// <summary>
///     Pins the command that starts the server, in each manifest that fetches it from NuGet, to
///     <c>dotnet dnx</c>, and the directory a plugin host starts it in.
/// </summary>
/// <remarks>
///     The <c>dnx</c> script the .NET SDK installs beside <c>dotnet</c> is the other spelling of that command,
///     and a launcher cannot rely on it. Homebrew's <c>dotnet</c> formula and Arch Linux's <c>dotnet-host</c>
///     package put <c>dotnet</c> on <c>PATH</c> without it (read 2026-12-27), and on Windows it is
///     <c>dnx.cmd</c>, which a host that starts a bare command name without a shell does not find.
/// </remarks>
public sealed class LauncherCommandTests
{
    /// <summary>The command and the first argument a launcher declares.</summary>
    private const string DotnetDnx = "dotnet dnx";

    /// <summary>Stands in for a command or a first argument that a launcher does not declare.</summary>
    private const string Undeclared = "(undeclared)";

    [Theory]
    [MemberData(nameof(VersionSiteTests.NuGetLaunchers), MemberType = typeof(VersionSiteTests))]
    public void NuGetLauncher_StartsTheServerWithDotnetDnx(string manifestPath)
    {
        JsonElement servers = RepoManifest.Read(manifestPath, "/mcpServers");

        IEnumerable<string> everyLaunch = servers.EnumerateObject().Select(CommandAndFirstArgument);
        string launches = string.Join(", ", everyLaunch);

        launches.ShouldBe(
            DotnetDnx,
            $"{manifestPath} must declare one server, started with '{DotnetDnx}'. The dnx script is not on "
            + "PATH on every install that has dotnet, and not every MCP host can start a .cmd script on "
            + "Windows, so a launcher that names the script does not start there.");
    }

    // The floor is spelled here rather than read from the root global.json, so raising the build's pin does not
    // raise the SDK the install documents ask a plugin user for.
    [Fact]
    public void AgentPluginLauncher_RunsUnderAGlobalJsonThatAcceptsANewerSdk()
    {
        string? workingDirectory = RepoManifest.ReadString("mcp.json", "/mcpServers/resharper/cwd");
        string? version = RepoManifest.ReadString("launch/global.json", "/sdk/version");
        string? rollForward = RepoManifest.ReadString("launch/global.json", "/sdk/rollForward");

        $"{workingDirectory}: {version}, {rollForward}".ShouldBe(
            "./launch: 10.0.100, latestMajor",
            "mcp.json must start the server in ./launch, under a global.json that accepts SDK 10.0.100 or later. "
            + "A plugin host otherwise starts it in a copy of this repository, where the root global.json pins the "
            + "build to SDK 10 and 'dotnet dnx' fails on a machine with only a newer SDK.");
    }

    private static string CommandAndFirstArgument(JsonProperty server)
    {
        string command = server.Value.TryGetProperty("command", out JsonElement declaredCommand)
            ? declaredCommand.ToString()
            : Undeclared;
        string firstArgument = server.Value.TryGetProperty("args", out JsonElement arguments)
            ? arguments.EnumerateArray().Select(argument => argument.ToString()).FirstOrDefault(Undeclared)
            : Undeclared;

        return $"{command} {firstArgument}";
    }
}