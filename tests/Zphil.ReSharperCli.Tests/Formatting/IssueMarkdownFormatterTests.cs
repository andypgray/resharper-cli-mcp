using System.Text;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Formatting;
using Zphil.ReSharperCli.Sarif;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Formatting;

/// <summary>
///     Pins the inspection listing's exact text at each <see cref="DetailLevel" />, rendered from one fixture
///     that hits every branch of the ladder.
/// </summary>
public sealed class IssueMarkdownFormatterTests
{
    private const string OrderPath = @"C:\repo\src\Dto\Order.cs";
    private const string ControllerPath = @"C:\repo\src\Api\OrdersController.cs";
    private const string RepositoryPath = @"C:\repo\src\Data\OrderRepository.cs";

    private const string RedundantUsingMessage =
        "Using directive is not required by the code and can be safely removed";

    private const string NullReferenceMessage = "Possible 'System.NullReferenceException'";

    /// <summary>
    ///     Every level a reduction can settle at, which is every level but Full, derived from the enum so a level
    ///     added later is covered without an edit. Names, because the enum is internal.
    /// </summary>
    public static TheoryData<string> ReducibleLevels =>
        new(Enum.GetNames<DetailLevel>().Where(name => name != nameof(DetailLevel.Full)));

    [Fact]
    public void Format_NoIssues_ReturnsTheSameLiteralAtEveryLevel()
    {
        DetailLevels.RenderEach(level => IssueMarkdownFormatter.Format([], level))
            .Where(rendering => rendering.Value != "No issues found.")
            .ShouldBeEmpty();
    }

    [Fact]
    public void Format_ThreeIssuesAcrossTwoFiles_ProducesExactMarkdown()
    {
        string result = IssueMarkdownFormatter.Format(ThreeIssuesAcrossTwoFiles(), DetailLevel.Full);

        // A scoped scan that fits is returned at Full, so Full must not move by a character. The
        // header counts issues and distinct files.
        const string expected =
            "Found 3 issue(s) across 2 file(s):\n" +
            "\n" +
            "### A.cs\n" +
            "- **Line 1** [WARNING] `Rule1`: msg one\n" +
            "- **Line 5** [ERROR] `Rule2`: msg two\n" +
            "\n" +
            "### B.cs\n" +
            "- **Line 9** [SUGGESTION] `Rule3`: msg three\n";
        result.ShouldBe(expected);
    }

    [Fact]
    public void Format_IssuesInterleavedByFile_GroupsUnderFirstSeenFileOrder()
    {
        List<InspectIssue> issues =
        [
            new("B.cs", 1, null, "WARNING", "R1", "m1"),
            new("A.cs", 2, null, "WARNING", "R2", "m2"),
            new("B.cs", 3, null, "WARNING", "R3", "m3")
        ];

        string result = IssueMarkdownFormatter.Format(issues, DetailLevel.Full);

        // B.cs is seen first but sorts last, so a listing ordered by name rather than first sight
        // reds here. Both B.cs issues are collected before the A.cs heading begins.
        result.ShouldContainInOrder("### B.cs", "`R3`", "### A.cs");
    }

    [Fact]
    public void Format_EveryLevel_IsLineFeedOnlyAndAscii()
    {
        // StringBuilder.AppendLine would emit \r\n here on Windows; every level joins with \n.
        IReadOnlyDictionary<DetailLevel, string> renderings =
            DetailLevels.RenderEach(level => IssueMarkdownFormatter.Format(Mixed(), level));
        renderings.Where(rendering => rendering.Value.Contains("\r\n")).ShouldBeEmpty();
        renderings.Where(rendering => !Ascii.IsValid(rendering.Value)).ShouldBeEmpty(); // no em dash, for example
    }

    [Fact]
    public void Format_EveryLevel_StartsWithTheSameFoundHeader()
    {
        // The header is invariant at every level (Minimal swaps the ':' for a '.'), so a
        // caller can anchor on it without knowing which level fired.
        DetailLevels.RenderEach(level => IssueMarkdownFormatter.Format(Mixed(), level))
            .Where(rendering => !rendering.Value.StartsWith("Found 11 issue(s) across 3 file(s)", StringComparison.Ordinal))
            .ShouldBeEmpty();
    }

