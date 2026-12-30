using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Formatting;
using Zphil.ReSharperCli.Pipeline;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Pipeline;

public sealed class ResponseTruncatorTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-number")]
    [InlineData("0")]
    [InlineData("-100")]
    public void ComputeMaxChars_UnsetBlankUnparseableOrNonPositive_ReturnsDefault(string? value)
    {
        int result = ResponseTruncator.ComputeMaxChars(value);

        result.ShouldBe(25_000);
    }

    [Theory]
    [InlineData("1000", 2_500)]
    [InlineData("4000", 10_000)]
    public void ComputeMaxChars_PositiveTokenBudget_ReturnsTokensTimesCharsPerToken(string value, int expected)
    {
        int result = ResponseTruncator.ComputeMaxChars(value);

        result.ShouldBe(expected);
    }

    [Fact]
    public void TruncateIfNeeded_TextWithinLimit_ReturnsUnchanged()
    {
        const string text = "short output";

        string result = ResponseTruncator.TruncateIfNeeded(text, IssueMarkdownFormatter.NarrowingHint, 100);

        result.ShouldBe(text);
    }

    [Fact]
    public void TruncateIfNeeded_TextExceedsLimit_CutsAtTheLastNewlineThatLeavesRoomForTheFooter()
    {
        // The footer leaves the text fewer characters than the cap. The newline after the second line is the
        // first character past that room, and a newline at the cut is not kept, so both lines stay whole. The
        // one after the run of x is inside the cap but further past the room.
        string text = "line1\nline2 and a tail\n" + new string('x', 50) + "\n" + new string('x', 300);

        string result = ResponseTruncator.TruncateIfNeeded(text, "", 150);

        result.ShouldStartWith("line1\nline2 and a tail\n\n--- RESPONSE TRUNCATED ---");
    }

    [Fact]
    public void TruncateIfNeeded_NoNewlineInTheRoomLeft_CutsWhereTheFooterStillFits()
    {
        string text = string.Concat(Enumerable.Repeat("abcdefghijklmnopqrstuvwxyz", 12));

        string result = ResponseTruncator.TruncateIfNeeded(text, "", 150);

        // The whole response, which is as long as the cap.
        result.ShouldBe(
            "abcdefghijklmnopqrstuv\n\n--- RESPONSE TRUNCATED ---\n"
            + "Output was 312 characters, limit is 150 (290 characters omitted).\nThe results above are incomplete.");
    }

    [Fact]
    public void TruncateIfNeeded_ALineThatFitsOnlyBesideAShorterFooter_IsCutMidLine()
    {
        // The room for the footer is measured with all 1,000 characters omitted, which is two characters wider
        // than the footer that omits 980. The first line needs those two, so it is cut and the response ends
        // two characters inside the cap.
        string text = new string('y', 20) + "\n" + new string('x', 979);

        string result = ResponseTruncator.TruncateIfNeeded(text, "", 150);

        result.ShouldBe(
            new string('y', 18) + "\n\n--- RESPONSE TRUNCATED ---\n"
                                + "Output was 1,000 characters, limit is 150 (982 characters omitted).\nThe results above are incomplete.");
    }

    [Theory]
    [InlineData(21, "HL", 150, 21)]
    [InlineData(20, "HL", 150, 22)]
    [InlineData(22, "HL", 150, 22)]
    [InlineData(21, "H", 150, 22)]
    [InlineData(22, "L", 150, 22)]
    [InlineData(0, "HL", 129, 0)]
    public void TruncateIfNeeded_ASurrogateAtAMidLineCut_StepsBackOnlyFromBetweenTheHalvesOfAPair(
        int before, string halves, int maxChars, int kept)
    {
        // H is a high surrogate and L a low one, after a run of letters in a text with no newline. A cut between
        // the halves of a pair moves to before the pair, down to keeping no text. A pair that ends or begins at
        // the cut, and a half with no partner, leave the cut where it is.
        string surrogates = halves.Replace('H', '\uD83D').Replace('L', '\uDE00');
        string text = new string('a', before) + surrogates + new string('b', 312 - before - surrogates.Length);

        string result = ResponseTruncator.TruncateIfNeeded(text, "", maxChars);

        result.ShouldBe(
            text[..kept] + "\n\n--- RESPONSE TRUNCATED ---\n"
                         + $"Output was 312 characters, limit is {maxChars} ({312 - kept} characters omitted).\n"
                         + "The results above are incomplete.");
    }

    [Theory]
    [InlineData("", 500, 400, "Output was 500 characters, limit is 400", "(228 characters omitted).")]
    [InlineData("da-DK", 30_000, 25_000, "Output was 30,000 characters, limit is 25,000", "(5,137 characters omitted).")]
    public void TruncateIfNeeded_TextExceedsLimit_FooterReportsSizeAndOmittedCount(
        string culture, int length, int maxChars, string sizes, string omitted)
    {
        // The counts are grouped with ',' under every culture, including da-DK, which groups with '.'.
        using var scope = new CultureScope(culture);
        string text = new('x', length);

        string result = ResponseTruncator.TruncateIfNeeded(text, "", maxChars);

        result.ShouldContain("--- RESPONSE TRUNCATED ---");
        result.ShouldContain(sizes);
        result.ShouldContain(omitted);
        result.ShouldContain("The results above are incomplete.");
    }

    [Fact]
    public void TruncateIfNeeded_WithHint_AppendsItAfterTheFooter()
    {
        string text = new('x', 50);

        string result = ResponseTruncator.TruncateIfNeeded(text, IssueMarkdownFormatter.NarrowingHint, 20);

        // The verbatim spec, plus the shared-const relationship: the same remedy reaches an agent
        // from a truncation footer and from a progressive-reduction note, in one spelling.
        result.ShouldEndWith(IssueMarkdownFormatter.NarrowingHint);
        result.ShouldEndWith("Narrow the scan with the files parameter or raise severity.");
    }

    [Fact]
    public void TruncateIfNeeded_EmptyHint_FooterEndsAtIncomplete()
    {
        string text = new('x', 50);

        string result = ResponseTruncator.TruncateIfNeeded(text, "", 20);

        result.ShouldEndWith("The results above are incomplete.");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TruncateIfNeeded_AtTheDefaultBudget_ReturnsTextAndFooterWithinIt(bool withHint, bool inLines)
    {
        // In lines, a newline is the last character inside the cap, so a cut made with no room kept for the footer
        // would fall there and leave the footer past the cap.
        string text = inLines
            ? string.Concat(Enumerable.Repeat(new string('x', 99) + "\n", 300))
            : new string('x', 30_000);
        string hint = withHint ? IssueMarkdownFormatter.TruncationRemedy : "";

        string result = ResponseTruncator.TruncateIfNeeded(text, hint, 25_000);

        result.Length.ShouldBeLessThanOrEqualTo(25_000);
    }

    [Fact]
    public void TruncateIfNeeded_BudgetBelowTheFooter_KeepsNoTextAndReturnsTheFooterWhole()
    {
        string text = new('x', 50);

        string result = ResponseTruncator.TruncateIfNeeded(text, "", 20);

        // The marker is what tells a caller the result is incomplete, so it comes back whole and over the budget
        // in preference to a cut that carries none.
        result.ShouldBe(
            "\n\n--- RESPONSE TRUNCATED ---\nOutput was 50 characters, limit is 20 (50 characters omitted).\n"
            + "The results above are incomplete.");
    }

    [Fact]
    public void BudgetForBody_PrefixLargerThanTheWholeBudget_StaysPositiveAndWithinTheBudget()
    {
        // A pathological MAX_MCP_OUTPUT_TOKENS must not drive the residual negative, which would
        // print as a negative character limit in the reduction note, nor above the budget it came from.
        string prefix = new('w', 50);

        int budget = ResponseTruncator.BudgetForBody(10, prefix);

        budget.ShouldBe(10);
    }

    [Fact]
    public void BudgetForBody_NoPrefix_LeavesTheBudgetExactlyAsItWas()
    {
        // A result with nothing to lead with must keep the whole budget, exactly — including under a budget
        // smaller than the floor, where rounding up would silently un-reduce an output the client cannot
        // afford.
        ResponseTruncator.BudgetForBody(25_000, "").ShouldBe(25_000);
        ResponseTruncator.BudgetForBody(100, "").ShouldBe(100);
    }
}