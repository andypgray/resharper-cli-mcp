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
    private readonly FakeEnvironment _environment = new();
    private readonly string _solutionDirectory;

    public FilePathListTests()
    {
        _solutionDirectory = _environment.CurrentDirectory;
    }

    public static bool OnWindows => OperatingSystem.IsWindows();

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

    public void Dispose()
    {
        _environment.Dispose();
    }

    // Each row is one facet of the rule: split on "," and ";", trim each fragment, drop the empty ones, and keep
    // request order with the fragments in the joined entry's place.
    [Theory]
    [InlineData(new[] { "src/A.cs, src/B.cs" }, new[] { "src/A.cs", "src/B.cs" })]
    // A semicolon already reaches jb as its own separator (both tools join files with ";"), so without the split
    // inspect works and cleanup rejects it. Splitting makes the two agree.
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
    // absolute entry is an Ant pattern that matches nothing at all.
    [Theory]
    [InlineData("src/A.cs")]
    // Inspect's argument is globs, and an absolute one is just as unmatchable as an absolute path. Relativising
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
        // problem it looks like: being absolute at all is.
        const string solutionDirectory = @"C:\Users\dev\source\repos\app";
        const string entry = "c:/Users/dev/source/repos/app/tests/App.Tests/Foo/BarTests.cs";

        string pattern = FilePathList.ToIncludePattern(entry, solutionDirectory);

        pattern.ShouldBe("tests/App.Tests/Foo/BarTests.cs");
    }

    [Fact(Skip = "Only Windows has a volume a path can be relative to.", SkipUnless = nameof(OnWindows))]
    public void ToIncludePattern_PathOnAnotherVolume_StaysAbsolute()
    {
        // Two volumes have no relative path between them, so GetRelativePath hands the target back
        // unchanged. Nothing better exists: an --include that cannot be relativised cannot be made to match.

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

    [Fact]
    public void ToIncludePattern_PathTheRuntimeRejects_IsKeptVerbatimRatherThanThrowing()
    {
        // An embedded null throws out of the path APIs. Translation runs on the way to jb, so it
        // must leave a malformed entry for the validation that reports it rather than adding a crash.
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
    public void FindMissing_ABlankEntry_IsReportedAsMissingRatherThanThrowing()
    {
        // Inspect has no blank guard and must not grow one: a read-only tool that throws on a malformed
        // list is worse than one that names the entry it could not use.
        FilePathList.FindMissing([""], _solutionDirectory).ShouldBe([""]);
    }

    /// <summary>
    ///     Returns an absolute entry under the solution directory, long enough to pass the NT path limit.
    /// </summary>
    private string EntryBeyondTheOsPathLimit()
    {
        return _solutionDirectory + Path.DirectorySeparatorChar + new string('a', 40_000);
    }
}