    [Fact]
    public void Format_Full_ListsEveryIssueOnItsOwnLine()
    {
        string result = IssueMarkdownFormatter.Format(Mixed(), DetailLevel.Full);

        result.ShouldBe(
            "Found 11 issue(s) across 3 file(s):\n"
            + "\n"
            + $"### {OrderPath}\n"
            + "- **Line 13** [WARNING] `NotAccessedPositionalProperty.Global`: Positional property 'CustomerReference' is never used\n"
            + "- **Line 14** [WARNING] `NotAccessedPositionalProperty.Global`: Positional property 'PlacedOn' is never used\n"
            + "- **Line 15** [WARNING] `NotAccessedPositionalProperty.Global`: Positional property 'Total' is never used\n"
            + "- **Line 20** [WARNING] `NotAccessedPositionalProperty.Global`: Positional property 'Notes' is never used\n"
            + "- **Line 40** [SUGGESTION] `UnusedMember.Global`: Method 'Total' is never used\n"
            + "\n"
            + $"### {ControllerPath}\n"
            + $"- **Line 1** [WARNING] `RedundantUsingDirective`: {RedundantUsingMessage}\n"
            + $"- **Line 2** [WARNING] `RedundantUsingDirective`: {RedundantUsingMessage}\n"
            + $"- **Line 3** [WARNING] `RedundantUsingDirective`: {RedundantUsingMessage}\n"
            + "\n"
            + $"### {RepositoryPath}\n"
            + "- **Line 12** [ERROR] `.CSharpErrors`: Cannot resolve symbol 'OrderDto'\n"
            + $"- **Line 5** [WARNING] `PossibleNullReferenceException`: {NullReferenceMessage}\n"
            + $"- **Line 5** [WARNING] `PossibleNullReferenceException`: {NullReferenceMessage}\n");
    }

    [Fact]
    public void Format_High_CollapsesRepeatedRulesWithinAFileToOneLine()
    {
        string result = IssueMarkdownFormatter.Format(Mixed(), DetailLevel.High);

        // A run and a stray line compress to "13-15, 20"; the group's messages differ so the child
        // is an example, while RedundantUsingDirective's three identical messages render bare (lossless);
        // the two issues sharing line 5 dedupe in the range list while x2 keeps the true count.
        result.ShouldBe(
            "Found 11 issue(s) across 3 file(s):\n"
            + "\n"
            + $"### {OrderPath}\n"
            + "- **`NotAccessedPositionalProperty.Global`** [WARNING] x4, lines 13-15, 20\n"
            + "  - e.g. Positional property 'CustomerReference' is never used\n"
            + "- **Line 40** [SUGGESTION] `UnusedMember.Global`: Method 'Total' is never used\n"
            + "\n"
            + $"### {ControllerPath}\n"
            + "- **`RedundantUsingDirective`** [WARNING] x3, lines 1-3\n"
            + $"  - {RedundantUsingMessage}\n"
            + "\n"
            + $"### {RepositoryPath}\n"
            + "- **Line 12** [ERROR] `.CSharpErrors`: Cannot resolve symbol 'OrderDto'\n"
            + "- **`PossibleNullReferenceException`** [WARNING] x2, lines 5\n"
            + $"  - {NullReferenceMessage}\n");
    }

    [Fact]
    public void Format_Medium_FewerFilesThanTheCap_IsByteIdenticalToHigh()
    {
        // The free-skip property: with 3 files against a cap of 8, Medium has nothing to omit, so
        // ProgressiveRenderer's content-equality check skips the level rather than reporting a reduction
        // that changed nothing. Holds only because Medium selects by count but emits in first-seen order.
        IssueMarkdownFormatter.Format(Mixed(), DetailLevel.Medium)
            .ShouldBe(IssueMarkdownFormatter.Format(Mixed(), DetailLevel.High));
    }

