using System.Globalization;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Services;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Services;

/// <summary>
///     Pins <see cref="FilePathList" /> over real files, because the existing-file guard is the whole reason
///     splitting is safe for the destructive tool.
/// </summary>
public sealed class FilePathListTests : IDisposable
{
    private const string Separator = "jb reads \";\" as the separator between patterns";
    private const string Backslash = "a \"\\\" in its path would reach jb as \"/\"";
    private const string Parent = "it has a \"..\" after a wildcard";
    private const string Wildcard = "what follows its first wildcard would not reach jb as written";
    private const string FoldsCaseOnly = "Only Windows and macOS take a path in another letter case for the same path.";
    private const string DecomposesOnly = "Only Windows and macOS ignore case in a path, and invariant globalization mode decomposes no name.";

    private readonly FakeEnvironment _environment = new();
    private readonly string _solutionDirectory;

    public FilePathListTests()
    {
        _solutionDirectory = _environment.CurrentDirectory;
    }

    public static bool OnWindows => OperatingSystem.IsWindows();

    /// <summary>Gets whether <see cref="Path.GetRelativePath" /> ignores case here.</summary>
    public static bool FoldsCase => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    /// <summary>Gets whether <see cref="FoldsCase" /> holds and the runtime decomposes a name.</summary>
    public static bool FoldsCaseAndDecomposes => FoldsCase && !InvariantGlobalization;

    /// <summary>
    ///     Gets whether this process runs in .NET's invariant globalization mode, in which no named culture exists.
    /// </summary>
    private static bool InvariantGlobalization =>
        CultureInfo.GetCultures(CultureTypes.AllCultures).All(culture => culture.Name.Length == 0);

