using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Discovery;

public sealed class CompileOwnershipTests : IDisposable
{
    private readonly FakeEnvironment _environment = new();
    private readonly string _root;

    public CompileOwnershipTests()
    {
        _root = _environment.CreateTempDirectory();
    }

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Fact]
    public void SecondCompiler_FileOneProjectCompiles_IsUnshared()
    {
        string solution = SolutionFiles.PlantThreeProjects(_root);

        SecondCompilerReading reading = Read(solution, "A/Foo.cs");

        reading.Shared.ShouldBeNull();
        reading.NotRead.ShouldBeNull();
    }

    [Theory]
    [InlineData("linked", "A/Foo.cs", new[] { "A/A.csproj", "C/C.csproj <- ../A/Foo.cs" })]
    [InlineData("linked in another letter case", "A/Foo.cs", new[] { "A/A.csproj", "C/C.csproj <- ../A/Foo.cs" })]
    [InlineData("linked beside an item that needs MSBuild", "A/Foo.cs", new[] { "A/A.csproj", "C/C.csproj <- ../A/Foo.cs" })]
    [InlineData("linked beside an item path that does not resolve", "A/Foo.cs", new[] { "A/A.csproj", "C/C.csproj <- ../A/Foo.cs" })]
    [InlineData("linked beside a reference path that does not resolve", "A/Foo.cs", new[] { "A/A.csproj", "C/C.csproj <- ../A/Foo.cs" })]
    [InlineData("linked after a path that does not resolve in one Include", "A/Foo.cs", new[] { "A/A.csproj", "C/C.csproj <- %00.cs;../A/Foo.cs" })]
    [InlineData("linked after an item list in one Include", "A/Foo.cs", new[] { "A/A.csproj", "C/C.csproj <- @(Generated);../A/Foo.cs" })]
    [InlineData("linked by glob", "A/Foo.cs", new[] { "A/A.csproj", "C/C.csproj <- ../A/**/*.cs" })]
    [InlineData("project in a directory above", "A/Foo.cs", new[] { "A/A.csproj", "Root.csproj" })]
    [InlineData("two projects in one directory", "A/Foo.cs", new[] { "A/A.csproj", "A/Twin.csproj" })]
    [InlineData("loose file two projects link", "Shared/Guard.cs", new[] { "B/B.csproj <- ../Shared/Guard.cs", "C/C.csproj <- ../Shared/Guard.cs" })]
    [InlineData(
        "shared project",
        "Shared/Guard.cs",
        new[] { "A/A.csproj <- $(MSBuildThisFileDirectory)Guard.cs", "C/C.csproj <- $(MSBuildThisFileDirectory)Guard.cs" })]
    [InlineData("Visual Basic", "A/Foo.vb", new[] { "A/A.vbproj", "C/C.vbproj <- ../A/Foo.vb" })]
    public void SecondCompiler_FileTwoProjectsMayCompile_NamesThemInSolutionOrder(string shape, string file, string[] expected)
    {
        // Arrange
        string solution = SolutionFiles.PlantThreeProjects(_root);

        switch (shape)
        {
            case "linked":
                PlantLinkedC();
                break;
            case "linked in another letter case":
                SolutionFiles.PlantSdkProject(_root, "C/C.csproj", """<ItemGroup><compile Include="../A/Foo.cs" Link="Foo.cs" /></ItemGroup>""");
                break;
            case "linked beside an item that needs MSBuild":
                PlantLinkedC("""<Compile Remove="@(Generated)" />""");
                break;
            case "linked beside an item path that does not resolve":
                PlantLinkedC("""<Compile Include="%00.cs" Condition="'a' == 'b'" />""");
                break;
            case "linked beside a reference path that does not resolve":
                PlantLinkedC("""<ProjectReference Include="%00/B.csproj" />""");
                break;
            case "linked after a path that does not resolve in one Include":
                SolutionFiles.PlantSdkProject(_root, "C/C.csproj", """<ItemGroup><Compile Include="%00.cs;../A/Foo.cs" /></ItemGroup>""");
                break;
            case "linked after an item list in one Include":
                SolutionFiles.PlantSdkProject(_root, "C/C.csproj", """<ItemGroup><Compile Include="@(Generated);../A/Foo.cs" /></ItemGroup>""");
                break;
            case "linked by glob":
                SolutionFiles.PlantSdkProject(_root, "C/C.csproj", """<ItemGroup><Compile Include="../A/**/*.cs" /></ItemGroup>""");
                break;
            case "project in a directory above":
                SolutionFiles.PlantProject(_root, "Root.csproj");
                solution = SolutionFiles.PlantSlnx(_root, "App.slnx", "A/A.csproj", "B/B.csproj", "C/C.csproj", "Root.csproj");
                break;
            case "two projects in one directory":
                SolutionFiles.PlantProject(_root, "A/Twin.csproj");
                solution = SolutionFiles.PlantSlnx(_root, "App.slnx", "A/A.csproj", "A/Twin.csproj", "B/B.csproj");
                break;
            case "loose file two projects link":
                SolutionFiles.Plant(_root, "Shared/Guard.cs");
                SolutionFiles.PlantSdkProject(_root, "B/B.csproj", """<ItemGroup><Compile Include="../Shared/Guard.cs" /></ItemGroup>""");
                SolutionFiles.PlantSdkProject(_root, "C/C.csproj", """<ItemGroup><Compile Include="../Shared/Guard.cs" /></ItemGroup>""");
                break;
            case "shared project":
                SolutionFiles.Plant(_root, "Shared/Guard.cs");
                SolutionFiles.Plant(_root, "Shared/Shared.shproj", "<Project />");
                SolutionFiles.Plant(
                    _root,
                    "Shared/Shared.projitems",
                    """<Project><ItemGroup><Compile Include="$(MSBuildThisFileDirectory)Guard.cs" /></ItemGroup></Project>""");
                SolutionFiles.PlantSdkProject(
                    _root,
                    "A/A.csproj",
                    """
                    <ItemGroup><ProjectReference Include="../B/B.csproj" /></ItemGroup>
                    <Import Project="../Shared/Shared.projitems" Label="Shared" />
                    """);
                SolutionFiles.PlantSdkProject(_root, "C/C.csproj", """<Import Project="../Shared/Shared.projitems" Label="Shared" />""");
                solution = SolutionFiles.PlantSlnx(_root, "App.slnx", "A/A.csproj", "B/B.csproj", "C/C.csproj", "Shared/Shared.shproj");
                break;
            case "Visual Basic":
                SolutionFiles.Plant(_root, "A/Foo.vb");
                SolutionFiles.PlantProject(_root, "A/A.vbproj", "../B/B.csproj");
                SolutionFiles.PlantSdkProject(_root, "C/C.vbproj", """<ItemGroup><Compile Include="../A/Foo.vb" Link="Foo.vb" /></ItemGroup>""");
                solution = SolutionFiles.PlantSlnx(_root, "App.slnx", "A/A.vbproj", "B/B.csproj", "C/C.vbproj");
                break;
        }

        // Act
        SecondCompilerReading reading = Read(solution, file);

        // Assert
        ShouldBeSharedBy(reading, expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SecondCompiler_SharedFileBesideAProjectThatCannotBeRead_IsStillShared(bool unreadableFirst)
    {
        SolutionFiles.PlantThreeProjects(_root);
        PlantLinkedC();
        SolutionFiles.Plant(_root, "D/D.csproj", "<Project>");
        string solution = unreadableFirst
            ? SolutionFiles.PlantSlnx(_root, "App.slnx", "D/D.csproj", "A/A.csproj", "B/B.csproj", "C/C.csproj")
            : SolutionFiles.PlantSlnx(_root, "App.slnx", "A/A.csproj", "B/B.csproj", "C/C.csproj", "D/D.csproj");

        SecondCompilerReading reading = Read(solution, "A/Foo.cs");

        ShouldBeSharedBy(reading, ["A/A.csproj", "C/C.csproj <- ../A/Foo.cs"]);
    }

    [Fact]
    public void SecondCompiler_ProjectAtTheFilesystemRoot_HoldsTheFile()
    {
        // Nothing is written at the root: the project file is absent, which reads as a project that could not
        // be read, and its directory still holds the file.
        string solution = SolutionFiles.PlantThreeProjects(_root);
        string rootProject = Path.Combine(Path.GetPathRoot(_root)!, $"rscli-{Guid.NewGuid():N}.csproj");
        List<SolutionProject> projects = [.. SolutionModel.ReadProjects(solution).ShouldHaveValue(), new("Root.csproj", rootProject)];

        SecondCompilerReading reading = CompileOwnership.SecondCompiler(projects, Path.GetFullPath("A/Foo.cs", _root), new ProjectReadings(_root));

        reading.Shared.ShouldNotBeNull().Select(compiler => compiler.Project).ShouldBe(["A/A.csproj", "Root.csproj"]);
    }

    [Theory]
    [InlineData("unreadable", "C.csproj could not be read (")]
    [InlineData("package import", "from the package folder, which is not read")]
    [InlineData("unevaluable include", "which needs MSBuild to evaluate")]
    public void SecondCompiler_OneCompilerFoundAndAProjectUnread_SaysWhyItCouldNotAnswer(string shape, string reason)
    {
        string solution = SolutionFiles.PlantThreeProjects(_root);
        switch (shape)
        {
            case "unreadable":
                SolutionFiles.Plant(_root, "C/C.csproj", "<Project>");
                break;
            case "package import":
                SolutionFiles.PlantSdkProject(_root, "C/C.csproj", """<Import Project="$(NuGetPackageRoot)x/build/x.targets" />""");
                break;
            case "unevaluable include":
                SolutionFiles.PlantSdkProject(_root, "C/C.csproj", """<ItemGroup><Compile Include="@(Shared)" /></ItemGroup>""");
                break;
        }

        SecondCompilerReading reading = Read(solution, "A/Foo.cs");

        reading.Shared.ShouldBeNull();
        reading.NotRead.ShouldNotBeNull().ShouldContain(reason);
    }

    [Fact]
    public void SecondCompiler_FileThatIsNotCSharpOrVisualBasic_IsNotRead()
    {
        string solution = SolutionFiles.PlantThreeProjects(_root);
        SolutionFiles.Plant(_root, "A/Counter.razor");

        SecondCompilerReading reading = Read(solution, "A/Counter.razor");

        reading.Shared.ShouldBeNull();
        reading.NotRead.ShouldBe("only a .cs or .vb file reaches compilation through Compile items, the only items read");
    }

    [Theory]
    [InlineData("a .vbproj above a C# file")]
    [InlineData("an unreadable F# project")]
    public void SecondCompiler_ProjectsOfAnotherLanguage_AreNotCounted(string shape)
    {
        SolutionFiles.PlantThreeProjects(_root);
        string extra;
        if (shape == "a .vbproj above a C# file")
        {
            SolutionFiles.PlantProject(_root, "Root.vbproj");
            extra = "Root.vbproj";
        }
        else
        {
            SolutionFiles.Plant(_root, "F/F.fsproj", "<Project>");
            extra = "F/F.fsproj";
        }

        string solution = SolutionFiles.PlantSlnx(_root, "App.slnx", "A/A.csproj", "B/B.csproj", "C/C.csproj", extra);

        SecondCompilerReading reading = Read(solution, "A/Foo.cs");

        reading.Shared.ShouldBeNull();
        reading.NotRead.ShouldBeNull();
    }

    [Fact]
    public void SecondCompiler_LooseFileOneProjectLinks_IsUnshared()
    {
        string solution = SolutionFiles.PlantThreeProjects(_root);
        SolutionFiles.Plant(_root, "Shared/Guard.cs");
        SolutionFiles.PlantSdkProject(_root, "C/C.csproj", """<ItemGroup><Compile Include="../Shared/Guard.cs" /></ItemGroup>""");

        SecondCompilerReading reading = Read(solution, "Shared/Guard.cs");

        reading.Shared.ShouldBeNull();
        reading.NotRead.ShouldBeNull();
    }

    [Fact]
    public void SecondCompiler_TheContractSuitesLinkedSolution_NamesTheOwnerAndTheLinker()
    {
        // A copy, so no Directory.Build.props above the build output is read. This is the solution over which
        // the contract suite watches jb remove a using only the linking project needs.
        string[] names = ["LinkedSource.slnx", "Owner/Owner.csproj", "Linker/Linker.csproj", "Owner/Shared.cs"];
        foreach (string name in names)
            SolutionFiles.Plant(_root, name, File.ReadAllText(Fixtures.PathTo("LinkedSourceSolution", name)));

        SecondCompilerReading reading = Read(Path.Combine(_root, "LinkedSource.slnx"), "Owner/Shared.cs");

        ShouldBeSharedBy(reading, ["Owner/Owner.csproj", "Linker/Linker.csproj <- ../Owner/Shared.cs"]);
    }

    private void PlantLinkedC(string besideTheLink = "")
    {
        SolutionFiles.PlantSdkProject(_root, "C/C.csproj", $"""<ItemGroup><Compile Include="../A/Foo.cs" Link="Foo.cs" />{besideTheLink}</ItemGroup>""");
    }

    /// <summary>
    ///     Reads the second compiler of <paramref name="file" />, relative to <paramref name="solution" />'s
    ///     directory, failing first with the reason when the solution's projects cannot be read.
    /// </summary>
    private static SecondCompilerReading Read(string solution, string file)
    {
        string solutionDirectory = Path.GetDirectoryName(solution)!;

        return CompileOwnership.SecondCompiler(
            SolutionModel.ReadProjects(solution).ShouldHaveValue(),
            Path.GetFullPath(file, solutionDirectory),
            new ProjectReadings(solutionDirectory));
    }

    /// <summary>
    ///     Asserts that <paramref name="reading" /> is shared by <paramref name="expected" />, in order, and carries
    ///     no reason it could not answer.
    /// </summary>
    private static void ShouldBeSharedBy(SecondCompilerReading reading, string[] expected)
    {
        reading.NotRead.ShouldBeNull();
        reading.Shared.ShouldNotBeNull()
            .Select(compiler => compiler.Include is null ? compiler.Project : $"{compiler.Project} <- {compiler.Include}")
            .ShouldBe(expected);
    }
}