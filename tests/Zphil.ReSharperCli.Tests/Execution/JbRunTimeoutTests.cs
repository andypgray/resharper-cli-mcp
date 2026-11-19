using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Execution;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Execution;

/// <summary>
///     Pins how <c>RESHARPER_MCP_TIMEOUT_SECS</c> reads: a value nobody can make sense of costs the shipped
///     default, never a failed call, and the clamps keep a plausible typo from turning the cap into something
///     worse than having no lever at all.
/// </summary>
/// <remarks>
///     A pure function from <c>string?</c> to <c>TimeSpan</c>, which is what keeps the variable out of the
///     parallel suite's way: nothing here touches the real process environment.
/// </remarks>
public sealed class JbRunTimeoutTests
{
    [Fact]
    public void Default_IsSixHundredSeconds()
    {
        // The number matters as well as the lever: a cold whole-solution analysis needs more than five
        // minutes, and an MCP client's own tool-call limit is typically far longer.
        JbRunTimeout.Default.ShouldBe(TimeSpan.FromSeconds(600));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ten")]
    [InlineData("600s")]
    [InlineData("10 minutes")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("0")]
    [InlineData("-5")]
    public void Resolve_UnusableValue_FallsBackToTheDefault(string? envValue)
    {
        // A misconfigured variable must never be the reason a call fails, so every unreadable spelling lands on
        // the default, including the non-finite ones that would throw out of TimeSpan.FromSeconds.
        JbRunTimeout.Resolve(envValue).ShouldBe(JbRunTimeout.Default);
    }

    [Theory]
    [InlineData("1200", 1200)]
    [InlineData("  1200  ", 1200)]
    [InlineData("90", 90)]
    [InlineData("1e3", 1000)]
    public void Resolve_UsableValue_IsThatManySeconds(string envValue, double expectedSeconds)
    {
        // Seconds, not minutes: the point of the finer unit is that a cap can sit just above a measured
        // cold run rather than at the next whole minute up.
        JbRunTimeout.Resolve(envValue).ShouldBe(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Theory]
    [InlineData("30", "")]
    [InlineData("0.5", "")]
    [InlineData("0.5", "da-DK")]
    public void Resolve_BelowTheFloor_IsRaisedToOneMinute(string envValue, string culture)
    {
        // A cap under a minute would kill warm runs that were never in trouble, so it reads as a mistake
        // rather than as an instruction to make the server useless. Under da-DK, where '.' groups thousands,
        // "0.5" is still half a second.
        using var scope = new CultureScope(culture);

        JbRunTimeout.Resolve(envValue).ShouldBe(TimeSpan.FromSeconds(60));
    }

    [Theory]
    [InlineData("100000")]
    [InlineData("1e300")]
    public void Resolve_AboveTheCeiling_IsCappedAtADay(string envValue)
    {
        // A cap exists to bound a hung jb, so a value large enough to overflow TimeSpan.FromSeconds must clamp
        // rather than throw on the way past.
        JbRunTimeout.Resolve(envValue).ShouldBe(TimeSpan.FromHours(24));
    }

    [Theory]
    [InlineData("")]
    [InlineData("da-DK")]
    public void Resolve_ThousandsSeparator_FallsBackRatherThanGuessingWhichNumberWasMeant(string culture)
    {
        // Parsed invariantly and without thousands grouping, which matters most at this scale: "1,200" is a
        // plausible way to write 1200 seconds, and a parser that accepted it under one culture and read it
        // as 1.2 under another would hand two machines different caps from the same config. da-DK is a
        // culture that reads ',' as the decimal point.
        using var scope = new CultureScope(culture);

        JbRunTimeout.Resolve("1,200").ShouldBe(JbRunTimeout.Default);
    }
}