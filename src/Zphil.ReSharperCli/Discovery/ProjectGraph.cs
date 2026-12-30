using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Zphil.ReSharperCli.Execution;

namespace Zphil.ReSharperCli.Discovery;

/// <summary>
///     Reads what a project's files declare (<see cref="Read" />), and from that which of a solution's projects a set
///     of projects needs loaded beside it: the transitive closure of their <c>ProjectReference</c> items.
/// </summary>
/// <remarks>
///     <para>
///         Read from the XML, not evaluated. Conditions are ignored, so a reference that only some configuration
///         takes is followed anyway: a project loaded needlessly costs a little time, while one left out is
///         resolved by <c>jb</c> from its build output, which a stale build makes wrong. A reference to a
///         project outside the solution is skipped, because a solution-wide run would not load it either.
///     </para>
///     <para>
///         A project's items can be declared outside its own file, so a reading also covers every file of
///         <see cref="AncestorFiles" /> on the project's ancestor chain (all of them, a superset of the nearest one
///         MSBuild imports), the project's <c>.user</c> file, every file one of those or the project imports, and the
///         file an import hook names (<see cref="ImportHookProperties" />, <see cref="ImportHookPrefixes" />). An
///         item's relative path resolves against the project's directory whichever file declares it, and an import's
///         against the directory of the file that imports it, as MSBuild resolves them.
///     </para>
///     <para>
///         A path may use <c>$(MSBuildThisFileDirectory)</c>, <c>$(MSBuildProjectDirectory)</c>,
///         <c>$(SolutionDir)</c>, and any property a <c>PropertyGroup</c> in the files read defines. It expands to
///         each spelling it can take: every value the files give a property counts, except one given to a directory
///         property left as written (<see cref="ProjectScan._leftAsWritten" />), and <see cref="Standing" /> says
///         what else counts where an assignment may not apply. A default the SDK gives a property is not read,
///         and a value the files give <c>Configuration</c> or <c>Platform</c> is not the whole reading of a path
///         (<see cref="SolutionConfigurationProperties" />).
///     </para>
///     <para>
///         The files are read in the order MSBuild evaluates them (<see cref="ReadFiles" />), but a property counts
///         as defined wherever a path names it, with two exceptions. An <c>Import</c> element whose path names a
///         property that no file read so far defines takes the unset value too
///         (<see cref="ProjectScan.AwaitImportProperties" />), and a property whose value names one that only a file
///         after its own and that file's imports defines has no known value
///         (<see cref="ProjectScan.RecordUnsettledValues" />). The order inside one of those files and the files it
///         imports, or among the ancestor files of one name, is not modelled: a definition the scan reads there
///         before the use is taken as in force, whichever of the two MSBuild evaluates first.
///     </para>
///     <para>
///         What cannot be read declines. An item that still needs MSBuild or names a path no filesystem accepts, or a
///         reference that holds a wildcard, declines the reading of its own kind. An import whose path still needs
///         MSBuild or holds a wildcard, or a hook's value that is relative, declines both kinds, because an item
///         declared inside the file could not be seen. <see cref="ProjectScan.LooksUpFromTheWalk" /> and
///         <see cref="ProjectScan.IsOutOfReach" /> name the exceptions; one from the package folder still declines
///         the <c>Compile</c> items. An import of a file that does not exist declines nothing. The whole reading
///         declines where a file will not parse, where no filesystem accepts an import's path, and where the file
///         MSBuild imports may not be the one read (<see cref="ProjectScan.OverriddenAncestor" />,
///         <see cref="ProjectScan.ImportWithALateSpelling" />).
///     </para>
/// </remarks>
internal static partial class ProjectGraph
{
    /// <summary>How many property references one path may expand through before it counts as unevaluated.</summary>
    /// <remarks>Bounds a property defined in terms of itself, which would otherwise expand forever.</remarks>
    private const int MaxSubstitutions = 32;

    /// <summary>How many distinct paths one spelling may expand to before it counts as unevaluated.</summary>
    private const int MaxCandidates = 64;

    /// <summary>The property naming the NuGet package folder, which holds none of a solution's projects.</summary>
    /// <remarks>
    ///     An import from it declares no reference the closure needs, but could still declare a <c>Compile</c>
    ///     item, so <see cref="ProjectDeclarations.CompileItems" /> declines.
    /// </remarks>
    private const string PackageRoot = "NuGetPackageRoot";

    /// <summary>The property naming the directory of the file that uses it.</summary>
    private const string ThisFileDirectory = "MSBuildThisFileDirectory";

    /// <summary>
    ///     The properties the start of a <c>Directory.Build</c> lookup may name and still be shown by the import
    ///     as written.
    /// </summary>
    private static readonly string[] LookupStartProperties = [ThisFileDirectory, "MSBuildProjectDirectory"];

    /// <summary>
    ///     The files the SDK imports from the nearest directory above a project that holds one, in the order MSBuild
    ///     evaluates them.
    /// </summary>
    private static readonly AncestorFile[] AncestorFiles =
    [
        new(
            "Directory.Build.props",
            false,
            "DirectoryBuildPropsPath",
            ["ImportDirectoryBuildProps", "_DirectoryBuildPropsFile", "_DirectoryBuildPropsBasePath", "AlternateCommonProps"]),
        new(
            "Directory.Packages.props",
            false,
            "DirectoryPackagesPropsPath",
            ["ImportDirectoryPackagesProps", "_DirectoryPackagesPropsFile", "_DirectoryPackagesPropsBasePath"]),
        new(
            "Directory.Build.targets",
            true,
            "DirectoryBuildTargetsPath",
            ["ImportDirectoryBuildTargets", "_DirectoryBuildTargetsFile", "_DirectoryBuildTargetsBasePath"])
    ];

    /// <summary>
    ///     The properties whose value the SDK imports as a file, from its own targets and without an
    ///     <c>Import</c> element in the project's files.
    /// </summary>
    /// <remarks>
    ///     A property the SDK points at one of its own files by default, <c>LanguageTargets</c> for instance, is not
    ///     among them, so a file in the solution's tree that a project points one at is left unread.
    /// </remarks>
    private static readonly string[] ImportHookProperties =
    [
        .. AncestorFiles.Select(file => file.Redirect),
        "BeforeMicrosoftNETSdkTargets",
        "AfterMicrosoftNETSdkTargets",
        "AfterMicrosoftNetSdkProps",
        "BeforeTargetFrameworkInferenceTargets",
        "AfterTargetFrameworkInferenceTargets"
    ];