    [Fact]
    public void Format_Medium_MoreFilesThanTheCap_ListsTheMostAffectedInFirstSeenOrder()
    {
        string result = IssueMarkdownFormatter.Format(NineFiles(), DetailLevel.Medium);

        // F9 is seen last but is the most affected, so it survives the top-8 selection and still
        // renders last; F8, a singleton beyond the cap, is collapsed to the trailing count.
        result.ShouldBe(
            "Found 10 issue(s) across 9 file(s):\n"
            + "\n"
            + "### src/F1.cs\n"
            + "- **Line 1** [WARNING] `R`: m1\n"
            + "\n"
            + "### src/F2.cs\n"
            + "- **Line 2** [WARNING] `R`: m2\n"
            + "\n"
            + "### src/F3.cs\n"
            + "- **Line 3** [WARNING] `R`: m3\n"
            + "\n"
            + "### src/F4.cs\n"
            + "- **Line 4** [WARNING] `R`: m4\n"
            + "\n"
            + "### src/F5.cs\n"
            + "- **Line 5** [WARNING] `R`: m5\n"
            + "\n"
            + "### src/F6.cs\n"
            + "- **Line 6** [WARNING] `R`: m6\n"
            + "\n"
            + "### src/F7.cs\n"
            + "- **Line 7** [WARNING] `R`: m7\n"
            + "\n"
            + "### src/F9.cs\n"
            + "- **`R`** [WARNING] x2, lines 9, 20\n"
            + "  - e.g. m9\n"
            + "\n"
            + "  (+1 file(s) with 1 issue(s), not listed)");
    }

    [Fact]
    public void Format_Low_ReplacesTheListingWithRuleAndFileRollups()
    {
        string result = IssueMarkdownFormatter.Format(Mixed(), DetailLevel.Low);

        // Rules rank by count alone (never severity first), ties break on rule id; files rank by
        // count with first-seen keeping the two 3-issue files in source order.
        result.ShouldBe(
            "Found 11 issue(s) across 3 file(s):\n"
            + "\n"
            + "By rule (5 of 5):\n"
            + "  `NotAccessedPositionalProperty.Global` [WARNING]: 4 issue(s) in 1 file(s)\n"
            + "  `RedundantUsingDirective` [WARNING]: 3 issue(s) in 1 file(s)\n"
            + "  `PossibleNullReferenceException` [WARNING]: 2 issue(s) in 1 file(s)\n"
            + "  `.CSharpErrors` [ERROR]: 1 issue(s) in 1 file(s)\n"
            + "  `UnusedMember.Global` [SUGGESTION]: 1 issue(s) in 1 file(s)\n"
            + "\n"
            + "By file (3 of 3):\n"
            + $"  {OrderPath}: 4 WARNING, 1 SUGGESTION\n"
            + $"  {ControllerPath}: 3 WARNING\n"
            + $"  {RepositoryPath}: 1 ERROR, 2 WARNING");
    }

    [Fact]
    public void Format_Low_MoreRulesAndFilesThanItLists_CountsTheRestOfEach()
    {
        string result = IssueMarkdownFormatter.Format(SeventeenRuleRowsAcrossTwelveFiles(), DetailLevel.Low);

        // R01 is reported at two severities and keeps a row for each, since the row prints the severity.
        result.ShouldBe(
            "Found 18 issue(s) across 12 file(s):\n"
            + "\n"
            + "By rule (15 of 17):\n"
            + "  `R01` [SUGGESTION]: 2 issue(s) in 2 file(s)\n"
            + "  `R01` [WARNING]: 1 issue(s) in 1 file(s)\n"
            + "  `R02` [WARNING]: 1 issue(s) in 1 file(s)\n"
            + "  `R03` [WARNING]: 1 issue(s) in 1 file(s)\n"
            + "  `R04` [WARNING]: 1 issue(s) in 1 file(s)\n"
            + "  `R05` [WARNING]: 1 issue(s) in 1 file(s)\n"
            + "  `R06` [WARNING]: 1 issue(s) in 1 file(s)\n"
            + "  `R07` [WARNING]: 1 issue(s) in 1 file(s)\n"
            + "  `R08` [WARNING]: 1 issue(s) in 1 file(s)\n"
            + "  `R09` [WARNING]: 1 issue(s) in 1 file(s)\n"
            + "  `R10` [WARNING]: 1 issue(s) in 1 file(s)\n"
            + "  `R11` [WARNING]: 1 issue(s) in 1 file(s)\n"
            + "  `R12` [WARNING]: 1 issue(s) in 1 file(s)\n"
            + "  `R13` [WARNING]: 1 issue(s) in 1 file(s)\n"
            + "  `R14` [WARNING]: 1 issue(s) in 1 file(s)\n"
            + "  (+2 rule(s) not listed)\n"
            + "\n"
            + "By file (10 of 12):\n"
            + "  src/F01.cs: 2 WARNING, 1 SUGGESTION\n"
            + "  src/F02.cs: 2 WARNING, 1 SUGGESTION\n"
            + "  src/F03.cs: 2 WARNING\n"
            + "  src/F04.cs: 2 WARNING\n"
            + "  src/F05.cs: 1 WARNING\n"
            + "  src/F06.cs: 1 WARNING\n"
            + "  src/F07.cs: 1 WARNING\n"
            + "  src/F08.cs: 1 WARNING\n"
            + "  src/F09.cs: 1 WARNING\n"
            + "  src/F10.cs: 1 WARNING\n"
            + "  (+2 file(s) not listed)");
    }

