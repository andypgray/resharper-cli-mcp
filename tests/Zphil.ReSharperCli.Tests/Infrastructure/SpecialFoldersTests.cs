using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Infrastructure;

namespace Zphil.ReSharperCli.Tests.Infrastructure;

/// <summary>
///     Pins that <see cref="SpecialFolders.PathOf" /> names a folder whose directory is missing.
/// </summary>
public sealed class SpecialFoldersTests
{
    [Fact]
    public void PathOf_AFolderWhoseDirectoryIsMissing_StillAnswersWithItsPath()
    {
        // The machine supplies the case: a folder the platform has a path for and no directory at.
        Environment.SpecialFolder[] missing = Enum.GetValues<Environment.SpecialFolder>()
            .Where(folder => PlatformPath(folder) is { Length: > 0 } path && !Directory.Exists(path))
            .ToArray();
        Assert.SkipWhen(missing.Length == 0, "Every special folder this platform has a path for exists on this machine.");
        Environment.SpecialFolder folder = missing[0];

        SpecialFolders.PathOf(folder).ShouldBe(PlatformPath(folder));
    }

    private static string PlatformPath(Environment.SpecialFolder folder)
    {
        return Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
    }
}