    /// <summary>
    ///     What the SDK's files begin the name of a property with when they import its value as a file. A property
    ///     so named is read as a hook the SDK may not have.
    /// </summary>
    private static readonly string[] ImportHookPrefixes = ["CustomBefore", "CustomAfter"];

    /// <summary>What marks a value as one only MSBuild can finish expanding.</summary>
    private static readonly string[] EvaluationMarkers = ["$(", "@(", "%("];

    private static readonly char[] Wildcards = ['*', '?'];

    /// <summary>The properties that turn an SDK project's default items off.</summary>
    private static readonly string[] DefaultItemProperties = ["EnableDefaultCompileItems", "EnableDefaultItems"];

    /// <summary>
    ///     The properties <c>jb</c> gives a project as MSBuild global properties, with the values of the
    ///     solution's configuration. A global property overrides an assignment in the project's files, so a path
    ///     that uses one of them where a file read sets it also counts as one that still needs evaluating.
    /// </summary>
    /// <remarks>
    ///     Observed 2026-12-30 with <c>jb</c> 2026.3 on Windows, under <c>inspectcode</c> and
    ///     <c>cleanupcode</c>. In a project that names the property in its <c>TreatAsLocalProperty</c> attribute,
    ///     MSBuild takes the assignment instead (verified 2026-12-30, .NET SDK 10.0.405). The scan does not read
    ///     that attribute, so a path there needs evaluating too. Where no file read sets one, a path that uses it
    ///     needs evaluating as written. The SDK defaults other properties when it finds them empty, and a path
    ///     takes those as empty with nothing added.
    /// </remarks>
    private static readonly string[] SolutionConfigurationProperties = ["Configuration", "Platform"];

    /// <summary>
    ///     The properties that name the MSBuild toolset, whose files are the SDK's own and know nothing of the
    ///     solution's tree, so an import under one declares no item either reader needs.
    /// </summary>
    private static readonly string[] ToolsetRoots =
    [
        "MSBuildExtensionsPath",
        "MSBuildExtensionsPath32",
        "MSBuildExtensionsPath64",
        "MSBuildToolsPath",
        "MSBuildBinPath",
        "MSBuildSDKsPath",
        "VSToolsPath"
    ];

    /// <summary>
    ///     Returns <paramref name="roots" /> and every project of <paramref name="solution" /> they reach through
    ///     <c>ProjectReference</c> items, in the solution's order, or why the references could not be read.
    /// </summary>
    public static ModelReading<IReadOnlyList<SolutionProject>> Closure(
        IReadOnlyList<SolutionProject> solution,
        IEnumerable<SolutionProject> roots,
        ProjectReadings readings)
    {
        Dictionary<string, SolutionProject> byPath = solution.ToDictionary(project => project.FullPath, SolutionModel.PathComparer);
        HashSet<string> reached = new(SolutionModel.PathComparer);
        Queue<SolutionProject> pending = new();

        foreach (SolutionProject root in roots)
            if (reached.Add(root.FullPath))
                pending.Enqueue(root);

        while (pending.TryDequeue(out SolutionProject? project))
        {
            ModelReading<ProjectDeclarations> declarations = readings.Of(project.FullPath);
            if (declarations.Value is null) return ModelReading<IReadOnlyList<SolutionProject>>.Decline(declarations.Declined!);

            ModelReading<IReadOnlyList<string>> references = declarations.Value.References;
            if (references.Value is null) return ModelReading<IReadOnlyList<SolutionProject>>.Decline(references.Declined!);

            foreach (string reference in references.Value)
                if (byPath.TryGetValue(reference, out SolutionProject? referenced) && reached.Add(reference))
                    pending.Enqueue(referenced);
        }

        List<SolutionProject> closure = solution.Where(project => reached.Contains(project.FullPath)).ToList();
        return ModelReading<IReadOnlyList<SolutionProject>>.Of(closure);
    }

    /// <summary>
    ///     Returns what <paramref name="projectPath" />'s files declare, or why they could not be read.
    ///     <paramref name="solutionDirectory" /> is the directory <c>$(SolutionDir)</c> names.
    /// </summary>
    /// <remarks>
    ///     An import path that no filesystem accepts, one holding a NUL for instance, throws as it is resolved. That
    ///     is a project that could not be read, as one whose XML does not parse is, since an item the import
    ///     declares could not be seen. A reference or a <c>Compile</c> item with such a path declines its own
    ///     reading alone.
    /// </remarks>
    internal static ModelReading<ProjectDeclarations> Read(string projectPath, string solutionDirectory)
    {
        try
        {
            return ReadFiles(projectPath, solutionDirectory);
        }
        catch (Exception exception) when (FilesystemFailure.Covers(exception))
        {
            return ModelReading<ProjectDeclarations>.Decline($"{projectPath} could not be read ({exception.Message})");
        }
    }

    /// <summary>Reads the project's files, throwing what resolving a path they declare throws.</summary>
    /// <remarks>
    ///     The files are read in the order MSBuild evaluates them, the ancestor files of one name together. The
    ///     imports of each file, or of each such group, are followed as far as their paths can be placed before the
    ///     next is read, so a property that only a later one defines is still undefined when an earlier one's import
    ///     names it. That import is followed after the later file is read.
    /// </remarks>
    private static ModelReading<ProjectDeclarations> ReadFiles(string projectPath, string solutionDirectory)
    {
        string projectDirectory = Path.GetDirectoryName(projectPath)!;
        ProjectScan scan = new(projectPath, solutionDirectory);

        foreach (AncestorFile ancestor in AncestorFiles.Where(file => !file.FollowsProject))
            ReadAncestors(scan, ancestor, projectDirectory);

        scan.Visit(projectPath, true, Standing.Taken);
        scan.FollowImports();

        // The SDK imports the project's .user file beside it whenever there is one.
        string userFile = projectPath + ".user";
        if (File.Exists(userFile))
        {
            scan.Visit(userFile, false, Standing.Taken);
            scan.FollowImports();
        }

        foreach (AncestorFile ancestor in AncestorFiles.Where(file => file.FollowsProject))
            ReadAncestors(scan, ancestor, projectDirectory);

        return scan.Resolve();
    }

