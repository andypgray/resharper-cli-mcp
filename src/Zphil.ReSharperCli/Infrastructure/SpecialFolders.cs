namespace Zphil.ReSharperCli.Infrastructure;

/// <summary>Reads the per-user folders the platform names.</summary>
internal static class SpecialFolders
{
    /// <summary>
    ///     Returns the path the platform gives <paramref name="folder" />, whether or not a directory exists
    ///     there.
    /// </summary>
    /// <remarks>
    ///     With its existence check, the platform returns the empty string for a folder whose directory is
    ///     missing. A path combined onto that is relative, and resolves under the working directory, which is the
    ///     client's checkout. Without the check it still returns the empty string for a folder it has no path for,
    ///     so a path built on the result must be tested with <see cref="Path.IsPathFullyQualified(string)" />.
    /// </remarks>
    internal static string PathOf(Environment.SpecialFolder folder)
    {
        return Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
    }
}