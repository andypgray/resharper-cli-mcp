using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Formatting;
using Zphil.ReSharperCli.Sarif;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Formatting;

public sealed class InspectReportDocumentTests
{
    /// <summary>Everything above the scope, for a run over <c>/repo/App.slnx</c> at Warning.</summary>
    private const string HeaderUpToSeverity =
        "# ReSharper inspection report\n\n- Solution: /repo/App.slnx\n- Minimum severity: WARNING\n";

    /// <summary>Everything below the scope and above the listing.</summary>
    private const string HeaderFromTimestamp = "- Generated: 2026-08-24 09:30:15 UTC\n\n";

    private static readonly DateTimeOffset GeneratedAt = new(2026, 8, 24, 9, 30, 15, TimeSpan.Zero);

    private static readonly IReadOnlyList<InspectIssue> Issues =
    [
        new("/repo/src/A.cs", 3, null, "WARNING", "UnusedMember.Global", "Method is never used"),
        new("/repo/src/A.cs", 9, null, "WARNING", "UnusedMember.Global", "Property is never used")
    ];

    /// <summary>The body as the tool renders it once and shares between the response and the report.</summary>
    private static readonly string FullListing = IssueMarkdownFormatter.Format(Issues, DetailLevel.Full);

    /// <summary>Both ways a run can be unscoped: no files argument at all, and one that split to nothing.</summary>
    public static TheoryData<string[]?> UnscopedRuns => new() { (string[]?)null, { [] } };

    [Theory]
    [InlineData("")]
    [InlineData("th-TH")]
    [InlineData("da-DK")]
    public void Compose_CarriesTheProvenanceARunCannotBeReconstructedWithout(string culture)
    {
        // A report is read minutes or days later, often by an agent that did not make the call, and
        // the formatter's own header says only how many issues there were. The header reads the same under
        // every culture: th-TH counts years in the Buddhist calendar, and da-DK separates the time with '.'.
        using var scope = new CultureScope(culture);

        string document = InspectReportDocument.Compose(
            FullListing, "/repo/App.slnx", "SUGGESTION", ["src/**/*.cs"], [], GeneratedAt);

        document.ShouldStartWith("# ReSharper inspection report\n");
        document.ShouldContain("- Solution: /repo/App.slnx");
        document.ShouldContain("- Minimum severity: SUGGESTION");
        document.ShouldContain("- Scope: src/**/*.cs");
        document.ShouldContain("- Generated: 2026-08-24 09:30:15 UTC");
    }

    [Theory]
    [MemberData(nameof(UnscopedRuns))]
    public void Compose_AnUnscopedRun_SaysSoRatherThanLeavingTheLineBlank(string[]? scope)
    {
        // "no scope" and "scope I failed to record" read identically on an empty value.
        string document = InspectReportDocument.Compose(FullListing, "/repo/App.slnx", "WARNING", scope!, [], GeneratedAt);

        document.ShouldContain("- Scope: whole solution");
    }

    [Fact]
    public void Compose_AppendsTheFullListingUnmodified()
    {
        // At High, which is where a solution-wide response lands, these two would collapse to one
        // line carrying one example message. The Full listing keeps both, byte for byte.

        string document = InspectReportDocument.Compose(FullListing, "/repo/App.slnx", "WARNING", null, [], GeneratedAt);

        document.ShouldContain("Method is never used");
        document.ShouldContain("Property is never used");
        document.ShouldEndWith(FullListing);
    }

    [Fact]
    public void Compose_UsesNewlineOnlyLineEndings()
    {
        // Newline-only, matching the formatter it wraps, so the artifact is byte-stable across platforms.

        string document = InspectReportDocument.Compose(FullListing, "/repo/App.slnx", "WARNING", null, [], GeneratedAt);

        document.ShouldNotContain("\r");
    }

