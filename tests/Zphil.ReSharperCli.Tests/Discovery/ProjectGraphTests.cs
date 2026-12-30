using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Discovery;

public sealed class ProjectGraphTests : IDisposable
{
    private readonly FakeEnvironment _environment = new();
    private readonly string _root;

    public ProjectGraphTests()
    {
        _root = _environment.CreateTempDirectory();
    }

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Fact]
    public void Closure_TransitiveReferencesWithACycle_ReachesEachOnceInSolutionOrder()
    {
        // A → B → C → B, with D and E unreachable from A and one reference outside the solution.
        SolutionFiles.PlantProject(_root, "A/A.csproj", @"..\B\B.csproj", @"..\..\Elsewhere\X.csproj");
        SolutionFiles.PlantProject(_root, "B/B.csproj", @"..\C\C.csproj");
        SolutionFiles.PlantProject(_root, "C/C.csproj", @"..\B\B.csproj");
        SolutionFiles.PlantProject(_root, "D/D.csproj", @"..\A\A.csproj");
        SolutionFiles.PlantProject(_root, "E/E.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("E/E.csproj", "C/C.csproj", "A/A.csproj", "D/D.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[2]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["C/C.csproj", "A/A.csproj", "B/B.csproj"]);
    }

    [Fact]
    public void Closure_ReferenceDeclaredInADirectoryBuildFile_ResolvesAgainstTheProjectAsMSBuildDoes()
    {
        // A relative item path resolves against the project that evaluates it, not the file declaring it,
        // so from src/A this names src/Shared, where resolving against src/ would name a project that does not exist.
        SolutionFiles.PlantProject(_root, "src/A/A.csproj");
        SolutionFiles.PlantProject(_root, "src/Shared/Shared.csproj");
        SolutionFiles.PlantProject(_root, "src/Other/Other.csproj");
        SolutionFiles.Plant(_root, "src/Directory.Build.props", ProjectWith("""<ProjectReference Include="..\Shared\Shared.csproj" />"""));
        IReadOnlyList<SolutionProject> solution = Solution("src/A/A.csproj", "src/Shared/Shared.csproj", "src/Other/Other.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["src/A/A.csproj", "src/Shared/Shared.csproj"]);
    }

    [Fact]
    public void Closure_ReferenceInAnImportedFile_IsFollowed()
    {
        // The import is spelt from the importing file's own directory, and so is the reference in it.
        SolutionFiles.Plant(
            _root,
            "src/A/A.csproj",
            FileWith("""<Import Project="$(MSBuildThisFileDirectory)..\..\build\refs.props" />"""));
        SolutionFiles.Plant(
            _root,
            "build/refs.props",
            ProjectWith("""<ProjectReference Include="$(MSBuildThisFileDirectory)..\src\B\B.csproj" />"""));
        SolutionFiles.PlantProject(_root, "src/B/B.csproj");
        SolutionFiles.PlantProject(_root, "src/C/C.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("src/A/A.csproj", "src/B/B.csproj", "src/C/C.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["src/A/A.csproj", "src/B/B.csproj"]);
    }

    [Fact]
    public void Closure_ProjectReferenceInAnotherLetterCase_IsFollowed()
    {
        // MSBuild matches an item's name without regard to case, so this element is a ProjectReference.
        SolutionFiles.Plant(_root, "A/A.csproj", ProjectWith("""<projectreference Include="..\B\B.csproj" />"""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "C/C.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "C/C.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["A/A.csproj", "B/B.csproj"]);
    }

    [Fact]
    public void Read_CompileItemInAnotherLetterCase_IsRead()
    {
        SolutionFiles.PlantSdkProject(
            _root,
            "A/A.csproj",
            """<ItemGroup><compile Include="Shared/Common.cs" /><COMPILE Remove="Old/Stale.cs" /></ItemGroup>""");

        ProjectDeclarations declarations = ShouldHaveRead("A/A.csproj");

        Described(declarations.CompileItems.ShouldHaveValue())
            .ShouldBe(
            [
                $"Include {Path.GetFullPath(Path.Combine(_root, "A", "Shared", "Common.cs"))}",
                $"Remove {Path.GetFullPath(Path.Combine(_root, "A", "Old", "Stale.cs"))}"
            ]);
    }

    [Fact]
    public void Closure_ImportThroughAPropertyADirectoryBuildFileDefines_IsFollowed()
    {
        SolutionFiles.Plant(_root, "Directory.Build.props", FileWith("""<PropertyGroup><BuildDir>$(MSBuildThisFileDirectory)build\</BuildDir></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "src/A/A.csproj", FileWith("""<Import Project="$(BuildDir)refs.props" />"""));
        SolutionFiles.Plant(_root, "build/refs.props", ProjectWith("""<ProjectReference Include="$(MSBuildThisFileDirectory)..\src\B\B.csproj" />"""));
        SolutionFiles.PlantProject(_root, "src/B/B.csproj");
        SolutionFiles.PlantProject(_root, "src/C/C.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("src/A/A.csproj", "src/B/B.csproj", "src/C/C.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["src/A/A.csproj", "src/B/B.csproj"]);
    }

    [Fact]
    public void Closure_ImportThroughAPropertyAnImportedFileDefines_IsFollowed()
    {
        // The import that needs the property comes first, so it resolves only once the second is read.
        SolutionFiles.Plant(
            _root,
            "src/A/A.csproj",
            FileWith("""
                     <Import Project="$(RefsDir)refs.props" />
                     <Import Project="$(MSBuildThisFileDirectory)..\..\build\paths.props" />
                     """));
        SolutionFiles.Plant(_root, "build/paths.props", FileWith("""<PropertyGroup><RefsDir>$(MSBuildThisFileDirectory)refs\</RefsDir></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "build/refs/refs.props", ProjectWith("""<ProjectReference Include="$(SolutionDir)src\B\B.csproj" />"""));
        SolutionFiles.PlantProject(_root, "src/B/B.csproj");
        SolutionFiles.PlantProject(_root, "src/C/C.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("src/A/A.csproj", "src/B/B.csproj", "src/C/C.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["src/A/A.csproj", "src/B/B.csproj"]);
    }

    [Fact]
    public void Closure_ImportThroughAPropertyDefinedAfterIt_ReadsTheUnsetSpellingToo()
    {
        // MSBuild reads Flavor as unset at the first import, since the file that defines it is imported after, so
        // the file it imports is prefix.props.
        SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith("""
                     <Import Project="$(Flavor)prefix.props" />
                     <Import Project="override.props" />
                     """));
        SolutionFiles.Plant(_root, "A/override.props", FileWith("""<PropertyGroup><Flavor>Other</Flavor></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "A/prefix.props", ProjectWith("""<ProjectReference Include="$(MSBuildThisFileDirectory)..\B\B.csproj" />"""));
        SolutionFiles.Plant(_root, "A/Otherprefix.props", FileWith(""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "C/C.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "C/C.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["A/A.csproj", "B/B.csproj"]);
    }

    [Theory]
    [InlineData(
        "declared in an imported file",
        """<Import Project="between.props" /><Import Project="override.props" />""",
        "A/between.props",
        """<Import Project="$(Flavor)prefix.props" />""")]
    [InlineData(
        "declared in a Directory.Build file",
        """<Import Project="override.props" />""",
        "A/Directory.Build.props",
        """<Import Project="$(Flavor)prefix.props" />""")]
    [InlineData(
        "through a property an earlier import defines",
        """<Import Project="between.props" /><Import Project="$(Name).props" /><Import Project="override.props" />""",
        "A/between.props",
        """<PropertyGroup><Name>$(Flavor)prefix</Name></PropertyGroup>""")]
    public void Closure_ImportReadBeforeTheFileThatDefinesItsProperty_ReadsTheUnsetSpellingToo(
        string shape, string projectBody, string secondFile, string secondBody)
    {
        // In each shape MSBuild reaches the import before override.props, so Flavor is unset there and the file it
        // imports is prefix.props.
        SolutionFiles.Plant(_root, "A/A.csproj", FileWith(projectBody));
        SolutionFiles.Plant(_root, secondFile, FileWith(secondBody));
        SolutionFiles.Plant(_root, "A/override.props", FileWith("""<PropertyGroup><Flavor>Other</Flavor></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "A/prefix.props", ProjectWith("""<ProjectReference Include="$(MSBuildThisFileDirectory)..\B\B.csproj" />"""));
        SolutionFiles.Plant(_root, "A/Otherprefix.props", FileWith(""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "C/C.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "C/C.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["A/A.csproj", "B/B.csproj"], shape);
    }

    [Theory]
    [InlineData("A/Directory.Build.props", "A/Directory.Packages.props")]
    [InlineData("A/Directory.Build.props", "A/A.csproj")]
    [InlineData("A/Directory.Build.props", "A/Directory.Build.targets")]
    [InlineData("A/Directory.Packages.props", "A/A.csproj")]
    [InlineData("A/A.csproj", "A/A.csproj.user")]
    [InlineData("A/A.csproj", "A/Directory.Build.targets")]
    [InlineData("A/A.csproj.user", "A/Directory.Build.targets")]
    public void Closure_ImportInAFileMSBuildEvaluatesBeforeTheOneThatDefinesItsProperty_ReadsTheUnsetSpellingToo(
        string importingFile, string definingFile)
    {
        // Flavor is unset where MSBuild evaluates the import, so the file it imports is prefix.props.
        SolutionFiles.PlantProject(_root, "A/A.csproj");
        SolutionFiles.Plant(_root, importingFile, FileWith("""<Import Project="$(Flavor)prefix.props" />"""));
        SolutionFiles.Plant(_root, definingFile, FileWith("""<PropertyGroup><Flavor>Other</Flavor></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "A/prefix.props", ProjectWith("""<ProjectReference Include="..\B\B.csproj" />"""));
        SolutionFiles.Plant(_root, "A/Otherprefix.props", FileWith(""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "C/C.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "C/C.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["A/A.csproj", "B/B.csproj"]);
    }

    [Fact]
    public void Closure_NestedImportUnderADirectoryBuildFileWhosePropertyTheProjectDefines_ReadsTheUnsetSpellingToo()
    {
        // MSBuild evaluates first.props with Directory.Build.props, before the project sets Flavor.
        SolutionFiles.Plant(_root, "A/Directory.Build.props", FileWith("""<Import Project="first.props" />"""));
        SolutionFiles.Plant(_root, "A/first.props", FileWith("""<Import Project="$(Flavor)prefix.props" />"""));
        SolutionFiles.Plant(_root, "A/A.csproj", FileWith("""<PropertyGroup><Flavor>Other</Flavor></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "A/prefix.props", ProjectWith("""<ProjectReference Include="..\B\B.csproj" />"""));
        SolutionFiles.Plant(_root, "A/Otherprefix.props", FileWith(""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "C/C.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "C/C.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["A/A.csproj", "B/B.csproj"]);
    }

    [Fact]
    public void Closure_ImportThroughAConfigurationALaterFileSets_Declines()
    {
        // The SDK has set Configuration to Debug before the project's body, so the file MSBuild imports is
        // Debug.props, where the scan reads the import under the unset value and under the later one.
        SolutionFiles.PlantSdkProject(_root, "A/A.csproj", """<Import Project="$(Configuration).props" />""");
        SolutionFiles.Plant(_root, "A/Directory.Build.targets", FileWith("<PropertyGroup><Configuration>Release</Configuration></PropertyGroup>"));
        string project = Path.GetFullPath("A/A.csproj", _root);
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{project} imports \"$(Configuration).props\", which needs MSBuild to evaluate");
    }

    [Theory]
    [InlineData("A/Directory.Build.props", "A/Directory.Packages.props")]
    [InlineData("A/Directory.Build.props", "A/A.csproj")]
    [InlineData("A/Directory.Build.props", "A/Directory.Build.targets")]
    [InlineData("A/Directory.Packages.props", "A/A.csproj")]
    [InlineData("A/A.csproj", "A/A.csproj.user")]
    [InlineData("A/A.csproj", "A/Directory.Build.targets")]
    [InlineData("A/A.csproj.user", "A/Directory.Build.targets")]
    public void Closure_PropertyWhoseValueUsesOneAFileMSBuildEvaluatesLaterDefines_DoesNotSettleAReference(
        string assigningFile, string definingFile)
    {
        // Flavor is unset where MSBuild evaluates Name, so Name is B.
        SolutionFiles.PlantProject(_root, "A/A.csproj");
        SolutionFiles.Plant(
            _root,
            assigningFile,
            FileWith("""
                     <PropertyGroup><Name>$(Flavor)B</Name></PropertyGroup>
                     <ItemGroup><ProjectReference Include="..\$(Name)\B.csproj" /></ItemGroup>
                     """));
        SolutionFiles.Plant(_root, definingFile, FileWith("""<PropertyGroup><Flavor>Other</Flavor></PropertyGroup>"""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "C/C.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "C/C.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldEndWith("references a project as \"..\\$(Name)\\B.csproj\", which needs MSBuild to evaluate");
    }

    [Fact]
    public void Closure_PropertyInADirectoryBuildFilesImportWhoseValueUsesOneTheProjectDefines_Declines()
    {
        // MSBuild evaluates RefsDir with Directory.Build.props, where Later is unset, and skips the project's own
        // import of paths.props, so the file the last import names is A/refs.props.
        SolutionFiles.Plant(_root, "A/Directory.Build.props", FileWith("""<Import Project="paths.props" />"""));
        SolutionFiles.Plant(_root, "A/paths.props", FileWith("""<PropertyGroup><RefsDir>$(Later)</RefsDir></PropertyGroup>"""));
        SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith("""
                     <PropertyGroup><Later>other/</Later></PropertyGroup>
                     <Import Project="paths.props" Condition="false" />
                     <Import Project="$(RefsDir)refs.props" />
                     """));
        SolutionFiles.Plant(_root, "A/refs.props", ProjectWith("""<ProjectReference Include="..\B\B.csproj" />"""));
        SolutionFiles.Plant(_root, "A/other/refs.props", FileWith(""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "C/C.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "C/C.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldEndWith("imports \"$(RefsDir)refs.props\", which needs MSBuild to evaluate");
    }

    [Fact]
    public void Closure_ImportThroughAPropertyWhoseValueUsesOneALaterFileDefines_Declines()
    {
        // Flavor is unset where MSBuild evaluates Stem, so it imports first.props and Configuration keeps the SDK's
        // default, Debug. Every file Otherfirst.props leads to is one MSBuild never reads.
        SolutionFiles.Plant(_root, "A/Directory.Build.props", FileWith("""<PropertyGroup><Stem>$(Flavor)</Stem></PropertyGroup>"""));
        SolutionFiles.PlantSdkProject(
            _root,
            "A/A.csproj",
            """
            <PropertyGroup><Flavor>Other</Flavor></PropertyGroup>
            <Import Project="$(Stem)first.props" />
            <ItemGroup><ProjectReference Include="../$(Configuration)/B.csproj" /></ItemGroup>
            """);
        SolutionFiles.Plant(_root, "A/first.props", FileWith(""));
        SolutionFiles.Plant(
            _root,
            "A/Otherfirst.props",
            FileWith("""<PropertyGroup><Next>Real</Next></PropertyGroup><Import Project="$(Next)refs.props" />"""));
        SolutionFiles.Plant(_root, "A/Realrefs.props", FileWith(""));
        SolutionFiles.Plant(_root, "A/refs.props", FileWith("""<PropertyGroup><Configuration>Other</Configuration></PropertyGroup>"""));
        SolutionFiles.PlantProject(_root, "Debug/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "Debug/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldEndWith("imports \"$(Stem)first.props\", which needs MSBuild to evaluate");
    }

    [Theory]
    [InlineData("DirectoryBuildTargetsPath", "$(MSBuildThisFileDirectory)$(Flavor)refs.targets", "A/Directory.Build.props", "A/A.csproj")]
    [InlineData("DirectoryBuildTargetsPath", "$(MSBuildThisFileDirectory)$(Flavor)refs.targets", "A/Directory.Packages.props", "A/A.csproj.user")]
    [InlineData("AfterMicrosoftNetSdkProps", "$(MSBuildThisFileDirectory)$(Flavor)refs.targets", "A/Directory.Build.props", "A/Directory.Packages.props")]
    [InlineData("AfterMicrosoftNETSdkTargets", "$(MSBuildThisFileDirectory)$(Flavor)refs.targets", "A/A.csproj", "A/Directory.Build.targets")]
    [InlineData("CustomAfterMicrosoftCommonTargets", "$(MSBuildThisFileDirectory)$(Flavor)refs.targets", "A/A.csproj.user", "A/Directory.Build.targets")]
    [InlineData("CustomBeforeMicrosoftCommonTargets", "$(Stem)refs.targets", "A/Directory.Build.props", "A/A.csproj")]
    public void Closure_HookPropertyWhoseValueUsesOneALaterFileDefines_DeclinesNamingTheFileAndTheValue(
        string hook, string value, string assigningFile, string definingFile)
    {
        // Flavor is unset where MSBuild evaluates the hook, which then names refs.targets and never Otherrefs.targets.
        SolutionFiles.PlantProject(_root, "A/A.csproj");
        string assigning = Path.GetFullPath(SolutionFiles.Plant(
            _root,
            assigningFile,
            FileWith($"<PropertyGroup><Stem>$(MSBuildThisFileDirectory)$(Flavor)</Stem><{hook}>{value}</{hook}></PropertyGroup>")));
        SolutionFiles.Plant(_root, definingFile, FileWith("<PropertyGroup><Flavor>Other</Flavor></PropertyGroup>"));
        SolutionFiles.Plant(_root, "A/refs.targets", ProjectWith("""<ProjectReference Include="..\B\B.csproj" />"""));
        SolutionFiles.Plant(_root, "A/Otherrefs.targets", FileWith(""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{assigning} imports \"{value}\", which needs MSBuild to evaluate");
    }

    [Fact]
    public void Closure_ImportThroughAPropertyWhoseValueUsesTwoOthersAndALaterFileDefinesOne_Declines()
    {
        // PkgVersion is unset where MSBuild evaluates PkgDir. NuGetPackageRoot stays undefined in the files read, so
        // the path would start at the package folder, and be left unread, if PkgDir were taken as known.
        SolutionFiles.Plant(
            _root,
            "A/Directory.Build.props",
            FileWith("<PropertyGroup><PkgDir>$(NuGetPackageRoot)pkg/$(PkgVersion)/</PkgDir></PropertyGroup>"));
        SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith("""<PropertyGroup><PkgVersion>1</PkgVersion></PropertyGroup><Import Project="$(PkgDir)build/Pkg.targets" />"""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldEndWith("imports \"$(PkgDir)build/Pkg.targets\", which needs MSBuild to evaluate");
    }

    [Fact]
    public void Closure_ImportThatGainsASecondPathWhereAnEarlierValueUsesItsProperty_StillDeclines()
    {
        // MSBuild imports Realprefix.props, so Configuration keeps the SDK's default, Debug. Probe's use of Flavor
        // before the project sets it says nothing of the import, which has one path until Directory.Build.targets is
        // read.
        SolutionFiles.Plant(_root, "A/Directory.Build.props", FileWith("""<PropertyGroup><Probe>$(Flavor)</Probe></PropertyGroup>"""));
        SolutionFiles.PlantSdkProject(
            _root,
            "A/A.csproj",
            """
            <PropertyGroup><Flavor>Real</Flavor></PropertyGroup>
            <Import Project="$(Flavor)prefix.props" />
            <ItemGroup><ProjectReference Include="../$(Configuration)/B.csproj" /></ItemGroup>
            """);
        SolutionFiles.Plant(_root, "A/Directory.Build.targets", FileWith("""<PropertyGroup><Flavor>Other</Flavor></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "A/Realprefix.props", FileWith(""));
        SolutionFiles.Plant(_root, "A/Otherprefix.props", FileWith("""<PropertyGroup><Configuration>Other</Configuration></PropertyGroup>"""));
        SolutionFiles.PlantProject(_root, "Debug/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "Debug/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldEndWith("imports \"$(Flavor)prefix.props\", whose path changes with a property a file read after it sets");
    }

    [Fact]
    public void Closure_ReferenceThroughAPropertyAnEarlierValueUses_ReachesItsOwnValueAlone()
    {
        // Name is unknown, since Flavor is unset where MSBuild evaluates it, but the reference uses Flavor itself.
        SolutionFiles.Plant(_root, "A/Directory.Build.props", FileWith("""<PropertyGroup><Name>$(Flavor)</Name></PropertyGroup>"""));
        SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith("""
                     <PropertyGroup><Flavor>Other</Flavor></PropertyGroup>
                     <ItemGroup><ProjectReference Include="..\$(Flavor)B\B.csproj" /></ItemGroup>
                     """));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "OtherB/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "OtherB/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["A/A.csproj", "OtherB/B.csproj"]);
    }

    [Fact]
    public void Closure_PropertyWhoseValueUsesOneItsFilesOwnImportDefines_ReachesThatValueAlone()
    {
        // MSBuild has read flavor.props where it evaluates Name, so Name is never B.
        SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith("""
                     <Import Project="flavor.props" />
                     <PropertyGroup><Name>$(Flavor)B</Name></PropertyGroup>
                     <ItemGroup><ProjectReference Include="..\$(Name)\B.csproj" /></ItemGroup>
                     """));
        SolutionFiles.Plant(_root, "A/flavor.props", FileWith("""<PropertyGroup><Flavor>Other</Flavor></PropertyGroup>"""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "OtherB/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "OtherB/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["A/A.csproj", "OtherB/B.csproj"]);
    }

    [Fact]
    public void Closure_ImportThroughAPropertyADirectoryBuildFilesImportDefines_IsReadAsAlwaysImported()
    {
        // MSBuild has read paths.props, and so has set RefsDir, before the project's import, which leaves Prefix no
        // unset value to name B by.
        SolutionFiles.Plant(_root, "Directory.Build.props", FileWith("""<Import Project="build\paths.props" />"""));
        SolutionFiles.Plant(_root, "build/paths.props", FileWith("""<PropertyGroup><RefsDir>$(MSBuildThisFileDirectory)</RefsDir></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "build/refs.props", FileWith("""<PropertyGroup><Prefix>Other</Prefix></PropertyGroup>"""));
        SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith("""
                     <Import Project="$(RefsDir)refs.props" />
                     <ItemGroup><ProjectReference Include="..\$(Prefix)B\B.csproj" /></ItemGroup>
                     """));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "OtherB/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "OtherB/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["A/A.csproj", "OtherB/B.csproj"]);
    }

    [Fact]
    public void Closure_HookPropertyThroughAPropertyAnImportedFileDefines_IsFollowed()
    {
        // MSBuild evaluates paths.props before the property group below its import, so RefsDir is set where the
        // hook uses it. The scan meets the hook before it reads paths.props.
        SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith("""
                     <Import Project="..\build\paths.props" />
                     <PropertyGroup><DirectoryBuildTargetsPath>$(RefsDir)refs.targets</DirectoryBuildTargetsPath></PropertyGroup>
                     """));
        SolutionFiles.Plant(_root, "build/paths.props", FileWith("""<PropertyGroup><RefsDir>$(MSBuildThisFileDirectory)</RefsDir></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "build/refs.targets", ProjectWith("""<ProjectReference Include="$(MSBuildThisFileDirectory)..\B\B.csproj" />"""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "C/C.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "C/C.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["A/A.csproj", "B/B.csproj"]);
    }

    [Theory]
    [InlineData("two files", """<Import Project="..\build\common.props;..\build\refs.props" />""")]
    [InlineData(
        "a list held in a property",
        """<PropertyGroup><Extras>..\build\common.props;..\build\refs.props</Extras></PropertyGroup><Import Project="$(Extras)" />""")]
    [InlineData("after a package file", """<Import Project="$(NuGetPackageRoot)pkg\build\Pkg.props;..\build\refs.props" />""")]
    [InlineData("before a package file", """<Import Project="..\build\refs.props;$(NuGetPackageRoot)pkg\build\Pkg.props" />""")]
    public void Closure_ImportThatListsSeveralFiles_FollowsEachOfThem(string shape, string body)
    {
        // MSBuild splits an import's expression on semicolons and imports each file it names.
        SolutionFiles.Plant(_root, "A/A.csproj", FileWith(body));
        SolutionFiles.Plant(_root, "build/common.props", FileWith(""));
        SolutionFiles.Plant(_root, "build/refs.props", ProjectWith("""<ProjectReference Include="$(MSBuildThisFileDirectory)..\B\B.csproj" />"""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "C/C.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "C/C.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["A/A.csproj", "B/B.csproj"], shape);
    }

    [Theory]
    [MemberData(nameof(AmbiguousDirectories))]
    public void Closure_ImportThroughADirectoryWhoseNameMSBuildMayReadAsSyntax_Declines(string directory, string property, string import)
    {
        // Whether MSBuild reads the ; as a separator, or decodes the %41, differs by property, so neither the file
        // at the name as it stands nor the one at the decoded name is known to be the one it imports.
        string project = Path.GetFullPath(SolutionFiles.Plant(_root, $"{directory}/A.csproj", FileWith($"{property}<Import Project=\"{import}\" />")));
        SolutionFiles.Plant(_root, $"{directory}/refs.props", FileWith(""));
        SolutionFiles.Plant(_root, "AA;x/refs.props", ProjectWith("""<ProjectReference Include="..\B\B.csproj" />"""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution($"{directory}/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure =
            ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(Path.Combine(_root, directory)));

        closure.ShouldHaveDeclined().ShouldBe($"{project} imports \"{import}\", which needs MSBuild to evaluate");
    }

    public static TheoryData<string, string, string> AmbiguousDirectories()
    {
        TheoryData<string, string, string> rows = [];
        foreach (string directory in new[] { "A;x", "A%41x", "A%41;x" })
        {
            rows.Add(directory, "", "$(MSBuildThisFileDirectory)refs.props");
            rows.Add(directory, "", @"$(MSBuildProjectDirectory)\refs.props");
            rows.Add(directory, "", "$(SolutionDir)refs.props");
            rows.Add(directory, "", "$(VSToolsPath)$(MSBuildThisFileDirectory)refs.props");
            rows.Add(directory, "", "$(VSToolsPath)$(msbuildthisfiledirectory)refs.props");
            rows.Add(directory, "", "$(NuGetPackageRoot)$(MSBuildThisFileDirectory)refs.props");
            rows.Add(directory, "", "$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))");
            rows.Add(directory, "", "$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildProjectDirectory)'))");
            rows.Add(directory, "<PropertyGroup><Dir>$(MSBuildThisFileDirectory)</Dir></PropertyGroup>", "$(Dir)refs.props");
            rows.Add(directory, @"<PropertyGroup><SolutionDir Condition=""'$(SolutionDir)' == ''"">.\</SolutionDir></PropertyGroup>", "$(SolutionDir)refs.props");
        }

        return rows;
    }

    [Theory]
    [InlineData("$(MSBuildThisFileDirectory)refs.props")]
    [InlineData("$(MSBuildProjectDirectory)/refs.props")]
    [InlineData("$(SolutionDir)refs.props")]
    [InlineData("$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../src'))")]
    [InlineData("$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildProjectDirectory)/../src'))")]
    public void Closure_ImportThroughADirectoryNamedAsAPropertyReference_Declines(string import)
    {
        // The directory is called $(Slot), and the first file read defines Slot, so no value that names it is
        // unsettled. With the name read as that property, refs.props would be sought in src/ and the lookups would
        // start there, on the ancestor chain. The files the imports name are beside the project and in src/src/, and
        // each declares a reference to B.
        const string directory = "src/$(Slot)";
        SolutionFiles.Plant(_root, "src/Directory.Build.props", FileWith("<PropertyGroup><Slot>.</Slot></PropertyGroup>"));
        string project = Path.GetFullPath(SolutionFiles.Plant(_root, $"{directory}/A.csproj", FileWith($"""<Import Project="{import}" />""")));
        string reference = ProjectWith("""<ProjectReference Include="..\..\B\B.csproj" />""");
        SolutionFiles.Plant(_root, $"{directory}/refs.props", reference);
        SolutionFiles.Plant(_root, "src/src/Directory.Build.props", reference);
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution($"{directory}/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure =
            ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(Path.Combine(_root, directory)));

        closure.ShouldHaveDeclined().ShouldBe($"{project} imports \"{import}\", which needs MSBuild to evaluate");
    }

    [Theory]
    [InlineData("$(MSBuildThisFileDirectory)")]
    [InlineData(@"$(MSBuildProjectDirectory)\")]
    [InlineData("$(SolutionDir)")]
    public void Read_ItemsThroughADirectoryWhoseNameMSBuildMayReadAsSyntax_DeclineBothReadings(string prefix)
    {
        string directory = Path.GetFullPath(Path.Combine(_root, "A%41x"));
        string project = SolutionFiles.Plant(
            _root,
            "A%41x/A.csproj",
            ProjectWith($"""<ProjectReference Include="{prefix}B.csproj" /><Compile Include="{prefix}Common.cs" />"""));

        ProjectDeclarations declarations = new ProjectReadings(directory).Of(Path.GetFullPath(project)).ShouldHaveValue();

        declarations.References.ShouldHaveDeclined().ShouldEndWith($"references a project as \"{prefix}B.csproj\", which needs MSBuild to evaluate");
        declarations.CompileItems.ShouldHaveDeclined().ShouldEndWith($"declares Compile Include \"{prefix}Common.cs\", which needs MSBuild to evaluate");
    }

    [Theory]
    [InlineData("$(Slot)")]
    [InlineData("A;x")]
    [InlineData("A%41x")]
    public void Read_ItemsThroughAFileDirectoryThatASkippedFileAssigns_DeclineBothReadings(string directory)
    {
        // MSBuild skips unused.props. With its empty value taken for the directory of Directory.Build.props, the items
        // would resolve against the project's directory, one level down, and name files that are not there.
        SolutionFiles.Plant(
            _root,
            $"{directory}/Directory.Build.props",
            ProjectWith("""<ProjectReference Include="$(MSBuildThisFileDirectory)../B/B.csproj" /><Compile Include="$(MSBuildThisFileDirectory)Common.cs" />"""));
        string project = SolutionFiles.Plant(_root, $"{directory}/A/A.csproj", FileWith("""<Import Project="unused.props" Condition="false" />"""));
        SolutionFiles.Plant(_root, $"{directory}/A/unused.props", FileWith("<PropertyGroup><MSBuildThisFileDirectory /></PropertyGroup>"));

        ProjectDeclarations declarations = ShouldHaveRead(project);

        declarations.ShouldSatisfyAllConditions(
            () => declarations.References.ShouldHaveDeclined().ShouldEndWith(
                "references a project as \"$(MSBuildThisFileDirectory)../B/B.csproj\", which needs MSBuild to evaluate"),
            () => declarations.CompileItems.ShouldHaveDeclined().ShouldEndWith(
                "declares Compile Include \"$(MSBuildThisFileDirectory)Common.cs\", which needs MSBuild to evaluate"));
    }

    [Theory]
    [InlineData("$(Slot)")]
    [InlineData("A;x")]
    [InlineData("A%41x")]
    public void Closure_ImportThroughAStoredFileDirectoryThatASkippedFileAssigns_Declines(string directory)
    {
        // Dir is the directory of Directory.Build.props, whose refs.props references B. With the empty value of
        // unused.props taken for it, the import would name the refs.props beside the project, which references nothing.
        SolutionFiles.Plant(
            _root,
            $"{directory}/Directory.Build.props",
            FileWith("""
                     <Import Project="unused.props" Condition="false" />
                     <PropertyGroup><Dir>$(MSBuildThisFileDirectory)</Dir></PropertyGroup>
                     """));
        SolutionFiles.Plant(_root, $"{directory}/unused.props", FileWith("<PropertyGroup><MSBuildThisFileDirectory /></PropertyGroup>"));
        SolutionFiles.Plant(_root, $"{directory}/refs.props", ProjectWith("""<ProjectReference Include="..\..\B\B.csproj" />"""));
        string project = Path.GetFullPath(SolutionFiles.Plant(_root, $"{directory}/A/A.csproj", FileWith("""<Import Project="$(Dir)refs.props" />""")));
        SolutionFiles.Plant(_root, $"{directory}/A/refs.props", FileWith(""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution($"{directory}/A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{project} imports \"$(Dir)refs.props\", which needs MSBuild to evaluate");
    }

    [Fact]
    public void Closure_PropertySetOnlyInAFileAnAmbiguousDirectoryCouldName_DoesNotSettleAReference()
    {
        // Split at the ; of A;x, the import would name x/refs.props, whose Configuration hides that the reference
        // uses a property no file of the project sets.
        SolutionFiles.PlantSdkProject(
            _root,
            "A;x/A.csproj",
            """
            <Import Project="$(MSBuildProjectDirectory)/refs.props" Condition="false" />
            <ItemGroup><ProjectReference Include="../$(Configuration)/B.csproj" /></ItemGroup>
            """);
        SolutionFiles.Plant(_root, "A;x/x/refs.props", FileWith("""<PropertyGroup><Configuration>Other</Configuration></PropertyGroup>"""));
        SolutionFiles.PlantProject(_root, "Debug/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A;x/A.csproj", "Debug/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldEndWith("imports \"$(MSBuildProjectDirectory)/refs.props\", which needs MSBuild to evaluate");
    }

    [Theory]
    [InlineData("A;x")]
    [InlineData("A%41x")]
    public void Closure_RelativePathsInADirectoryWhoseNameHoldsASeparatorOrAnEscape_AreFollowed(string directory)
    {
        // No path here is written through the directory's name, so the name is never read as syntax.
        SolutionFiles.Plant(_root, $"{directory}/A.csproj", FileWith("""<Import Project="refs.props" />"""));
        SolutionFiles.Plant(_root, $"{directory}/refs.props", ProjectWith("""<ProjectReference Include="..\B\B.csproj" />"""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "C/C.csproj");
        IReadOnlyList<SolutionProject> solution = Solution($"{directory}/A.csproj", "B/B.csproj", "C/C.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe([$"{directory}/A.csproj", "B/B.csproj"]);
    }

    [Theory]
    [InlineData("$(Flavor).props")]
    [InlineData(@"$(MSBuildToolsPath)\$(Flavor).props")]
    public void Closure_ImportThroughAPropertyWithMoreValuesThanTheScanExpands_Declines(string import)
    {
        IEnumerable<string> assignments = Enumerable.Range(1, 65).Select(value => $"<Flavor>f{value}</Flavor>");
        string project = Path.GetFullPath(SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith($"<PropertyGroup>{string.Concat(assignments)}</PropertyGroup><Import Project=\"{import}\" />")));
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{project} imports \"{import}\", which needs MSBuild to evaluate");
    }

    [Fact]
    public void Closure_HookPropertyListingARelativePathAfterARootedOne_DeclinesNamingTheFileAndTheValue()
    {
        string project = Path.GetFullPath(SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith("""<PropertyGroup><DirectoryBuildTargetsPath>$(MSBuildThisFileDirectory)first.targets;second.targets</DirectoryBuildTargetsPath></PropertyGroup>""")));
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe(
            $"{project} imports \"$(MSBuildThisFileDirectory)first.targets;second.targets\" through DirectoryBuildTargetsPath, which MSBuild resolves from the SDK's own directory");
    }

    [Fact]
    public void Read_CompileItemsInADirectoryBuildFileAndAnImport_ResolveAgainstTheProject()
    {
        // The relative include is written in src/ but names a file in the project's directory, while the
        // removal is spelt from the imported file's own directory.
        string project = SolutionFiles.Plant(_root, "src/A/A.csproj", FileWith("""<Import Project="$(MSBuildThisFileDirectory)..\..\build\items.props" />"""));
        SolutionFiles.Plant(_root, "src/Directory.Build.props", ProjectWith("""<Compile Include="Shared\Common.cs" />"""));
        SolutionFiles.Plant(_root, "build/items.props", ProjectWith("""<Compile Remove="$(MSBuildThisFileDirectory)Generated\**" />"""));

        ModelReading<ProjectDeclarations> reading = new ProjectReadings(_root).Of(Path.GetFullPath(project));

        IReadOnlyList<CompileItem> items = reading.ShouldHaveValue().CompileItems.ShouldHaveValue();
        Described(items).ShouldBe(
        [
            $"Include {Path.GetFullPath(Path.Combine(_root, "src", "A", "Shared", "Common.cs"))}",
            $"Remove {Path.GetFullPath(Path.Combine(_root, "build", "Generated", "**"))}"
        ]);
    }

    [Theory]
    [InlineData("A/A.csproj", """<Import Project="$(NuGetPackageRoot)pkg/1.0.0/build/Pkg.targets" />""")]
    [InlineData("A/A.csproj", """<Import Project="$(MSBuildToolsPath)\Microsoft.CSharp.targets" />""")]
    [InlineData("A/A.csproj", """<Import Project="$(MSBuildToolsPath)\$(Configuration.ToLowerInvariant())\Extra.targets" />""")]
    [InlineData(
        "A/A.csproj",
        """<PropertyGroup><Configuration>Release</Configuration></PropertyGroup><Import Sdk="Microsoft.NET.Sdk" Project="$(MSBuildToolsPath)\$(Configuration.ToLowerInvariant())\Extra.targets" />""")]
    [InlineData(
        "Directory.Build.targets",
        """
        <PropertyGroup Condition="'$(ByDownload)' == 'true'"><PkgDir>$(NuGetPackageRoot)pkg/$(PkgVersion)/</PkgDir></PropertyGroup>
        <Import Project="$(PkgDir)buildTransitive/Pkg.targets" Condition="Exists('$(PkgDir)buildTransitive/Pkg.targets')" />
        """)]
    [InlineData(
        "Directory.Build.props",
        """<Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))" />""")]
    [InlineData(
        "A/A.csproj",
        """<Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)'))" />""")]
    [InlineData(
        "A/A.csproj",
        """<Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildProjectDirectory)/../'))" />""")]
    [InlineData(
        "Directory.Build.targets",
        """<Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.targets', '$(MSBuildThisFileDirectory)../'))" />""")]
    [InlineData(
        "A/A.csproj",
        """<Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildProjectDirectory)%2F..%2F'))" />""")]
    public void Closure_ImportFromAPackageOrToolsetFolder_IsLeftUnfollowed(string file, string body)
    {
        // The project file is planted first, so a row naming it replaces it.
        SolutionFiles.PlantProject(_root, "A/A.csproj");
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.Plant(_root, file, FileWith(body));
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["A/A.csproj"]);
    }

    [Theory]
    [InlineData("""<Import Project="$(PackageRoot)build/Package.targets" Condition="Exists('$(PackageRoot)')" />""", "$(PackageRoot)build/Package.targets")]
    [InlineData(
        """<Import Project="$([MSBuild]::GetDirectoryNameOfFileAbove('$(MSBuildThisFileDirectory)', 'global.json'))/eng/refs.props" />""",
        "$([MSBuild]::GetDirectoryNameOfFileAbove('$(MSBuildThisFileDirectory)', 'global.json'))/eng/refs.props")]
    [InlineData(
        """<Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)'))" />""",
        "$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)'))")]
    [InlineData(
        """<Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildProjectDirectory)'))" />""",
        "$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildProjectDirectory)'))")]
    [InlineData("""<PropertyGroup><Loop>$(Loop)x/</Loop></PropertyGroup><Import Project="$(Loop)refs.props" />""", "$(Loop)refs.props")]
    [InlineData("""<Import Project="refs.props;$(Unknown)more.props" />""", "refs.props;$(Unknown)more.props")]
    [InlineData(
        """<PropertyGroup><More>$(More);refs.props</More></PropertyGroup><Import Project="$(MSBuildToolsPath)\Sdk.props$(More)" />""",
        @"$(MSBuildToolsPath)\Sdk.props$(More)")]
    [InlineData(
        """<PropertyGroup><More>$(More);refs.props</More></PropertyGroup><Import Project="$(NuGetPackageRoot)Pkg.props$(More)" />""",
        "$(NuGetPackageRoot)Pkg.props$(More)")]
    [InlineData(
        """<PropertyGroup><Configuration Condition="'$(Mode)' == 'ci'">Release</Configuration></PropertyGroup><Import Project="$(Configuration).props" />""",
        "$(Configuration).props")]
    [InlineData(
        """<PropertyGroup><Platform Condition="'$(Mode)' == 'ci'">x64</Platform></PropertyGroup><Import Project="$(MSBuildToolsPath)\$(Platform)\Extra.targets" />""",
        @"$(MSBuildToolsPath)\$(Platform)\Extra.targets")]
    [InlineData(
        """<PropertyGroup><Configuration>Release</Configuration></PropertyGroup><Import Project="$(Configuration).props" />""",
        "$(Configuration).props")]
    [InlineData(
        """<PropertyGroup><Platform>x64</Platform></PropertyGroup><Import Project="$(MSBuildToolsPath)\$(Platform)\Extra.targets" />""",
        @"$(MSBuildToolsPath)\$(Platform)\Extra.targets")]
    [InlineData(
        """<PropertyGroup><Configuration>Release</Configuration></PropertyGroup><Import Project="$(MSBuildToolsPath)\$(Configuration.ToLowerInvariant())\Extra.targets" />""",
        @"$(MSBuildToolsPath)\$(Configuration.ToLowerInvariant())\Extra.targets")]
    [InlineData(
        """<PropertyGroup><Platform>x64</Platform><Dir>$(Platform[0])</Dir></PropertyGroup><Import Project="$(MSBuildToolsPath)\$(Dir)\Extra.targets" />""",
        @"$(MSBuildToolsPath)\$(Dir)\Extra.targets")]
    [InlineData(
        """<PropertyGroup><More>;refs.props</More></PropertyGroup><Import Project="$(MSBuildToolsPath)\Sdk.props$( More .Trim())" />""",
        @"$(MSBuildToolsPath)\Sdk.props$( More .Trim())")]
    [InlineData(
        """<Import Project="$(MSBuildToolsPath)\Sdk.props$(MSBuildThisFileDirectory.Substring(2))" />""",
        @"$(MSBuildToolsPath)\Sdk.props$(MSBuildThisFileDirectory.Substring(2))")]
    [InlineData(
        """<Import Project="$(MSBuildToolsPath)\Sdk.props$(SolutionDir.Substring(2))" />""",
        @"$(MSBuildToolsPath)\Sdk.props$(SolutionDir.Substring(2))")]
    public void Closure_ImportThatCouldHideAReference_DeclinesNamingTheFileAndTheImport(string body, string project)
    {
        // Declared in a file the project imports, which the Directory.Build walk does not reach.
        SolutionFiles.Plant(_root, "A/A.csproj", FileWith("""<Import Project="$(MSBuildThisFileDirectory)..\build\extra.props" />"""));
        string declaring = Path.GetFullPath(SolutionFiles.Plant(_root, "build/extra.props", FileWith(body)));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{declaring} imports \"{project}\", which needs MSBuild to evaluate");
    }

    [Theory]
    [InlineData("beside the project", """$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../shared/'))""")]
    [InlineData("below the project", """$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)sub/'))""")]
    [InlineData("a start in another case", """$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../a/'))""")]
    [InlineData("a relative start", """$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '../'))""")]
    [InlineData("a start through a property no file defines", """$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)$(Elsewhere)/../'))""")]
    [InlineData("a start through a property a file defines", """$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(Above)'))""")]
    [InlineData("a start no filesystem accepts", """$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)%00'))""")]
    [InlineData("an unquoted start", """$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', $(MSBuildThisFileDirectory)../))""")]
    [InlineData("no start", """$([MSBuild]::GetPathOfFileAbove('Directory.Build.props'))""")]
    [InlineData("a path before the lookup", """x/$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))""")]
    [InlineData("a path after the lookup", """$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))/../extra.props""")]
    [InlineData("a start through a property function", """$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)$([System.IO.Path]::GetRandomFileName())/../'))""")]
    [InlineData("a list separator in the start", """$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildProjectDirectory)/x;*/../'))""")]
    [InlineData("a list that goes on after the lookup", """$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildProjectDirectory)'));extra.props""")]
    [InlineData("a list that ends with the lookup", """extra.props;$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildProjectDirectory)'))""")]
    [InlineData("an unquoted file name", """$([MSBuild]::GetPathOfFileAbove(Directory.Build.props, '$(MSBuildProjectDirectory)'))""")]
    [InlineData("a file name in another case", """$([MSBuild]::GetPathOfFileAbove('directory.build.props', '$(MSBuildThisFileDirectory)../'))""")]
    [InlineData("a targets file looked up from the project", """$([MSBuild]::GetPathOfFileAbove('Directory.Build.targets', '$(MSBuildThisFileDirectory)'))""")]
    public void Closure_DirectoryBuildLookupNotShownToStartOnTheWalk_DeclinesNamingTheFileAndTheImport(string shape, string project)
    {
        // A lookup that does not start on the project's ancestor chain may return a file the walk does not read,
        // as the one from shared/ does, and a reference declared there would be missing. Above is the root, on
        // the chain, but MSBuild reads a property as it stands where the import is evaluated. Some rows start on
        // the chain and are not the lookup alone, or are not written as the reading matches it. The targets lookup
        // starts on the chain and could import Directory.Build.targets before the project's body ends, ahead
        // of the place the reading gives that file.
        string declaring = Path.GetFullPath(SolutionFiles.Plant(_root, "A/A.csproj", FileWith($"""<Import Project="{project}" />""")));
        SolutionFiles.Plant(_root, "Directory.Build.props", FileWith("""<PropertyGroup><Above>$(MSBuildThisFileDirectory)</Above></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "shared/Directory.Build.props", ProjectWith("""<ProjectReference Include="$(MSBuildThisFileDirectory)..\B\B.csproj" />"""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{declaring} imports \"{project}\", which needs MSBuild to evaluate", shape);
    }

    [Fact]
    public void Closure_DirectoryBuildLookupWhoseStartTakesMoreStepsThanTheScanExpands_Declines()
    {
        // Each step climbs back to the root of the drive, so the start is on the chain, and only the number of
        // steps declines it.
        string climb = string.Concat(Enumerable.Repeat("/..", 20)) + "/";
        string start = string.Concat(Enumerable.Repeat("$(MSBuildProjectDirectory)" + climb, 32));
        var lookup = $"$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '{start}'))";
        string declaring = Path.GetFullPath(SolutionFiles.Plant(_root, "A/A.csproj", FileWith($"""<Import Project="{lookup}" />""")));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{declaring} imports \"{lookup}\", which needs MSBuild to evaluate");
    }

    [Fact]
    public void Closure_DirectoryBuildLookupThroughAProjectDirectoryAFileAssigns_Declines()
    {
        // MSBuild refuses a project that assigns this reserved property. The reading does not, and holds both values.
        const string lookup = "$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildProjectDirectory)'))";
        const string assignment = "<MSBuildProjectDirectory>$(MSBuildThisFileDirectory)../shared</MSBuildProjectDirectory>";
        string declaring = Path.GetFullPath(SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith($"""<PropertyGroup>{assignment}</PropertyGroup><Import Project="{lookup}" />""")));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{declaring} imports \"{lookup}\", which needs MSBuild to evaluate");
    }

    [Fact]
    public void Closure_DirectoryBuildLookupAnImportedFileStoresInAProperty_DeclinesWhereItStartsOffTheWalk()
    {
        // The lookup starts at build/, the directory of the file that wrote it, though a file on the walk imports it.
        string declaring = Path.GetFullPath(SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith("""<Import Project="$(MSBuildThisFileDirectory)..\build\up.props" /><Import Project="$(Up)" />""")));
        SolutionFiles.Plant(
            _root,
            "build/up.props",
            FileWith("""<PropertyGroup><Up>$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)'))</Up></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "build/Directory.Build.props", ProjectWith("""<ProjectReference Include="$(MSBuildThisFileDirectory)..\B\B.csproj" />"""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{declaring} imports \"$(Up)\", which needs MSBuild to evaluate");
    }

    [Fact]
    public void Closure_DirectoryBuildLookupGivenToAnImportHook_Declines()
    {
        // A hook's value is a lookup kept in a property, which the SDK imports at a place of its own.
        const string lookup = "$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildProjectDirectory)'))";
        string declaring = Path.GetFullPath(SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith($"<PropertyGroup><CustomBeforeMicrosoftCommonTargets>{lookup}</CustomBeforeMicrosoftCommonTargets></PropertyGroup>")));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{declaring} imports \"{lookup}\", which needs MSBuild to evaluate");
    }

    [Fact]
    public void Closure_DirectoryBuildLookupInAnAncestorFile_DeclinesWhereItStartsBesideThatFilesDirectory()
    {
        // From the root's Directory.Build.props, ../A/ is a directory beside the root. Read from the project's
        // directory it would be the project's own.
        const string lookup = "$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../A/'))";
        string declaring = Path.GetFullPath(SolutionFiles.Plant(_root, "Directory.Build.props", FileWith($"""<Import Project="{lookup}" />""")));
        SolutionFiles.PlantProject(_root, "A/A.csproj");
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{declaring} imports \"{lookup}\", which needs MSBuild to evaluate");
    }

    [Fact]
    public void Closure_DirectoryBuildLookupWithABackslashInItsStartOffWindows_Declines()
    {
        // Off Windows MSBuild decodes %5C after its path fix-up, so x\.. is one directory's name and the lookup
        // starts at shared/, beside the project. Read as a separator, the backslash would put the start at the root.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a backslash is a separator on Windows");
        const string lookup = "$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildProjectDirectory)/../shared/x%5C../..'))";
        string declaring = Path.GetFullPath(SolutionFiles.Plant(_root, "A/A.csproj", FileWith($"""<Import Project="{lookup}" />""")));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{declaring} imports \"{lookup}\", which needs MSBuild to evaluate");
    }

    [Theory]
    [InlineData("", """<ProjectReference Include="$(SolutionDir)B\B.csproj" />""", new[] { "A/A.csproj", "B/B.csproj" })]
    [InlineData(
        """<PropertyGroup><Shared>$(MSBuildThisFileDirectory)B\</Shared></PropertyGroup>""",
        """<ProjectReference Include="$(Shared)B.csproj" />""",
        new[] { "A/A.csproj", "B/B.csproj" })]
    [InlineData(
        """
        <PropertyGroup Condition="'$(Flavour)' == 'b'"><Dep>B</Dep></PropertyGroup>
        <PropertyGroup Condition="'$(Flavour)' == 'c'"><Dep>C</Dep></PropertyGroup>
        """,
        """<ProjectReference Include="..\$(Dep)\$(Dep).csproj" />""",
        new[] { "A/A.csproj", "B/B.csproj", "C/C.csproj" })]
    [InlineData(
        """<ItemGroup><ProjectReference Include="$(MSBuildProjectDirectory)\..\B\B.csproj" /></ItemGroup>""",
        "",
        new[] { "A/A.csproj", "B/B.csproj" })]
    [InlineData(
        """<PropertyGroup Condition="'$(Mode)' == 'other'"><Prefix>Other</Prefix></PropertyGroup>""",
        """<ProjectReference Include="..\$(Prefix)B\B.csproj" />""",
        new[] { "A/A.csproj", "B/B.csproj" })]
    [InlineData("", """<ProjectReference Include="..\%42\B.csproj" />""", new[] { "A/A.csproj", "B/B.csproj" })]
    public void Closure_ReferenceThroughAKnownProperty_ReachesEveryValue(string directoryBuildProps, string reference, string[] expected)
    {
        // Conditions are ignored, so a property given two values names two projects, and one set only
        // under a condition names the spelling it has unset as well.
        if (directoryBuildProps.Length > 0) SolutionFiles.Plant(_root, "Directory.Build.props", FileWith(directoryBuildProps));
        SolutionFiles.Plant(_root, "A/A.csproj", ProjectWith(reference));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "C/C.csproj");
        SolutionFiles.PlantProject(_root, "D/D.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "C/C.csproj", "D/D.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(expected);
    }

    [Theory]
    [InlineData(
        "conditional import",
        "A/A.csproj",
        """<Import Project="$(MSBuildThisFileDirectory)..\build\prefix.props" Condition="'$(Mode)' == 'other'" />""",
        "build/prefix.props",
        """<PropertyGroup><Prefix>Other</Prefix></PropertyGroup>""")]
    [InlineData(
        "shadowed Directory.Build file",
        "A/Directory.Build.props",
        "",
        "Directory.Build.props",
        """<PropertyGroup><Prefix>Other</Prefix></PropertyGroup>""")]
    [InlineData(
        "one of an import's spellings",
        "A/A.csproj",
        """
        <PropertyGroup Condition="'$(Mode)' == 'other'"><ImportPrefix>Other\</ImportPrefix></PropertyGroup>
        <Import Project="$(MSBuildThisFileDirectory)..\build\$(ImportPrefix)prefix.props" />
        """,
        "build/Other/prefix.props",
        """<PropertyGroup><Prefix>Other</Prefix></PropertyGroup>""")]
    [InlineData(
        "an import that may name a toolset file instead",
        "A/A.csproj",
        """
        <PropertyGroup><Choice>$(MSBuildThisFileDirectory)..\build\Other\prefix.props</Choice></PropertyGroup>
        <PropertyGroup><Choice>$(MSBuildToolsPath)\Microsoft.Common.targets</Choice></PropertyGroup>
        <Import Project="$(Choice)" />
        """,
        "build/Other/prefix.props",
        """<PropertyGroup><Prefix>Other</Prefix></PropertyGroup>""")]
    [InlineData(
        "an import whose whole path may be unset",
        "A/A.csproj",
        """
        <PropertyGroup Condition="'$(Mode)' == 'other'"><Choice>$(MSBuildThisFileDirectory)..\build\Other\prefix.props</Choice></PropertyGroup>
        <Import Project="$(Choice)" />
        """,
        "build/Other/prefix.props",
        """<PropertyGroup><Prefix>Other</Prefix></PropertyGroup>""")]
    public void Closure_PropertyFromAFileMSBuildMayNotImport_ReachesTheUnsetSpellingToo(
        string shape, string firstFile, string firstBody, string secondFile, string secondBody)
    {
        // The reference is planted last, so a row naming A's project file gets the reference added after
        // its own body. Prefix unset names B; Prefix=Other names a project that does not exist.
        SolutionFiles.Plant(_root, "build/prefix.props", FileWith(""));
        SolutionFiles.Plant(_root, firstFile, FileWith(firstBody));
        SolutionFiles.Plant(_root, secondFile, FileWith(secondBody));
        var reference = """<ItemGroup><ProjectReference Include="..\$(Prefix)B\B.csproj" /></ItemGroup>""";
        string projectBody = firstFile == "A/A.csproj" ? $"{firstBody}\n{reference}" : reference;
        SolutionFiles.Plant(_root, "A/A.csproj", FileWith(projectBody));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["A/A.csproj", "B/B.csproj"], shape);
    }

    [Theory]
    [InlineData(
        "a condition on the assignment",
        "A/A.csproj",
        """<PropertyGroup><Configuration Condition="'$(Mode)' == 'ci'">Release</Configuration></PropertyGroup>""",
        "../$(Configuration)/B.csproj")]
    [InlineData(
        "a condition on the group, in the nearest Directory.Build file",
        "A/Directory.Build.props",
        """<PropertyGroup Condition="'$(Mode)' == 'ci'"><Platform>x64</Platform></PropertyGroup>""",
        "../$(Platform)/B.csproj")]
    [InlineData(
        "a file imported under a condition",
        "A/flavor.props",
        "<PropertyGroup><Configuration>Release</Configuration></PropertyGroup>",
        "../$(Configuration)/B.csproj")]
    [InlineData(
        "a Directory.Build file above the nearest",
        "Directory.Build.props",
        "<PropertyGroup><Platform>x64</Platform></PropertyGroup>",
        "../$(Platform)/B.csproj")]
    [InlineData(
        "the reference's spelling of the name in another letter case",
        "A/A.csproj",
        """<PropertyGroup><Platform Condition="'$(Mode)' == 'ci'">x64</Platform></PropertyGroup>""",
        "../$(platform)/B.csproj")]
    [InlineData(
        "an assignment of nothing, in the nearest Directory.Build file",
        "A/Directory.Build.props",
        "<PropertyGroup><Configuration /></PropertyGroup>",
        "../$(Configuration)/B.csproj")]
    [InlineData(
        "an assignment of a property set to nothing",
        "A/Directory.Build.props",
        "<PropertyGroup><Flavor /><Configuration>$(Flavor)</Configuration></PropertyGroup>",
        "../$(Configuration)/B.csproj")]
    [InlineData(
        "an assignment that reaches nothing through two properties, each defined after its use",
        "A/Directory.Build.props",
        "<PropertyGroup><Platform>$(Outer)</Platform><Outer>$(Flavor)</Outer><Flavor /></PropertyGroup>",
        "../$(Platform)/B.csproj")]
    [InlineData(
        "a reference through a property whose value is a name set under a condition",
        "A/A.csproj",
        """<PropertyGroup><Configuration Condition="'$(Mode)' == 'ci'">Release</Configuration><Dir>$(Configuration)</Dir></PropertyGroup>""",
        "../$(Dir)/B.csproj")]
    [InlineData(
        "an assignment with no condition",
        "A/A.csproj",
        "<PropertyGroup><Configuration>Release</Configuration></PropertyGroup>",
        "../$(Configuration)/B.csproj")]
    [InlineData(
        "an assignment with no condition, in the nearest Directory.Build file",
        "A/Directory.Build.props",
        "<PropertyGroup><Platform>x64</Platform></PropertyGroup>",
        "../$(Platform)/B.csproj")]
    [InlineData(
        "an assignment with no condition beside one with a condition",
        "A/A.csproj",
        """<PropertyGroup><Configuration>Release</Configuration><Configuration Condition="'$(Mode)' == 'ci'">Staging</Configuration></PropertyGroup>""",
        "../$(Configuration)/B.csproj")]
    [InlineData(
        "an assignment of text beside a property set to nothing",
        "A/A.csproj",
        "<PropertyGroup><Flavor /><Configuration>Staging$(Flavor)</Configuration></PropertyGroup>",
        "../$(Configuration)/B.csproj")]
    [InlineData(
        "an assignment of a property that is not empty",
        "A/A.csproj",
        "<PropertyGroup><Flavor>Staging</Flavor><Configuration>$(Flavor)</Configuration></PropertyGroup>",
        "../$(Configuration)/B.csproj")]
    [InlineData(
        "a reference through a property whose value is a name set with no condition",
        "A/A.csproj",
        "<PropertyGroup><Platform>x64</Platform><Dir>$(Platform)</Dir></PropertyGroup>",
        "../$(Dir)/B.csproj")]
    public void Closure_ReferenceThroughAConfigurationOrPlatformAFileSets_DeclinesNamingTheFileAndTheEntry(
        string shape, string assigningFile, string assignment, string entry)
    {
        // jb loads a project with the solution's Configuration and Platform as global properties, which an
        // assignment in a file replaces only where the project names the property in TreatAsLocalProperty, so a
        // value the files give either does not say which project the reference names. Every row has the
        // conditional import and a nearest Directory.Build.props, empty unless the row assigns there.
        SolutionFiles.Plant(_root, "A/Directory.Build.props", FileWith(""));
        SolutionFiles.Plant(_root, "A/flavor.props", FileWith(""));
        var rest = $"""<Import Project="flavor.props" Condition="'$(Mode)' == 'ci'" /><ItemGroup><ProjectReference Include="{entry}" /></ItemGroup>""";
        bool inTheProject = assigningFile == "A/A.csproj";
        SolutionFiles.PlantSdkProject(_root, "A/A.csproj", inTheProject ? assignment + rest : rest);
        if (!inTheProject) SolutionFiles.Plant(_root, assigningFile, FileWith(assignment));
        SolutionFiles.PlantProject(_root, "Debug/B.csproj");
        SolutionFiles.PlantProject(_root, "AnyCPU/B.csproj");
        string project = Path.GetFullPath("A/A.csproj", _root);
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "Debug/B.csproj", "AnyCPU/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{project} references a project as \"{entry}\", which needs MSBuild to evaluate", shape);
    }

    [Fact]
    public void Closure_ReferencesThroughAConfigurationAndAPlatformSetWithNoCondition_Decline()
    {
        // jb loads a project with the solution's Configuration and Platform as global properties, so under a
        // solution of Debug and Any CPU it takes LibDebug and PlatAnyCPU, where the files name LibCustom and
        // PlatCustom.
        SolutionFiles.PlantSdkProject(
            _root,
            "App/App.csproj",
            """
            <PropertyGroup><Configuration>Custom</Configuration><Platform>Custom</Platform></PropertyGroup>
            <ItemGroup>
              <ProjectReference Include="..\Lib$(Configuration)\Lib$(Configuration).csproj" />
              <ProjectReference Include="..\Plat$(Platform)\Plat$(Platform).csproj" />
            </ItemGroup>
            """);
        string[] others = ["LibDebug/LibDebug.csproj", "LibCustom/LibCustom.csproj", "PlatAnyCPU/PlatAnyCPU.csproj", "PlatCustom/PlatCustom.csproj"];
        foreach (string other in others) SolutionFiles.PlantProject(_root, other);
        string project = Path.GetFullPath("App/App.csproj", _root);
        IReadOnlyList<SolutionProject> solution = Solution(["App/App.csproj", .. others]);

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{project} references a project as \"..\\Lib$(Configuration)\\Lib$(Configuration).csproj\", which needs MSBuild to evaluate");
    }

    [Fact]
    public void Closure_ImportThatGainsASecondPathAfterItIsFollowed_DeclinesNamingTheFileAndTheImport()
    {
        // MSBuild evaluates override.props with first.props, so Flavor is empty at the second import. The scan opens
        // override.props only after it follows that import, while Flavor has one value, and so reads
        // Otherprefix.props as a file MSBuild always imports.
        string project = Path.GetFullPath(SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith("""
                     <Import Project="first.props" />
                     <Import Project="$(Flavor)prefix.props" />
                     <ItemGroup><ProjectReference Include="..\$(Prefix)B\B.csproj" /></ItemGroup>
                     """)));
        SolutionFiles.Plant(
            _root,
            "A/Directory.Build.props",
            FileWith("""<PropertyGroup><Flavor>Other</Flavor></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "A/first.props", FileWith("""<Import Project="override.props" />"""));
        SolutionFiles.Plant(_root, "A/override.props", FileWith("""<PropertyGroup><Flavor></Flavor></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "A/Otherprefix.props", FileWith("""<PropertyGroup><Prefix>Other</Prefix></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "A/prefix.props", FileWith(""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{project} imports \"$(Flavor)prefix.props\", whose path changes with a property a file read after it sets");
    }

    [Fact]
    public void Closure_ConditionalImportThatGainsASecondPathAfterItIsFollowed_IsReadUnderBoth()
    {
        // The condition already makes Otherprefix.props a file MSBuild may not import, so the second path takes
        // nothing back from the reading.
        SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith("""
                     <Import Project="first.props" />
                     <Import Project="$(Flavor)prefix.props" Condition="'$(Mode)' == 'other'" />
                     <ItemGroup><ProjectReference Include="..\$(Prefix)B\B.csproj" /></ItemGroup>
                     """));
        SolutionFiles.Plant(
            _root,
            "A/Directory.Build.props",
            FileWith("""<PropertyGroup><Flavor>Other</Flavor></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "A/first.props", FileWith("""<Import Project="override.props" />"""));
        SolutionFiles.Plant(_root, "A/override.props", FileWith("""<PropertyGroup><Flavor></Flavor></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "A/Otherprefix.props", FileWith("""<PropertyGroup><Prefix>Other</Prefix></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "A/prefix.props", ProjectWith("""<ProjectReference Include="..\C\C.csproj" />"""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "C/C.csproj");
        SolutionFiles.PlantProject(_root, "D/D.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "C/C.csproj", "D/D.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["A/A.csproj", "B/B.csproj", "C/C.csproj"]);
    }

    [Fact]
    public void Closure_ImportThatGainsAToolsetPathAfterItIsFollowed_DeclinesToo()
    {
        // The second value names a file under the toolset, which the scan never follows. It still makes the
        // first file one MSBuild may not import.
        string project = Path.GetFullPath(SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith("""
                     <Import Project="first.props" />
                     <Import Project="$(Choice)" />
                     <ItemGroup><ProjectReference Include="..\$(Prefix)B\B.csproj" /></ItemGroup>
                     """)));
        SolutionFiles.Plant(
            _root,
            "A/Directory.Build.props",
            FileWith("""<PropertyGroup><Choice>$(MSBuildThisFileDirectory)Otherprefix.props</Choice></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "A/first.props", FileWith("""<Import Project="override.props" />"""));
        SolutionFiles.Plant(
            _root, "A/override.props", FileWith("""<PropertyGroup><Choice>$(MSBuildToolsPath)\Microsoft.Common.targets</Choice></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "A/Otherprefix.props", FileWith("""<PropertyGroup><Prefix>Other</Prefix></PropertyGroup>"""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{project} imports \"$(Choice)\", whose path changes with a property a file read after it sets");
    }

    [Theory]
    [InlineData("""<PropertyGroup><DirectoryBuildTargetsPath>$(MSBuildThisFileDirectory)..\build\refs.targets</DirectoryBuildTargetsPath></PropertyGroup>""", "build/refs.targets")]
    [InlineData("""<PropertyGroup><CustomAfterMicrosoftCommonTargets>$(MSBuildThisFileDirectory)..\build\refs.targets</CustomAfterMicrosoftCommonTargets></PropertyGroup>""", "build/refs.targets")]
    [InlineData("", "A/A.csproj.user")]
    [InlineData("", "Directory.Packages.props")]
    public void Closure_ReferenceInAFileTheSdkImportsWithoutAnImportElement_IsFollowed(string projectBody, string file)
    {
        SolutionFiles.Plant(_root, "A/A.csproj", FileWith(projectBody));
        SolutionFiles.Plant(_root, file, ProjectWith("""<ProjectReference Include="$(MSBuildProjectDirectory)\..\B\B.csproj" />"""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "C/C.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "C/C.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["A/A.csproj", "B/B.csproj"]);
    }

    [Theory]
    [InlineData(
        "the unset spelling of a path a later file completes",
        """<Import Project="$(Flavor)prefix.props" Condition="false" />""",
        "<PropertyGroup><Flavor>Other</Flavor></PropertyGroup>",
        "<PropertyGroup><AssemblyName>Other</AssemblyName></PropertyGroup>")]
    [InlineData(
        "a file imported by one so named",
        """<Import Project="$(Flavor)first.props" Condition="false" />""",
        "<PropertyGroup><Flavor>Other</Flavor></PropertyGroup>",
        "<PropertyGroup><AssemblyName>Other</AssemblyName></PropertyGroup>")]
    [InlineData(
        "an assignment with a condition of its own",
        """<Import Project="$(Flavor)prefix.props" Condition="false" />""",
        "<PropertyGroup><Flavor>Other</Flavor></PropertyGroup>",
        """<PropertyGroup Condition="'$(Mode)' == 'other'"><AssemblyName>Other</AssemblyName></PropertyGroup>""")]
    [InlineData(
        "one of a list",
        "",
        """<Import Project="Otherprefix.props;prefix.props" Condition="false" />""",
        "<PropertyGroup><AssemblyName>Other</AssemblyName></PropertyGroup>")]
    [InlineData(
        "a name that only follows the hook convention",
        "",
        "<PropertyGroup><CustomBeforeExample>$(MSBuildThisFileDirectory)prefix.props</CustomBeforeExample></PropertyGroup>",
        "<PropertyGroup><AssemblyName>Other</AssemblyName></PropertyGroup>")]
    [InlineData(
        "a hook property the SDK reads before the project sets it",
        "",
        "<PropertyGroup><AfterMicrosoftNetSdkProps>$(MSBuildThisFileDirectory)prefix.props</AfterMicrosoftNetSdkProps></PropertyGroup>",
        "<PropertyGroup><AssemblyName>Other</AssemblyName></PropertyGroup>")]
    [InlineData(
        "a hook property cleared after it is set",
        "",
        """
        <PropertyGroup>
          <BeforeTargetFrameworkInferenceTargets>$(MSBuildThisFileDirectory)prefix.props</BeforeTargetFrameworkInferenceTargets>
          <BeforeTargetFrameworkInferenceTargets></BeforeTargetFrameworkInferenceTargets>
        </PropertyGroup>
        """,
        "<PropertyGroup><AssemblyName>Other</AssemblyName></PropertyGroup>")]
    public void Closure_PropertySetOnlyInAFileReadOnAGuess_DoesNotSettleAReference(
        string shape, string directoryBuildProps, string projectBody, string prefixBody)
    {
        // MSBuild imports prefix.props in no shape, so AssemblyName holds the SDK's default, the project's name,
        // which the scan does not read. The Compile item shows that the scan read prefix.props.
        SolutionFiles.Plant(_root, "A/Directory.Build.props", FileWith(directoryBuildProps));
        SolutionFiles.PlantSdkProject(
            _root,
            "A/A.csproj",
            $"""{projectBody}<ItemGroup><ProjectReference Include="../$(AssemblyName)/B.csproj" /></ItemGroup>""");
        SolutionFiles.Plant(_root, "A/first.props", FileWith("""<Import Project="prefix.props" />"""));
        SolutionFiles.Plant(_root, "A/prefix.props", FileWith(prefixBody + """<ItemGroup><Compile Include="Marker.cs" /></ItemGroup>"""));
        SolutionFiles.Plant(_root, "A/Otherprefix.props", FileWith(""));
        SolutionFiles.PlantProject(_root, "A/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "A/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldEndWith("references a project as \"../$(AssemblyName)/B.csproj\", which needs MSBuild to evaluate", shape);
        ShouldHaveRead("A/A.csproj").ReadableCompileItems.ShouldHaveSingleItem().Paths.ShouldBe([Path.GetFullPath("A/Marker.cs", _root)]);
    }

    [Fact]
    public void Closure_OrdinaryPropertySetOnlyInAFileReadOnAGuess_DoesNotSettleAReference()
    {
        // The SDK defaults no property here, so only the standing of prefix.props, a file MSBuild may never
        // import, keeps Prefix from settling the reference.
        SolutionFiles.PlantSdkProject(
            _root,
            "A/A.csproj",
            """<PropertyGroup><CustomBeforeExample>$(MSBuildThisFileDirectory)prefix.props</CustomBeforeExample></PropertyGroup><ItemGroup><ProjectReference Include="../$(Prefix)B/B.csproj" /></ItemGroup>""");
        SolutionFiles.Plant(_root, "A/prefix.props", FileWith("<PropertyGroup><Prefix>Other</Prefix></PropertyGroup>"));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        string project = Path.GetFullPath("A/A.csproj", _root);
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{project} references a project as \"../$(Prefix)B/B.csproj\", which needs MSBuild to evaluate");
    }

    [Fact]
    public void Closure_PropertyFromAFileNamedThroughAPropertyASiblingImportDefines_ReachesEveryValue()
    {
        // The scan meets the second import before it reads paths.props, so it reads the import under an unset
        // RepoRoot too. That spelling names no file, and the one the import does name still settles Prefix.
        SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith("""
                     <Import Project="..\paths.props" />
                     <Import Project="$(RepoRoot)eng\prefix.props" />
                     <ItemGroup><ProjectReference Include="..\$(Prefix)B\B.csproj" /></ItemGroup>
                     """));
        SolutionFiles.Plant(_root, "paths.props", FileWith("""<PropertyGroup><RepoRoot>$(MSBuildThisFileDirectory)</RepoRoot></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "eng/prefix.props", FileWith("""<PropertyGroup><Prefix>Other</Prefix></PropertyGroup>"""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "OtherB/B.csproj");
        SolutionFiles.PlantProject(_root, "C/C.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "OtherB/B.csproj", "C/C.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["A/A.csproj", "B/B.csproj", "OtherB/B.csproj"]);
    }

    [Theory]
    [InlineData("CustomAfterDirectoryBuildTargets")]
    [InlineData("CustomBeforeDirectoryBuildProps")]
    [InlineData("CustomAfterMicrosoftVisualBasicTargets")]
    [InlineData("customBeforeRazorSdkTargets")]
    [InlineData("DirectoryPackagesPropsPath")]
    [InlineData("AfterMicrosoftNetSdkProps")]
    [InlineData("BeforeTargetFrameworkInferenceTargets")]
    [InlineData("AfterTargetFrameworkInferenceTargets")]
    public void Closure_ReferenceInTheFileAHookPropertyNames_IsFollowed(string hook)
    {
        SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith($"""<PropertyGroup><{hook}>$(MSBuildThisFileDirectory)..\build\refs.targets</{hook}></PropertyGroup>"""));
        SolutionFiles.Plant(_root, "build/refs.targets", ProjectWith("""<ProjectReference Include="$(MSBuildProjectDirectory)\..\B\B.csproj" />"""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        SolutionFiles.PlantProject(_root, "C/C.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj", "C/C.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        ShouldHaveClosed(closure).ShouldBe(["A/A.csproj", "B/B.csproj"], hook);
    }

    [Fact]
    public void Closure_HookPropertySetToARelativePath_DeclinesNamingTheFileAndTheValue()
    {
        // The SDK imports a hook property's file from its own targets, so a relative value names a file
        // beside the SDK rather than beside the project.
        string project = Path.GetFullPath(SolutionFiles.Plant(
            _root, "A/A.csproj", FileWith("""<PropertyGroup><DirectoryBuildTargetsPath>build\refs.targets</DirectoryBuildTargetsPath></PropertyGroup>""")));
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{project} imports \"build\\refs.targets\" through DirectoryBuildTargetsPath, which MSBuild resolves from the SDK's own directory");
    }

    [Theory]
    [InlineData("ImportDirectoryBuildProps", "Directory.Build.props")]
    [InlineData("_DirectoryBuildPropsFile", "Directory.Build.props")]
    [InlineData("_DirectoryBuildPropsBasePath", "Directory.Build.props")]
    [InlineData("AlternateCommonProps", "Directory.Build.props")]
    [InlineData("ImportDirectoryBuildTargets", "Directory.Build.targets")]
    [InlineData("_DirectoryBuildTargetsFile", "Directory.Build.targets")]
    [InlineData("_DirectoryBuildTargetsBasePath", "Directory.Build.targets")]
    [InlineData("ImportDirectoryPackagesProps", "Directory.Packages.props")]
    [InlineData("_DirectoryPackagesPropsFile", "Directory.Packages.props")]
    [InlineData("_DirectoryPackagesPropsBasePath", "Directory.Packages.props")]
    public void Closure_PropertyThatDecidesAnAncestorImport_DeclinesNamingTheFileAndTheProperty(string property, string ancestorName)
    {
        // No file of that name is above the project: the property alone leaves what MSBuild imports unknown.
        string project = Path.GetFullPath(SolutionFiles.Plant(
            _root, "A/A.csproj", FileWith($"""<PropertyGroup><{property}>false</{property}></PropertyGroup>""")));
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{project} sets {property}, so which {ancestorName} MSBuild imports, if any, is not known");
    }

    [Theory]
    [InlineData("DirectoryBuildPropsPath", "Directory.Build.props")]
    [InlineData("DirectoryBuildTargetsPath", "Directory.Build.targets")]
    [InlineData("DirectoryPackagesPropsPath", "Directory.Packages.props")]
    public void Closure_PropertyThatRedirectsAnAncestorFileAboveTheProject_DeclinesNamingBoth(string property, string ancestorFile)
    {
        // The file above A sets Prefix, so the reference names OtherB unless MSBuild imports the redirect's
        // file in its place.
        string project = Path.GetFullPath(SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith($"""
                      <PropertyGroup><{property}>$(MSBuildThisFileDirectory)..\build\other.props</{property}></PropertyGroup>
                      <ItemGroup><ProjectReference Include="..\$(Prefix)B\B.csproj" /></ItemGroup>
                      """)));
        string ancestor = Path.GetFullPath(SolutionFiles.Plant(
            _root, $"A/{ancestorFile}", FileWith("""<PropertyGroup><Prefix>Other</Prefix></PropertyGroup>""")));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{project} sets {property}, so MSBuild may not import {ancestor}");
    }

    [Theory]
    [InlineData("""<ImportDirectoryBuildTargets>false</ImportDirectoryBuildTargets><DirectoryBuildTargetsPath>$(MSBuildThisFileDirectory)..\build\other.targets</DirectoryBuildTargetsPath>""")]
    [InlineData("""<DirectoryBuildTargetsPath>$(MSBuildThisFileDirectory)..\build\other.targets</DirectoryBuildTargetsPath><ImportDirectoryBuildTargets>false</ImportDirectoryBuildTargets>""")]
    public void Closure_RedirectedAncestorImportSwitchedOff_NamesTheSwitch(string properties)
    {
        // No Directory.Build.targets is above A. The redirect's file sets Prefix, and the switch stops MSBuild
        // importing it, so the reference may name B.
        string project = Path.GetFullPath(SolutionFiles.Plant(
            _root,
            "A/A.csproj",
            FileWith($"""
                      <PropertyGroup>{properties}</PropertyGroup>
                      <ItemGroup><ProjectReference Include="..\$(Prefix)B\B.csproj" /></ItemGroup>
                      """)));
        SolutionFiles.Plant(_root, "build/other.targets", FileWith("""<PropertyGroup><Prefix>Other</Prefix></PropertyGroup>"""));
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{project} sets ImportDirectoryBuildTargets, so which Directory.Build.targets MSBuild imports, if any, is not known");
    }

    [Fact]
    public void Closure_AncestorRedirectSetInAnImportedFile_DeclinesNamingThatFile()
    {
        // The redirect is read with the project's imports, before the walk reads the file it displaces, which is
        // above the project's own directory.
        SolutionFiles.Plant(_root, "A/A.csproj", FileWith("""<Import Project="..\build\redirect.props" />"""));
        string redirect = Path.GetFullPath(SolutionFiles.Plant(
            _root,
            "build/redirect.props",
            FileWith("""<PropertyGroup><DirectoryBuildTargetsPath>$(MSBuildThisFileDirectory)other.targets</DirectoryBuildTargetsPath></PropertyGroup>""")));
        string ancestor = Path.GetFullPath(SolutionFiles.Plant(_root, "Directory.Build.targets", FileWith("")));
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{redirect} sets DirectoryBuildTargetsPath, so MSBuild may not import {ancestor}");
    }

    [Theory]
    [InlineData("A/A.csproj", """<ProjectReference Include="$(Root)/B/B.csproj" />""", "$(Root)/B/B.csproj")]
    [InlineData("A/A.csproj", """<ProjectReference Include="../*/*.csproj" />""", "../*/*.csproj")]
    [InlineData("Directory.Build.props", """<ProjectReference Include="@(Shared)" />""", "@(Shared)")]
    public void Closure_ReferenceThatNeedsEvaluating_DeclinesNamingTheFileAndTheEntry(string file, string body, string entry)
    {
        // The project file is planted first, so a row naming it replaces it.
        SolutionFiles.PlantProject(_root, "A/A.csproj");
        SolutionFiles.PlantProject(_root, "B/B.csproj");
        string declaring = Path.GetFullPath(SolutionFiles.Plant(_root, file, ProjectWith(body)));
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj", "B/B.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldBe($"{declaring} references a project as \"{entry}\", which needs MSBuild to evaluate");
    }

    [Fact]
    public void Closure_ProjectThatWillNotParse_DeclinesNamingIt()
    {
        string broken = Path.GetFullPath(SolutionFiles.Plant(_root, "A/A.csproj", "<Project><ItemGroup>"));
        IReadOnlyList<SolutionProject> solution = Solution("A/A.csproj");

        ModelReading<IReadOnlyList<SolutionProject>> closure = ProjectGraph.Closure(solution, [solution[0]], new ProjectReadings(_root));

        closure.ShouldHaveDeclined().ShouldStartWith($"{broken} could not be read (");
    }

    [Fact]
    public void Read_CompileItemBesideOneThatNeedsMSBuild_KeepsTheItemsItCouldRead()
    {
        SolutionFiles.PlantSdkProject(
            _root,
            "A/A.csproj",
            """<ItemGroup><Compile Include="Shared/Common.cs;@(Generated)" /><Compile Remove="@(Stale)" /></ItemGroup>""");

        ProjectDeclarations declarations = ShouldHaveRead("A/A.csproj");

        declarations.CompileItems.ShouldHaveDeclined().ShouldContain("declares Compile Include \"@(Generated)\", which needs MSBuild to evaluate");
        Described(declarations.ReadableCompileItems)
            .ShouldBe([$"Include {Path.GetFullPath(Path.Combine(_root, "A", "Shared", "Common.cs"))}", "Remove "]);
    }

    [Theory]
    [InlineData("""<Configuration Condition="'$(Mode)' == 'ci'">Release</Configuration>""", new[] { "Common.Release.cs", "Common..cs" })]
    [InlineData("<Configuration>Release</Configuration>", new[] { "Common.Release.cs" })]
    public void Read_CompileItemThroughAConfigurationAFileSets_DeclinesAndKeepsThePathsItExpandsTo(string assignment, string[] keptNames)
    {
        SolutionFiles.PlantSdkProject(
            _root,
            "A/A.csproj",
            $"""<PropertyGroup>{assignment}</PropertyGroup><ItemGroup><Compile Include="../Shared/Common.$(Configuration).cs" /></ItemGroup>""");
        string project = Path.GetFullPath("A/A.csproj", _root);
        string[] kept = keptNames.Select(name => Path.GetFullPath(Path.Combine(_root, "Shared", name))).ToArray();

        ProjectDeclarations declarations = ShouldHaveRead(project);

        declarations.CompileItems.ShouldHaveDeclined()
            .ShouldBe($"{project} declares Compile Include \"../Shared/Common.$(Configuration).cs\", which needs MSBuild to evaluate");
        declarations.ReadableCompileItems.ShouldHaveSingleItem().Paths.ShouldBe(kept, true);
    }

    [Theory]
    [InlineData(
        """<PropertyGroup><Configuration Condition="'$(Mode)' == 'ci'">Release</Configuration></PropertyGroup><Import Project="$(Configuration).props" Condition="Exists('$(Configuration).props')" />""",
        "imports \"$(Configuration).props\", which needs MSBuild to evaluate")]
    [InlineData(
        """<Import Project="$(Unknown)refs.props" />""",
        "imports \"$(Unknown)refs.props\", which needs MSBuild to evaluate")]
    [InlineData(
        "<PropertyGroup><CustomBeforeExample>refs.props</CustomBeforeExample></PropertyGroup>",
        "imports \"refs.props\" through CustomBeforeExample, which MSBuild resolves from the SDK's own directory")]
    public void Read_ImportThatCouldNotBeFollowed_DeclinesBothItemReadingsAndKeepsTheCompileItems(string body, string reason)
    {
        // An item inside the import could not be seen, so neither list is whole. The items outside it still say
        // which files the project may compile.
        SolutionFiles.PlantSdkProject(
            _root, "C/C.csproj", body + """<ItemGroup><ProjectReference Include="../B/B.csproj" /><Compile Include="../A/Foo.cs" /></ItemGroup>""");
        string project = Path.GetFullPath("C/C.csproj", _root);

        ProjectDeclarations declarations = ShouldHaveRead(project);

        declarations.References.ShouldHaveDeclined().ShouldBe($"{project} {reason}");
        declarations.CompileItems.ShouldHaveDeclined().ShouldBe($"{project} {reason}");
        declarations.ReadableCompileItems.ShouldHaveSingleItem().Paths.ShouldBe([Path.GetFullPath("A/Foo.cs", _root)]);
    }

    [Theory]
    [InlineData("""<PropertyGroup><Configuration Condition="'$(Mode)' == 'ci'">Release</Configuration></PropertyGroup><Import Project="$(Configuration).props" Condition="Exists('$(Configuration).props')" />""")]
    [InlineData("""<PropertyGroup><Configuration>Release</Configuration></PropertyGroup><Import Project="$(Configuration).props" />""")]
    public void Read_ImportFollowedUnderOneOfItsPathsOnly_DeclinesBothItemReadingsAndKeepsTheItemsOfTheFileItRead(string body)
    {
        // Release.props is one file the import can name, and the solution's Configuration can name another. So
        // Release.props is read as a file MSBuild may not import, and Sub is unset where it does not apply.
        SolutionFiles.PlantSdkProject(_root, "C/C.csproj", body);
        SolutionFiles.Plant(
            _root,
            "C/Release.props",
            FileWith("""<PropertyGroup><Sub>Sub/</Sub></PropertyGroup><ItemGroup><ProjectReference Include="../B/B.csproj" /><Compile Include="../A/$(Sub)Foo.cs" /></ItemGroup>"""));
        string project = Path.GetFullPath("C/C.csproj", _root);
        var reason = $"{project} imports \"$(Configuration).props\", which needs MSBuild to evaluate";
        string[] fromTheImport = [Path.GetFullPath("A/Sub/Foo.cs", _root), Path.GetFullPath("A/Foo.cs", _root)];

        ProjectDeclarations declarations = ShouldHaveRead(project);

        declarations.References.ShouldHaveDeclined().ShouldBe(reason);
        declarations.CompileItems.ShouldHaveDeclined().ShouldBe(reason);
        declarations.ReadableCompileItems.ShouldHaveSingleItem().Paths.ShouldBe(fromTheImport, true);
    }

    [Fact]
    public void Read_ImportThatCouldNotBeFollowedBesideAnAncestorMSBuildMayNotImport_DeclinesTheWholeReading()
    {
        // Which Directory.Build.props MSBuild imports is not known either, so the items read may come from a file
        // that is no part of the project.
        SolutionFiles.PlantSdkProject(
            _root,
            "C/C.csproj",
            """<PropertyGroup><ImportDirectoryBuildProps>false</ImportDirectoryBuildProps></PropertyGroup><Import Project="$(Unknown)refs.props" />""");
        string project = Path.GetFullPath("C/C.csproj", _root);

        ModelReading<ProjectDeclarations> reading = new ProjectReadings(_root).Of(project);

        reading.ShouldHaveDeclined().ShouldBe($"{project} imports \"$(Unknown)refs.props\", which needs MSBuild to evaluate");
    }

    [Fact]
    public void SecondCompiler_FileLinkedByAProjectWhoseImportTakesAConfigurationAsEmpty_IsStillShared()
    {
        // A cleanup that rewrites the file says to build first only where this reading finds both projects.
        SolutionFiles.PlantProject(_root, "A/A.csproj");
        SolutionFiles.PlantSdkProject(
            _root,
            "C/C.csproj",
            """<PropertyGroup><Configuration Condition="'$(Mode)' == 'ci'">Release</Configuration></PropertyGroup><Import Project="$(Configuration).props" Condition="Exists('$(Configuration).props')" /><ItemGroup><Compile Include="../A/Foo.cs" /></ItemGroup>""");

        SecondCompilerReading reading = CompileOwnership.SecondCompiler(
            Solution("A/A.csproj", "C/C.csproj"), Path.GetFullPath("A/Foo.cs", _root), new ProjectReadings(_root));

        reading.Shared.ShouldNotBeNull(reading.NotRead).ShouldBe([new MayCompile("A/A.csproj", null), new MayCompile("C/C.csproj", "../A/Foo.cs")]);
    }

    public static TheoryData<string, string> DirectoriesLeftAsWritten()
    {
        TheoryData<string, string> rows = [];
        foreach (string directory in new[] { "$(Slot)", "A;x", "A%41x" })
        foreach (string prefix in new[] { "$(MSBuildThisFileDirectory)", "$(MSBuildProjectDirectory)/", "$(SolutionDir)" })
            rows.Add(directory, prefix);

        return rows;
    }

    [Theory]
    [MemberData(nameof(DirectoriesLeftAsWritten))]
    public void SecondCompiler_FileListedBesideAPathThroughADirectoryLeftAsWritten_IsStillShared(string directory, string prefix)
    {
        // The second path of the list needs MSBuild to evaluate it. The first does not, and names the shared file.
        SolutionFiles.PlantProject(_root, "A/A.csproj");
        SolutionFiles.PlantSdkProject(
            _root,
            $"{directory}/C.csproj",
            $"""<PropertyGroup><Sources>../A/Foo.cs;{prefix}Other.cs</Sources></PropertyGroup><ItemGroup><Compile Include="$(Sources)" /></ItemGroup>""");
        ProjectReadings readings = new(Path.Combine(_root, directory));

        SecondCompilerReading reading = CompileOwnership.SecondCompiler(
            Solution("A/A.csproj", $"{directory}/C.csproj"), Path.GetFullPath("A/Foo.cs", _root), readings);

        reading.Shared.ShouldNotBeNull(reading.NotRead).ShouldBe([new MayCompile("A/A.csproj", null), new MayCompile($"{directory}/C.csproj", "$(Sources)")]);
    }

    [Theory]
    [MemberData(nameof(DirectoriesLeftAsWritten))]
    public void Read_ImportListedBesideAPathThroughADirectoryLeftAsWritten_DeclinesBothItemReadingsAndKeepsTheItemsOfTheFileItRead(
        string directory,
        string prefix)
    {
        // The second import of the list needs MSBuild to evaluate it, and could hide an item. The first does not, and
        // names a file that links the shared one.
        SolutionFiles.PlantProject(_root, "A/A.csproj");
        SolutionFiles.PlantSdkProject(
            _root,
            $"{directory}/C.csproj",
            $"""<PropertyGroup><Extras>refs.props;{prefix}other.props</Extras></PropertyGroup><Import Project="$(Extras)" />""");
        SolutionFiles.Plant(_root, $"{directory}/refs.props", ProjectWith("""<Compile Include="../A/Foo.cs" />"""));
        string project = Path.GetFullPath($"{directory}/C.csproj", _root);
        string file = Path.GetFullPath("A/Foo.cs", _root);
        var reason = $"{project} imports \"$(Extras)\", which needs MSBuild to evaluate";
        ProjectReadings readings = new(Path.Combine(_root, directory));

        ProjectDeclarations declarations = readings.Of(project).ShouldHaveValue();
        SecondCompilerReading second = CompileOwnership.SecondCompiler(Solution("A/A.csproj", $"{directory}/C.csproj"), file, readings);

        declarations.ShouldSatisfyAllConditions(
            () => declarations.References.ShouldHaveDeclined().ShouldBe(reason),
            () => declarations.CompileItems.ShouldHaveDeclined().ShouldBe(reason),
            () => declarations.ReadableCompileItems.SelectMany(item => item.Paths).ShouldBe([file]),
            () => second.Shared.ShouldNotBeNull(second.NotRead).ShouldBe(
                [new MayCompile("A/A.csproj", null), new MayCompile($"{directory}/C.csproj", "../A/Foo.cs")]));
    }

    [Fact]
    public void Read_ImportPathThatDoesNotResolve_DeclinesNamingTheProject()
    {
        // An item the import declares could not be seen, so the whole reading declines.
        SolutionFiles.PlantSdkProject(_root, "A/A.csproj", """<Import Project="%00.props" />""");

        ModelReading<ProjectDeclarations> reading = new ProjectReadings(_root).Of(Path.GetFullPath("A/A.csproj", _root));

        // The substring stops before the runtime's own punctuation.
        reading.ShouldHaveDeclined().ShouldContain("A.csproj could not be read (Null character in path");
    }

    [Fact]
    public void Read_CompileItemPathThatDoesNotResolve_DeclinesTheCompileItemsAndKeepsTheRest()
    {
        SolutionFiles.PlantSdkProject(
            _root,
            "A/A.csproj",
            """<ItemGroup><ProjectReference Include="../B/B.csproj" /><Compile Include="Shared/Common.cs" /><Compile Include="%00.cs" Condition="'a' == 'b'" /></ItemGroup>""");

        ProjectDeclarations declarations = ShouldHaveRead("A/A.csproj");

        declarations.CompileItems.ShouldHaveDeclined()
            .ShouldContain("A.csproj declares Compile Include \"%00.cs\", which does not resolve to a path (Null character in path");
        Described(declarations.ReadableCompileItems)
            .ShouldBe([$"Include {Path.GetFullPath(Path.Combine(_root, "A", "Shared", "Common.cs"))}", "Include "]);
        declarations.References.ShouldHaveValue().ShouldBe([Path.GetFullPath(Path.Combine(_root, "B", "B.csproj"))]);
    }

    [Fact]
    public void Read_PathThatDoesNotResolveBeforeAnotherInOneInclude_DeclinesAndKeepsTheOther()
    {
        SolutionFiles.PlantSdkProject(_root, "A/A.csproj", """<ItemGroup><Compile Include="%00.cs;Shared/Common.cs" /></ItemGroup>""");

        ProjectDeclarations declarations = ShouldHaveRead("A/A.csproj");

        declarations.CompileItems.ShouldHaveDeclined()
            .ShouldContain("A.csproj declares Compile Include \"%00.cs\", which does not resolve to a path (Null character in path");
        declarations.ReadableCompileItems.ShouldHaveSingleItem().Paths
            .ShouldBe([Path.GetFullPath(Path.Combine(_root, "A", "Shared", "Common.cs"))]);
    }

    [Fact]
    public void Read_ReferencePathThatDoesNotResolve_DeclinesTheReferencesAndKeepsTheCompileItems()
    {
        SolutionFiles.PlantSdkProject(
            _root,
            "A/A.csproj",
            """<ItemGroup><ProjectReference Include="%00/B.csproj" /><Compile Include="Shared/Common.cs" /></ItemGroup>""");

        ProjectDeclarations declarations = ShouldHaveRead("A/A.csproj");

        declarations.References.ShouldHaveDeclined()
            .ShouldContain("A.csproj references a project as \"%00/B.csproj\", which does not resolve to a path (Null character in path");
        declarations.CompileItems.ShouldHaveValue()
            .Select(item => string.Join(";", item.Paths))
            .ShouldBe([Path.GetFullPath(Path.Combine(_root, "A", "Shared", "Common.cs"))]);
    }

    [Fact]
    public void Read_ItemThatNeedsMSBuildBeforeOneThatDoesNotResolve_KeepsTheFirstReason()
    {
        SolutionFiles.PlantSdkProject(_root, "A/A.csproj", """<ItemGroup><Compile Include="@(Generated)" /><Compile Include="%00.cs" /></ItemGroup>""");

        ProjectDeclarations declarations = ShouldHaveRead("A/A.csproj");

        declarations.CompileItems.ShouldHaveDeclined().ShouldEndWith("A.csproj declares Compile Include \"@(Generated)\", which needs MSBuild to evaluate");
    }

    [Theory]
    [InlineData("""<Import Project="$(Unknown)refs.props" /><Import Project="$(NuGetPackageRoot)x.targets" />""", "imports \"$(NuGetPackageRoot)x.targets\" from the package folder, which is not read")]
    [InlineData("""<Import Project="$(Unknown)refs.props" />""", "imports \"$(Unknown)refs.props\", which needs MSBuild to evaluate")]
    [InlineData("", "declares Compile Include \"@(Generated)\", which needs MSBuild to evaluate")]
    public void Read_SeveralReasonsToDeclineTheCompileItems_GivesThePackageImportThenTheUnfollowedOneThenTheItem(string imports, string reason)
    {
        SolutionFiles.PlantSdkProject(_root, "A/A.csproj", imports + """<ItemGroup><Compile Include="@(Generated)" /></ItemGroup>""");
        string project = Path.GetFullPath("A/A.csproj", _root);

        ProjectDeclarations declarations = ShouldHaveRead(project);

        declarations.CompileItems.ShouldHaveDeclined().ShouldBe($"{project} {reason}");
    }

    [Fact]
    public void Read_ImportFromThePackageFolderBesideOneThatCouldNotBeFollowed_DeclinesTheReferencesForTheSecond()
    {
        // The closure needs nothing from the package folder, so that import is no reason to decline it.
        SolutionFiles.PlantSdkProject(
            _root, "A/A.csproj", """<Import Project="$(NuGetPackageRoot)x.targets" /><Import Project="$(Unknown)refs.props" />""");
        string project = Path.GetFullPath("A/A.csproj", _root);

        ProjectDeclarations declarations = ShouldHaveRead(project);

        declarations.References.ShouldHaveDeclined().ShouldBe($"{project} imports \"$(Unknown)refs.props\", which needs MSBuild to evaluate");
    }

    private static string ProjectWith(string body)
    {
        return FileWith($"<ItemGroup>{body}</ItemGroup>");
    }

    private static string FileWith(string body)
    {
        return $"""
                <Project>
                  {body}
                </Project>
                """;
    }

    /// <summary>Renders each item as its operation and the paths it expands to.</summary>
    private static IEnumerable<string> Described(IEnumerable<CompileItem> items)
    {
        return items.Select(item => $"{item.Operation} {string.Join(";", item.Paths)}");
    }

    /// <summary>
    ///     Returns what the project at <paramref name="project" />, absolute or relative to the root, declares,
    ///     failing with the reason its reading declined.
    /// </summary>
    private ProjectDeclarations ShouldHaveRead(string project)
    {
        return new ProjectReadings(_root).Of(Path.GetFullPath(project, _root)).ShouldHaveValue();
    }

    private IReadOnlyList<SolutionProject> Solution(params string[] spellings)
    {
        return spellings.Select(spelling => new SolutionProject(spelling, SolutionModel.ResolveSpelling(spelling, _root))).ToList();
    }

    /// <summary>
    ///     Returns the closure's projects as the solution spells them, failing with the reason it declined.
    /// </summary>
    private static List<string> ShouldHaveClosed(ModelReading<IReadOnlyList<SolutionProject>> closure)
    {
        return closure.ShouldHaveValue().Select(project => project.Spelling).ToList();
    }
}