namespace Zphil.ReSharperCli.Infrastructure;

/// <summary>
///     Reads an enum member from text that has to be one of its names.
/// </summary>
internal static class EnumNames
{
    /// <summary>
    ///     Finds the member of <typeparamref name="T" /> that <paramref name="value" /> names, ignoring letter
    ///     case and surrounding white space.
    /// </summary>
    /// <remarks>
    ///     <see cref="Enum.TryParse{TEnum}(string,bool,out TEnum)" /> takes more than a name. It reads a
    ///     comma-separated list as a combination of members, with or without <c>[Flags]</c>, so
    ///     <c>"Suggestion, Error"</c> is <c>Error</c>, and it reads a number as an ordinal, so <c>"0"</c> is
    ///     the member declared first. Each is a different option from the one written, so neither is a name
    ///     here.
    /// </remarks>
    /// <returns>
    ///     <see langword="true" /> with the member in <paramref name="member" />. Otherwise
    ///     <see langword="false" />, for null, for blank, and for anything else that is not one declared name;
    ///     <paramref name="member" /> is then the default value and carries no meaning.
    /// </returns>
    internal static bool TryParse<T>(string? value, out T member) where T : struct, Enum
    {
        string? name = value?.Trim();
        string? declared = Enum.GetNames<T>()
            .FirstOrDefault(candidate => candidate.Equals(name, StringComparison.OrdinalIgnoreCase));

        return Enum.TryParse(declared, out member);
    }
}