using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Formatting;
using Zphil.ReSharperCli.Pipeline;
using Zphil.ReSharperCli.Services;

namespace Zphil.ReSharperCli.Tests.Formatting;

/// <summary>
///     Pins the text of <see cref="ConfigWarningBanner" />, and the budget arithmetic of
///     <see cref="ResponseTruncator.BudgetForBody" /> that keeps the banner whole while the body is reduced.
/// </summary>
public sealed class ConfigWarningBannerTests
{
    private static readonly ConfigWarnings MissingSettings = new("C:/repo/gone.DotSettings");

    [Fact]
    public void For_NoWarnings_IsEmpty()
    {
        string banner = ConfigWarningBanner.For(new ConfigWarnings(null));

        // The ordinary case adds nothing at all, not even a blank line.
        banner.ShouldBe("");
    }

    [Fact]
    public void For_MissingSettingsPath_NamesTheEnvironmentVariableAndThePath()
    {
        string banner = ConfigWarningBanner.For(MissingSettings);

        // The severities and the profile that file was to carry were never applied.
        banner.ShouldBe(
            "WARNING: JB_SETTINGS_PATH is set to \"C:/repo/gone.DotSettings\" but no such file exists, so "
            + "the ReSharper settings it names were not applied to this run.\n\n");
    }

    [Fact]
    public void For_MissingSettingsPathHoldingALineBreak_StaysOnOneLineAndKeepsItsOuterSpaces()
    {
        // The variable's value is echoed as the environment gave it, and the warning also goes into a Markdown
        // report, where a second line could read as a heading of its own. A space at either end can be part of
        // the name, and can be why no such file exists.
        string banner = ConfigWarningBanner.For(new ConfigWarnings(" C:/repo/gone\r\n# Heading "));

        banner.ShouldBe(
            "WARNING: JB_SETTINGS_PATH is set to \" C:/repo/gone # Heading \" but no such file exists, so "
            + "the ReSharper settings it names were not applied to this run.\n\n");
    }

    [Fact]
    public void ForUnreadSettings_AFailure_NamesTheFileAndTheReasonOnOneLine()
    {
        SettingsReadFailure failure = new("C:/repo/App\n.sln.DotSettings ", "Access denied.\r\nRetry as admin.\n");

        string banner = ConfigWarningBanner.ForUnreadSettings(failure);

        banner.ShouldBe(
            "WARNING: This server could not read the ReSharper settings file \"C:/repo/App .sln.DotSettings \" "
            + "(Access denied. Retry as admin.), so some or all of the settings that file declares may be missing "
            + "from this result.\n\n");
    }

    [Fact]
    public void Render_BodyThatWouldFitWithoutTheBanner_ReducesSoTheTotalStillFits()
    {
        // The budget is one character short of banner + Full, so Full fits the raw budget and does
        // not fit the banner-charged one. Without the deduction the total would overshoot and hand the
        // truncator the mid-chop the renderer exists to prevent.
        CleanupOutcome outcome = OutcomeWith(20, CleanupFileStatus.Unchanged);
        string banner = ConfigWarningBanner.For(MissingSettings);
        string full = CleanupSummaryFormatter.Format(outcome, DetailLevel.Full);
        int maxChars = banner.Length + full.Length - 1;

        string result = banner + Render(outcome, ResponseTruncator.BudgetForBody(maxChars, banner));

        full.Length.ShouldBeLessThanOrEqualTo(maxChars); // precondition: only the banner pushes it over
        result.Length.ShouldBeLessThanOrEqualTo(maxChars);
        result.ShouldContain("--- DETAIL REDUCED ---");
    }

    [Fact]
    public void Render_BudgetThatOnlyMinimalFits_KeepsTheBannerWhole()
    {
        // Every entry changed, so Full through Low render identically and the ladder drops
        // straight through them to Minimal. The banner must not shrink with the body, because it
        // says the run was not configured as the caller asked.
        CleanupOutcome outcome = OutcomeWith(40, CleanupFileStatus.Changed);
        string banner = ConfigWarningBanner.For(MissingSettings);
        int maxChars = banner.Length + CleanupSummaryFormatter.Format(outcome, DetailLevel.Low).Length - 1;

        string result = banner + Render(outcome, ResponseTruncator.BudgetForBody(maxChars, banner));

        result.Length.ShouldBeLessThanOrEqualTo(maxChars);
        result.ShouldContain("Reduced to Minimal");
        result.ShouldContain("Cleanup completed with profile \"Built-in: Full Cleanup\". 40 of 40 file(s)");
    }

    private static CleanupOutcome OutcomeWith(int count, CleanupFileStatus status)
    {
        List<CleanupEntry> entries = [];
        for (var i = 0; i < count; i++)
            entries.Add(new CleanupEntry($"src/very/long/path/to/File{i:D3}.cs", status));

        return new CleanupOutcome("Built-in: Full Cleanup", entries);
    }

    private static string Render(CleanupOutcome outcome, int maxChars)
    {
        return ProgressiveRenderer.Render(
            outcome, CleanupSummaryFormatter.Format, maxChars, CleanupSummaryFormatter.DescribeReduction).Text;
    }
}