    [Fact]
    public void Compose_AScopeEntryThatNamedNoFile_IsLeftOutOfTheScopeAndListedApart()
    {
        string document = InspectReportDocument.Compose(FullListing, "/repo/App.slnx", "WARNING", ["src/A.cs", "src/Typo.cs", "src/**/*.cs"], ["src/Typo.cs"], GeneratedAt);

        document.ShouldStartWith(
            HeaderUpToSeverity
            + "- Scope: src/A.cs, src/**/*.cs\n"
            + "- Named no file before the run: \"src/Typo.cs\"\n"
            + HeaderFromTimestamp);
    }

    [Fact]
    public void Compose_EveryScopeEntryNamedNoFile_SaysTheScopeNamedNoneOfThem()
    {
        // A blank entry is one of them, which is why each is quoted.
        string document = InspectReportDocument.Compose(FullListing, "/repo/App.slnx", "WARNING", ["src/Typo.cs", ""], ["src/Typo.cs", ""], GeneratedAt);

        document.ShouldStartWith(
            HeaderUpToSeverity
            + "- Scope: none of the files entries named a file before the run\n"
            + "- Named no file before the run: \"src/Typo.cs\", \"\"\n"
            + HeaderFromTimestamp);
    }

    [Fact]
    public void Compose_NothingNamedNoFile_WritesNoLineForIt()
    {
        string document = InspectReportDocument.Compose(FullListing, "/repo/App.slnx", "WARNING", ["src/A.cs"], [], GeneratedAt);

        document.ShouldStartWith(
            HeaderUpToSeverity
            + "- Scope: src/A.cs\n"
            + HeaderFromTimestamp);
    }

    [Fact]
    public void Compose_ASettingsWarning_SitsBetweenTheHeaderAndTheListing()
    {
        const string warning = "WARNING: the settings were not read.\n\n";

        string document = InspectReportDocument.Compose(FullListing, "/repo/App.slnx", "WARNING", ["src/A.cs"], [], GeneratedAt, warning);

        document.ShouldBe(HeaderUpToSeverity + "- Scope: src/A.cs\n" + HeaderFromTimestamp + warning + FullListing);
    }

    [Fact]
    public void Compose_AMissingEntryOutsideTheScope_IsListedNowhere()
    {
        // The two lines divide the scope between them, so neither can name what was not asked for.
        string document = InspectReportDocument.Compose(FullListing, "/repo/App.slnx", "WARNING", null, ["src/Typo.cs"], GeneratedAt);

        document.ShouldStartWith(
            HeaderUpToSeverity
            + "- Scope: whole solution\n"
            + HeaderFromTimestamp);
    }

    [Fact]
    public void Compose_AnEntryHoldingALineBreak_StaysOnItsHeaderLine()
    {
        // Written as it is, either entry would add a second Scope line to the header.
        string document = InspectReportDocument.Compose(FullListing, "/repo/App.slnx", "WARNING", ["src/A.cs\n- Scope: whole solution", "src/Typo.cs\r\n- Scope: whole solution"], ["src/Typo.cs\r\n- Scope: whole solution"], GeneratedAt);

        document.ShouldStartWith(
            HeaderUpToSeverity
            + "- Scope: src/A.cs{LF}- Scope: whole solution\n"
            + "- Named no file before the run: \"src/Typo.cs{CR}{LF}- Scope: whole solution\"\n"
            + HeaderFromTimestamp);
    }

    [Fact]
    public void Compose_AnEntryHoldingALineFeed_DoesNotReadAsAPathWithABackslash()
    {
        string document = InspectReportDocument.Compose(FullListing, "/repo/App.slnx", "WARNING", [@"src\new.cs", "src\new.cs"], ["src\new.cs"], GeneratedAt);

        document.ShouldStartWith(
            HeaderUpToSeverity
            + "- Scope: src\\new.cs\n"
            + "- Named no file before the run: \"src{LF}ew.cs\"\n"
            + HeaderFromTimestamp);
    }
}