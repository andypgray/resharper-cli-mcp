using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Execution;

/// <summary>
///     Pins the evidence <see cref="GoneCheckoutProof" /> needs before it calls a checkout gone, one decline
///     at a time, since a cache is deleted unasked on that verdict alone.
/// </summary>
/// <remarks>
///     Each decline is arranged from the one shape that is gone, a solution directory missing from a parent
///     that lists something else, with a single fact changed, and asserted as the exact verdict, so a row
///     cannot pass on some other decline.
/// </remarks>
public sealed class GoneCheckoutProofTests : IDisposable
{
    private static readonly TimeSpan Aged = GoneCheckoutProof.Grace + TimeSpan.FromMinutes(1);

    private readonly string _cacheHome;
    private readonly FakeEnvironment _environment = new();

    /// <summary>The directory the checkouts sit in, holding one directory that is still there.</summary>
    private readonly string _parent;

    public GoneCheckoutProofTests()
    {
        _cacheHome = _environment.CreateTempDirectory();
        _parent = _environment.CreateTempDirectory();
        Directory.CreateDirectory(Path.Combine(_parent, "kept"));
    }

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Fact]
    public void Evaluate_SolutionDirectoryMissingFromAParentThatListsOthers_IsGone()
    {
        Evaluate(Path.Combine(_parent, "gone", "App.sln")).ShouldBe(GoneCheckoutVerdict.Gone);
    }

    [Fact]
    public void Evaluate_SeveralDirectoriesMissing_ReadsTheNearestOneThatSurvives()
    {
        // A worktree directory removed with the folders above the solution: the listing that counts
        // is the first directory that still exists, however far up it is.
        string solutionPath = Path.Combine(_parent, "gone", "src", "App.sln");

        Evaluate(solutionPath).ShouldBe(GoneCheckoutVerdict.Gone);
    }

    [Fact]
    public void Evaluate_MarkerRecordingNoPath_Declines()
    {
        GoneCheckoutProof.Evaluate(null, "0123456789abcdef", _cacheHome, Aged).ShouldBe(GoneCheckoutVerdict.NoPathRecorded);
    }

    [Theory]
    [InlineData("App.sln")]
    [InlineData("repo/App.sln")]
    public void Evaluate_RelativePath_Declines(string recordedPath)
    {
        // A relative path would resolve against this process's working directory, which the run that
        // recorded it never named.
        Evaluate(recordedPath).ShouldBe(GoneCheckoutVerdict.PathNotFullyQualified);
    }

    [Fact]
    public void Evaluate_PathWrittenOnAnotherOperatingSystem_Declines()
    {
        // A cache home shared with a container or the other half of a dual boot. The path is
        // absolute where it was written and names nothing here.
        string recordedPath = OperatingSystem.IsWindows() ? "/repo/App.sln" : @"C:\repo\App.sln";

        Evaluate(recordedPath).ShouldBe(GoneCheckoutVerdict.PathNotFullyQualified);
    }

    [Fact]
    public void Evaluate_PathThatDoesNotDeriveTheMarkersKey_Declines()
    {
        // A marker file holding another path's content. The key in the file name is what ties the
        // lease, the sidecars and the generations to one path, so a path that derives a different key is not
        // this marker's to speak for.
        string recordedPath = Path.Combine(_parent, "gone", "App.sln");
        string keyOfAnotherPath = JbSidecar.ComputeKey(Path.Combine(_parent, "other", "App.sln"), _cacheHome);

        GoneCheckoutProof.Evaluate(recordedPath, keyOfAnotherPath, _cacheHome, Aged).ShouldBe(GoneCheckoutVerdict.KeyMismatch);
    }

    [Fact]
    public void Evaluate_PathNoPathApiAccepts_DeclinesRatherThanThrowing()
    {
        // Marker content is whatever is in the file. A path that derives no key matches none.
        string recordedPath = Path.Combine(_parent, "go\0ne", "App.sln");

        GoneCheckoutProof.Evaluate(recordedPath, "0123456789abcdef", _cacheHome, Aged).ShouldBe(GoneCheckoutVerdict.KeyMismatch);
    }

    [Fact]
    public void Evaluate_MarkerStampedWithinTheGrace_Declines()
    {
        Evaluate(Path.Combine(_parent, "gone", "App.sln"), GoneCheckoutProof.Grace - TimeSpan.FromMinutes(1))
            .ShouldBe(GoneCheckoutVerdict.MarkerWithinGrace);
    }

    [Fact]
    public void Evaluate_MarkerExactlyAsOldAsTheGrace_IsOldEnough()
    {
        Evaluate(Path.Combine(_parent, "gone", "App.sln"), GoneCheckoutProof.Grace).ShouldBe(GoneCheckoutVerdict.Gone);
    }

    [Fact]
    public void Evaluate_MarkerDatedInTheFuture_Declines()
    {
        // A moved clock, or a cache home copied between machines. Its age says nothing about when
        // the checkout was last used.
        string solutionPath = Path.Combine(_parent, "gone", "App.sln");
        string key = JbSidecar.ComputeKey(solutionPath, _cacheHome);

        GoneCheckoutProof.Evaluate(solutionPath, key, _cacheHome, TimeSpan.FromMinutes(-1)).ShouldBe(GoneCheckoutVerdict.MarkerDateUnusable);
    }

    [Fact]
    public void Evaluate_MarkerWhoseAgeCannotBeRead_Declines()
    {
        string solutionPath = Path.Combine(_parent, "gone", "App.sln");
        string key = JbSidecar.ComputeKey(solutionPath, _cacheHome);

        GoneCheckoutProof.Evaluate(solutionPath, key, _cacheHome, null).ShouldBe(GoneCheckoutVerdict.MarkerDateUnusable);
    }

    [Fact]
    public void Evaluate_SolutionFileStillThere_Declines()
    {
        string solutionPath = SolutionFiles.Plant(_parent, Path.Combine("live", "App.sln"));

        Evaluate(solutionPath).ShouldBe(GoneCheckoutVerdict.SolutionFilePresent);
    }

    [Fact]
    public void Evaluate_SolutionFileMissingFromADirectoryStillThere_Declines()
    {
        // A checkout whose solution was renamed or moved. Its cache is stale, and a caller that
        // names the old path can reset it, but the checkout is not gone.
        Directory.CreateDirectory(Path.Combine(_parent, "moved"));

        Evaluate(Path.Combine(_parent, "moved", "App.sln")).ShouldBe(GoneCheckoutVerdict.SolutionDirectoryPresent);
    }

    [Fact]
    public void ScreenOut_SolutionFileMissingFromADirectoryStillThere_LeavesItToTheFullProof()
    {
        // The screen decides only whether a lease is worth taking, on the marker and one stat. The
        // directory and the listing belong to the evaluation made under the lease.
        Directory.CreateDirectory(Path.Combine(_parent, "moved"));
        string solutionPath = Path.Combine(_parent, "moved", "App.sln");
        string key = JbSidecar.ComputeKey(solutionPath, _cacheHome);

        GoneCheckoutProof.ScreenOut(solutionPath, key, _cacheHome, Aged).ShouldBeNull();
    }

    [Fact]
    public void Evaluate_SurvivingAncestorThatListsNothing_Declines()
    {
        // What a mount point looks like with nothing mounted on it: the directory is there and empty,
        // and everything that was under it reads as absent.
        string emptyParent = _environment.CreateTempDirectory();

        Evaluate(Path.Combine(emptyParent, "gone", "App.sln")).ShouldBe(GoneCheckoutVerdict.AncestorEmpty);
    }

    [Fact]
    public void Evaluate_ListingNamesTheMissingDirectoryInAnotherCase_Declines()
    {
        // An entry with the missing directory's name that is not a directory a stat can open, spelt
        // in another case. jb hashes the lower-cased path, so on a case-sensitive filesystem a checkout under
        // the other spelling shares this path's generation; the listing is compared without regard to case so
        // that one of the pair being absent never reads as both. Several levels down, so the name compared is
        // the first missing one and not the solution's own directory.
        File.WriteAllText(Path.Combine(_parent, "GONE"), string.Empty);

        Evaluate(Path.Combine(_parent, "gone", "src", "App.sln")).ShouldBe(GoneCheckoutVerdict.ChildListed);
    }

    [Fact]
    public void Evaluate_AnotherSpellingOfAnAncestorLeadsToTheMissingDirectory_Declines()
    {
        // On a case-sensitive filesystem, a live checkout under a directory spelt in another case
        // above the first missing one. jb hashes the lower-cased path, so the live checkout and the gone one
        // share a cache generation, and the spelling that differs is not the one the nearest surviving
        // ancestor's listing can show.
        Assert.SkipUnless(IsCaseSensitive(_parent), "Two spellings of one directory name need a case-sensitive filesystem.");
        Directory.CreateDirectory(Path.Combine(_parent, "repo", "kept"));
        Directory.CreateDirectory(Path.Combine(_parent, "Repo", "wt"));

        Evaluate(Path.Combine(_parent, "repo", "wt", "App.sln")).ShouldBe(GoneCheckoutVerdict.ChildListed);
    }

    [Fact]
    public void Evaluate_AnEntryUnderAnotherSpellingThatCannotBeFollowed_Declines()
    {
        // A link under the other spelling whose target is not there, as a mount that is not mounted
        // leaves it: a stat reads it as no directory, and what it points at could be a live checkout sharing
        // this path's generation.
        Assert.SkipUnless(IsCaseSensitive(_parent), "Two spellings of one directory name need a case-sensitive filesystem.");
        Directory.CreateDirectory(Path.Combine(_parent, "repo", "kept"));
        File.CreateSymbolicLink(Path.Combine(_parent, "Repo"), Path.Combine(_parent, "unmounted"));

        Evaluate(Path.Combine(_parent, "repo", "wt", "App.sln")).ShouldBe(GoneCheckoutVerdict.ChildListed);
    }

    [Fact]
    public void Evaluate_DirectoryAboveTheNearestSurvivingAncestorThatCannotBeListed_Declines()
    {
        // The nearest surviving ancestor lists fine, and a directory above it does not. Another
        // spelling of the path could pass through that directory, so its listing is evidence the proof needs.
        Assert.SkipWhen(
            !OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess,
            "A privileged process lists a directory whatever its mode.");
        Directory.CreateDirectory(Path.Combine(_parent, "repo", "kept"));
        using IDisposable unlistable = DeniedAccess.ToListing(_parent);

        Evaluate(Path.Combine(_parent, "repo", "gone", "App.sln")).ShouldBe(GoneCheckoutVerdict.AncestorUnreadable);
    }

    [Fact]
    public void Evaluate_SurvivingAncestorThatCannotBeListed_Declines()
    {
        // A directory this process may not read. A stat of anything under it fails the way a stat of
        // something absent does, which is why the proof is the listing.
        Assert.SkipWhen(
            !OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess,
            "A privileged process lists a directory whatever its mode.");
        using IDisposable unlistable = DeniedAccess.ToListing(_parent);

        Evaluate(Path.Combine(_parent, "gone", "App.sln")).ShouldBe(GoneCheckoutVerdict.AncestorUnreadable);
    }

    [Fact]
    public void Evaluate_NoAncestorSurvives_Declines()
    {
        // A drive that is not mounted: nothing above the solution exists, so there is no listing to
        // read absence from.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows has a root that can be absent; elsewhere / always exists.");
        HashSet<char> mounted = DriveInfo.GetDrives().Select(drive => char.ToUpperInvariant(drive.Name[0])).ToHashSet();
        char unmounted = "ZYXWVUTSRQPONMLKJIHGFED".FirstOrDefault(letter => !mounted.Contains(letter));
        Assert.SkipWhen(unmounted == default, "Every drive letter is mounted.");

        Evaluate($@"{unmounted}:\gone\App.sln").ShouldBe(GoneCheckoutVerdict.NoSurvivingAncestor);
    }

    [Theory]
    // A macOS volume mounted at /Volumes/<name>, the checkout inside it.
    [InlineData(1, "other", "usb/repo/App.sln")]
    // The same volume with the solution at its top.
    [InlineData(1, "other", "usb/App.sln")]
    // A Linux desktop's /run/media/<user>/<label>, another volume of the same user mounted beside it.
    [InlineData(2, "user/other", "user/usb/repo/App.sln")]
    // The same layout with the user's directory gone too, only another user's volume mounted.
    [InlineData(2, "other", "user/usb/repo/App.sln")]
    public void Evaluate_FirstMissingDirectoryIsWhereAVolumeMounts_DeclinesAsNotMounted(
        int mountDepth,
        string present,
        string solution)
    {
        string volumes = Path.Combine(_parent, "volumes");
        Directory.CreateDirectory(Under(volumes, present));

        Evaluate(Under(volumes, solution), volumeRoots: [new VolumeRoot(volumes, mountDepth)])
            .ShouldBe(GoneCheckoutVerdict.VolumeNotMounted);
    }

    [Fact]
    public void Evaluate_VolumeRootItselfMissing_DeclinesAsNotMounted()
    {
        string volumes = Path.Combine(_parent, "run", "media");

        Evaluate(Under(volumes, "user/usb/repo/App.sln"), volumeRoots: [new VolumeRoot(volumes, 2)])
            .ShouldBe(GoneCheckoutVerdict.VolumeNotMounted);
    }

    [Fact]
    public void Evaluate_VolumeRootSpelledInAnotherCase_StillDeclines()
    {
        Directory.CreateDirectory(Under(_parent, "volumes/other"));

        Evaluate(Under(_parent, "volumes/usb/repo/App.sln"), volumeRoots: [new VolumeRoot(Path.Combine(_parent, "VOLUMES"), 1)])
            .ShouldBe(GoneCheckoutVerdict.VolumeNotMounted);
    }

    [Fact]
    public void Evaluate_DirectoryMissingBelowAMountedVolume_IsGone()
    {
        // The volume is there and lists something else: the checkout inside it was deleted.
        string volumes = Path.Combine(_parent, "volumes");
        Directory.CreateDirectory(Under(volumes, "usb/other"));

        Evaluate(Under(volumes, "usb/repo/App.sln"), volumeRoots: [new VolumeRoot(volumes, 1)])
            .ShouldBe(GoneCheckoutVerdict.Gone);
    }

    [Fact]
    public void Evaluate_PathOutsideEveryVolumeRoot_IsGone()
    {
        string volumes = Path.Combine(_parent, "volumes");

        Evaluate(Path.Combine(_parent, "gone", "App.sln"), volumeRoots: [new VolumeRoot(volumes, 1)])
            .ShouldBe(GoneCheckoutVerdict.Gone);
    }

    [Fact]
    public void VolumeRoots_NameWhereRemovableVolumesMount()
    {
        GoneCheckoutProof.VolumeRoots.ShouldBe(
            [new VolumeRoot("/Volumes", 1), new VolumeRoot("/media", 2), new VolumeRoot("/run/media", 2)]);
    }

    [Fact]
    public void Evaluate_OffWindows_PathUnderAVolumeRootOfThisSystem_DeclinesWithNoRootsPassed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "No fully qualified Windows path sits under a directory in VolumeRoots.");
        string volumeRoot = OperatingSystem.IsMacOS() ? "/Volumes" : "/run/media";
        string nearest = Directory.Exists(volumeRoot) ? volumeRoot : Path.GetDirectoryName(volumeRoot)!;
        Assert.SkipUnless(
            Directory.EnumerateFileSystemEntries(nearest).Any(),
            $"{nearest} lists nothing here, which declines as an empty ancestor before the volume roots are read.");
        string solutionPath = Path.Combine(
            volumeRoot, Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), "repo", "App.sln");

        Evaluate(solutionPath).ShouldBe(GoneCheckoutVerdict.VolumeNotMounted);
    }

    /// <summary>
    ///     Evaluates the proof for a marker that is this path's own, and old enough where
    ///     <paramref name="markerAge" /> gives no age, so the verdict turns on the path, the filesystem and
    ///     <paramref name="volumeRoots" />.
    /// </summary>
    private GoneCheckoutVerdict Evaluate(
        string solutionPath,
        TimeSpan? markerAge = null,
        IReadOnlyList<VolumeRoot>? volumeRoots = null)
    {
        string key = JbSidecar.ComputeKey(solutionPath, _cacheHome);
        return GoneCheckoutProof.Evaluate(solutionPath, key, _cacheHome, markerAge ?? Aged, volumeRoots);
    }

    /// <summary>Resolves a slash-separated <paramref name="relative" /> path below <paramref name="root" />.</summary>
    private static string Under(string root, string relative)
    {
        return Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>
    ///     Determines whether <paramref name="directory" /> keeps names that differ only in case apart, by
    ///     creating one and looking for it under another spelling.
    /// </summary>
    private static bool IsCaseSensitive(string directory)
    {
        Directory.CreateDirectory(Path.Combine(directory, "case-probe"));
        return !Directory.Exists(Path.Combine(directory, "CASE-PROBE"));
    }
}