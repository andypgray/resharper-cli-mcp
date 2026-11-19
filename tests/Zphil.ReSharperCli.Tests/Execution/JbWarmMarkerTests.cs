using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Execution;

/// <summary>
///     Pins the failure direction of each <see cref="JbWarmMarker" /> reader, which is one-sided per reader and
///     not the same for all of them.
/// </summary>
/// <remarks>
///     The hints (freshness, generation name and <c>jb</c> build) must read as "not warm", "no name" and "not
///     this build" whatever goes wrong, so they can permit a redundant pre-warm or a skipped copy but never
///     suppress one forever or point at the wrong directory. <see cref="JbWarmMarker.Exists" /> must read as
///     "protected", because its caller's only use for the other answer is to delete. That a marker bug cannot
///     clobber the lock file beside it is the sidecar scheme's guarantee, pinned in
///     <see cref="JbSidecarTests" />.
/// </remarks>
public sealed class JbWarmMarkerTests : IDisposable
{
    private const string SolutionPath = "/repo/App.sln";

    private static readonly TimeSpan OneHour = TimeSpan.FromHours(1);

    private readonly string _cacheHome;
    private readonly FakeEnvironment _environment = new();

    public JbWarmMarkerTests()
    {
        _cacheHome = _environment.CreateTempDirectory();
    }

