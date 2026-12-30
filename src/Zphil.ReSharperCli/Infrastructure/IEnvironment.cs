namespace Zphil.ReSharperCli.Infrastructure;

/// <summary>
///     Defines the seam through which services read process environment variables, the current working
///     directory, and the user's home directory.
/// </summary>
/// <remarks>
///     A test hands a service its own values through a double, which is what lets the xUnit suite run in
///     parallel without ever mutating real process state.
/// </remarks>
internal interface IEnvironment
{
    string CurrentDirectory { get; }

    /// <summary>
    ///     Gets the user's home directory as the platform names it, whether or not the directory exists.
    /// </summary>
    /// <remarks>
    ///     Nothing makes it absolute: the platform answers with the empty string where it names no home. A
    ///     path built on it must be tested with <see cref="Path.IsPathFullyQualified(string)" />, because a
    ///     relative one resolves under the working directory.
    /// </remarks>
    string HomeDirectory { get; }

    string? GetVariable(string name);
}