    [Fact]
    public void Format_Minimal_IsSingleLineOfTotalsSeveritiesAndTopRules()
    {
        string result = IssueMarkdownFormatter.Format(Mixed(), DetailLevel.Minimal);

        result.ShouldBe(
            "Found 11 issue(s) across 3 file(s). 1 ERROR, 9 WARNING, 1 SUGGESTION. "
            + "Top rules: `NotAccessedPositionalProperty.Global` x4, `RedundantUsingDirective` x3, "
            + "`PossibleNullReferenceException` x2 (+2 rule(s) not listed).");
    }

    [Fact]
    public void Format_Minimal_ARuleReportedAtTwoSeverities_IsListedOnceWithItsWholeCount()
    {
        string result = IssueMarkdownFormatter.Format(OneRuleAtTwoSeverities(), DetailLevel.Minimal);

        // R1's four issues outrank R2's three only when counted together, and it is one of four rules, so one
        // is left unlisted. R4 is seen before R3 and has the same count, so only the tie-break on rule id lists R3.
        result.ShouldBe(
            "Found 9 issue(s) across 2 file(s). 7 WARNING, 2 SUGGESTION. "
            + "Top rules: `R1` x4, `R2` x3, `R3` x1 (+1 rule(s) not listed).");
    }

    [Fact]
    public void Format_High_NoRuleRepeatsWithinAFile_IsByteIdenticalToFull()
    {
        List<InspectIssue> issues = ThreeIssuesAcrossTwoFiles();

        // Nothing to collapse, so High costs nothing and ProgressiveRenderer skips it.
        IssueMarkdownFormatter.Format(issues, DetailLevel.High)
            .ShouldBe(IssueMarkdownFormatter.Format(issues, DetailLevel.Full));
    }

    [Fact]
    public void Format_LowerLevelsAreMonotonicallySmaller()
    {
        IReadOnlyList<InspectIssue> issues = SolutionWideRepetition();

        List<int> lengths = Enum.GetValues<DetailLevel>()
            .Select(level => IssueMarkdownFormatter.Format(issues, level).Length)
            .ToList();

        // A level that accidentally grows would make ProgressiveRenderer's walk pointless.
        lengths.ShouldBe(lengths.OrderByDescending(length => length).ToList());
    }

    [Fact]
    public void Render_SolutionWideRepetition_SelectsHighUnderTheDefaultBudget()
    {
        IReadOnlyList<InspectIssue> issues = SolutionWideRepetition();
        const int maxChars = 25_000;
        string full = IssueMarkdownFormatter.Format(issues, DetailLevel.Full);

        string result = ProgressiveRenderer.Render(
            issues, IssueMarkdownFormatter.Format, maxChars,
            level => IssueMarkdownFormatter.DescribeReduction(level, 12, false, false)).Text;

        // This pins the size arithmetic: if a format change pushes High past the budget, this
        // fails loudly instead of silently degrading every solution-wide run to Medium.
        full.Length.ShouldBeGreaterThan(maxChars); // precondition: Full did not fit
        result.Length.ShouldBeLessThanOrEqualTo(maxChars); // note included, so the budget holds
        result.ShouldStartWith("Found 150 issue(s) across 24 file(s):"); // header intact, no mid-line chop
        result.ShouldContain("--- DETAIL REDUCED ---");
        result.ShouldContain("Reduced to High");
        result.ShouldContain("x30, lines "); // the repeated rule collapsed rather than filling the budget
    }

