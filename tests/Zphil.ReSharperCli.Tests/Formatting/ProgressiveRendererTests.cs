using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Formatting;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Formatting;

public sealed class ProgressiveRendererTests
{
    [Theory]
    [InlineData(50)]
    [InlineData(100)] // the boundary is inclusive: exactly at the budget still fits
    public void Render_FullWithinTheBudget_ReturnsItVerbatim(int length)
    {
        var output = new string('x', length);

        ProgressiveRendering rendering = ProgressiveRenderer.Render("input", (_, _) => output, 100, Collapsed);

        rendering.Level.ShouldBe(DetailLevel.Full);
        rendering.Text.ShouldBe(output);
    }

    [Theory]
    [InlineData("", 400, "400")]
    [InlineData("da-DK", 25_000, "25,000")]
    public void Render_FitsAtHigh_AppendsTheReductionNote(string culture, int maxChars, string limit)
    {
        // The limit is grouped with ',' under every culture, including da-DK, which groups with '.'.
        using var scope = new CultureScope(culture);

        // Full is too large; High plus its reduction note fits.
        ProgressiveRendering rendering = ProgressiveRenderer.Render(
            "input",
            (_, level) => level == DetailLevel.Full ? new string('x', maxChars + 1) : new string('y', 50),
            maxChars,
            Collapsed);

        // The whole note, layout and description included: the budget it names and the level it
        // settled at are what a caller reads to decide whether to narrow the scan.
        rendering.Level.ShouldBe(DetailLevel.High);
        rendering.Text.ShouldBe(
            new string('y', 50)
            + "\n\n--- DETAIL REDUCED ---\n"
            + $"Output exceeded the {limit} character limit. Reduced to High: "
            + "detail was collapsed.");
    }

    [Fact]
    public void Render_FitsAtLow_NamesLowLevel()
    {
        // Full, High and Medium each render something different and each too large, so the walk
        // tries all three before Low plus its note fits. (Identical oversized levels would be content-skipped
        // instead, which is the byte-identical test below.)
        ProgressiveRendering rendering = ProgressiveRenderer.Render(
            "input",
            (_, level) => level switch
            {
                DetailLevel.Full => new string('f', 1000),
                DetailLevel.High => new string('h', 900),
                DetailLevel.Medium => new string('m', 800),
                _ => new string('y', 50)
            },
            400,
            Collapsed);

        rendering.Level.ShouldBe(DetailLevel.Low);
        rendering.Text.ShouldContain("Reduced to Low");
    }

    [Fact]
    public void Render_AllLevelsExceed_ReturnsMinimalForFailsafe()
    {
        ProgressiveRendering rendering = ProgressiveRenderer.Render("input", (_, _) => new string('x', 200), 100, Collapsed);

        // The note is appended but the output still exceeds the limit; ResponseTruncator finishes.
        rendering.Level.ShouldBe(DetailLevel.Minimal);
        rendering.Text.ShouldContain("--- DETAIL REDUCED ---");
        rendering.Text.ShouldContain("Reduced to Minimal");
    }

    [Fact]
    public void Render_SkipsByteIdenticalLevels_ReportsCorrectLevel()
    {
        // Medium renders what High rendered, and only its shorter note would let it fit: High's 300
        // characters plus its 100-character description miss the budget, where the same 300 under Medium's
        // one-word description would not. Skipped, Medium cannot claim a reduction that removed nothing from
        // the response, so Low is where the walk settles.
        ProgressiveRendering rendering = ProgressiveRenderer.Render(
            "input",
            (_, level) => level switch
            {
                DetailLevel.Full => new string('x', 1000),
                DetailLevel.High or DetailLevel.Medium => new string('h', 300),
                _ => new string('y', 50)
            },
            400,
            level => level == DetailLevel.High ? new string('d', 100) : "short.");

        rendering.Level.ShouldBe(DetailLevel.Low);
        rendering.Text.ShouldStartWith(new string('y', 50));
        rendering.Text.ShouldNotContain("Reduced to Medium");
    }

