using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Infrastructure;
using Zphil.ReSharperCli.Services;

namespace Zphil.ReSharperCli.Tests.Infrastructure;

/// <summary>
///     Pins <see cref="EnumNames.TryParse{T}" /> through <see cref="InspectSeverity" />: one declared name
///     binds, and nothing else does.
/// </summary>
public sealed class EnumNamesTests
{
    /// <summary>Gets every name <see cref="InspectSeverity" /> declares.</summary>
    public static TheoryData<string> MemberNames => new(Enum.GetNames<InspectSeverity>());

    [Theory]
    [InlineData("Warning")]
    [InlineData("warning")]
    [InlineData("WARNING")]
    [InlineData("  Warning ")]
    public void TryParse_OneMemberNameInAnyCaseOrPadding_FindsThatMember(string value)
    {
        bool found = EnumNames.TryParse(value, out InspectSeverity member);

        // Warning is not the member declared first, which is the value a failed read leaves behind.
        found.ShouldBeTrue();
        member.ShouldBe(InspectSeverity.Warning);
    }

    [Theory]
    [MemberData(nameof(MemberNames))]
    public void TryParse_EachDeclaredName_FindsItsOwnMember(string name)
    {
        bool found = EnumNames.TryParse(name, out InspectSeverity member);

        found.ShouldBeTrue();
        member.ShouldBe(Enum.Parse<InspectSeverity>(name));
    }

    [Theory]
    // A list of names, which Enum.TryParse combines.
    [InlineData("Suggestion, Error")]
    [InlineData("Suggestion,Error")]
    // A number, which Enum.TryParse binds to an ordinal, signed or padded, unless it overflows the enum's type.
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("+2")]
    [InlineData(" 1 ")]
    [InlineData("5 ")]
    [InlineData("99999999999999999999999")]
    // Text that is neither.
    [InlineData("HIGH")]
    [InlineData("Warning5")]
    [InlineData("0x1")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void TryParse_AnythingButOneMemberName_FindsNothing(string? value)
    {
        bool found = EnumNames.TryParse(value, out InspectSeverity _);

        found.ShouldBeFalse();
    }
}