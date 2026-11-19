using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Execution;

/// <summary>
///     Pins <see cref="PathSearch" /> on every platform. Each case arranges the same files everywhere and lets
///     the platform's own rule decide, so no case is gated and neither leg's skip count moves.
/// </summary>
public sealed class PathSearchTests : IDisposable
{
    private readonly FakeEnvironment _environment = new();

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Fact]
    public void Resolve_JbInTwoPathDirectories_ReturnsTheFirstAndSkipsEmptyEntries()
    {
        // A spawn starts the first match, so the first match is the file worth watching. The
        // empty entry is the shape a doubled or trailing separator leaves in a real PATH.
        string first = _environment.CreateTempDirectory();
        string second = _environment.CreateTempDirectory();
        string expected = JbInstalls.PlantJbIn(first);
        JbInstalls.PlantJbIn(second);

        string? resolved = PathSearch.Resolve("jb", PathOf(string.Empty, first, second));

        resolved.ShouldBe(expected);
    }

    [Fact]
    public void Resolve_AFileTheSpawnCouldNotStart_IsPassedOverForTheNextEntry()
    {
        // A bare file called jb, which each platform refuses for its own reason: Windows looks for
        // jb.exe, and elsewhere a file with no execute bit cannot be exec'd.
        string unstartable = _environment.CreateTempDirectory();
        File.WriteAllText(Path.Combine(unstartable, "jb"), "jb");
        string startable = _environment.CreateTempDirectory();
        string expected = JbInstalls.PlantJbIn(startable);

        string? resolved = PathSearch.Resolve("jb", PathOf(unstartable, startable));

        resolved.ShouldBe(expected);
    }

    [Fact]
    public void Resolve_NameWithADirectory_IsThatFileWithoutSearchingPath()
    {
        string jb = JbInstalls.PlantJbIn(_environment.CreateTempDirectory());

        string? resolved = PathSearch.Resolve(jb, null);

        resolved.ShouldBe(jb);
    }

    [Fact]
    public void Resolve_NameWithADirectoryNamingNothingToStart_ReturnsNull()
    {
        // A bare file called jb, which no platform starts, named by its path this time.
        string plain = Path.Combine(_environment.CreateTempDirectory(), "jb");
        File.WriteAllText(plain, "jb");

        string? resolved = PathSearch.Resolve(plain, null);

        resolved.ShouldBeNull();
    }

    [Fact]
    public void Resolve_NoMatchOnPath_ReturnsNull()
    {
        string? resolved = PathSearch.Resolve("jb", _environment.CreateTempDirectory());

        resolved.ShouldBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Resolve_NoPathToSearch_ReturnsNull(string? pathVariable)
    {
        string? resolved = PathSearch.Resolve("jb", pathVariable);

        resolved.ShouldBeNull();
    }

    private static string PathOf(params string[] directories)
    {
        return string.Join(Path.PathSeparator, directories);
    }
}