    [Theory]
    [InlineData("13,14,15", "13-15")] // a run collapses
    [InlineData("13,15", "13, 15")] // a gap does not
    [InlineData("3,1,2", "1-3")] // input order is irrelevant
    [InlineData("5,5", "5")] // two issues on one line dedupe; the x{n} count carries the true total
    [InlineData("7", "7")]
    [InlineData("1,2,4,5,6,9", "1-2, 4-6, 9")]
    public void FormatLineRanges_CollapsesRunsAndSortsAscending(string input, string expected)
    {
        IEnumerable<int> lines = input.Split(',').Select(int.Parse);

        IssueMarkdownFormatter.FormatLineRanges(lines).ShouldBe(expected);
    }

    [Fact]
    public void FormatLineRanges_MoreRangesThanTheCap_ListsTwelveThenCountsTheRest()
    {
        // 30 alternating lines never collapse, so each is its own range.
        List<int> lines = Enumerable.Range(0, 30).Select(i => 1 + i * 2).ToList();

        string result = IssueMarkdownFormatter.FormatLineRanges(lines);

        result.ShouldBe("1, 3, 5, 7, 9, 11, 13, 15, 17, 19, 21, 23 (+18 more)");
    }

    [Theory]
    [InlineData(nameof(DetailLevel.Medium))]
    [InlineData(nameof(DetailLevel.Low))]
    [InlineData(nameof(DetailLevel.Minimal))]
    public void DescribeReduction_LevelsThatDropContent_CarryBothRemediesWithTheReportLast(string levelName)
    {
        var level = Enum.Parse<DetailLevel>(levelName);

        string description = IssueMarkdownFormatter.DescribeReduction(level, 12, false, false);

        // Narrowing is "ask for less", the report is "get all of it out of band", and the second is
        // the better answer for a caller reading this note because it wanted the detail.
        description.ShouldContain(IssueMarkdownFormatter.NarrowingHint);
        description.ShouldEndWith(IssueMarkdownFormatter.FullReportHint);
    }

    [Fact]
    public void DescribeReduction_High_OmitsTheNarrowingHintButOffersTheReport()
    {
        string description = IssueMarkdownFormatter.DescribeReduction(DetailLevel.High, 12, false, false);

        // High is the level a solution-wide run usually lands on, and re-running scoped is a whole
        // solution's analysis again, so telling the agent to do that here would be noise. A report is the
        // opposite trade: it recovers the messages High collapsed, for no extra jb work.
        description.ShouldNotContain("Narrow the scan");
        description.ShouldContain("Every issue is still counted.");
        description.ShouldEndWith(IssueMarkdownFormatter.FullReportHint);
    }

    [Theory]
    [MemberData(nameof(ReducibleLevels))]
    public void DescribeReduction_AReportAlreadyWritten_OffersNoReportAtAnyLevel(string levelName)
    {
        // InspectReportNote has already named the file in the banner. Telling a caller to do what
        // it just did is worse than saying nothing.
        var level = Enum.Parse<DetailLevel>(levelName);

        IssueMarkdownFormatter.DescribeReduction(level, 12, true, false)
            .ShouldNotContain(IssueMarkdownFormatter.FullReportHint);
    }

    [Theory]
    [InlineData(nameof(DetailLevel.Medium))]
    [InlineData(nameof(DetailLevel.Low))]
    [InlineData(nameof(DetailLevel.Minimal))]
    public void DescribeReduction_TheLevelTheCallerAskedFor_DropsNarrowingAndKeepsTheReportOffer(string levelName)
    {
        // The same principle the report flag settled, in the other direction: a caller that
        // passed detail has already asked for less, so "ask for less" is the one remedy that cannot help
        // it. A report is the opposite trade and still can.
        var level = Enum.Parse<DetailLevel>(levelName);

        string description = IssueMarkdownFormatter.DescribeReduction(level, 12, false, true);

        description.ShouldNotContain(IssueMarkdownFormatter.NarrowingHint);
        description.ShouldEndWith(IssueMarkdownFormatter.FullReportHint);
    }

