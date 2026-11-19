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
    public void TruncateIfNeeded_TextExceedsLimit_CutsAtLastNewlineBeforeCap()
    {
        // A newline sits at index 5 and index 11; the cap falls at 12.
        const string text = "line1\nline2\nline3-and-a-long-tail-past-the-cap";

        string result = ResponseTruncator.TruncateIfNeeded(text, "", 12);

        result.ShouldStartWith("line1\nline2\n\n--- RESPONSE TRUNCATED ---");
    }

    [Fact]
    public void TruncateIfNeeded_NoNewlineBeforeCap_CutsAtCap()
    {
        const string text = "abcdefghijklmnopqrstuvwxyz";

        string result = ResponseTruncator.TruncateIfNeeded(text, "", 8);

        result.ShouldStartWith("abcdefgh\n\n--- RESPONSE TRUNCATED ---");
    }

    [Theory]
    [InlineData("", 50, 20, "Output was 50 characters, limit is 20", "30 characters omitted")]
    [InlineData("da-DK", 30_000, 25_000, "Output was 30,000 characters, limit is 25,000", "5,000 characters omitted")]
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