    /// <summary>Gets a directory under this platform's root that no test creates.</summary>
    private static string Work => Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "work");

    /// <summary>
    ///     Gets a caller's filter directory under this platform's root, so an expected spelling is a literal.
    /// </summary>
    private static string FilterDirectory => Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "repo", "filters");

    /// <summary>
    ///     Gets lists in which no entry needs splitting.
    /// </summary>
    public static TheoryData<string[]> NothingToSplit => new()
    {
        new[] { "src/A.cs", "src/**/*.cs" },
        Array.Empty<string>()
    };

    /// <summary>
    ///     Gets entries the path APIs refuse outright on every platform.
    /// </summary>
    /// <remarks>
    ///     Relative, so the row needs no instance state: <see cref="FilePathList.ResolvesToExistingFile" />
    ///     resolves it against the solution directory, which is where the refusal happens.
    /// </remarks>
    public static TheoryData<string> EntriesTheRuntimeRefuses => new()
    {
        // An embedded null, which Path.GetFullPath throws on as an ArgumentException.
        "src/\0.cs"
    };

    /// <summary>
    ///     Gets lists holding an entry <c>jb</c> cannot take as one pattern, and the refusal each draws. Where a
    ///     list holds two such entries, or one entry has both faults, the row says which is named.
    /// </summary>
    public static TheoryData<string[], string> EntriesJbCannotTake => new()
    {
        { ["src/A.cs", "A.cs;B.cs"], SemicolonRefusal("A.cs;B.cs") },
        { ["src/*.cs\0.bak"], NulRefusal("src/*.cs\\0.bak") },
        { ["a;b", "c\0"], SemicolonRefusal("a;b") },
        { ["c\0", "a;b"], NulRefusal("c\\0") },
        { ["a\0;b"], NulRefusal("a\\0;b") },
        // Nothing but delimiters, which the split keeps.
        { [" ; "], SemicolonRefusal(" ; ") }
    };

    /// <summary>Gets lists <c>jb</c> takes as they are, no list at all among them.</summary>
    public static TheoryData<string[]?> EntriesJbTakesAsGiven => new()
    {
        null!,
        Array.Empty<string>(),
        new[] { "src/A.cs", "src/**/*.cs", "Foo,Bar.cs", " , " }
    };

    public void Dispose()
    {
        _environment.Dispose();
    }

    // Each row is one facet of the rule: split on "," and ";", trim each fragment, drop the empty ones, and keep
    // request order with the fragments in the joined entry's place.
    [Theory]
    [InlineData(new[] { "src/A.cs, src/B.cs" }, new[] { "src/A.cs", "src/B.cs" })]
    // A semicolon is jb's own separator, so this entry left whole would be a pattern that ThrowIfUnpassable
    // refuses. Splitting makes it work in both tools.
    [InlineData(new[] { "src/A.cs;src/B.cs" }, new[] { "src/A.cs", "src/B.cs" })]
    [InlineData(new[] { "a.cs;b.cs,c.cs" }, new[] { "a.cs", "b.cs", "c.cs" })]
    [InlineData(new[] { "  src/A.cs  ;  src/B.cs  " }, new[] { "src/A.cs", "src/B.cs" })]
    // A trailing delimiter or a doubled one is what hand-joining produces, and an empty fragment would
    // reach jb as an --include pattern matching nothing.
    [InlineData(new[] { "a.cs,,b.cs," }, new[] { "a.cs", "b.cs" })]
    // Inspect's argument is globs, not paths; splitting must not disturb the wildcards.
    [InlineData(new[] { "src/**/*.cs;tests/**/*.cs" }, new[] { "src/**/*.cs", "tests/**/*.cs" })]
    [InlineData(new[] { "src/A.cs", "src/B.cs;src/C.cs", "src/D.cs" }, new[] { "src/A.cs", "src/B.cs", "src/C.cs", "src/D.cs" })]
    // A caller who joins once tends to join throughout, so the second joined entry must be split into the list
    // the first one started rather than replacing it.
    [InlineData(new[] { "a.cs;b.cs", "c.cs", "d.cs,e.cs" }, new[] { "a.cs", "b.cs", "c.cs", "d.cs", "e.cs" })]
    public void Split_JoinedEntries_ExpandInPlaceOnEitherDelimiter(string[] files, string[] expected)
    {
        IReadOnlyList<string> split = FilePathList.Split(files, _solutionDirectory);

        split.ShouldBe(expected);
    }

    [Theory]
    [MemberData(nameof(NothingToSplit))]
    public void Split_NothingToSplit_ReturnsTheOriginalList(string[] files)
    {
        IReadOnlyList<string> split = FilePathList.Split(files, _solutionDirectory);

        split.ShouldBeSameAs(files);
    }

    [Fact]
    public void Split_EntryNamingAFileThatExists_IsNeverSplit()
    {
        // The guard that makes splitting safe for the destructive tool: a comma is a legal filename
        // character, so an entry that already resolves to a real file is kept verbatim.
        string[] files = ["Foo,Bar.cs"];
        SolutionFiles.Plant(_solutionDirectory, "Foo,Bar.cs");

        IReadOnlyList<string> split = FilePathList.Split(files, _solutionDirectory);

        split.ShouldBeSameAs(files);
    }

    [Theory]
    [InlineData("work;v2", "src/*.cs")]
    [InlineData("a,b", "src/*.cs")]
    // Kept whole, so the error or the note about it names the path the caller sent.
    [InlineData("work;v2", "src/Missing.cs")]
    public void Split_AnAbsoluteEntryBelowADirectoryWithADelimiterInItsName_IsKeptWhole(string directory, string below)
    {
        string root = Path.Combine(_solutionDirectory, directory);
        string[] files = [Path.Combine(root, below)];

        IReadOnlyList<string> split = FilePathList.Split(files, root);

        split.ShouldBeSameAs(files);
    }

    [Fact]
    public void Split_AnAbsoluteEntryBesideTheSolutionDirectoryBelowTheSameDelimiterDirectory_IsKeptWhole()
    {
        // The directory with the delimiter is above both, so the relative spelling does not pass through it.
        string shared = Path.Combine(_solutionDirectory, "work;v2");
        string solutionDirectory = Path.Combine(shared, "app");
        string entry = Path.Combine(shared, "lib", "*.cs");
        string[] files = [entry];
        FilePathList.ToIncludePattern(entry, solutionDirectory).ShouldBe("../lib/*.cs");

        IReadOnlyList<string> split = FilePathList.Split(files, solutionDirectory);

        split.ShouldBeSameAs(files);
    }

    [Theory]
    [InlineData(";")]
    [InlineData(",")]
    public void Split_JoinedPathsWhoseParentSegmentTakesTheDelimiterAway_AreSplit(string delimiter)
    {
        // Resolved as one path, the ".." of the second takes the first one's name and the delimiter with it.
        string first = Path.Combine(_solutionDirectory, "A", "Missing.cs");

        IReadOnlyList<string> split = FilePathList.Split([first + delimiter + "src/../B/*.cs"], _solutionDirectory);

        split.ShouldBe([first, "src/../B/*.cs"]);
    }

    [Fact]
    public void Split_RelativePathsJoinedBelowADirectoryWithADelimiter_AreSplit()
    {
        // The directory's own name is not in a relative entry, so a split does not cut it.
        string solutionDirectory = Path.Combine(_solutionDirectory, "work;v2");

        IReadOnlyList<string> split = FilePathList.Split(["A.cs;B.cs"], solutionDirectory);

        split.ShouldBe(["A.cs", "B.cs"]);
    }

    [Fact]
    public void Split_AnAbsoluteEntryThePathApisRefuse_IsSplitRatherThanThrowing()
    {
        // An entry that does not resolve shares no directory that can be read from it.
        string refused = Path.Combine(_solutionDirectory, "A.cs");

        IReadOnlyList<string> split = FilePathList.Split([refused + ";\0.cs"], _solutionDirectory);

        split.ShouldBe([refused, "\0.cs"]);
    }

    [Theory]
    [InlineData("./work;v2/A/Gone.cs")]
    [InlineData("work;v2//A/*.cs")]
    [InlineData("work;v2/./A/*.cs")]
    [InlineData("x/../work;v2/A/Gone.cs")]
    [InlineData("work;v2/x/../A/*.cs")]
    // A name after the last "..", so a wildcard there loses nothing.
    [InlineData("work;v2/x/../A*/*.cs")]
    // A trailing separator, which names a directory.
    [InlineData("work;v2/A/")]
    public void Split_AnAbsoluteEntrySpeltTheLongWayRound_IsKeptWholeAndPassable(string entry)
    {
        // The pieces of it would be paths of their own, and could name files that exist.
        string[] files = [_solutionDirectory + Path.DirectorySeparatorChar + entry];
        string solutionDirectory = Path.Combine(_solutionDirectory, "work;v2");

        IReadOnlyList<string> split = FilePathList.Split(files, solutionDirectory);

        split.ShouldBeSameAs(files);
        Should.NotThrow(() => FilePathList.ThrowIfUnpassable(split, solutionDirectory, false));
    }

    [Theory]
    // Resolved, each has lost a wildcard, or the segment before a "..", with what it asked for.
    [InlineData("work;v2/Missing*/../**/*.cs", "**/*.cs", false)]
    [InlineData("work;v2/Missing*/x/../*.cs", "Missing*/*.cs", false)]
    // Two paths joined below the directory, which resolve to one pattern for a third.
    [InlineData("work;v2/A/Gone.cs;src/../B/*.cs", "A/B/*.cs", false)]
    [InlineData("work;v2/A/Gone.cs,src/../B/*.cs", "A/B/*.cs", false)]
    // A delimiter below the directory as well: one path, or two of which the second is relative.
    [InlineData("work;v2/A,x/*.cs", "A,x/*.cs", false)]
    [InlineData("work;v2/A.cs;B.cs", "A.cs;B.cs", false)]
    // Refused through a caller's filter as well, where any other ";" is left to a later check.
    [InlineData("work;v2/Missing*/../**/*.cs", "**/*.cs", true)]
    public void ThrowIfUnpassable_AnAbsoluteEntryItsPatternMayNotCarryOver_IsRefusedWhole(string entry, string pattern, bool throughCallersFilter)
    {
        string solutionDirectory = Path.Combine(_solutionDirectory, "work;v2");
        string written = _solutionDirectory + Path.DirectorySeparatorChar + entry;

        ShouldBeKeptWholeAndRefused(written, solutionDirectory, pattern, throughCallersFilter);
    }

    [Theory]
    [InlineData(";")]
    [InlineData(",")]
    public void ThrowIfUnpassable_AbsolutePathsJoinedBelowADirectoryWithADelimiter_AreRefusedWhole(string delimiter)
    {
        // Split at every delimiter, the first piece would be a path that ends inside the directory's name.
        string solutionDirectory = Path.Combine(_solutionDirectory, "work;v2");
        string second = Path.Combine(solutionDirectory, "B.cs");
        string pattern = "A.cs" + delimiter + second.Replace('\\', '/');

        ShouldBeKeptWholeAndRefused(Path.Combine(solutionDirectory, "A.cs") + delimiter + second, solutionDirectory, pattern, false);
    }

    [Theory(Skip = "Only Windows drops a dot at the end of a name, or ignores case in a relative path here.", SkipUnless = nameof(OnWindows))]
    // Without its dot the pattern would match files the entry does not name.
    [InlineData("work;v2", "work;v2/src/Foo*.", "src/Foo*", false)]
    // A directory of its own on a case-sensitive volume, whose files the pattern would trade for the solution's.
    [InlineData("Team;v2", "team;v2/src/*.cs", "src/*.cs", false)]
    [InlineData("Team;v2", "team;v2/src/*.cs", "src/*.cs", true)]
    // The directory with the delimiter is spelt alike, and the one below it is not.
    [InlineData("work;v2/Team", "work;v2/team/src/*.cs", "src/*.cs", false)]
    public void ThrowIfUnpassable_AnAbsoluteEntryWindowsWouldRespell_IsRefusedWhole(
        string solution, string entry, string pattern, bool throughCallersFilter)
    {
        string above = _solutionDirectory + Path.DirectorySeparatorChar;

        ShouldBeKeptWholeAndRefused(above + entry, above + solution, pattern, throughCallersFilter);
    }

    [Theory]
    // Off Windows the backslash is part of a name, and the pattern makes a directory of half of it.
    [InlineData("/repo/work;v2/src\\*.cs", '/', false)]
    [InlineData("/repo/work;v2/src\\*.cs", '\\', true)]
    [InlineData("/../repo/work;v2/src/*.cs", '/', true)]
    public void LeadsBack_ABackslashInTheEntry_IsReadAsThePlatformReadsIt(string entry, char directorySeparator, bool expected)
    {
        FilePathList.LeadsBack(entry, "/repo/work;v2/src/*.cs", directorySeparator).ShouldBe(expected);
    }

    [Fact(Skip = "Only off Windows can a name hold a backslash.", SkipWhen = nameof(OnWindows))]
    public void ThrowIfUnpassable_AnAbsoluteEntryWithABackslashInAName_IsRefusedWhole()
    {
        // The pattern turns the backslash into a slash, which makes a directory of half the name.
        string solutionDirectory = Path.Combine(_solutionDirectory, "work;v2");

        ShouldBeKeptWholeAndRefused(solutionDirectory + "/src\\*.cs", solutionDirectory, "src/*.cs", false);
    }

    [Fact]
    public void ThrowIfUnpassable_AnAbsoluteEntryThatNamesAFile_IsLeftAloneHoweverItIsSpelt()
    {
        // The file is there, so there is nothing for its pattern to be mistaken about.
        string solutionDirectory = Path.Combine(_solutionDirectory, "work;v2");
        SolutionFiles.Plant(solutionDirectory, "A/Foo.cs");
        string entry = Path.Combine(_solutionDirectory, "x;y") + "/../work;v2/A/Foo.cs";

        Should.NotThrow(() => FilePathList.ThrowIfUnpassable([entry], solutionDirectory, false));
    }

    [Fact(Skip = "Only Windows spells a path with a drive letter.", SkipUnless = nameof(OnWindows))]
    public void Split_AnAbsoluteEntryWithItsDriveLetterInTheOtherCase_IsKeptWhole()
    {
        // An agent often writes a drive letter in lower case, and it names the same drive.
        string[] files = ["c:/work;v2/src/*.cs"];

        IReadOnlyList<string> split = FilePathList.Split(files, @"C:\work;v2");

        split.ShouldBeSameAs(files);
        Should.NotThrow(() => FilePathList.ThrowIfUnpassable(split, @"C:\work;v2", false));
    }

    [Fact(Skip = "Only Windows refuses a path past its length limit.", SkipUnless = nameof(OnWindows))]
    public void ThrowIfUnpassable_AnAbsoluteEntryWhosePatternCannotBeResolvedAgain_IsRefused()
    {
        // The entry is within the operating system's path limit. Joined to the solution directory again, its
        // pattern is not.
        string solutionDirectory = @"C:\work;v2\" + string.Join('\\', Enumerable.Repeat(new string('d', 200), 20));
        string entry = @"C:\work;v2\" + new string('a', 30_000);

        Should.Throw<UserErrorException>(() => FilePathList.ThrowIfUnpassable([entry], solutionDirectory, false));
    }

    [Theory]
    [InlineData(";")]
    [InlineData(",")]
    public void Split_AbsolutePathsJoinedInOneEntry_AreSplitAtTheDelimiter(string delimiter)
    {
        // Relative to the solution directory the joined string still holds the delimiter, so it is not one path.
        string a = Path.Combine(_solutionDirectory, "src", "A.cs");
        string b = Path.Combine(_solutionDirectory, "src", "B.cs");

        IReadOnlyList<string> split = FilePathList.Split([a + delimiter + b], _solutionDirectory);

        split.ShouldBe([a, b]);
    }

    [Fact]
    public void Split_EntryOfNothingButDelimiters_IsKeptVerbatim()
    {
        // Splitting this yields no fragments at all. Keeping it lets the caller's own list reach the
        // existing validation, which names what was sent rather than silently dropping the entry.
        string[] files = [" , ; "];

        IReadOnlyList<string> split = FilePathList.Split(files, _solutionDirectory);

        split.ShouldBeSameAs(files);
    }

    [Fact]
    public void Split_NullFiles_PassesThrough()
    {
        // Inspect's files argument is optional, and a solution-wide scan must stay solution-wide.
        IReadOnlyList<string>? split = FilePathList.Split(null, _solutionDirectory);

        split.ShouldBeNull();
    }

    // jb's --include takes "a set of relative paths" and matches them against the solution model, so an
    // absolute entry on the solution's own volume is an Ant pattern that matches nothing at all.
    [Theory]
    [InlineData("src/A.cs")]
    // Inspect's argument is globs, and an absolute one there is just as unmatchable as an absolute path. Relativising
    // must not disturb the wildcards it carries.
    [InlineData("src/**/*.cs")]
    // A project living above the solution file is a legitimate layout, so this is translated best-effort rather
    // than rejected: "../" is still the relative path jb asked for.
    [InlineData("../shared/A.cs")]
    public void ToIncludePattern_FullyQualifiedEntry_IsRespeltRelativeToTheSolution(string relative)
    {
        string fullyQualified = Path.GetFullPath(Path.Combine(_solutionDirectory, relative));

        string pattern = FilePathList.ToIncludePattern(fullyQualified, _solutionDirectory);

        // Forward-slashed whatever the platform's separator.
        pattern.ShouldBe(relative);
    }

    [Fact(Skip = "Only Windows spells a path with a drive letter.", SkipUnless = nameof(OnWindows))]
    public void ToIncludePattern_TheFieldSpelling_Resolves()
    {
        // A lowercase drive letter and forward slashes, which is how an agent tends to write a
        // Windows path. GetRelativePath compares case-insensitively on Windows, so the drive letter is not the
        // problem it looks like: being absolute on the solution's own volume is.
        const string solutionDirectory = @"C:\Users\dev\source\repos\app";
        const string entry = "c:/Users/dev/source/repos/app/tests/App.Tests/Foo/BarTests.cs";

        string pattern = FilePathList.ToIncludePattern(entry, solutionDirectory);

        pattern.ShouldBe("tests/App.Tests/Foo/BarTests.cs");
    }

    [Fact(Skip = "Only Windows has a volume a path can be relative to.", SkipUnless = nameof(OnWindows))]
    public void ToIncludePattern_PathOnAnotherVolume_StaysAbsolute()
    {
        // Two volumes have no relative path between them, so GetRelativePath hands the target back. jb matches
        // that spelling, and only the file it names. The whole path behind "**/" would also match a file of
        // the solution whose path ends with the same segments.

        string pattern = FilePathList.ToIncludePattern(@"D:\other\src\A.cs", @"C:\repo");

        pattern.ShouldBe("D:/other/src/A.cs");
    }

    [Fact(Skip = "Only Windows has drive-relative paths.", SkipUnless = nameof(OnWindows))]
    public void ToIncludePattern_DriveRelativePath_IsUntouched()
    {
        // The reason the test is IsPathFullyQualified rather than IsPathRooted. On Windows
        // "/src/Foo.cs" is rooted but drive-relative; it is already the relative form jb wants, and
        // relativising it against the solution directory would turn it into "../src/Foo.cs".

        string pattern = FilePathList.ToIncludePattern("/src/Foo.cs", _solutionDirectory);

        pattern.ShouldBe("/src/Foo.cs");
    }

    [Fact]
    public void ToIncludePattern_AlreadyRelative_IsUntouched()
    {
        // The spelling jb documents, arriving as documented.
        string pattern = FilePathList.ToIncludePattern("src/A.cs", _solutionDirectory);

        pattern.ShouldBe("src/A.cs");
    }

    [Theory]
    [InlineData("src/A.cs", "**/repo/src/A.cs")]
    [InlineData("../shared/B.cs", "**/shared/B.cs")]
    public void ToFilterIncludePattern_AnyEntry_IsTheWholePathBelowTheRoot(string entry, string expected)
    {
        // Rooted at whatever this platform's root is, so the expected spelling is the same everywhere.
        string solutionDirectory = Path.Combine(Path.GetPathRoot(_solutionDirectory)!, "repo");

        string pattern = FilePathList.ToFilterIncludePattern(entry, solutionDirectory);

        pattern.ShouldBe(expected);
    }

    [Theory(Skip = "Only Windows spells a path with a drive letter or a share.", SkipUnless = nameof(OnWindows))]
    [InlineData(@"D:\work\app\src\A.cs", "**/work/app/src/A.cs")]
    [InlineData(@"\\server\share\app\src\A.cs", "**/app/src/A.cs")]
    public void ToFilterIncludePattern_AnAbsoluteWindowsEntry_DropsTheRootAndTurnsTheSlashes(string entry, string expected)
    {
        // A drive's root ends in a separator and a share's does not, and neither leaves one behind.
        string pattern = FilePathList.ToFilterIncludePattern(entry, @"C:\repo");

        pattern.ShouldBe(expected);
    }

    [Theory]
    [InlineData(@"/repo\part/A/Foo.cs", '/', true)]
    [InlineData("/repo/part/A/Foo.cs", '/', false)]
    // A separator, which the pattern spells as a slash without changing the path.
    [InlineData(@"C:\repo\A.cs", '\\', false)]
    public void WholePathTurnsABackslash_ABackslashThatIsPartOfAName_IsTurned(string path, char directorySeparator, bool expected)
    {
        FilePathList.WholePathTurnsABackslash(path, directorySeparator).ShouldBe(expected);
    }

    [Theory]
    [InlineData("src/A.cs")]
    [InlineData("src/**/*.cs")]
    [InlineData("sub/../src/A.cs")]
    // A directory whose name starts with two dots is below, not above.
    [InlineData("..cache/A.cs")]
    [InlineData("../filters/src/A.cs")]
    // The directory itself, with a separator at its end.
    [InlineData("sub/../")]
    public void LeavesDirectory_EntryAtOrBelowTheDirectory_IsInside(string entry)
    {
        FilePathList.LeavesDirectory(entry, FilterDirectory).ShouldBeFalse();
    }

    [Fact]
    public void LeavesDirectory_AbsolutePathBelowTheDirectory_IsInside()
    {
        string below = Path.Combine(FilterDirectory, "src", "A.cs");

        FilePathList.LeavesDirectory(below, FilterDirectory).ShouldBeFalse();
    }

    [Theory]
    [InlineData("../shared/A.cs")]
    [InlineData("../shared/**/*.cs")]
    [InlineData("..")]
    // On a case-sensitive directory this names another file, which a relative pattern would trade for one of the
    // filter's own.
    [InlineData("../FILTERS/src/A.cs")]
    public void LeavesDirectory_EntryAboveOrBesideTheDirectory_IsOutside(string entry)
    {
        FilePathList.LeavesDirectory(entry, FilterDirectory).ShouldBeTrue();
    }

    [Fact]
    public void LeavesDirectory_AbsolutePathInASiblingDirectory_IsOutside()
    {
        string sibling = Path.Combine(Path.GetDirectoryName(FilterDirectory)!, "shared", "A.cs");

        FilePathList.LeavesDirectory(sibling, FilterDirectory).ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LeavesDirectory_PathTheRuntimeRejects_IsNotJudgedOutside(bool absolute)
    {
        // Outside the directory but for the embedded null, which the path APIs refuse.
        string malformed = absolute
            ? Path.Combine(Path.GetDirectoryName(FilterDirectory)!, "shared") + Path.DirectorySeparatorChar + "\0.cs"
            : "../shared/\0.cs";

        FilePathList.LeavesDirectory(malformed, FilterDirectory).ShouldBeFalse();
    }

    [Fact(Skip = "Only Windows has a volume a path can be relative to.", SkipUnless = nameof(OnWindows))]
    public void LeavesDirectory_PathOnAnotherVolume_IsOutside()
    {
        FilePathList.LeavesDirectory(@"D:\other\src\A.cs", @"C:\repo\filters").ShouldBeTrue();
    }

    [Fact(Skip = "Only Windows spells a path with a drive letter.", SkipUnless = nameof(OnWindows))]
    public void LeavesDirectory_AbsoluteEntryWithAParentSegment_IgnoresTheCaseOfItsDriveLetter()
    {
        // The spelling rule is for a relative entry. An agent often writes a drive letter in lower case.
        FilePathList.LeavesDirectory(@"c:\repo\filters\..\filters\src\A.cs", @"C:\repo\filters").ShouldBeFalse();
    }

    [Fact(Skip = "Only Windows has drive-relative paths.", SkipUnless = nameof(OnWindows))]
    public void LeavesDirectory_DriveRelativeEntry_IsLeftToToIncludePattern()
    {
        FilePathList.LeavesDirectory("/src/Foo.cs", @"C:\repo\filters").ShouldBeFalse();
    }

    [Theory]
    [InlineData("src/A.cs", "src/A.cs")]
    [InlineData("../shared/A.cs", "**/repo/shared/A.cs")]
    [InlineData("../shared/**/*.cs", "**/repo/shared/**/*.cs")]
    [InlineData("../shared/\0.cs", "../shared/\0.cs")]
    // An entry that climbs and comes back is spelt from the filter's directory, since jb matches no ../ path
    // through a filter.
    [InlineData("../filters/src/A.cs", "src/A.cs")]
    [InlineData("../filters/src/**/*.cs", "src/**/*.cs")]
    [InlineData("src/../../filters/src/A.cs", "src/A.cs")]
    [InlineData("../FILTERS/src/A.cs", "**/repo/FILTERS/src/A.cs")]
    [InlineData("..cache/A.cs", "..cache/A.cs")]
    public void ToCallerFilterIncludePattern_EachSideOfTheFilter_TakesItsSpelling(string entry, string expected)
    {
        string pattern = FilePathList.ToCallerFilterIncludePattern(entry, FilterDirectory);

        pattern.ShouldBe(expected);
    }

    [Theory]
    [InlineData("../filters/A.cs;Missing.cs", Separator)]
    // Not respelt, so the pattern equals the entry, and jb still reads two.
    [InlineData("A.cs;Missing.cs", Separator)]
    [InlineData("../filters/Missing*/../**/*.cs", Parent)]
    [InlineData("Missing*/../**/*.cs", Parent)]
    // The ".." leaves a plain directory, and the pattern no longer asks for one of that name.
    [InlineData("src/*/sub/../*.cs", Parent)]
    [InlineData("../shared/a?/../*.cs", Parent)]
    [InlineData("../filters/[ab]/../*.cs", Parent)]
    // Refused by the path APIs, so it is passed as it is written, and refused all the same.
    [InlineData("*\0/../A.cs", Parent)]
    public void WhyInexact_EntryThatReachesJbAsAnotherPattern_GivesTheReason(string entry, string reason)
    {
        FilePathList.WhyInexact(entry, FilterDirectory, Path.DirectorySeparatorChar).ShouldBe(reason);
    }

    [Theory]
    [InlineData("src/A.cs")]
    [InlineData("src/**/*.cs")]
    [InlineData("../filters/src/A.cs")]
    [InlineData("../filters/src/**/*.cs")]
    [InlineData("../filters/src/**/./*.cs")]
    [InlineData("../filters/src*//")]
    [InlineData("sub/../src/*.cs")]
    [InlineData("../shared/**/*.cs")]
    // Refused by the path APIs, so it is passed as it is written and there is nothing to resolve.
    [InlineData("../filters/*\0.cs")]
    public void WhyInexact_EntryThatReachesJbAsWritten_GivesNone(string entry)
    {
        FilePathList.WhyInexact(entry, FilterDirectory, Path.DirectorySeparatorChar).ShouldBeNull();
    }

    [Fact]
    public void WhyInexact_AbsoluteEntryBelowADirectoryWhosePathHoldsASemicolonAndABracket_GivesNone()
    {
        // The filter's own directory is not in the pattern, so what its path holds cannot change a match.
        string directory = Path.Combine(FilterDirectory, "a;b[1]");

        FilePathList.WhyInexact(Path.Combine(directory, "src", "A.cs"), directory, Path.DirectorySeparatorChar).ShouldBeNull();
    }

    // Judged as on a system that separates directories with "/" alone, whichever system the test runs on.
    [Theory]
    [InlineData(@"../filters/src\A.cs", Backslash)]
    [InlineData(@"../shared\A.cs", Backslash)]
    [InlineData(@"../filters/src\*.cs", Backslash)]
    // Passed as it is written, so no backslash is turned.
    [InlineData(@"src\A.cs", null)]
    [InlineData("../filters/A.cs", null)]
    [InlineData("../filters", null)]
    [InlineData("../../A.cs", null)]
    public void WhyInexact_BackslashThatIsPartOfAName_IsRefusedWhereItWouldBeTurned(string entry, string? reason)
    {
        FilePathList.WhyInexact(entry, FilterDirectory, '/').ShouldBe(reason);
    }

    // Rooted and not fully qualified, so it is passed as it is written, and a ".." after a wildcard in it is
    // refused all the same.
    [Theory(Skip = "Only Windows has drive-relative paths.", SkipUnless = nameof(OnWindows))]
    [InlineData("/src/*/../A.cs", Parent)]
    [InlineData(@"\src\*\..\A.cs", Parent)]
    [InlineData(@"C:src\*\..\A.cs", Parent)]
    [InlineData("/src/*.cs", null)]
    [InlineData("/src/../*.cs", null)]
    public void WhyInexact_DriveRelativeEntry_IsRefusedForAParentSegmentAfterAWildcard(string entry, string? reason)
    {
        FilePathList.WhyInexact(entry, FilterDirectory, Path.DirectorySeparatorChar).ShouldBe(reason);
    }

    [Theory(Skip = "Only Windows drops a dot at the end of a name.", SkipUnless = nameof(OnWindows))]
    [InlineData("../filters/src/*.")]
    [InlineData("../filters/src*./A.cs")]
    public void WhyInexact_WildcardNameEndingInADot_IsRefused(string entry)
    {
        FilePathList.WhyInexact(entry, FilterDirectory, Path.DirectorySeparatorChar).ShouldBe(Wildcard);
    }

    [Theory]
    [InlineData("Missing*/../**/*.cs")]
    [InlineData("src/*/sub/../*.cs")]
    [InlineData("a?/../*.cs")]
    [InlineData("[ab]/../*.cs")]
    public void WhyRespeltInexactly_AbsoluteWildcardThatReachesJbAsAnotherPattern_GivesTheReason(string below)
    {
        FilePathList.WhyRespeltInexactly(Absolute(below), _solutionDirectory, Path.DirectorySeparatorChar).ShouldBe(Parent);
    }

    [Fact]
    public void WhyRespeltInexactly_ParentSegmentAfterABracketInASharedDirectory_IsRefused()
    {
        // The bracket is not in the pattern, and the entry is refused all the same: a segment counts wherever it is.
        string directory = Absolute("repo[1]");

        FilePathList.WhyRespeltInexactly(directory + "/sub/../*.cs", directory, Path.DirectorySeparatorChar).ShouldBe(Parent);
    }

    [Theory(Skip = "Only Windows drops a dot at the end of a name.", SkipUnless = nameof(OnWindows))]
    [InlineData("src/Foo*.")]
    [InlineData("src*./A.cs")]
    public void WhyRespeltInexactly_AbsoluteWildcardNameEndingInADot_IsRefused(string below)
    {
        FilePathList.WhyRespeltInexactly(Absolute(below), _solutionDirectory, Path.DirectorySeparatorChar).ShouldBe(Wildcard);
    }

    // Judged as on a system that separates directories with "/" alone, whichever system the test runs on.
    [Theory]
    [InlineData(@"src\A.cs", Backslash)]
    [InlineData(@"src\*.cs", Backslash)]
    [InlineData("A.cs", null)]
    [InlineData("*.cs", null)]
    public void WhyRespeltInexactly_BackslashThatIsPartOfAName_IsRefusedWhereItWouldBeTurned(string below, string? reason)
    {
        FilePathList.WhyRespeltInexactly(Absolute(below), _solutionDirectory, '/').ShouldBe(reason);
    }

    [Theory]
    [InlineData("src/A.cs")]
    [InlineData("src/**/*.cs")]
    [InlineData("sub/../src/*.cs")]
    [InlineData("src/**/./*.cs")]
    [InlineData("src*//")]
    [InlineData("../shared/**/*.cs")]
    // The pattern holds no wildcard, so the entry is the file it names.
    [InlineData("x*/../A/Foo.cs")]
    [InlineData("x[1]/../A/Foo.cs")]
    public void WhyRespeltInexactly_AbsoluteEntryThatReachesJbAsWritten_GivesNone(string below)
    {
        FilePathList.WhyRespeltInexactly(Absolute(below), _solutionDirectory, Path.DirectorySeparatorChar).ShouldBeNull();
    }

    [Theory]
    [InlineData("Missing*/../**/*.cs")]
    [InlineData("src/*.cs")]
    public void WhyRespeltInexactly_EntryPassedAsItIsWritten_GivesNone(string entry)
    {
        // A relative entry is not resolved, so nothing is taken out of it.
        FilePathList.WhyRespeltInexactly(entry, _solutionDirectory, Path.DirectorySeparatorChar).ShouldBeNull();
    }

    [Theory(Skip = "Only Windows has drive-relative paths.", SkipUnless = nameof(OnWindows))]
    [InlineData("/src/*/../A.cs")]
    [InlineData(@"C:src\*\..\A.cs")]
    public void WhyRespeltInexactly_DriveRelativeEntry_IsPassedAsItIsWritten(string entry)
    {
        FilePathList.WhyRespeltInexactly(entry, _solutionDirectory, Path.DirectorySeparatorChar).ShouldBeNull();
    }

    [Theory]
    [InlineData("repo[1]", "repo[1]/A/*.cs")]
    // The pattern is ../lib/*.cs, whose ".." the entry was not written with.
    [InlineData("repo[1]/app", "repo[1]/lib/*.cs")]
    public void WhyRespeltInexactly_WildcardBelowABracketedDirectory_GivesNone(string directory, string below)
    {
        FilePathList.WhyRespeltInexactly(Absolute(below), Absolute(directory), Path.DirectorySeparatorChar).ShouldBeNull();
    }

    [Fact]
    public void ToIncludePattern_PathTheRuntimeRejects_IsKeptVerbatimRatherThanThrowing()
    {
        // An embedded null throws out of the path APIs. The entry need not have been validated yet, so
        // translation must leave a malformed one for the validation that reports it rather than adding a crash.
        string malformed = _solutionDirectory + Path.DirectorySeparatorChar + "\0.cs";

        string pattern = FilePathList.ToIncludePattern(malformed, _solutionDirectory);

        pattern.ShouldBe(malformed);
    }

    [Fact(Skip = "Only Windows refuses a path past its length limit; elsewhere the entry relativises like any other.", SkipUnless = nameof(OnWindows))]
    public void ToIncludePattern_EntryBeyondTheOsPathLimit_IsKeptRatherThanThrowing()
    {
        // A refusal that arrives as a different exception: Windows maps the length failure to
        // PathTooLongException, which is an IOException and not an ArgumentException.
        string tooLong = EntryBeyondTheOsPathLimit();

        string pattern = FilePathList.ToIncludePattern(tooLong, _solutionDirectory);

        // Handed back verbatim, as an entry it cannot re-spell is.
        pattern.ShouldBe(tooLong);
    }

    [Fact]
    public void ResolvesToExistingFile_AbsolutePath_IgnoresTheSolutionDirectory()
    {
        string absolute = SolutionFiles.Plant(_solutionDirectory, "src/A.cs");

        FilePathList.ResolvesToExistingFile(absolute, _solutionDirectory).ShouldBeTrue();
        FilePathList.ResolvesToExistingFile("src/A.cs", _solutionDirectory).ShouldBeTrue();
        FilePathList.ResolvesToExistingFile("src/Missing.cs", _solutionDirectory).ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(EntriesTheRuntimeRefuses))]
    public void ResolvesToExistingFile_EntryTheRuntimeRefuses_IsFalseRatherThanThrowing(string refused)
    {
        // A refused entry names no file, and this predicate runs before validation has had a
        // chance to reject anything, so a throw here would surface as an unexpected error instead of naming
        // the entry.
        FilePathList.ResolvesToExistingFile(refused, _solutionDirectory).ShouldBeFalse();
    }

    [Fact(Skip = "Only Windows refuses a path past its length limit; elsewhere the entry resolves like any other.", SkipUnless = nameof(OnWindows))]
    public void ResolvesToExistingFile_EntryPastTheWindowsPathLimit_IsFalseRatherThanThrowing()
    {
        // Past the NT path limit rather than the legacy 260-character one, which the runtime does not
        // enforce. Windows raises PathTooLongException, an IOException and not an ArgumentException, so it
        // reaches the other catch.
        string tooLong = new('a', 40_000);

        FilePathList.ResolvesToExistingFile(tooLong, _solutionDirectory).ShouldBeFalse();
    }

    [Fact]
    public void FindMissing_ReportsTheEntriesThatNameNoFile_AndLeavesTheOthersOut()
    {
        SolutionFiles.Plant(_solutionDirectory, "src/A.cs");

        List<string> missing = FilePathList.FindMissing(["src/A.cs", "src/Typo.cs"], _solutionDirectory);

        missing.ShouldBe(["src/Typo.cs"]);
    }

    [Fact]
    public void FindMissing_WildcardEntries_AreNeverReported()
    {
        // jb expands a pattern against the solution model, so this server cannot say what it matched — and
        // a pattern that resolves to no file on disk is the normal case, not a defect.
        FilePathList.FindMissing(["src/**/*.cs", "tests/**/*.cs"], _solutionDirectory).ShouldBeEmpty();
    }

    [Fact]
    public void FindMissing_AnAbsoluteEntryWhoseWildcardIsNotInItsPattern_IsCheckedAsTheFileItNames()
    {
        // jb is given the path below the solution directory, so a bracket in that directory's own name asks for
        // nothing, and neither does a wildcard a ".." takes away.
        string solutionDirectory = Path.Combine(_solutionDirectory, "repo[1]");
        string present = SolutionFiles.Plant(solutionDirectory, "A/Foo.cs");
        string gone = Path.Combine(solutionDirectory, "A", "Gone.cs");
        string goneTheLongWay = solutionDirectory + "/x*/../A/Gone.cs";
        string wildcard = Path.Combine(solutionDirectory, "A", "*.cs");

        List<string> missing = FilePathList.FindMissing([present, gone, goneTheLongWay, wildcard], solutionDirectory);

        missing.ShouldBe([gone, goneTheLongWay]);
    }

    // No entry names a file. One that starts with a slash is absolute, below the directory above the filter's.
    [Theory]
    // Outside the filter's directory: spelt by its whole path through the filter, and as ../A/Gone.cs without it.
    [InlineData("/A/Gone.cs", true, false)]
    [InlineData("/A/Gone.cs", false, true)]
    [InlineData("/A/*.cs", true, false)]
    // The whole path has a bracket that the entry does not, and the caller asked for one file.
    [InlineData("../A/Gone.cs", true, true)]
    // Below the filter's directory.
    [InlineData("/filters[1]/A/Gone.cs", true, true)]
    // Respelt as A/Gone.cs through the filter, and sent as it is written without it.
    [InlineData("../filters[1]/A/Gone.cs", true, true)]
    [InlineData("../filters[1]/A/Gone.cs", false, false)]
    public void FindMissing_ABracketInADirectorysName_CountsWhereItReachesJb(string entry, bool throughCallersFilter, bool isMissing)
    {
        string above = Path.Combine(_solutionDirectory, "repo[1]");
        string written = entry.StartsWith('/') ? above + entry : entry;

        List<string> missing = FilePathList.FindMissing([written], Path.Combine(above, "filters[1]"), throughCallersFilter);

        missing.ShouldBe(isMissing ? [written] : []);
    }

    [Fact]
    public void FindMissing_ABlankEntry_IsReportedAsMissingRatherThanThrowing()
    {
        // Inspect has no blank guard and must not grow one: a read-only tool that throws on a malformed
        // list is worse than one that names the entry it could not use.
        FilePathList.FindMissing([""], _solutionDirectory).ShouldBe([""]);
    }

    [Theory]
    [MemberData(nameof(EntriesJbCannotTake))]
    public void ThrowIfUnpassable_AnEntryJbCannotTakeAsOnePattern_IsRefusedByName(string[] entries, string expected)
    {
        Should.Throw<UserErrorException>(() => FilePathList.ThrowIfUnpassable(entries, _solutionDirectory, false)).Message.ShouldBe(expected);
    }

    [Theory]
    [MemberData(nameof(EntriesJbTakesAsGiven))]
    public void ThrowIfUnpassable_EntriesJbTakesAsGiven_AreLeftAlone(string[]? entries)
    {
        Should.NotThrow(() => FilePathList.ThrowIfUnpassable(entries, _solutionDirectory, false));
    }

    [Fact]
    public void ThrowIfUnpassable_AnAbsoluteEntryBelowARootWithASemicolonInItsPath_IsLeftAlone()
    {
        // The entry holds the ";" and its pattern does not, so a checkout below such a directory works.
        string root = Path.Combine(_solutionDirectory, "a;b");
        string entry = Path.Combine(root, "src", "A.cs");
        FilePathList.ToIncludePattern(entry, root).ShouldBe("src/A.cs");

        Should.NotThrow(() => FilePathList.ThrowIfUnpassable([entry], root, false));
    }

    [Fact]
    public void ThrowIfUnpassable_AnAbsoluteEntryWithASemicolonBelowTheRoot_IsRefusedAsGiven()
    {
        string entry = Path.Combine(_solutionDirectory, "A.cs;B.cs");

        Should.Throw<UserErrorException>(() => FilePathList.ThrowIfUnpassable([entry], _solutionDirectory, false))
            .Message.ShouldBe(SemicolonRefusal(entry));
    }

    [Fact]
    public void ThrowIfUnpassable_ThroughACallersFilter_LeavesTheSemicolonAndRefusesTheNul()
    {
        // Through a filter an entry can be respelt without the ";" it was written with, so the check that reads
        // that spelling judges it. No spelling loses a NUL.
        Should.NotThrow(() => FilePathList.ThrowIfUnpassable(["../w;x/A.cs"], _solutionDirectory, true));
        Should.Throw<UserErrorException>(() => FilePathList.ThrowIfUnpassable(["../w;x/A.cs", "src/*.cs\0.bak"], _solutionDirectory, true))
            .Message.ShouldBe(NulRefusal("src/*.cs\\0.bak"));
    }

    [Theory]
    [InlineData(false)]
    // Left to the check that reads the spelling such a run sends.
    [InlineData(true)]
    public void ThrowIfUnpassable_AnAbsoluteWildcardWithAParentSegmentAfterAWildcard_IsRefusedAgainstTheSolution(bool throughCallersFilter)
    {
        string entry = Absolute("Missing*/../**/*.cs");
        Action check = () => FilePathList.ThrowIfUnpassable([entry], _solutionDirectory, throughCallersFilter);

        if (throughCallersFilter)
            Should.NotThrow(check);
        else
            Should.Throw<UserErrorException>(check).Message.ShouldBe(InexactRefusal(entry, Parent, "**/*.cs"));
    }

    [Fact]
    public void ThrowIfUnpassable_AnAbsoluteEntryWhoseParentSegmentLeavesNoWildcardInItsPattern_IsLeftAlone()
    {
        // The pattern is A/Foo.cs, one file, which the missing-file check looks for.
        string entry = Absolute("x*/../A/Foo.cs");

        Should.NotThrow(() => FilePathList.ThrowIfUnpassable([entry], _solutionDirectory, false));
    }

    [Theory(Skip = "Only Windows refuses a path past its length limit.", SkipUnless = nameof(OnWindows))]
    [InlineData(false)]
    [InlineData(true)]
    public void ThrowIfUnpassable_AnEntryBeyondTheOsPathLimit_IsLeftAlone(bool throughCallersFilter)
    {
        // The path APIs refuse it, so it is passed as it is written and there is nothing to compare.
        string entry = EntryBeyondTheOsPathLimit();

        Should.NotThrow(() => FilePathList.ThrowIfUnpassable([entry], _solutionDirectory, throughCallersFilter));
    }

    [Fact(Skip = "Windows reads a backslash as a separator, so no file name holds one.", SkipWhen = nameof(OnWindows))]
    public void ThrowIfUnpassable_AnAbsolutePathOfAFileWithABackslashInItsName_IsRefused()
    {
        // The file exists, and its pattern names another one.
        string entry = SolutionFiles.Plant(_solutionDirectory, @"src\A.cs");

        Should.Throw<UserErrorException>(() => FilePathList.ThrowIfUnpassable([entry], _solutionDirectory, false))
            .Message.ShouldBe(InexactRefusal(entry, Backslash, "src/A.cs"));
    }

    [Theory(Skip = FoldsCaseOnly, SkipUnless = nameof(FoldsCase))]
    [InlineData("Team")]
    [InlineData("other", "Team")]
    // Listed in a third spelling, as where the solution's own path was typed in another case.
    [InlineData("TEAM")]
    public void SharedDirectoryRefusal_ASharedDirectorySpeltInAnotherCase_IsOneDirectoryWhereTheListingAndBothSpellingsSaySo(
        params string[] listed)
    {
        string directory = Path.Combine(Work, "Team");
        string written = Path.Combine(Work, "team");

        string? refusal = FilePathList.SharedDirectoryRefusal(
            Path.Combine(written, "src", "A.cs"), directory, Listing((Work, listed)), Existing(directory, written), true);

        refusal.ShouldBeNull();
    }

    [Theory(Skip = FoldsCaseOnly, SkipUnless = nameof(FoldsCase))]
    [InlineData("lists 2 names that match it without regard to case or Unicode normalization, so the two spellings can be two directories", "Team", "team")]
    [InlineData("lists 3 names that match it without regard to case or Unicode normalization, so the two spellings can be two directories", "TEAM", "Team", "team")]
    [InlineData("does not list that directory, so nothing shows the two spellings are one directory")]
    [InlineData("does not list that directory, so nothing shows the two spellings are one directory", "other")]
    public void SharedDirectoryRefusal_AListingThatDoesNotShowOneName_IsARefusal(string why, params string[] listed)
    {
        string directory = Path.Combine(Work, "Team");
        string written = Path.Combine(Work, "team");
        string entry = Path.Combine(written, "src", "A.cs");

        string? refusal = FilePathList.SharedDirectoryRefusal(
            entry, directory, Listing((Work, listed)), Existing(directory, written), true);

        refusal.ShouldBe(SharedDirectoryMessage(entry, directory, directory, "team", $"\"{Work}\" {why}"));
    }

    [Theory(Skip = DecomposesOnly, SkipUnless = nameof(FoldsCaseAndDecomposes))]
    // An APFS volume finds a directory under every normalization form of its name, a case-sensitive one included, so
    // both spellings are found and the listing alone shows the second directory.
    [InlineData("T\u00e9am", "t\u00e9am", "T\u00e9am", "te\u0301am")]
    [InlineData("T\u00e9am", "t\u00e9am", "Te\u0301am", "t\u00e9am")]
    [InlineData("J\u030cam", "j\u030cam", "J\u030cam", "\u01f0am")]
    // U+1E60 is the upper case of U+1E9B, and their decomposed forms, S and long s with a dot, are not a case pair.
    [InlineData("\u1e60am", "\u1e9bam", "\u1e60am", "\u1e9bam")]
    [InlineData("\u1e60am", "\u1e9bam", "\u1e60am", "\u017f\u0307am")]
    [InlineData("\u1e60am", "\u1e9bam", "S\u0307am", "\u1e9bam")]
    public void SharedDirectoryRefusal_TwoListedNamesInDifferentNormalizationForms_IsARefusal(
        string ownName, string writtenName, params string[] listed)
    {
        string directory = Path.Combine(Work, ownName);
        string written = Path.Combine(Work, writtenName);
        string entry = Path.Combine(written, "A.cs");

        string? refusal = FilePathList.SharedDirectoryRefusal(
            entry, directory, Listing((Work, listed)), Existing(directory, written), true);

        var why = $"\"{Work}\" lists 2 names that match it without regard to case or Unicode normalization, so the two spellings can be two directories";
        refusal.ShouldBe(SharedDirectoryMessage(entry, directory, directory, writtenName, why));
    }

    [Theory(Skip = DecomposesOnly, SkipUnless = nameof(FoldsCaseAndDecomposes))]
    // HFS+ lists a name decomposed, however it was typed.
    [InlineData("T\u00e9am", "t\u00e9am", "Te\u0301am")]
    // No single character is the upper case of U+01F0, so only the decomposed forms match without regard to case.
    [InlineData("\u01f0am", "\u01f0AM", "J\u030cam")]
    public void SharedDirectoryRefusal_OneNameListedInAnotherNormalizationForm_IsOneDirectory(
        string ownName, string writtenName, string listed)
    {
        string directory = Path.Combine(Work, ownName);
        string written = Path.Combine(Work, writtenName);

        string? refusal = FilePathList.SharedDirectoryRefusal(
            Path.Combine(written, "A.cs"), directory, Listing((Work, [listed])), Existing(directory, written), true);

        refusal.ShouldBeNull();
    }

    [Theory(Skip = FoldsCaseOnly, SkipUnless = nameof(FoldsCase))]
    [InlineData("T\u00e9am", "t\u00e9am", "te\u0301am", "T\u00e9am", "te\u0301am")]
    // No name matches as it is, and the reason given is the name that could not be compared.
    [InlineData("T\u00e9am", "t\u00e9am", "Te\u0301am", "Te\u0301am")]
    // The Kelvin sign decomposes to K, so a name outside ASCII and one inside it can be two forms of one name.
    [InlineData("Kit", "kit", "\u212ait", "\u212ait", "kit")]
    [InlineData("\u212ait", "\u212aIT", "KIT", "\u212ait", "KIT")]
    public void SharedDirectoryRefusal_AnotherListedNameTheRuntimeCannotDecompose_IsARefusal(
        string ownName, string writtenName, string other, params string[] listed)
    {
        string directory = Path.Combine(Work, ownName);
        string written = Path.Combine(Work, writtenName);
        string entry = Path.Combine(written, "A.cs");

        string? refusal = FilePathList.SharedDirectoryRefusal(
            entry, directory, Listing((Work, listed)), Existing(directory, written), false);

        refusal.ShouldBe(SharedDirectoryMessage(entry, directory, directory, writtenName, NotCompared(Work, other)));
    }

    [Theory(Skip = FoldsCaseOnly, SkipUnless = nameof(FoldsCase))]
    [InlineData("lists 2 names that match it without regard to case or Unicode normalization, so the two spellings can be two directories", "\u65e5", "Team", "team")]
    [InlineData("does not list that directory, so nothing shows the two spellings are one directory", "src")]
    public void SharedDirectoryRefusal_AListingThatNeedsNoDecomposingToBeRefused_GivesTheSameReasonWithoutIt(
        string why, params string[] listed)
    {
        string directory = Path.Combine(Work, "Team");
        string written = Path.Combine(Work, "team");
        string entry = Path.Combine(written, "A.cs");

        string? refusal = FilePathList.SharedDirectoryRefusal(
            entry, directory, Listing((Work, listed)), Existing(directory, written), false);

        refusal.ShouldBe(SharedDirectoryMessage(entry, directory, directory, "team", $"\"{Work}\" {why}"));
    }

    [Theory(Skip = FoldsCaseOnly, SkipUnless = nameof(FoldsCase))]
    [InlineData("Team", "team", "src", "Team")]
    [InlineData("T\u00e9am", "t\u00e9am", "T\u00e9am")]
    public void SharedDirectoryRefusal_NoOtherListedNameThatNeedsDecomposing_IsOneDirectoryWithoutIt(
        string ownName, string writtenName, params string[] listed)
    {
        string directory = Path.Combine(Work, ownName);
        string written = Path.Combine(Work, writtenName);

        string? refusal = FilePathList.SharedDirectoryRefusal(
            Path.Combine(written, "A.cs"), directory, Listing((Work, listed)), Existing(directory, written), false);

        refusal.ShouldBeNull();
    }

    [Fact(Skip = FoldsCaseOnly, SkipUnless = nameof(FoldsCase))]
    public void SharedDirectoryRefusal_AListedNameThatCannotBeNormalized_IsComparedAsItIs()
    {
        // Half of a surrogate pair, which NTFS stores and string.Normalize refuses.
        string directory = Path.Combine(Work, "Team");
        string written = Path.Combine(Work, "team");

        string? refusal = FilePathList.SharedDirectoryRefusal(
            Path.Combine(written, "A.cs"), directory, Listing((Work, ["\ud800", "Team"])), Existing(directory, written), true);

        refusal.ShouldBeNull();
    }

    [Theory(Skip = FoldsCaseOnly, SkipUnless = nameof(FoldsCase))]
    // A directory that keeps case apart lists the one name it holds.
    [InlineData("Team", "team")]
    [InlineData("team", "Team")]
    public void SharedDirectoryRefusal_OneListedNameWithASpellingThatFindsNoDirectory_IsARefusal(string found, string notFound)
    {
        string directory = Path.Combine(Work, "Team");
        string entry = Path.Combine(Work, "team", "src", "A.cs");

        string? refusal = FilePathList.SharedDirectoryRefusal(
            entry, directory, Listing((Work, ["Team"])), Existing(Path.Combine(Work, found)), true);

        var why = $"\"{Path.Combine(Work, notFound)}\" is not found as a directory, so nothing shows the two spellings are one directory";
        refusal.ShouldBe(SharedDirectoryMessage(entry, directory, directory, "team", why));
    }

    [Theory(Skip = FoldsCaseOnly, SkipUnless = nameof(FoldsCase))]
    [InlineData(false)]
    // The one name is read before the listing fails, and is not taken for the whole listing.
    [InlineData(true)]
    public void SharedDirectoryRefusal_AListingThatFails_IsARefusal(bool partOfTheWayThrough)
    {
        string directory = Path.Combine(Work, "Team");
        string written = Path.Combine(Work, "team");
        string entry = Path.Combine(written, "src", "A.cs");
        Func<string, IEnumerable<string>> listNames = partOfTheWayThrough
            ? _ => OneNameAndThenAFailure()
            : _ => throw new UnauthorizedAccessException("denied");

        string? refusal = FilePathList.SharedDirectoryRefusal(entry, directory, listNames, Existing(directory, written), true);

        refusal.ShouldBe(SharedDirectoryMessage(
            entry, directory, directory, "team", $"\"{Work}\" could not be listed, so nothing shows the two spellings are one directory"));

        static IEnumerable<string> OneNameAndThenAFailure()
        {
            yield return "Team";
            throw new IOException("the listing stopped");
        }
    }

    [Fact(Skip = FoldsCaseOnly, SkipUnless = nameof(FoldsCase))]
    public void SharedDirectoryRefusal_SecondDirectorySpeltInAnotherCase_IsLookedForUnderTheDirectorysOwnSpelling()
    {
        string users = Path.Combine(Work, "Users");
        string dev = Path.Combine(users, "Dev");
        string directory = Path.Combine(dev, "app");
        string entry = Path.Combine(Work, "users", "dev", "app", "A.cs");

        string? refusal = FilePathList.SharedDirectoryRefusal(
            entry,
            directory,
            Listing((Work, ["Users"]), (users, ["Dev", "dev"])),
            Existing(users, Path.Combine(Work, "users")), true);

        var why = $"\"{users}\" lists 2 names that match it without regard to case or Unicode normalization, so the two spellings can be two directories";
        refusal.ShouldBe(SharedDirectoryMessage(entry, directory, dev, "dev", why));
    }

    [Theory(Skip = FoldsCaseOnly, SkipUnless = nameof(FoldsCase))]
    [InlineData(false, "Repo")]
    [InlineData(true, "Repo", "repo")]
    public void SharedDirectoryRefusal_EntryBesideTheDirectory_IsJudgedOnTheDirectoriesTheyShare(bool refused, params string[] listed)
    {
        // The pattern is ../lib/A.cs, which is read from the solution's spelling of the directory above. The
        // directories below that one are not shared, and a listing of them would fail the test.
        string shared = Path.Combine(Work, "Repo");
        string written = Path.Combine(Work, "repo");
        string directory = Path.Combine(shared, "app");
        string entry = Path.Combine(written, "lib", "A.cs");

        string? refusal = FilePathList.SharedDirectoryRefusal(
            entry, directory, Listing((Work, listed)), Existing(shared, written), true);

        var why = $"\"{Work}\" lists 2 names that match it without regard to case or Unicode normalization, so the two spellings can be two directories";
        refusal.ShouldBe(refused ? SharedDirectoryMessage(entry, directory, shared, "repo", why) : null);
    }

    [Fact]
    public void SharedDirectoryRefusal_EverySharedDirectorySpeltAlike_ReadsNothing()
    {
        string directory = Path.Combine(Work, "Team");

        string? refusal = FilePathList.SharedDirectoryRefusal(
            Path.Combine(directory, "src", "A.cs"), directory, Listing(), Existing(), true);

        refusal.ShouldBeNull();
    }

    [Fact(Skip = "Only Windows spells a path with a drive letter.", SkipUnless = nameof(OnWindows))]
    public void SharedDirectoryRefusal_DriveLetterInAnotherCase_ReadsNothing()
    {
        // An agent often writes a drive letter in lower case, and it names the same drive.
        FilePathList.SharedDirectoryRefusal(@"c:\work\Team\A.cs", @"C:\work\Team", Listing(), Existing(), true).ShouldBeNull();
    }

    [Fact(Skip = "Only Windows has a volume a path can be relative to.", SkipUnless = nameof(OnWindows))]
    public void SharedDirectoryRefusal_EntryOnAnotherVolume_ReadsNothing()
    {
        // The two share no directory, though each path has names in the same places.
        FilePathList.SharedDirectoryRefusal(@"D:\other\A.cs", @"C:\work\Team", Listing(), Existing(), true).ShouldBeNull();
    }

    [Fact(Skip = "Windows and macOS take a path in another letter case for the same path.", SkipWhen = nameof(FoldsCase))]
    public void SharedDirectoryRefusal_WhereCaseIsNotFolded_ReadsNothing()
    {
        // The pattern is ../team/A.cs, which names what the entry names.
        string entry = Path.Combine(Work, "team", "A.cs");

        FilePathList.SharedDirectoryRefusal(entry, Path.Combine(Work, "Team"), Listing(), Existing(), true).ShouldBeNull();
    }

    [Theory(Skip = FoldsCaseOnly, SkipUnless = nameof(FoldsCase))]
    [InlineData(false)]
    [InlineData(true)]
    public void ThrowIfUnpassable_AnAbsoluteEntryInAnotherCaseOnADirectoryThatKeepsOneSpelling_IsLeftAlone(bool throughCallersFilter)
    {
        string above = _environment.CreateTempDirectory();
        string directory = Path.Combine(above, "Team");
        string written = Path.Combine(above, "team");
        SolutionFiles.Plant(directory, "src/A.cs");
        Assert.SkipUnless(
            Directory.Exists(written),
            "The temp directory keeps names that differ only in case apart, so the other spelling names no directory.");
        string[] entries = [Path.Combine(written, "src", "A.cs"), Path.Combine(written, "src", "*.cs")];

        Should.NotThrow(() => FilePathList.ThrowIfUnpassable(entries, directory, throughCallersFilter));
    }

    [Fact(Skip = FoldsCaseOnly, SkipUnless = nameof(FoldsCase))]
    public void ThrowIfUnpassable_AnAbsoluteEntryInAnotherCaseBesideANameOutsideAscii_IsRefusedOnlyWhereTheRuntimeCannotDecompose()
    {
        string above = _environment.CreateTempDirectory();
        string directory = Path.Combine(above, "Team");
        string written = Path.Combine(above, "team");
        SolutionFiles.Plant(directory, "A.cs");
        SolutionFiles.Plant(Path.Combine(above, "\u65e5"), "B.cs");
        Assert.SkipUnless(
            Directory.Exists(written),
            "The temp directory keeps names that differ only in case apart, so the other spelling names no directory.");
        string entry = Path.Combine(written, "A.cs");

        Exception? refusal = Record.Exception(() => FilePathList.ThrowIfUnpassable([entry], directory, false));

        string? expected = InvariantGlobalization
            ? SharedDirectoryMessage(entry, directory, directory, "team", NotCompared(above, "\u65e5"))
            : null;
        string? message = refusal?.Message;
        message.ShouldBe(expected);
    }

    [Theory(Skip = FoldsCaseOnly, SkipUnless = nameof(FoldsCase))]
    [InlineData(false)]
    [InlineData(true)]
    public void ThrowIfUnpassable_AnAbsoluteEntryInAnotherCaseWhoseDirectoryIsNotListed_IsRefused(bool throughCallersFilter)
    {
        string above = _environment.CreateTempDirectory();
        string directory = Path.Combine(above, "Team");
        string entry = Path.Combine(above, "team", "A.cs");

        var why = $"\"{above}\" does not list that directory, so nothing shows the two spellings are one directory";
        Should.Throw<UserErrorException>(() => FilePathList.ThrowIfUnpassable([entry], directory, throughCallersFilter))
            .Message.ShouldBe(SharedDirectoryMessage(entry, directory, directory, "team", why));
    }

    [Fact(Skip = FoldsCaseOnly, SkipUnless = nameof(FoldsCase))]
    public void ThrowIfUnpassable_AnAbsoluteEntryOutsideACallersFilter_IsNotJudgedOnASharedDirectorysCase()
    {
        // Through the filter the entry is not given relative to the filter's directory. Against a solution there
        // it is, as ../lib/A.cs.
        string above = _environment.CreateTempDirectory();
        string directory = Path.Combine(above, "Team", "filters");
        string entry = Path.Combine(above, "team", "lib", "A.cs");

        Should.NotThrow(() => FilePathList.ThrowIfUnpassable([entry], directory, true));
        Should.Throw<UserErrorException>(() => FilePathList.ThrowIfUnpassable([entry], directory, false));
    }

    private static void ShouldBeKeptWholeAndRefused(string entry, string solutionDirectory, string pattern, bool throughCallersFilter)
    {
        IReadOnlyList<string> split = FilePathList.Split([entry], solutionDirectory);

        split.ShouldBe([entry]);
        Should.Throw<UserErrorException>(() => FilePathList.ThrowIfUnpassable(split, solutionDirectory, throughCallersFilter))
            .Message.ShouldBe(
                $"The files entry \"{entry}\" holds \";\" or \",\" in the name of a directory it shares with "
                + $"\"{solutionDirectory}\", and the pattern jb would be given for it, \"{pattern}\", may not name the same "
                + "files. Nothing was inspected or cleaned up. If the entry joins several paths, pass each as an entry of "
                + "its own. If it is one path, rewrite it or leave it out, and do not respell it as a relative path that "
                + "holds \";\" or \",\", which would be split.");
    }

    private static string SemicolonRefusal(string entry)
    {
        return $"The files entry \"{entry}\" still holds \";\" after joined paths were split. jb reads \";\" as the "
               + "separator between include patterns, so the entry cannot reach it as one pattern. Nothing was "
               + "inspected or cleaned up.";
    }

    private static string NulRefusal(string shown)
    {
        return $"The files entry \"{shown}\" holds a NUL character, which cannot be passed on jb's command line. "
               + "Nothing was inspected or cleaned up.";
    }

    private static string InexactRefusal(string entry, string reason, string pattern)
    {
        return $"The files entry \"{entry}\" cannot be passed to jb exactly ({reason}): the pattern jb would be given "
               + $"for it, \"{pattern}\", could match files it does not name. Nothing was inspected or cleaned up. "
               + "Rewrite the entry or leave it out.";
    }

    /// <summary>Returns the reason given where the runtime cannot compare <paramref name="name" />.</summary>
    private static string NotCompared(string parent, string name)
    {
        return $"\"{parent}\" lists \"{name}\", and .NET's invariant globalization mode cannot tell whether that is "
               + "another form of the same name, so nothing shows the two spellings are one directory";
    }

    private static string SharedDirectoryMessage(string entry, string directory, string sharedDirectory, string writtenName, string why)
    {
        return $"The files entry \"{entry}\" spells \"{sharedDirectory}\", a directory it shares with \"{directory}\", as "
               + $"\"{writtenName}\", and {why}. The pattern jb would be given is relative to \"{directory}\", so it could "
               + "name files the entry does not. Nothing was inspected or cleaned up. Spell that directory as "
               + $"\"{directory}\" spells it, or leave the entry out.";
    }

    /// <summary>
    ///     Returns a lister that answers with the names given for a parent, compared by its exact spelling, and
    ///     fails the test for any other.
    /// </summary>
    private static Func<string, IEnumerable<string>> Listing(params (string Parent, string[] Names)[] listings)
    {
        return parent =>
        {
            foreach ((string listedParent, string[] names) in listings)
                if (string.Equals(listedParent, parent, StringComparison.Ordinal))
                    return names;

            // Not an exception FilesystemFailure covers, so it is not read as a listing that failed.
            throw new InvalidOperationException($"\"{parent}\" was listed, and this test expects no listing of it.");
        };
    }

    /// <summary>Returns a check that finds <paramref name="directories" />, by their exact spelling, and no others.</summary>
    private static Func<string, bool> Existing(params string[] directories)
    {
        return path => directories.Contains(path, StringComparer.Ordinal);
    }

    /// <summary>Returns the absolute path of <paramref name="below" />, spelt as given, in the solution directory.</summary>
    private string Absolute(string below)
    {
        return _solutionDirectory + "/" + below;
    }

    /// <summary>
    ///     Returns an absolute entry under the solution directory, long enough to pass the NT path limit.
    /// </summary>
    private string EntryBeyondTheOsPathLimit()
    {
        return _solutionDirectory + Path.DirectorySeparatorChar + new string('a', 40_000);
    }
}