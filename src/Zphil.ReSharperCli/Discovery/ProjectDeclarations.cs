namespace Zphil.ReSharperCli.Discovery;

/// <summary>
///     Represents what one project's files declare, read from the XML rather than evaluated: the projects it
///     references, its <c>Compile</c> items, the switches that turn its default items off, and whether it is an SDK
///     project.
/// </summary>
/// <remarks>
///     An item that cannot be read declines the reading of its own kind, so that the other is left to a reader
///     that needs it alone: the reference closure never looks at a <c>Compile</c> item, and the owner proof never
///     follows a reference. An import with a path that could not be followed declines both, unless
///     <see cref="ProjectGraph" /> finds that the path can declare nothing the closure needs. One from the package
///     folder is such a path, and declines the <c>Compile</c> items alone, since it could declare one. A project was
///     read in full only when neither declined. The readable items serve a reader that looks for an item naming a
///     file, where an item left out costs a finding and never a proof.
/// </remarks>
/// <param name="References">
///     The absolute path of every project it references, or why one needs MSBuild or does not resolve to a path, or
///     why an import declined both item readings.
/// </param>
/// <param name="CompileItems">
///     Every <c>Compile</c> item its files declare, or why one needs MSBuild or does not resolve to a path, or why
///     an import that was not followed can hide one.
/// </param>
/// <param name="ReadableCompileItems">
///     The <c>Compile</c> items that could be read whatever <paramref name="CompileItems" /> says: each item with
///     the paths of its value that resolved, an entry that needs MSBuild or does not resolve left out.
/// </param>
/// <param name="DefaultItemSwitches">
///     Every value <c>EnableDefaultCompileItems</c> or <c>EnableDefaultItems</c> is assigned, as written and
///     trimmed, conditions ignored.
/// </param>
/// <param name="IsSdkStyle">Whether the project file itself names an SDK.</param>
internal sealed record ProjectDeclarations(
    ModelReading<IReadOnlyList<string>> References,
    ModelReading<IReadOnlyList<CompileItem>> CompileItems,
    IReadOnlyList<CompileItem> ReadableCompileItems,
    IReadOnlyList<DefaultItemSwitch> DefaultItemSwitches,
    bool IsSdkStyle);

/// <summary>Defines what a <c>Compile</c> element does to the project's list of compiled files.</summary>
internal enum CompileOperation
{
    /// <summary>Adds files.</summary>
    Include,

    /// <summary>Takes files out.</summary>
    Remove,

    /// <summary>Changes the metadata of files already in.</summary>
    Update
}

/// <summary>
///     Represents one <c>Compile</c> element: what it does, the value as written, and the absolute paths that value
///     expands to.
/// </summary>
/// <remarks>
///     A path may still hold a wildcard, since one is ordinary in an item and only <c>jb</c> or MSBuild expands it.
///     Relative paths resolve against the project's directory, as MSBuild resolves an item wherever it is declared.
/// </remarks>
internal sealed record CompileItem(CompileOperation Operation, string Spelling, IReadOnlyList<string> Paths);

/// <summary>Represents one value given to a property that turns default items on or off.</summary>
internal sealed record DefaultItemSwitch(string Property, string Value);

/// <summary>
///     Reads each project's <see cref="ProjectDeclarations" /> once, so every reader in one decision shares the parse.
/// </summary>
/// <remarks>Not thread-safe; one instance serves one decision.</remarks>
internal sealed class ProjectReadings(string solutionDirectory)
{
    private readonly Dictionary<string, ModelReading<ProjectDeclarations>> _readings = new(SolutionModel.PathComparer);

    /// <summary>
    ///     Returns what <paramref name="projectPath" /> declares, or why its files could not be read.
    /// </summary>
    public ModelReading<ProjectDeclarations> Of(string projectPath)
    {
        if (!_readings.TryGetValue(projectPath, out ModelReading<ProjectDeclarations>? reading))
            _readings[projectPath] = reading = ProjectGraph.Read(projectPath, solutionDirectory);

        return reading;
    }
}