    [Fact]
    public void Render_TriesLevelsInOrder()
    {
        List<DetailLevel> callLog = [];

        // All levels too large, so all get tried.
        ProgressiveRenderer.Render("input", (_, level) =>
        {
            callLog.Add(level);
            return new string('x', 200);
        }, 100, Collapsed);

        callLog.ShouldBe([DetailLevel.Full, DetailLevel.High, DetailLevel.Medium, DetailLevel.Low, DetailLevel.Minimal]);
    }

    [Fact]
    public void Render_OutputFitsButNoteWouldNot_FallsToNextLevel()
    {
        // High's raw output fits the 200-char budget on its own but not once the reduction note
        // is appended; Medium fits including its note. Returning High would hand the downstream truncator
        // an over-budget string, the mid-chop this renderer exists to prevent.
        ProgressiveRendering rendering = ProgressiveRenderer.Render(
            "input",
            (_, level) => level switch
            {
                DetailLevel.Full => new string('F', 500),
                DetailLevel.High => new string('H', 190),
                _ => new string('M', 20)
            },
            200,
            Collapsed);

        rendering.Level.ShouldBe(DetailLevel.Medium);
        rendering.Text.Length.ShouldBeLessThanOrEqualTo(200);
        rendering.Text.ShouldNotContain(new string('H', 190));
        rendering.Text.ShouldContain("Reduced to Medium");
    }

    [Fact]
    public void Render_EqualLengthDistinctLevels_ReturnsLowestLevelNotStaleEarlierLevel()
    {
        // Every level produces distinct 20-char content; none fits the 10-char limit. Identical
        // lengths across levels would fool a length-based skip into returning a stale earlier level's content
        // under Minimal's label. Content comparison must avoid that.
        ProgressiveRendering rendering = ProgressiveRenderer.Render("input", (_, level) => level switch
        {
            DetailLevel.Full => new string('F', 20),
            DetailLevel.High => new string('H', 20),
            DetailLevel.Medium => new string('M', 20),
            DetailLevel.Low => new string('L', 20),
            _ => new string('N', 20)
        }, 10, Collapsed);

        // Returned content is the Minimal level (matching the note's label), not stale Full.
        rendering.Level.ShouldBe(DetailLevel.Minimal);
        rendering.Text.ShouldContain("Reduced to Minimal");
        rendering.Text.ShouldContain(new string('N', 20));
        rendering.Text.ShouldNotContain(new string('F', 20));
    }

    [Fact]
    public void Render_DescribeReduction_IsHandedTheLevelItSettledAt()
    {
        // Each domain words its own reduction, and the wording can turn on the level.
        string result = ProgressiveRenderer.Render(
            "input",
            FullOverflows,
            400,
            level => $"custom reduction note for {level}").Text;

        result.ShouldContain("custom reduction note for High");
    }

    [Fact]
    public void Render_EmptyDescription_EmitsNoNoteAtAll()
    {
        // The domain's way of saying this result lost nothing at this level. Only it can know:
        // below a cap the level above was never rendered, and rendering it to compare is the work the cap
        // exists to avoid.
        string result = ProgressiveRenderer.Render(
            "input", (_, _) => "No issues found.", 400, _ => "", DetailLevel.Minimal).Text;

        // No note with an empty tail either: the whole marker goes, because an agent matches on it to
        // know the response is a reduction.
        result.ShouldNotContain("DETAIL REDUCED");
        result.ShouldBe("No issues found.");
    }

    [Fact]
    public void Render_EmptyDescriptionAndNothingFits_StillEmitsNoNote()
    {
        // The failsafe path takes the same branch. Nothing was reduced, so nothing is announced,
        // and ResponseTruncator's own footer reports the cut if there is one.
        string result = ProgressiveRenderer.Render(
            "input", (_, _) => new string('x', 200), 100, _ => "").Text;

        result.ShouldNotContain("DETAIL REDUCED");
        result.ShouldBe(new string('x', 200));
    }

