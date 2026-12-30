using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Formatting;
using Zphil.ReSharperCli.Services;

namespace Zphil.ReSharperCli.Tests.Formatting;

public sealed class SharedCompileNoteTests
{
    private const string Header =
        "NOTE: 1 file(s) in this cleanup may be compiled by more than one project. jb cleans a file as one project "
        + "sees it, so a using that only another project needs may have been removed. Build before relying on this "
        + "result. A profile that leaves usings alone, such as \"Built-in: Reformat Code\", cleans such a file "
        + "without that risk.";

    private static readonly MayCompile ByDirectory = new("A/A.csproj", null);
    private static readonly MayCompile ByLink = new("C/C.csproj", "../A/Foo.cs");

    [Fact]
    public void For_NoSharedFile_SaysNothing()
    {
        SharedCompileNote.For(SharedCompileFindings.None).ShouldBe("");

        // Entries not checked raise no note on their own.
        SharedCompileNote.For(new SharedCompileFindings([], 3)).ShouldBe("");
    }

    [Fact]
    public void For_OneChangedFile_NamesItItsProjectsAndTheCure()
    {
        SharedCompileFindings findings = Findings(0, new SharedFile("A/Foo.cs", CleanupFileStatus.Changed, [ByDirectory, ByLink]));

        string note = SharedCompileNote.For(findings);

        note.ShouldBe(
            "NOTE: 1 file(s) in this cleanup may be compiled by more than one project. jb cleans a file as one project "
            + "sees it, so a using that only another project needs may have been removed. Build before relying on this "
            + "result. A profile that leaves usings alone, such as \"Built-in: Reformat Code\", cleans such a file "
            + "without that risk.\n"
            + "  - A/Foo.cs (changed): A/A.csproj (its directory holds it), C/C.csproj (Compile Include \"../A/Foo.cs\")\n\n");
    }

    [Fact]
    public void For_FileThatCouldNotBeHashed_LabelsItStatusUnknown()
    {
        SharedCompileFindings findings = Findings(0, new SharedFile("A/Foo.cs", CleanupFileStatus.StatusUnknown, [ByDirectory, ByLink]));

        string note = SharedCompileNote.For(findings);

        note.ShouldContain("\n  - A/Foo.cs (status unknown): A/A.csproj (its directory holds it), C/C.csproj (Compile Include \"../A/Foo.cs\")");
    }

    [Fact]
    public void For_IncludeLongerThanTheCap_QuotesItsStartAndCountsItsLength()
    {
        string include = "../A/Foo.cs;" + string.Concat(Enumerable.Range(0, 20).Select(index => $"../Gen/File{index:00}.cs;"));
        SharedCompileFindings findings = Findings(0, new SharedFile("A/Foo.cs", CleanupFileStatus.Changed, [ByDirectory, new MayCompile("C/C.csproj", include)]));

        string note = SharedCompileNote.For(findings);

        note.ShouldEndWith(
            "\n  - A/Foo.cs (changed): A/A.csproj (its directory holds it), C/C.csproj (Compile Include "
            + $"\"{include[..80]}\", the first 80 of its {include.Length} characters)\n\n");
    }

    [Theory]
    [InlineData(79, 79)]
    [InlineData(78, 80)]
    public void For_LongIncludeWithASurrogatePairAtTheCap_NeverQuotesHalfOfIt(int before, int quoted)
    {
        // The pair takes two of the characters counted, so 79 before it put the cap between its halves.
        string include = new string('a', before) + "\U0001F600.cs;../A/Foo.cs";
        SharedCompileFindings findings = Findings(0, new SharedFile("A/Foo.cs", CleanupFileStatus.Changed, [ByDirectory, new MayCompile("C/C.csproj", include)]));

        string note = SharedCompileNote.For(findings);

        note.ShouldEndWith($"C/C.csproj (Compile Include \"{include[..quoted]}\", the first {quoted} of its {include.Length} characters)\n\n");
    }

    [Fact]
    public void For_IncludeAsLongAsTheCap_QuotesItWhole()
    {
        string include = "../" + new string('a', 74) + ".cs";
        SharedCompileFindings findings = Findings(0, new SharedFile("A/Foo.cs", CleanupFileStatus.Changed, [ByDirectory, new MayCompile("C/C.csproj", include)]));

        string note = SharedCompileNote.For(findings);

        note.ShouldEndWith($"C/C.csproj (Compile Include \"{include}\")\n\n");
    }

    [Fact]
    public void For_MoreProjectsThanTheCap_NamesTwoThenCountsTheRest()
    {
        MayCompile[] compilers = [ByDirectory, new("B/B.csproj", "../A/Foo.cs"), ByLink];
        SharedCompileFindings findings = Findings(0, new SharedFile("A/Foo.cs", CleanupFileStatus.Changed, compilers));

        string note = SharedCompileNote.For(findings);

        note.ShouldEndWith("A/A.csproj (its directory holds it), B/B.csproj (Compile Include \"../A/Foo.cs\") (+1 more)\n\n");
    }

    [Fact]
    public void For_MoreFilesThanTheCap_ListsTenThenCountsTheRest()
    {
        SharedFile[] files = Enumerable.Range(0, 13)
            .Select(index => new SharedFile($"src/File{index:00}.cs", CleanupFileStatus.Changed, [ByDirectory, ByLink]))
            .ToArray();

        string note = SharedCompileNote.For(Findings(0, files));

        note.ShouldStartWith("NOTE: 13 file(s) in this cleanup");
        note.ShouldContain("  - src/File09.cs (changed)");
        note.ShouldNotContain("src/File10.cs");
        note.ShouldEndWith("\n  (+3 more)\n\n");
    }

    [Fact]
    public void For_EntriesItCouldNotAnswerFor_CountsThemAfterTheList()
    {
        SharedCompileFindings findings = Findings(2, new SharedFile("A/Foo.cs", CleanupFileStatus.Changed, [ByDirectory, ByLink]));

        string note = SharedCompileNote.For(findings);

        note.ShouldEndWith(
            "\nNot checked: 2 other entry(s), which are wildcard patterns, files other than .cs and .vb, or files in a solution this server could not read in full.\n\n");
    }

    [Fact]
    public void For_CleanupOfACallersSolutionFilter_NamesTheSolutionToBuild()
    {
        SharedCompileFindings findings = Findings(0, new SharedFile("A/Foo.cs", CleanupFileStatus.Changed, [ByDirectory, ByLink]))
            with
            {
                SolutionBehindFilter = "C:/repo/App.slnx"
            };

        string note = SharedCompileNote.For(findings);

        note.ShouldBe(
            Header + "\n"
                   + "This cleanup ran against a solution filter, and a build of that filter can leave out a project listed here. Build the solution it names, \"C:/repo/App.slnx\".\n"
                   + "  - A/Foo.cs (changed): A/A.csproj (its directory holds it), C/C.csproj (Compile Include \"../A/Foo.cs\")\n\n");
    }

    private static SharedCompileFindings Findings(int notChecked, params SharedFile[] shared)
    {
        return new SharedCompileFindings(shared, notChecked);
    }
}