    /// <summary>
    ///     Reads every <paramref name="ancestor" /> file on the ancestor chain of
    ///     <paramref name="projectDirectory" />, nearest first, then follows their imports.
    /// </summary>
    private static void ReadAncestors(ProjectScan scan, AncestorFile ancestor, string projectDirectory)
    {
        for (DirectoryInfo? directory = new(projectDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, ancestor.Name);
            if (File.Exists(candidate)) scan.VisitAncestor(ancestor.Name, candidate);
        }

        scan.FollowImports();
    }

    /// <summary>Determines whether <paramref name="value" /> still needs MSBuild to evaluate it.</summary>
    private static bool NeedsEvaluating(string value)
    {
        return EvaluationMarkers.Any(marker => value.Contains(marker, StringComparison.Ordinal));
    }

    /// <summary>
    ///     Determines whether <paramref name="path" /> names no single file until MSBuild evaluates it or expands its
    ///     wildcard.
    /// </summary>
    private static bool NamesNoSingleFile(string path)
    {
        return NeedsEvaluating(path) || path.IndexOfAny(Wildcards) >= 0;
    }

    /// <summary>
    ///     Determines whether <paramref name="candidate" /> is a path under a property naming one of
    ///     <paramref name="roots" />.
    /// </summary>
    private static bool StartsAtAny(string candidate, IEnumerable<string> roots)
    {
        return roots.Any(root => candidate.StartsWith($"$({root})", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     Determines whether <paramref name="element" /> applies only under some condition: its own, an enclosing
    ///     element's, or an <c>Otherwise</c> branch's.
    /// </summary>
    private static bool IsConditional(XElement element)
    {
        return element.AncestorsAndSelf().Any(ancestor => ancestor.Attribute("Condition") is not null || ancestor.Name.LocalName == "Otherwise");
    }

    /// <summary>Replaces each MSBuild escape (<c>%</c> and two hex digits) with the character it stands for.</summary>
    private static string Unescape(string value)
    {
        return MSBuildEscape().Replace(value, match => ((char)Convert.ToInt32(match.Groups["hex"].Value, 16)).ToString());
    }

    [GeneratedRegex(@"\$\((?<name>[A-Za-z_][A-Za-z0-9_\-]*)\)")]
    private static partial Regex PropertyReference();

    /// <summary>
    ///     Matches the start of a reference to a property, up to the end of its name, whatever follows:
    ///     <c>$(Name)</c>, or a property function such as <c>$(Name.Trim())</c> or <c>$(Name[0])</c>.
    /// </summary>
    /// <remarks>
    ///     MSBuild evaluates a method call with whitespace around the property's name, as in
    ///     <c>$( Name .Trim())</c> (verified 2026-12-30, .NET SDK 10.0.405).
    /// </remarks>
    [GeneratedRegex(@"\$\(\s*(?<name>[A-Za-z_][A-Za-z0-9_\-]*)")]
    private static partial Regex PropertyReferenceStart();

    [GeneratedRegex("%(?<hex>[0-9A-Fa-f]{2})")]
    private static partial Regex MSBuildEscape();

    [GeneratedRegex("""^\$\(\[MSBuild\]::GetPathOfFileAbove\(\s*'(?<name>Directory\.Build\.(?:props|targets))'\s*,\s*'(?<start>[^';]*)'\s*\)\)\z""")]
    private static partial Regex DirectoryBuildLookup();

    /// <summary>
    ///     One of the files the SDK imports from the nearest directory above a project that holds it, with the
    ///     properties that govern that import.
    /// </summary>
    /// <param name="Name">The file's name.</param>
    /// <param name="FollowsProject">Whether MSBuild evaluates the file after the project's own body.</param>
    /// <param name="Redirect">
    ///     The property that points the import at another file, read as an import hook. Where it is set, the
    ///     nearest file of this name may not be imported.
    /// </param>
    /// <param name="Deciders">
    ///     The properties that decide whether the SDK imports a file of this name and which one it looks up: the
    ///     switch, the ones that rename the file or move where the lookup starts, and for
    ///     <c>Directory.Build.props</c> the one that replaces the SDK file holding the import.
    /// </param>
    private sealed record AncestorFile(string Name, bool FollowsProject, string Redirect, string[] Deciders);

    /// <summary>How sure the scan is that MSBuild takes a file, an import or an assignment, surest first.</summary>
    private enum Standing
    {
        /// <summary>MSBuild takes it.</summary>
        Taken,

        /// <summary>
        ///     The project's files name it under a condition, or as one of several alternatives. A property it assigns
        ///     counts as empty where it does not apply.
        /// </summary>
        Optional,

        /// <summary>
        ///     Only a reading of the scan's own names the file: an import hook, an unset spelling
        ///     (<see cref="ProjectScan.AwaitImportProperties" />), or one entry of a list. A property it assigns has
        ///     an unknown value where it does not apply, since the SDK may give one the scan does not read,
        ///     <c>AssemblyName</c> for instance, and taking it as empty would settle a path that names it.
        /// </summary>
        Guessed
    }

    /// <summary>
    ///     Collects what one project's files declare: their properties, references, compile items and imports. An
    ///     import whose path cannot be placed yet is tried again each time <see cref="FollowImports" /> runs, so its
    ///     path can use a property any file read defines.
    /// </summary>
    private sealed class ProjectScan
    {
        private readonly Dictionary<string, string> _assignedIn = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _awaited = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(CompileOperation Operation, DeclaredItem Item)> _compileItems = [];
        private readonly List<DeclaredImport> _imports = [];

        /// <summary>
        ///     The directory properties that hold no value here, so that <see cref="Expand" /> leaves a reference to
        ///     one in the path that names it: the path needs evaluating, and those listed beside it are still read.
        /// </summary>
        /// <remarks>
        ///     <see cref="ThisFileDirectory" /> is always one, since <see cref="Localize" /> substitutes it wherever it
        ///     can be.
        /// </remarks>
        private readonly HashSet<string> _leftAsWritten = new(StringComparer.OrdinalIgnoreCase) { ThisFileDirectory };

        private readonly Dictionary<string, string> _nearestAncestors = new(StringComparer.OrdinalIgnoreCase);
        private readonly string _projectDirectory;
        private readonly string _projectPath;
        private readonly Dictionary<string, HashSet<string>> _properties = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<DeclaredItem> _references = [];
        private readonly List<DeclaredImport> _soleSpellingImports = [];
        private readonly List<DefaultItemSwitch> _switches = [];
        private readonly Dictionary<string, HashSet<string>> _unsettledBy = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _visited = new(SolutionModel.PathComparer);

        private string? _declined;
        private bool _isSdkStyle;

        public ProjectScan(string projectPath, string solutionDirectory)
        {
            _projectPath = projectPath;
            _projectDirectory = Path.GetDirectoryName(projectPath)!;

            AddDirectory("MSBuildProjectDirectory", _projectDirectory);
            AddDirectory("SolutionDir", Path.TrimEndingDirectorySeparator(solutionDirectory) + Path.DirectorySeparatorChar);
        }

        /// <summary>
        ///     Reads <paramref name="file" />'s properties, items and imports, once. <paramref name="onTheWalk" /> is
        ///     true for the project and the <see cref="AncestorFiles" /> above it.
        /// </summary>
        public void Visit(string file, bool onTheWalk, Standing standing)
        {
            if (_declined is not null || !_visited.Add(file)) return;

            XDocument document;
            try
            {
                using FileStream stream = File.OpenRead(file);
                document = XDocument.Load(stream);
            }
            catch (Exception exception) when (FilesystemFailure.Covers(exception) || exception is XmlException)
            {
                _declined = $"{file} could not be read ({exception.Message})";
                return;
            }

            string fileDirectory = Path.GetDirectoryName(file)!;

            if (SolutionModel.PathComparer.Equals(file, _projectPath)) _isSdkStyle = NamesAnSdk(document);

            // A ProjectReference with no Include is an Update or a Remove. Neither names a new reference, and a
            // Remove left unapplied only keeps a superset of what is needed.
            foreach (XElement element in document.Descendants())
                if (element.Parent?.Name.LocalName == "PropertyGroup")
                    VisitProperty(element, file, fileDirectory, onTheWalk, StandingOf(element, standing));
                else if (IsItem(element, "ProjectReference") && element.Attribute("Include")?.Value is { } include)
                    _references.Add(new DeclaredItem(include, file, fileDirectory));
                else if (IsItem(element, "Compile") && CompileItemOf(element, file, fileDirectory) is { } compile)
                    _compileItems.Add(compile);
                else if (element.Name.LocalName == "Import" && element.Attribute("Sdk") is null && element.Attribute("Project")?.Value is { } project)
                    _imports.Add(new DeclaredImport(project, file, fileDirectory, onTheWalk, StandingOf(element, standing), null));
        }

        /// <summary>
        ///     Reads <paramref name="file" />, found above the project under the ancestor file name
        ///     <paramref name="name" />. The first file of a name is the nearest, the one MSBuild imports; a farther
        ///     one is read as a file it may not import.
        /// </summary>
        public void VisitAncestor(string name, string file)
        {
            bool nearest = _nearestAncestors.TryAdd(name, file);
            Visit(file, true, nearest ? Standing.Taken : Standing.Optional);
        }

        /// <summary>
        ///     Returns the standing of <paramref name="element" /> in a file whose own is <paramref name="file" />: a
        ///     condition makes it optional at most, and never surer than its file.
        /// </summary>
        private static Standing StandingOf(XElement element, Standing file)
        {
            return file == Standing.Taken && IsConditional(element) ? Standing.Optional : file;
        }

        /// <summary>
        ///     Records one property assignment: its value, the raw value when it switches default items, and an
        ///     import of its value when it is an import hook or is named as one.
        /// </summary>
        private void VisitProperty(XElement element, string file, string fileDirectory, bool onTheWalk, Standing standing)
        {
            string name = element.Name.LocalName;

            // The file that assigns a property first, in the order the files are read, is the one a decline names.
            _assignedIn.TryAdd(name, file);
            AddProperty(name, Localize(element.Value, fileDirectory), standing);

            if (DefaultItemProperties.Contains(name, StringComparer.OrdinalIgnoreCase))
                _switches.Add(new DefaultItemSwitch(name, element.Value.Trim()));

            // That MSBuild imports a hook's file is a guess: the SDK imports the value the property holds where the SDK
            // reads it, which another assignment can have replaced and this one can come too late for, and a name that
            // only follows the convention may be no hook of any SDK.
            bool isHook = ImportHookProperties.Contains(name, StringComparer.OrdinalIgnoreCase)
                          || ImportHookPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (isHook && element.Value.Trim().Length > 0)
                _imports.Add(new DeclaredImport(element.Value.Trim(), file, fileDirectory, onTheWalk, Standing.Guessed, name));
        }

        /// <summary>
        ///     Returns what the files read declare, or why one of them could not be read, once every file is visited
        ///     and its imports are followed.
        /// </summary>
        /// <remarks>
        ///     An import with a path the scan could not follow can hide an item, so both item readings decline when
        ///     <see cref="UnplaceableImport" /> finds one, which passes over an import
        ///     <see cref="LooksUpFromTheWalk" /> accepts and the paths <see cref="IsOutOfReach" /> accepts. The
        ///     readable <c>Compile</c> items stay, those of a file read for another path of the same import among
        ///     them, since that file was read as one MSBuild may not import. A file read as one MSBuild imports,
        ///     where it may not, declines the whole reading: the values it gives properties were taken as in force,
        ///     so a path read through one may be wrong.
        /// </remarks>
        public ModelReading<ProjectDeclarations> Resolve()
        {
            if (_declined is not null) return ModelReading<ProjectDeclarations>.Decline(_declined);

            string? unfollowed = UnplaceableImport();
            string? misread = OverriddenAncestor() ?? ImportWithALateSpelling();
            if (misread is not null) return ModelReading<ProjectDeclarations>.Decline(unfollowed ?? misread);

            ModelReading<IReadOnlyList<string>> references = unfollowed is null
                ? ResolveReferences()
                : ModelReading<IReadOnlyList<string>>.Decline(unfollowed);

            // The closure needs nothing from a package import, but one can declare a Compile item.
            (IReadOnlyList<CompileItem> readable, string? unreadItem) = ResolveCompileItems();
            string? incomplete = UnreadPackageImport() ?? unfollowed ?? unreadItem;
            ModelReading<IReadOnlyList<CompileItem>> compileItems = incomplete is null
                ? ModelReading<IReadOnlyList<CompileItem>>.Of(readable)
                : ModelReading<IReadOnlyList<CompileItem>>.Decline(incomplete);

            ProjectDeclarations declarations = new(references, compileItems, readable, _switches, _isSdkStyle);
            return ModelReading<ProjectDeclarations>.Of(declarations);
        }

        /// <summary>
        ///     Determines whether a project file names an SDK, by any of the three spellings MSBuild accepts.
        /// </summary>
        private static bool NamesAnSdk(XDocument document)
        {
            if (document.Root is not { } root) return false;

            return root.Attribute("Sdk") is not null
                   || root.Elements().Any(element => element.Name.LocalName == "Sdk"
                                                     || (element.Name.LocalName == "Import" && element.Attribute("Sdk") is not null));
        }

        /// <summary>
        ///     Determines whether <paramref name="element" /> declares an item of <paramref name="itemType" />, whose
        ///     name MSBuild matches without regard to case.
        /// </summary>
        private static bool IsItem(XElement element, string itemType)
        {
            return element.Name.LocalName.Equals(itemType, StringComparison.OrdinalIgnoreCase);
        }

        private static (CompileOperation, DeclaredItem)? CompileItemOf(XElement element, string file, string fileDirectory)
        {
            foreach (CompileOperation operation in Enum.GetValues<CompileOperation>())
                if (element.Attribute(operation.ToString())?.Value is { } value)
                    return (operation, new DeclaredItem(value, file, fileDirectory));

            return null;
        }

        private ModelReading<IReadOnlyList<string>> ResolveReferences()
        {
            List<string> references = [];
            foreach (DeclaredItem reference in _references)
            foreach ((string entry, string path) in ExpandItem(reference))
            {
                if (NamesNoSingleFile(path))
                    return ModelReading<IReadOnlyList<string>>.Decline(
                        $"{reference.File} references a project as \"{entry}\", which needs MSBuild to evaluate");

                (string? resolved, string? failure) = TryResolve(path);
                if (resolved is null)
                    return ModelReading<IReadOnlyList<string>>.Decline(
                        $"{reference.File} references a project as \"{entry}\", which does not resolve to a path ({failure})");

                references.Add(resolved);
            }

            return ModelReading<IReadOnlyList<string>>.Of(references);
        }

        /// <summary>
        ///     Returns <paramref name="path" /> resolved against the project's directory, or why no filesystem accepts
        ///     it: a path holding a NUL throws as it is resolved.
        /// </summary>
        private (string? Resolved, string? Failure) TryResolve(string path)
        {
            try
            {
                return (SolutionModel.ResolveSpelling(path, _projectDirectory), null);
            }
            catch (Exception exception) when (FilesystemFailure.Covers(exception))
            {
                return (null, exception.Message);
            }
        }

        /// <summary>
        ///     Returns the <c>Compile</c> items that could be read, and why the first that could not be needs MSBuild
        ///     or does not resolve to a path, where there is one.
        /// </summary>
        private (IReadOnlyList<CompileItem> Readable, string? Unread) ResolveCompileItems()
        {
            List<CompileItem> items = [];
            string? unread = null;
            foreach ((CompileOperation operation, DeclaredItem item) in _compileItems)
            {
                List<string> paths = [];
                foreach ((string entry, string path) in ExpandItem(item))
                {
                    if (NeedsEvaluating(path))
                    {
                        unread ??= $"{item.File} declares Compile {operation} \"{entry}\", which needs MSBuild to evaluate";
                        continue;
                    }

                    (string? resolved, string? failure) = TryResolve(path);
                    if (resolved is null)
                    {
                        unread ??= $"{item.File} declares Compile {operation} \"{entry}\", which does not resolve to a path ({failure})";
                        continue;
                    }

                    paths.Add(resolved);
                }

                items.Add(new CompileItem(operation, item.Value, paths));
            }

            return (items, unread);
        }

        /// <summary>
        ///     Returns each <c>;</c>-separated entry of <paramref name="item" />'s value beside every path it expands
        ///     to, itself split on <c>;</c> since a property's value can hold a list.
        /// </summary>
        private IEnumerable<(string Entry, string Path)> ExpandItem(DeclaredItem item)
        {
            foreach (string entry in item.Value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            foreach (string candidate in Expand(entry, item.FileDirectory))
            foreach (string path in candidate.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                yield return (entry, Unescape(path));
        }

        /// <summary>
        ///     Visits every file an import resolves to, until a pass reads nothing new: a file read for the first
        ///     time can define the property another import was waiting on.
        /// </summary>
        /// <remarks>
        ///     An import that names more than one file, as alternative spellings or as a list, has each of them read
        ///     as a file MSBuild may not import. A list imports them all, so there it only makes a path that uses a
        ///     property one of them assigns count as one that needs evaluating.
        /// </remarks>
        public void FollowImports()
        {
            AwaitImportProperties();

            bool readAny;
            do
            {
                readAny = false;
                foreach (DeclaredImport import in _imports.ToList())
                {
                    // Every spelling counts, placeable or not: one the scan cannot follow is still a file MSBuild may
                    // import in place of the others.
                    bool mayNotImport = import.Standing != Standing.Taken || SpellingsOf(import).Count > 1;
                    HashSet<string> written = WrittenSpellingsOf(import);
                    foreach (string candidate in PlaceableSpellings(import).ToList())
                    {
                        string resolved = SolutionModel.ResolveSpelling(Unescape(candidate), import.FileDirectory);
                        if (_visited.Contains(resolved) || !File.Exists(resolved)) continue;

                        Standing standing = !mayNotImport ? Standing.Taken
                            : written.Contains(candidate) && import.Standing != Standing.Guessed ? Standing.Optional
                            : Standing.Guessed;
                        Visit(resolved, false, standing);
                        if (_declined is not null) return;

                        AwaitImportProperties();
                        if (!mayNotImport) _soleSpellingImports.Add(import);
                        readAny = true;
                    }
                }
            } while (readAny);

            // A value waits until here because an import of the file that assigns it can define the property it uses
            // before the assignment, and the scan reads a file's assignments before its imports.
            RecordUnsettledValues();
        }

        /// <summary>
        ///     Records the properties that the <c>Import</c> elements read so far name and no file read so far
        ///     defines. MSBuild reads such a property as unset where the import comes before its definition, so a
        ///     definition read later keeps the unset value beside its own. That holds only when this runs before the
        ///     next file is read, since that file can hold the definition.
        /// </summary>
        /// <remarks>
        ///     A hook's value is left out: it is the value of a property, which <see cref="RecordUnsettledValues" />
        ///     reads.
        /// </remarks>
        private void AwaitImportProperties()
        {
            foreach (string path in _imports.Where(declared => declared.Hook is null).SelectMany(SpellingsOf))
                _awaited.UnionWith(UndefinedIn(path));
        }

        /// <summary>
        ///     Records, for each property with a value that names properties no file read so far defines, which ones
        ///     they are. MSBuild has evaluated that value with them unset, so once a later file defines one, neither
        ///     spelling is known to be the property's value: <see cref="Expand" /> gives up on a path that uses it, and
        ///     <see cref="SpellingsOf" /> on the value itself where the property is an import hook.
        /// </summary>
        private void RecordUnsettledValues()
        {
            foreach ((string name, HashSet<string> values) in _properties)
            {
                List<string> undefined = values.SelectMany(UndefinedIn).ToList();
                if (undefined.Count == 0) continue;

                if (!_unsettledBy.TryGetValue(name, out HashSet<string>? unsettledBy))
                    _unsettledBy[name] = unsettledBy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                unsettledBy.UnionWith(undefined);
            }
        }

        /// <summary>
        ///     Returns the name of each property <paramref name="expression" /> refers to, in order, leaving out one
        ///     it uses only in a property function.
        /// </summary>
        private static IEnumerable<string> PropertiesNamedIn(string expression)
        {
            return PropertyReference().Matches(expression).Select(reference => reference.Groups["name"].Value);
        }

        /// <summary>
        ///     Returns the properties <paramref name="expression" /> names that no file read so far defines.
        /// </summary>
        private IEnumerable<string> UndefinedIn(string expression)
        {
            return PropertiesNamedIn(expression).Where(name => !_properties.ContainsKey(name));
        }

        /// <summary>
        ///     Determines whether <paramref name="property" /> has a value that uses a property only a later file
        ///     defines.
        /// </summary>
        private bool IsUnsettled(string property)
        {
            return _unsettledBy.TryGetValue(property, out HashSet<string>? unsettledBy) && unsettledBy.Any(_properties.ContainsKey);
        }

        /// <summary>
        ///     Returns every path <paramref name="import" /> can name: each spelling its <c>Project</c> expands to,
        ///     split on <c>;</c> as MSBuild splits an import that lists several files. An empty entry stays, as the
        ///     spelling under which the import names no file.
        /// </summary>
        /// <remarks>
        ///     A hook's <c>Project</c> is the value of a property, evaluated where it is assigned, so it is left
        ///     unexpanded where <see cref="IsUnsettled" /> finds the hook property.
        /// </remarks>
        private List<string> SpellingsOf(DeclaredImport import)
        {
            List<string> expanded = import.Hook is not null && IsUnsettled(import.Hook)
                ? [Localize(import.Project, import.FileDirectory)]
                : Expand(import.Project, import.FileDirectory);

            return expanded
                .SelectMany(candidate => candidate.Split(';', StringSplitOptions.TrimEntries))
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        ///     Returns the paths <paramref name="import" /> names as a whole, without the unset value of a property
        ///     <see cref="AwaitImportProperties" /> recorded.
        /// </summary>
        private HashSet<string> WrittenSpellingsOf(DeclaredImport import)
        {
            return Expand(import.Project, import.FileDirectory, false)
                .Select(candidate => candidate.Trim())
                .ToHashSet(StringComparer.Ordinal);
        }

        /// <summary>
        ///     Returns the spellings of <paramref name="import" /> that name a file this scan can read: fully
        ///     evaluated, and rooted for a hook property, whose value the SDK resolves from its own directory.
        /// </summary>
        private IEnumerable<string> PlaceableSpellings(DeclaredImport import)
        {
            return SpellingsOf(import)
                .Where(candidate => !NamesNoSingleFile(candidate))
                .Where(candidate => import.Hook is null || Path.IsPathRooted(candidate));
        }

        /// <summary>Returns why an import that could still declare an item was not followed, if one was not.</summary>
        private string? UnplaceableImport()
        {
            DeclaredImport? relativeHook = _imports.FirstOrDefault(declared => declared.Hook is not null
                                                                               && SpellingsOf(declared).Any(candidate => candidate.Length > 0
                                                                                                                         && !NeedsEvaluating(candidate)
                                                                                                                         && !Path.IsPathRooted(candidate)));
            if (relativeHook is not null)
                return $"{relativeHook.File} imports \"{relativeHook.Project}\" through {relativeHook.Hook}, which MSBuild resolves from the SDK's own directory";

            DeclaredImport? import = _imports.FirstOrDefault(declared => !LooksUpFromTheWalk(declared)
                                                                         && UnfollowedSpellings(declared).Any(candidate => !IsOutOfReach(candidate)));

            return import is null ? null : $"{import.File} imports \"{import.Project}\", which needs MSBuild to evaluate";
        }

        /// <summary>
        ///     Returns why an ancestor file the SDK imports may not be the one the walk read, if a file read sets a
        ///     property that governs that import.
        /// </summary>
        private string? OverriddenAncestor()
        {
            foreach (AncestorFile ancestor in AncestorFiles)
            {
                foreach (string property in ancestor.Deciders)
                    if (_assignedIn.TryGetValue(property, out string? decidedIn))
                        return $"{decidedIn} sets {property}, so which {ancestor.Name} MSBuild imports, if any, is not known";

                if (_nearestAncestors.TryGetValue(ancestor.Name, out string? nearest)
                    && _assignedIn.TryGetValue(ancestor.Redirect, out string? redirectedIn))
                    return $"{redirectedIn} sets {ancestor.Redirect}, so MSBuild may not import {nearest}";
            }

            return null;
        }

        /// <summary>
        ///     Returns why a file read as one MSBuild always imports may not be, if an import that had one spelling
        ///     when it was followed has more now that every file is read.
        /// </summary>
        private string? ImportWithALateSpelling()
        {
            DeclaredImport? import = _soleSpellingImports.FirstOrDefault(followed => SpellingsOf(followed).Count > 1);

            return import is null ? null : $"{import.File} imports \"{import.Project}\", whose path changes with a property a file read after it sets";
        }

        /// <summary>Returns why an import from the package folder was left unread, if one was.</summary>
        private string? UnreadPackageImport()
        {
            DeclaredImport? import = _imports.FirstOrDefault(declared => UnfollowedSpellings(declared).Any(candidate => StartsAtAny(candidate, [PackageRoot])));

            return import is null ? null : $"{import.File} imports \"{import.Project}\" from the package folder, which is not read";
        }

        /// <summary>
        ///     Returns the spellings of <paramref name="import" /> that still need evaluating, and so were not
        ///     followed.
        /// </summary>
        private IEnumerable<string> UnfollowedSpellings(DeclaredImport import)
        {
            return SpellingsOf(import).Where(NamesNoSingleFile);
        }

        /// <summary>
        ///     Determines whether an import path that still needs evaluating can declare nothing the closure needs.
        /// </summary>
        /// <remarks>
        ///     Where the path starts proves nothing when it still names a property the scan holds a value for, which is
        ///     a path <see cref="Expand" /> gave up on, one it returned as written beside its spellings, or one that
        ///     uses the property in a property function, which <see cref="Expand" /> leaves in place. Nor does it when
        ///     the path names a property in <see cref="_leftAsWritten" />. Either value can hold a <c>;</c> and more
        ///     files after it.
        /// </remarks>
        private bool IsOutOfReach(string candidate)
        {
            IEnumerable<string> named = PropertyReferenceStart().Matches(candidate).Select(reference => reference.Groups["name"].Value);
            if (named.Any(name => _properties.ContainsKey(name) || _leftAsWritten.Contains(name))) return false;

            return StartsAtAny(candidate, [PackageRoot, .. ToolsetRoots]);
        }

        /// <summary>
        ///     Determines whether <paramref name="import" /> is a lookup of a <c>Directory.Build</c> file that a
        ///     file on the ancestor walk starts at the project's directory or one above it, so that the file it
        ///     finds is one the walk reads.
        /// </summary>
        /// <remarks>
        ///     The import as written has to show the start: it is an <c>Import</c> element whose <c>Project</c> is
        ///     the lookup alone, with both arguments in single quotes, and the second is fully qualified once the
        ///     properties in <see cref="LookupStartProperties" /> are substituted and its MSBuild escapes are
        ///     decoded. A start that names any other property does not count, since MSBuild reads one a file defines
        ///     as it stands where the import is evaluated, and a relative start resolves against MSBuild's working
        ///     directory. The file name is matched in the case the walk looks it up in. The start holds no
        ///     <c>;</c>, on which <see cref="SpellingsOf" /> splits an import. An import hook's value does not
        ///     count, since the SDK imports it at a place of its own. Where among the files of its name MSBuild
        ///     evaluates the file the lookup finds is not modelled, as for every ancestor file.
        /// </remarks>
        private bool LooksUpFromTheWalk(DeclaredImport import)
        {
            if (!import.OnTheWalk || import.Hook is not null) return false;

            Match lookup = DirectoryBuildLookup().Match(import.Project);
            if (!lookup.Success) return false;

            // MSBuild evaluates a file where it is first imported, so a file the scan reads after the project
            // is read too late when a file of another name looks it up.
            string name = lookup.Groups["name"].Value;
            bool readAfterTheProject = AncestorFiles.Any(ancestor => ancestor.FollowsProject && ancestor.Name == name);
            if (readAfterTheProject && Path.GetFileName(import.File) != name) return false;

            string written = lookup.Groups["start"].Value;
            if (PropertiesNamedIn(written).Any(property => !LookupStartProperties.Contains(property, StringComparer.OrdinalIgnoreCase))) return false;

            if (Expand(written, import.FileDirectory) is not [var expanded] || NeedsEvaluating(expanded)) return false;

            string start = Unescape(expanded);
            if (!Path.IsPathFullyQualified(start)) return false;

            // Off Windows MSBuild converts a backslash only where its path fix-up takes the text for a path, and
            // resolving the start here converts every one.
            if (Path.DirectorySeparatorChar != '\\' && start.Contains('\\')) return false;

            (string? resolved, _) = TryResolve(start);
            return resolved is not null && IsProjectDirectoryOrAbove(resolved);
        }

        /// <summary>
        ///     Determines whether <paramref name="directory" /> is the project's directory or one above it.
        /// </summary>
        /// <remarks>
        ///     Compared exactly on every platform: a name that differs only in letter case can be another
        ///     directory, where a folder is case-sensitive.
        /// </remarks>
        private bool IsProjectDirectoryOrAbove(string directory)
        {
            string sought = Path.TrimEndingDirectorySeparator(directory);
            for (string? ancestor = _projectDirectory; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
                if (string.Equals(Path.TrimEndingDirectorySeparator(ancestor), sought, StringComparison.Ordinal))
                    return true;

            return false;
        }

        /// <summary>
        ///     Returns every spelling <paramref name="value" /> takes once the properties the files define are
        ///     substituted, or <paramref name="value" /> with only <see cref="Localize" /> applied when that does not
        ///     settle within <see cref="MaxSubstitutions" /> and <see cref="MaxCandidates" />, or passes through a
        ///     property <see cref="IsUnsettled" /> finds. Where a spelling takes a value the files give a property
        ///     in <see cref="SolutionConfigurationProperties" />, <paramref name="value" /> with only
        ///     <see cref="Localize" /> applied is returned beside the spellings. <paramref name="fileDirectory" />
        ///     is the directory of the file that writes it, and <paramref name="unsetWhereAwaited" /> adds the
        ///     empty value of a property <see cref="AwaitImportProperties" /> recorded.
        /// </summary>
        private List<string> Expand(string value, string fileDirectory, bool unsetWhereAwaited = true)
        {
            string localized = Localize(value, fileDirectory);
            List<string> candidates = [localized];
            var overridden = false;
            for (var substitution = 0; substitution < MaxSubstitutions; substitution++)
            {
                List<string> next = [];
                var substituted = false;
                foreach (string candidate in candidates)
                {
                    Match? known = PropertyReference().Matches(candidate)
                        .FirstOrDefault(match => _properties.ContainsKey(match.Groups["name"].Value));

                    if (known is null)
                    {
                        next.Add(candidate);
                        continue;
                    }

                    substituted = true;
                    string before = candidate[..known.Index];
                    string after = candidate[(known.Index + known.Length)..];
                    string name = known.Groups["name"].Value;
                    if (IsUnsettled(name)) return [localized];

                    next.AddRange(_properties[name].Select(propertyValue => before + propertyValue + after));
                    if (unsetWhereAwaited && _awaited.Contains(name)) next.Add(before + after);

                    // jb gives the project the solution's Configuration and Platform, so the values the files
                    // give either are not the whole reading: the value as written joins the spellings as one
                    // that needs evaluating.
                    if (SolutionConfigurationProperties.Contains(name, StringComparer.OrdinalIgnoreCase)) overridden = true;
                }

                if (!substituted) return overridden ? [.. candidates, localized] : candidates;

                candidates = next.Distinct(StringComparer.Ordinal).ToList();
                if (candidates.Count > MaxCandidates) return [localized];
            }

            return [localized];
        }

        /// <summary>
        ///     Records <paramref name="value" /> as one <paramref name="name" /> can take, beside what the property
        ///     holds where an assignment of <paramref name="standing" /> does not apply. An unknown value is a
        ///     reference to the property itself, which <see cref="Expand" /> gives up on.
        /// </summary>
        /// <remarks>
        ///     A value for a property in <see cref="_leftAsWritten" /> is not recorded, since it would stand in for a
        ///     directory whose path the scan does not substitute.
        /// </remarks>
        private void AddProperty(string name, string value, Standing standing)
        {
            if (_leftAsWritten.Contains(name)) return;

            if (!_properties.TryGetValue(name, out HashSet<string>? values))
                _properties[name] = values = new HashSet<string>(StringComparer.Ordinal);

            values.Add(value);
            if (standing == Standing.Optional) values.Add("");
            if (standing == Standing.Guessed) values.Add($"$({name})");
        }

        /// <summary>
        ///     Records <paramref name="directory" /> as the value of the property <paramref name="name" />, or the
        ///     property in <see cref="_leftAsWritten" /> where <see cref="DirectoryValue" /> leaves the reference.
        /// </summary>
        private void AddDirectory(string name, string directory)
        {
            var reference = $"$({name})";
            string value = DirectoryValue(reference, directory);
            if (value == reference)
                _leftAsWritten.Add(name);
            else
                AddProperty(name, value, Standing.Taken);
        }

        /// <summary>
        ///     Substitutes <c>$(MSBuildThisFileDirectory)</c>, the one property whose value depends on the file that
        ///     names it.
        /// </summary>
        private static string Localize(string value, string fileDirectory)
        {
            const string reference = $"$({ThisFileDirectory})";
            string directory = DirectoryValue(reference, fileDirectory + Path.DirectorySeparatorChar);
            return value.Replace(reference, directory, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        ///     Returns what <paramref name="reference" />, a reference to a property that names
        ///     <paramref name="directory" />, stands for: the directory, or the reference itself where the directory's
        ///     path holds a <c>%</c>, a <c>;</c> or a <c>$(</c>, so that a path written through it still needs
        ///     evaluating.
        /// </summary>
        /// <remarks>
        ///     <see cref="Expand" /> looks for properties in the text it has substituted too, so in a directory's name
        ///     it would replace what reads as a reference to a property a file defines. MSBuild keeps such a name as
        ///     it is in <c>$(MSBuildThisFileDirectory)</c> and <c>$(MSBuildProjectDirectory)</c> (verified 2026-12-29,
        ///     .NET SDK 10.0.405). Which file a path through a directory with a <c>%</c> or a <c>;</c> in its name
        ///     names differs by property. MSBuild keeps both characters as they are in
        ///     <c>$(MSBuildProjectDirectory)</c>, and reads them as an escape and a separator in
        ///     <c>$(MSBuildThisFileDirectory)</c> and in a <c>$(SolutionDir)</c> passed on its command line (verified
        ///     2026-12-27, .NET SDK 10.0.405; a <c>;</c> was not tried in <c>$(SolutionDir)</c>).
        /// </remarks>
        private static string DirectoryValue(string reference, string directory)
        {
            bool readAsSyntax = directory.Contains('%') || directory.Contains(';') || directory.Contains("$(", StringComparison.Ordinal);
            return readAsSyntax ? reference : directory;
        }

        /// <summary>An item's value, as written, and the file that declares it.</summary>
        private sealed record DeclaredItem(string Value, string File, string FileDirectory);

        /// <summary>
        ///     An <c>Import</c>'s <c>Project</c>, as written, the file that declares it, whether MSBuild takes it,
        ///     and the hook property that names it when there is no <c>Import</c> element.
        /// </summary>
        private sealed record DeclaredImport(string Project, string File, string FileDirectory, bool OnTheWalk, Standing Standing, string? Hook);
    }
}