    public static bool OnWindows => OperatingSystem.IsWindows();

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Fact]
    public void IsFreshWithin_NoMarkerAtAll_ReportsStale()
    {
        // Assert
        JbWarmMarker.IsFreshWithin(SolutionPath, _cacheHome, OneHour, NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public void IsFreshWithin_JustStamped_ReportsFresh()
    {
        // Act
        JbWarmMarker.Stamp(SolutionPath, _cacheHome, NullLogger.Instance);

        // Assert — IsFreshWithin reads the mtime alone, so a marker that names no generation is still a fresh one.
        JbWarmMarker.IsFreshWithin(SolutionPath, _cacheHome, OneHour, NullLogger.Instance).ShouldBeTrue();
    }

    [Fact]
    public void Stamp_WithTheSolutionsGenerationOnDisk_RecordsWhichDirectoryItWarmed()
    {
        // Arrange — the marker's file name is a one-way key, so a solution that wants to know what another
        // solution left warm can only learn it from the content. This is where that content comes from.
        string generation = CacheHomes.PlantGenerationFor(_cacheHome, SolutionPath);

        // Act
        StampOutcome outcome = JbWarmMarker.Stamp(SolutionPath, _cacheHome, NullLogger.Instance);

        // Assert
        outcome.ShouldBe(StampOutcome.NamedGeneration);
        JbWarmMarker.TryReadMarker(JbWarmMarker.PathFor(SolutionPath, _cacheHome), _cacheHome, NullLogger.Instance).GenerationName
            .ShouldBe(Path.GetFileName(generation));
    }

    [Fact]
    public void Stamp_SolutionWithAForkedGeneration_RecordsTheOneWrittenMostRecently()
    {
        // Arrange — a concurrent jb forks ".01" off the same hash, and both are this solution's. The one the
        // run that just succeeded used is the one it has only just closed, and the ordinal-latest name is aged
        // here on purpose so a name-ordered pick would fail.
        string first = CacheHomes.PlantGenerationFor(_cacheHome, SolutionPath);
        string fork = CacheHomes.PlantFork(_cacheHome, first);
        Directory.SetLastWriteTimeUtc(fork, DateTime.UtcNow - TimeSpan.FromHours(2));
        Directory.SetLastWriteTimeUtc(first, DateTime.UtcNow);

        // Act
        JbWarmMarker.Stamp(SolutionPath, _cacheHome, NullLogger.Instance);

        // Assert
        JbWarmMarker.TryReadMarker(JbWarmMarker.PathFor(SolutionPath, _cacheHome), _cacheHome, NullLogger.Instance).GenerationName
            .ShouldBe(Path.GetFileName(first));
    }

    [Fact]
    public void Stamp_NoDirectoryMatchingTheComputedHash_ReportsNoGenerationMatchedAndRecordsTheBuildButNoName()
    {
        // Arrange — what jb changing its directory naming looks like from here: the run succeeded, and
        // nothing on disk answers to the hash this server computes.
        CacheHomes.PlantGeneration(_cacheHome, "_App.999.00");
        string markerPath = JbWarmMarker.PathFor(SolutionPath, _cacheHome);

        // Act
        StampOutcome outcome = JbWarmMarker.Stamp(SolutionPath, _cacheHome, NullLogger.Instance, "2026.2.1");

        // Assert — the outcome is the only account of why no name was written.
        outcome.ShouldBe(StampOutcome.NoGenerationMatched);

        // Every feature that needs a name is told there is none rather than being handed the nearest-looking
        // directory. That is the self-disable, not a degradation.
        JbWarmMarker.TryReadMarker(markerPath, _cacheHome, NullLogger.Instance).GenerationName.ShouldBeNull();

        // The build is still recorded, because the debounce asks it of every fresh marker: one that named none
        // would read as another build's, and drift would cost a pre-warm at every session start.
        JbWarmMarker.IsFreshWithin(SolutionPath, _cacheHome, OneHour, NullLogger.Instance).ShouldBeTrue();
        JbWarmMarker.TryReadJbVersion(markerPath, NullLogger.Instance).ShouldBe("2026.2.1");
        JbWarmMarker.TryReadMarker(markerPath, _cacheHome, NullLogger.Instance).SolutionPath.ShouldBe(SolutionPath);
    }

    [Fact]
    public void Stamp_WithTheJbBuildThatWroteIt_RecordsItBesideTheGenerationName()
    {
        // Arrange — jb rebuilds a cache another build wrote, so the name alone cannot say what a run against
        // this generation is about to cost. Both facts have to come back off one marker.
        string generation = CacheHomes.PlantGenerationFor(_cacheHome, SolutionPath);

        // Act
        StampOutcome outcome = JbWarmMarker.Stamp(SolutionPath, _cacheHome, NullLogger.Instance, "2026.2.1");

        // Assert — through the content reader and through the build's single-field reader: each has to read its
        // own line of a full marker, since a marker written by this build is read by every other feature here.
        outcome.ShouldBe(StampOutcome.NamedGeneration);
        string markerPath = JbWarmMarker.PathFor(SolutionPath, _cacheHome);
        WarmMarkerContent content = JbWarmMarker.TryReadMarker(markerPath, _cacheHome, NullLogger.Instance);
        content.GenerationName.ShouldBe(Path.GetFileName(generation));
        content.JbVersion.ShouldBe("2026.2.1");
        JbWarmMarker.TryReadJbVersion(markerPath, NullLogger.Instance).ShouldBe("2026.2.1");
    }

    [Fact]
    public void Stamp_RecordsTheSolutionPathOnTheThirdLine()
    {
        // Arrange — the marker's file name is a one-way key, so nothing else in the cache home can say which
        // checkout a generation belongs to. Without the path, a generation left alone by a reset can be listed
        // but not attributed, and nobody can act on it.
        string generation = CacheHomes.PlantGenerationFor(_cacheHome, SolutionPath);

        // Act
        JbWarmMarker.Stamp(SolutionPath, _cacheHome, NullLogger.Instance, "2026.2.1");

        // Assert — positional, one fact per line.
        string markerPath = JbWarmMarker.PathFor(SolutionPath, _cacheHome);
        File.ReadAllText(markerPath).ShouldBe($"{Path.GetFileName(generation)}\n2026.2.1\n{SolutionPath}");
        JbWarmMarker.TryReadMarker(markerPath, _cacheHome, NullLogger.Instance).SolutionPath.ShouldBe(SolutionPath);
    }

    [Fact]
    public void Stamp_WithNoJbBuildKnown_LeavesTheSecondLineEmptyRatherThanDroppingIt()
    {
        // Arrange — the lines are positional, so dropping the build would put the solution path on line two and
        // have every reader of the build read a path. An empty line costs one byte and keeps one parser for
        // every marker this build writes.
        string generation = CacheHomes.PlantGenerationFor(_cacheHome, SolutionPath);

        // Act
        JbWarmMarker.Stamp(SolutionPath, _cacheHome, NullLogger.Instance);

        // Assert — and the build still reads back as null, which is what the empty line has to preserve.
        string markerPath = JbWarmMarker.PathFor(SolutionPath, _cacheHome);
        File.ReadAllText(markerPath).ShouldBe($"{Path.GetFileName(generation)}\n\n{SolutionPath}");
        JbWarmMarker.TryReadJbVersion(markerPath, NullLogger.Instance).ShouldBeNull();
        JbWarmMarker.TryReadMarker(markerPath, _cacheHome, NullLogger.Instance).SolutionPath.ShouldBe(SolutionPath);
    }

    [Fact]
    public void TryReadMarker_TwoLineMarkerFromAnEarlierBuild_ReadsNoPath()
    {
        // Arrange — the name and the build still come back from a two-line marker; only the path is missing,
        // and the next clean run rewrites it.
        string generation = CacheHomes.PlantWarmDonorFromAnEarlierBuild(_cacheHome, SolutionPath, "2026.2.1");
        string markerPath = JbWarmMarker.PathFor(SolutionPath, _cacheHome);

        // Act
        WarmMarkerContent content = JbWarmMarker.TryReadMarker(markerPath, _cacheHome, NullLogger.Instance);

        // Assert
        content.GenerationName.ShouldBe(Path.GetFileName(generation));
        content.JbVersion.ShouldBe("2026.2.1");
        content.SolutionPath.ShouldBeNull();
    }

    [Fact]
    public void FindRecordedSolutionPaths_MapsEachNamedGenerationToItsPath()
    {
        // Arrange — three checkouts sharing a cache home: two markers record the path, one does not.
        string first = _environment.CreateSolutionPath("App.sln");
        string second = _environment.CreateSolutionPath("App.sln");
        string legacy = _environment.CreateSolutionPath("App.sln");
        string firstGeneration = CacheHomes.PlantWarmDonor(_cacheHome, first);
        string secondGeneration = CacheHomes.PlantWarmDonor(_cacheHome, second);
        string legacyGeneration = CacheHomes.PlantWarmDonorFromAnEarlierBuild(_cacheHome, legacy);
        CacheHomes.PlantGeneration(_cacheHome, "_App.999.00"); // on disk, never stamped by a run

        // Act
        Dictionary<string, string?> recorded = JbWarmMarker.FindRecordedSolutionPaths(_cacheHome, NullLogger.Instance);

        // Assert — a marker with no path is present and maps to null, which is a different answer from a
        // generation no successful run ever stamped: that one is absent altogether.
        recorded.ShouldContainKeyAndValue(Path.GetFileName(firstGeneration), first);
        recorded.ShouldContainKeyAndValue(Path.GetFileName(secondGeneration), second);
        recorded.ShouldContainKeyAndValue(Path.GetFileName(legacyGeneration), null);
        recorded.ShouldNotContainKey("_App.999.00");
    }

    [Fact]
    public void FindRecordedSolutionPaths_CacheHomeThatCannotBeRead_IsEmptyRatherThanThrowing()
    {
        // Assert — a report that cannot attribute is still a correct report, and this runs inside a call that
        // has already deleted directories.
        JbWarmMarker.FindRecordedSolutionPaths(CacheHomes.UnaddressableCacheHome(_cacheHome), NullLogger.Instance).ShouldBeEmpty();
    }

    [Fact]
    public void TryReadJbVersion_MarkerThatIsNotThere_IsNullRatherThanThrowing()
    {
        // Assert — no marker at all reads as no build: a cache written by something other than the jb about to
        // run. That is the direction every hint reader fails in.
        JbWarmMarker.TryReadJbVersion(JbWarmMarker.PathFor(SolutionPath, _cacheHome), NullLogger.Instance).ShouldBeNull();
    }

    [Fact]
    public void TryReadMarker_MarkerThatIsNotThere_NamesNoGenerationRatherThanThrowing()
    {
        // Assert — nothing has ever warmed this generation, which is an answer and not a fault.
        JbWarmMarker.TryReadMarker(JbWarmMarker.PathFor(SolutionPath, _cacheHome), _cacheHome, NullLogger.Instance).GenerationName.ShouldBeNull();
    }

    [Fact]
    public void TryReadMarker_GenerationDeletedSinceTheMarkerWasWritten_NamesNoGeneration()
    {
        // Arrange — a cache reset, or jb's own stale-cache collection, between the stamp and the read. The
        // name is still true about the past and useless about now.
        string generation = CacheHomes.PlantGenerationFor(_cacheHome, SolutionPath);
        JbWarmMarker.Stamp(SolutionPath, _cacheHome, NullLogger.Instance);
        Directory.Delete(generation, true);

        // Assert
        JbWarmMarker.TryReadMarker(JbWarmMarker.PathFor(SolutionPath, _cacheHome), _cacheHome, NullLogger.Instance).GenerationName.ShouldBeNull();
    }

    [Theory]
    // A parent or self reference, and a name carrying a path separator: none names a generation directory
    // inside the cache home, and a transplant would copy from wherever it resolves.
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("../_App.999.00")]
    [InlineData("sub/_App.999.00")]
    public void TryReadMarker_ContentThatIsNotABareDirectoryName_IsRefusedAsAGenerationName(string content)
    {
        ShouldRefuseAsAGenerationName(content);
    }

    [Theory(Skip = "Off Windows a backslash and a drive letter are ordinary characters in a bare name.", SkipUnless = nameof(OnWindows))]
    // A backslash separates a path on Windows only.
    [InlineData(@"sub\_App.999.00")]
    // A rooted path ignores the cache home entirely.
    [InlineData(@"C:\Windows")]
    public void TryReadMarker_OnWindows_ContentThatIsNotABareDirectoryName_IsRefusedAsAGenerationName(string content)
    {
        ShouldRefuseAsAGenerationName(content);
    }

    [Fact]
    public void Exists_NoMarker_IsFalse()
    {
        // Assert — no run against this generation has ever succeeded, which is what lets a transplant treat
        // whatever is on disk as the leftovers of one that never finished.
        JbWarmMarker.Exists(SolutionPath, _cacheHome, NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public void Exists_EmptyMarker_IsTrue()
    {
        // Arrange
        CacheHomes.PlantEmptyWarmMarker(_cacheHome, SolutionPath);

        // Assert — existence is the whole statement, so a marker this server cannot read a name out of
        // still protects the cache it was written for.
        JbWarmMarker.Exists(SolutionPath, _cacheHome, NullLogger.Instance).ShouldBeTrue();
    }

    [Fact]
    public void Exists_MarkerNamingAGeneration_IsTrue()
    {
        // Arrange
        CacheHomes.PlantGenerationFor(_cacheHome, SolutionPath);

        // Act
        JbWarmMarker.Stamp(SolutionPath, _cacheHome, NullLogger.Instance);

        // Assert
        JbWarmMarker.Exists(SolutionPath, _cacheHome, NullLogger.Instance).ShouldBeTrue();
    }

    [Fact]
    public void Exists_KeyThatCannotBeDerived_ReportsProtected()
    {
        // Arrange
        string invalid = CacheHomes.UnaddressableCacheHome(_cacheHome);

        // Assert — this one reader fails the opposite way to the rest of the class, and deliberately: a
        // caller only wants a false so it can delete a directory, so an unanswerable question has to read as
        // a cache worth keeping.
        JbWarmMarker.Exists(SolutionPath, invalid, NullLogger.Instance).ShouldBeTrue();
    }

    [Fact]
    public void IsFreshWithin_MarkerOlderThanTheWindow_ReportsStale()
    {
        // Arrange — age the marker rather than the test: no sleeping, and the real window stays pinned.
        JbWarmMarker.Stamp(SolutionPath, _cacheHome, NullLogger.Instance);
        CacheHomes.BackDateWarmMarker(_cacheHome, SolutionPath, TimeSpan.FromHours(2));

        // Assert
        JbWarmMarker.IsFreshWithin(SolutionPath, _cacheHome, OneHour, NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public void IsFreshWithin_FutureDatedMarker_ReportsStale()
    {
        // Arrange — a moved clock, or a cache home copied from another machine. Treating a negative age as
        // "fresh" would suppress pre-warming until the clock caught up, which could be forever.
        JbWarmMarker.Stamp(SolutionPath, _cacheHome, NullLogger.Instance);
        File.SetLastWriteTimeUtc(JbWarmMarker.PathFor(SolutionPath, _cacheHome), DateTime.UtcNow.AddDays(1));

        // Assert
        JbWarmMarker.IsFreshWithin(SolutionPath, _cacheHome, OneHour, NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public void Stamp_CacheHomeThatCannotHoldTheMarker_ReportsNotStampedRatherThanDrift()
    {
        // Arrange — the marker can never be created there. This runs straight after a jb run the user asked
        // for, so throwing here would fail a call that succeeded.
        string blocked = CacheHomes.BlockedCacheHome(_environment);

        // Act
        StampOutcome outcome = Should.NotThrow(() => JbWarmMarker.Stamp(SolutionPath, blocked, NullLogger.Instance));

        // Assert — NotStamped is kept apart from NoGenerationMatched here, because a caller turns the latter into
        // a warning about jb: no directory matched the hash on this cache home either, so an outcome decided
        // above the open would blame jb's naming for a filesystem this machine cannot write to.
        outcome.ShouldBe(StampOutcome.NotStamped);

        // An unwritable marker reads as stale, so the next pre-warm runs rather than being skipped.
        JbWarmMarker.IsFreshWithin(SolutionPath, blocked, OneHour, NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public void IsFreshWithin_PathNoFileApiWillAccept_ReportsStaleInsteadOfThrowing()
    {
        // Arrange
        string invalid = CacheHomes.UnaddressableCacheHome(_cacheHome);

        // Assert — every entry point, including the one a cache reset calls once it has already deleted
        // directories, where throwing would fail a call whose work is done.
        Should.NotThrow(() => JbWarmMarker.Stamp(SolutionPath, invalid, NullLogger.Instance));
        JbWarmMarker.IsFreshWithin(SolutionPath, invalid, OneHour, NullLogger.Instance).ShouldBeFalse();
        Should.NotThrow(() => JbWarmMarker.Clear(SolutionPath, invalid, NullLogger.Instance));
    }

    [Fact]
    public void Stamp_OneGeneration_DoesNotWarmAnother()
    {
        // Arrange — the marker is per cache generation: warming one solution says nothing about the next one in
        // the same cache home.
        JbWarmMarker.Stamp(SolutionPath, _cacheHome, NullLogger.Instance);

        // Assert
        JbWarmMarker.IsFreshWithin("/repo/Other.sln", _cacheHome, OneHour, NullLogger.Instance).ShouldBeFalse();
        JbWarmMarker.IsFreshWithin(SolutionPath, _environment.CreateTempDirectory(), OneHour, NullLogger.Instance).ShouldBeFalse();
    }

    [Fact]
    public void WithdrawGenerationName_MarkerNamingAGeneration_BlanksTheNameAndKeepsEverythingElse()
    {
        // A marker stamped three days ago, over a generation that is still on disk: the state a
        // reclaim finds before its first delete.
        CacheHomes.PlantWarmDonor(_cacheHome, SolutionPath, "2026.2.1");
        CacheHomes.BackDateWarmMarker(_cacheHome, SolutionPath, TimeSpan.FromDays(3));
        string markerPath = JbWarmMarker.PathFor(SolutionPath, _cacheHome);
        DateTime stampedAt = File.GetLastWriteTimeUtc(markerPath);

        bool withdrawn = JbWarmMarker.WithdrawGenerationName(SolutionPath, _cacheHome, NullLogger.Instance);

        // The name line is empty and the other two are where they were, so the directory still on
        // disk is no longer named. The write time is the old one: a withdrawal is not a successful run, and a
        // fresh time would read as one.
        withdrawn.ShouldBeTrue();
        File.ReadAllText(markerPath).ShouldBe($"\n2026.2.1\n{SolutionPath}");
        File.GetLastWriteTimeUtc(markerPath).ShouldBe(stampedAt);
    }

    [Fact]
    public void WithdrawGenerationName_NoMarker_ReportsNothingNamedAndWritesNone()
    {
        bool withdrawn = JbWarmMarker.WithdrawGenerationName(SolutionPath, _cacheHome, NullLogger.Instance);

        // Nothing names a generation, which is all the caller asked for, and no marker is created to
        // say a run succeeded.
        withdrawn.ShouldBeTrue();
        File.Exists(JbWarmMarker.PathFor(SolutionPath, _cacheHome)).ShouldBeFalse();
    }

    [Fact]
    public void WithdrawGenerationName_MarkerThatCannotBeOpened_ReportsFailureSoTheCallerDeletesNothing()
    {
        // Another handle holds the marker exclusively, so it goes on naming its generation.
        CacheHomes.PlantWarmDonor(_cacheHome, SolutionPath);
        string markerPath = JbWarmMarker.PathFor(SolutionPath, _cacheHome);

        bool withdrawn;
        using (new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            withdrawn = JbWarmMarker.WithdrawGenerationName(SolutionPath, _cacheHome, NullLogger.Instance);
        }

        withdrawn.ShouldBeFalse();
    }

    [Fact]
    public void AgeOfMarker_MarkerThatIsNotThere_IsNullRatherThanAncient()
    {
        // A missing file's write time reads as the year 1601, which as an age would make a marker
        // deleted a moment ago the oldest one in the cache home.
        string markerPath = JbWarmMarker.PathFor(SolutionPath, _cacheHome);

        JbWarmMarker.AgeOfMarker(markerPath, NullLogger.Instance).ShouldBeNull();
    }

    /// <summary>
    ///     Asserts that a marker holding <paramref name="content" /> names no generation, with every directory
    ///     the content could resolve to planted, so the refusal is the bare-name guard's rather than a missing
    ///     directory's.
    /// </summary>
    /// <remarks>
    ///     The marker is a file in a shared cache home, so its content is untrusted input to the path a transplant
    ///     reads from. The cache home sits one level down so that <c>..</c> resolves to a directory this test owns.
    /// </remarks>
    private void ShouldRefuseAsAGenerationName(string content)
    {
        // Arrange
        string cacheHome = Path.Combine(_environment.CreateTempDirectory(), "cache");
        CacheHomes.PlantGeneration(cacheHome, Path.Combine("sub", "_App.999.00"));
        CacheHomes.PlantGeneration(cacheHome, Path.Combine("..", "_App.999.00"));
        string markerPath = JbWarmMarker.PathFor(SolutionPath, cacheHome);
        File.WriteAllText(markerPath, content);

        // Assert
        JbWarmMarker.TryReadMarker(markerPath, cacheHome, NullLogger.Instance).GenerationName.ShouldBeNull();
    }
}