    [Fact]
    public void Render_StartLevelBelowFull_NeverRendersTheLevelsAboveIt()
    {
        List<DetailLevel> callLog = [];

        // Every level exceeds the limit, so every level the walk is willing to try gets tried.
        ProgressiveRenderer.Render(
            "input",
            (_, level) =>
            {
                callLog.Add(level);
                return new string('x', 200);
            },
            100,
            Collapsed,
            DetailLevel.Medium);

        // A cap skips the work, rather than doing it and discarding the result. Formatting a
        // solution-wide result at Full is the expensive step a caller asking for a rollup is avoiding.
        callLog.ShouldBe([DetailLevel.Medium, DetailLevel.Low, DetailLevel.Minimal]);
    }

    [Fact]
    public void Render_StartLevelFits_NoteSaysItWasRequestedRatherThanForced()
    {
        // Low renders well inside the budget, so nothing overflowed.
        string result = ProgressiveRenderer.Render(
            "input", (_, _) => new string('y', 50), 400, Collapsed, DetailLevel.Low).Text;

        // The marker stays the one anchor across both leads; claiming the budget forced this
        // would be false, and would send a caller off to narrow a scan that never overflowed.
        result.ShouldContain("--- DETAIL REDUCED ---");
        result.ShouldContain("Rendered at the requested detail level Low");
        result.ShouldNotContain("character limit");
    }

    [Fact]
    public void Render_StartLevelDoesNotFit_StepsBelowItAndNamesTheCharacterLimit()
    {
        // A cap is not a floor: Low is over the budget, so the walk keeps going.
        string result = ProgressiveRenderer.Render(
            "input",
            (_, level) => level == DetailLevel.Minimal ? new string('y', 50) : new string('x', 1000),
            400,
            Collapsed,
            DetailLevel.Low).Text;

        // Below the cap the budget is what decided, so the note names the character limit as an
        // uncapped render's does.
        result.ShouldContain("Output exceeded the 400 character limit. Reduced to Minimal");
        result.ShouldNotContain("requested detail level");
    }

    [Fact]
    public void Render_StartLevelFullAndFullFits_ReturnsItVerbatimWithNoNote()
    {
        var output = new string('x', 50);

        // The explicit Full is the whole test, so it must survive cleanup: stripped as a redundant
        // default, this becomes a duplicate of Render_FullWithinTheBudget_ReturnsItVerbatim and silently stops
        // pinning anything about the cap.
        // ReSharper disable once RedundantArgumentDefaultValue
        string result = ProgressiveRenderer.Render("input", (_, _) => output, 100, Collapsed, DetailLevel.Full).Text;

        // Full is returned verbatim whether or not it was asked for. That is what keeps the
        // requested-level lead unreachable on the default path, and the default response byte-identical.
        result.ShouldNotContain("DETAIL REDUCED");
        result.ShouldBe(output);
    }

    [Fact]
    public void Render_StartLevelIsTheLastLevelAndNothingFits_FailsafeNamesItRatherThanFull()
    {
        // With Minimal capped, no level above it is ever rendered, so a failsafe still seeding
        // its level at Full would label the returned content with a level nothing produced.
        ProgressiveRendering rendering = ProgressiveRenderer.Render(
            "input", (_, _) => new string('x', 200), 100, Collapsed, DetailLevel.Minimal);

        // The level reported is the one asked for; ResponseTruncator's own footer reports the cut.
        rendering.Level.ShouldBe(DetailLevel.Minimal);
        rendering.Text.ShouldContain("Rendered at the requested detail level Minimal");
        rendering.Text.ShouldNotContain("Reduced to Full");
    }

    /// <summary>Words every level's reduction the same, for the cases that are not about the wording.</summary>
    private static string Collapsed(DetailLevel _)
    {
        return "detail was collapsed.";
    }

    /// <summary>Renders Full past a 400-character budget, and every lower level in 50 characters.</summary>
    private static string FullOverflows(string _, DetailLevel level)
    {
        return level == DetailLevel.Full ? new string('x', 1000) : new string('y', 50);
    }
}