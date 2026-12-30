using System.Text.Json;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Pipeline;
using Zphil.ReSharperCli.Services;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Pipeline;

/// <summary>
///     Pins <see cref="EnumValidationConverterFactory" /> through <see cref="InspectSeverity" />, which stands
///     for every enum parameter the server advertises.
/// </summary>
public sealed class EnumValidationConverterFactoryTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new EnumValidationConverterFactory() }
    };

    [Theory]
    [InlineData("Warning")]
    [InlineData("warning")]
    public void Deserialize_AMemberNameInAnyCase_Binds(string name)
    {
        string json = JsonSerializer.Serialize(name);

        var result = JsonSerializer.Deserialize<InspectSeverity>(json, Options);

        result.ShouldBe(InspectSeverity.Warning);
    }

    [Theory]
    [InlineData("HIGH")]
    // A numeric string would bind to an ordinal via Enum.TryParse, violating the "integers not admitted"
    // contract, so it is refused like any unknown name.
    [InlineData("1")]
    [InlineData("0")]
    // A list of two valid names is not a name: Enum.TryParse would combine them into Error.
    [InlineData("Suggestion, Error")]
    public void Deserialize_AStringThatIsNoMemberName_ThrowsNamingItAndTheValidList(string name)
    {
        string json = JsonSerializer.Serialize(name);

        var ex = Should.Throw<UserErrorException>(() => JsonSerializer.Deserialize<InspectSeverity>(json, Options));

        // The bad value plus every valid name, so the model self-corrects to a name.
        ex.Message.ShouldBe($"Invalid value \"{name}\" for parameter. Valid values: Suggestion, Warning, Error.");
    }

    [Theory]
    [InlineData("ar-EG")]
    [InlineData("fa-IR")]
    public void Deserialize_ASignedNumberUnderACultureWhosePlusSignIsNotAsciiPlus_ThrowsAsUnderAnyOther(string culture)
    {
        // Under these cultures int.TryParse does not read "+2" as a number, while Enum.TryParse, which parses
        // invariantly, binds it to the member at ordinal 2.
        using var scope = new CultureScope(culture);
        string json = JsonSerializer.Serialize("+2");

        var ex = Should.Throw<UserErrorException>(() => JsonSerializer.Deserialize<InspectSeverity>(json, Options));

        ex.Message.ShouldBe("Invalid value \"+2\" for parameter. Valid values: Suggestion, Warning, Error.");
    }

    [Fact]
    public void Deserialize_NonStringToken_ThrowsUserErrorWithValidList()
    {
        // The advertised schema is "type": "string"; a client sending a raw number is already
        // violating the contract, so it gets the same valid-values message a bad string would.
        var ex = Should.Throw<UserErrorException>(() =>
            JsonSerializer.Deserialize<InspectSeverity>("1", Options));

        ex.Message.ShouldContain("Suggestion");
        ex.Message.ShouldContain("Warning");
        ex.Message.ShouldContain("Error");
    }
}