    [Fact]
    public void DescribeReduction_Low_IsOneSentenceWithTheNarrowingHintSpliced()
    {
        // The forced-down wording verbatim, with the narrowing hint spliced in and with it suppressed:
        // suppressing the hint must not move a byte of the rest.
        IssueMarkdownFormatter.DescribeReduction(DetailLevel.Low, 12, false, false).ShouldBe(
            "the per-file listing is replaced by a rollup of the top rules and the top files. "
            + "Narrow the scan with the files parameter or raise severity. "
            + "Set report to Markdown to have every finding written to a file with its own message.");

        IssueMarkdownFormatter.DescribeReduction(DetailLevel.Low, 12, false, true).ShouldBe(
            "the per-file listing is replaced by a rollup of the top rules and the top files. "
            + "Set report to Markdown to have every finding written to a file with its own message.");
    }

    [Fact]
    public void DescribeReduction_ANoIssueResult_SaysNothingAtAnyLevel()
    {
        // Format returns "No issues found." at every level, so a capped render of an empty result gives up
        // nothing. A note there would claim totals and the top rules were all that survived a listing that
        // never existed, and close with an offer to write the findings to a file when there are none. An
        // empty description is this directory's idiom for "nothing to say", and the renderer reads it as "no
        // reduction happened".
        DetailLevels.RenderEach(level => IssueMarkdownFormatter.DescribeReduction(level, 0, false, false))
            .Where(note => note.Value.Length > 0)
            .ShouldBeEmpty();
    }

    [Fact]
    public void DescribeReduction_OneIssue_StillDescribesTheReduction()
    {
        // The gate is "nothing was rendered", not "not much was". A single issue is still a listing that
        // Minimal replaces with a count, so the note is owed.
        IssueMarkdownFormatter.DescribeReduction(DetailLevel.Minimal, 1, false, false).ShouldNotBeEmpty();
    }

    /// <summary>
    ///     Returns 11 issues over 3 files, hitting every branch: four issues of one rule with differing messages
    ///     on a run plus a stray line, a singleton inside that collapsing file, three issues of one rule with
    ///     identical messages, one ERROR for the severity ordering, and two issues sharing a line.
    /// </summary>
    private static List<InspectIssue> Mixed()
    {
        return
        [
            new InspectIssue(OrderPath, 13, null, "WARNING", "NotAccessedPositionalProperty.Global",
                "Positional property 'CustomerReference' is never used"),
            new InspectIssue(OrderPath, 14, null, "WARNING", "NotAccessedPositionalProperty.Global",
                "Positional property 'PlacedOn' is never used"),
            new InspectIssue(OrderPath, 15, null, "WARNING", "NotAccessedPositionalProperty.Global",
                "Positional property 'Total' is never used"),
            new InspectIssue(OrderPath, 20, null, "WARNING", "NotAccessedPositionalProperty.Global",
                "Positional property 'Notes' is never used"),
            new InspectIssue(OrderPath, 40, null, "SUGGESTION", "UnusedMember.Global", "Method 'Total' is never used"),
            new InspectIssue(ControllerPath, 1, null, "WARNING", "RedundantUsingDirective", RedundantUsingMessage),
            new InspectIssue(ControllerPath, 2, null, "WARNING", "RedundantUsingDirective", RedundantUsingMessage),
            new InspectIssue(ControllerPath, 3, null, "WARNING", "RedundantUsingDirective", RedundantUsingMessage),
            new InspectIssue(RepositoryPath, 12, null, "ERROR", ".CSharpErrors", "Cannot resolve symbol 'OrderDto'"),
            new InspectIssue(RepositoryPath, 5, null, "WARNING", "PossibleNullReferenceException", NullReferenceMessage),
            new InspectIssue(RepositoryPath, 5, null, "WARNING", "PossibleNullReferenceException", NullReferenceMessage)
        ];
    }

    /// <summary>Returns three issues over two files, each a distinct rule: the scoped-scan shape.</summary>
    private static List<InspectIssue> ThreeIssuesAcrossTwoFiles()
    {
        return
        [
            new InspectIssue("A.cs", 1, null, "WARNING", "Rule1", "msg one"),
            new InspectIssue("A.cs", 5, null, "ERROR", "Rule2", "msg two"),
            new InspectIssue("B.cs", 9, null, "SUGGESTION", "Rule3", "msg three")
        ];
    }

