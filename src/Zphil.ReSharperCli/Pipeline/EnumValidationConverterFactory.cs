using System.Text.Json;
using System.Text.Json.Serialization;
using Zphil.ReSharperCli.Infrastructure;

namespace Zphil.ReSharperCli.Pipeline;

/// <summary>
///     Deserializes enum-typed tool parameters from JSON strings.
/// </summary>
/// <remarks>
///     A string that is not one member name throws a <see cref="UserErrorException" /> listing every valid
///     value, so the model can self-correct the next call: an unknown name (<c>severity: "HIGH"</c>), a
///     number, or a comma-separated list of names, for the reason <see cref="EnumNames.TryParse{T}" /> gives.
///     The default <see cref="JsonStringEnumConverter" /> binds <c>"0"</c> and <c>"Suggestion, Error"</c>, and
///     refuses an unknown name with a generic <c>JsonException</c> that carries no such list.
/// </remarks>
internal sealed class EnumValidationConverterFactory : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert)
    {
        return typeToConvert.IsEnum;
    }

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        Type converterType = typeof(ValidatingJsonStringEnumConverter<>).MakeGenericType(typeToConvert);
        return (JsonConverter)Activator.CreateInstance(converterType)!;
    }

    private sealed class ValidatingJsonStringEnumConverter<T> : JsonConverter<T> where T : struct, Enum
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            // Our advertised schema is "type": "string"; a client that sends a number is already
            // violating the contract, so reject non-strings with the same valid-values message
            // a bad string would get. This keeps the error surface uniform.
            if (reader.TokenType != JsonTokenType.String) throw new UserErrorException(BuildMessage(reader.TokenType.ToString()));

            string? name = reader.GetString();

            if (EnumNames.TryParse(name, out T parsed)) return parsed;

            throw new UserErrorException(BuildMessage(name));
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            writer.WriteStringValue(value.ToString());
        }

        private static string BuildMessage(string? attempted)
        {
            return $"Invalid value \"{attempted}\" for parameter. Valid values: {string.Join(", ", Enum.GetNames<T>())}.";
        }
    }
}