    /// <summary>
    ///     Returns nine files, one issue each except the last-seen, which has two. Past Medium's cap of eight, so
    ///     the top-8 selection and the first-seen emission order are both observable.
    /// </summary>
    private static List<InspectIssue> NineFiles()
    {
        List<InspectIssue> issues = [];
        for (var i = 1; i <= 9; i++) issues.Add(new InspectIssue($"src/F{i}.cs", i, null, "WARNING", "R", $"m{i}"));

        issues.Add(new InspectIssue("src/F9.cs", 20, null, "WARNING", "R", "m9b"));
        return issues;
    }

    /// <summary>
    ///     Returns sixteen rules, one warning each, dealt in turn over twelve files, plus two suggestions of the
    ///     first rule in the first two files: more rule rows and more files than the Low rollup lists.
    /// </summary>
    private static List<InspectIssue> SeventeenRuleRowsAcrossTwelveFiles()
    {
        List<InspectIssue> issues = [];
        for (var i = 1; i <= 16; i++)
            issues.Add(new InspectIssue($"src/F{(i - 1) % 12 + 1:D2}.cs", i, null, "WARNING", $"R{i:D2}", $"m{i}"));

        issues.Add(new InspectIssue("src/F01.cs", 40, null, "SUGGESTION", "R01", "m17"));
        issues.Add(new InspectIssue("src/F02.cs", 41, null, "SUGGESTION", "R01", "m18"));
        return issues;
    }

    private static List<InspectIssue> OneRuleAtTwoSeverities()
    {
        return
        [
            new InspectIssue("A.cs", 1, null, "WARNING", "R1", "m"),
            new InspectIssue("A.cs", 2, null, "WARNING", "R1", "m"),
            new InspectIssue("B.cs", 1, null, "SUGGESTION", "R1", "m"),
            new InspectIssue("B.cs", 2, null, "SUGGESTION", "R1", "m"),
            new InspectIssue("A.cs", 3, null, "WARNING", "R2", "m"),
            new InspectIssue("A.cs", 4, null, "WARNING", "R2", "m"),
            new InspectIssue("A.cs", 5, null, "WARNING", "R2", "m"),
            new InspectIssue("B.cs", 3, null, "WARNING", "R4", "m"),
            new InspectIssue("B.cs", 4, null, "WARNING", "R3", "m")
        ];
    }

    /// <summary>
    ///     Returns a solution-wide shape: 120 issues of one rule over 4 generated DTO files (each message naming
    ///     a different property), plus 30 singletons over 20 more files, at realistic absolute-path and message
    ///     lengths. 150 issues over 24 files, which overflow the default 25,000-character budget at Full.
    /// </summary>
    private static List<InspectIssue> SolutionWideRepetition()
    {
        List<InspectIssue> issues = [];

        for (var file = 0; file < 4; file++)
        {
            var path =
                $@"C:\src\Contoso.Ordering\src\Contoso.Ordering.Contracts\Generated\Dto\OrderContractDto{file:D2}.cs";
            for (var i = 0; i < 30; i++)
                issues.Add(new InspectIssue(
                    path,
                    13 + i,
                    null,
                    "WARNING",
                    "NotAccessedPositionalProperty.Global",
                    $"Positional property 'CustomerReferenceNumber{i:D2}' is never used anywhere in the solution "
                    + "and can safely be removed from the record declaration"));
        }

        for (var file = 0; file < 20; file++)
        {
            var path =
                $@"C:\src\Contoso.Ordering\src\Contoso.Ordering.Application\Handlers\Orders\PlaceOrderCommandHandler{file:D2}.cs";

            // Distinct rule ids keep these singletons: 30 issues that High has nothing to collapse.
            for (var i = 0; i < (file < 10 ? 2 : 1); i++)
                issues.Add(new InspectIssue(
                    path,
                    40 + i * 7,
                    null,
                    "SUGGESTION",
                    $"UnusedMember.Global{i}",
                    $"Method 'CalculateOrderTotalWithDiscounts{file:D2}{i}' is never used and can be removed "
                    + "from the handler"));
        }

        return issues;
    }
}