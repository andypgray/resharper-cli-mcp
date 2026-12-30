using System.Text.Json;
using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Discovery;
using Zphil.ReSharperCli.Services;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Services;

public sealed class CleanupFilterTests : IDisposable
{
    private readonly FakeEnvironment _environment = new();
    private readonly CleanupFilter _filter;
    private readonly string _root;

    public CleanupFilterTests()
    {
        _root = _environment.CreateTempDirectory();
        _filter = JbRunners.Filter(_environment.CreateTempDirectory());
    }

    public static bool OnWindows => OperatingSystem.IsWindows();

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Fact]
    public void Decide_FileInAProjectWithAReference_FiltersToTheProjectAndItsReference()
    {
        string solution = SolutionFiles.PlantThreeProjects(_root);
        ResolvedConfig config = Configs.Bare(solution, _environment.CreateTempDirectory());

        CleanupScope scope = _filter.Decide(config, ["A/Foo.cs"]);

        // The filter names the solution by its absolute path, so it can live anywhere, and each project
        // as the solution spells it.
        SolutionFilterPlan filter = scope.Filter.ShouldNotBeNull(scope.SolutionWideBecause);
        scope.Cause.ShouldBeNull();
        filter.Path.ShouldBe(_filter.PathFor(solution, config.CacheHome));
        filter.ProjectCount.ShouldBe(2);
        filter.SolutionProjectCount.ShouldBe(3);

        using JsonDocument content = JsonDocument.Parse(filter.Content);
        JsonElement declared = content.RootElement.GetProperty("solution");
        declared.GetProperty("path").GetString().ShouldBe(solution);
        declared.GetProperty("projects").EnumerateArray().Select(project => project.GetString()).ShouldBe(["A/A.csproj", "B/B.csproj"]);
    }

    [Theory]
    [InlineData("switched off", "RESHARPER_MCP_CLEANUP_FILTER is off", nameof(SolutionWideCause.Standing))]
    [InlineData("already a filter", "the solution is already a solution filter", nameof(SolutionWideCause.SolutionFilter))]
    [InlineData("wildcard", "\"A/*.cs\" is a wildcard, which only jb can expand", nameof(SolutionWideCause.Wildcard))]
    [InlineData("no owner", "\"Loose.cs\": no project of the solution is in a directory above it", nameof(SolutionWideCause.File))]
    [InlineData("two owners", "holds 2 of the solution's projects, so which one owns it is ambiguous", nameof(SolutionWideCause.File))]
    [InlineData("unreadable solution", "the solution file could not be read", nameof(SolutionWideCause.Unread))]
    [InlineData("unreadable reference", "references a project as \"$(Root)/B/B.csproj\"", nameof(SolutionWideCause.Unread))]
    [InlineData(
        "reference through a Configuration its project sets",
        "A.csproj references a project as \"../$(Configuration)/B.csproj\", which needs MSBuild to evaluate",
        nameof(SolutionWideCause.Unread))]
    [InlineData("every project", "the files' projects and their references are all 2 of the solution's projects", nameof(SolutionWideCause.EveryProject))]
    [InlineData("linked", "\"A/Foo.cs\": C/C.csproj may compile it too, through Compile Include \"../A/Foo.cs\"", nameof(SolutionWideCause.File))]
    [InlineData("linked by glob", "\"A/Foo.cs\": C/C.csproj may compile it too, through Compile Include \"../A/**/*.cs\"", nameof(SolutionWideCause.File))]
    [InlineData("conditional prefix", "\"A/Foo.cs\": C/C.csproj may compile it too, through Compile Include \"../$(Prefix)A/Foo.cs\"", nameof(SolutionWideCause.File))]
    [InlineData("compile remove", "\"A/Foo.cs\": A/A.csproj may not compile it as its directory implies, through Compile Remove \"Foo.cs\"", nameof(SolutionWideCause.File))]
    [InlineData("compile update", "\"A/Foo.cs\": A/A.csproj may not compile it as its directory implies, through Compile Update \"Foo.cs\"", nameof(SolutionWideCause.File))]
    [InlineData("default items off", "\"A/Foo.cs\": A/A.csproj sets EnableDefaultCompileItems to \"false\", so its directory may not say what it compiles", nameof(SolutionWideCause.File))]
    [InlineData("non-SDK owner", "\"A/Foo.cs\": A/A.csproj is not an SDK project, so only its own item list says what it compiles", nameof(SolutionWideCause.File))]
    [InlineData("nested under another project", "\"A/Foo.cs\": Root.csproj is in a directory above A/A.csproj, so its default items may compile it too", nameof(SolutionWideCause.File))]
    [InlineData("unreadable other project", "C.csproj could not be read (", nameof(SolutionWideCause.Unread))]
    [InlineData("unreadable owner", "A.csproj could not be read (", nameof(SolutionWideCause.Unread))]
    [InlineData(
        "item path that does not resolve",
        "C.csproj declares Compile Include \"%00.cs\", which does not resolve to a path (Null character in path",
        nameof(SolutionWideCause.Unread))]
    [InlineData(
        "reference path that does not resolve",
        "A.csproj references a project as \"%00/B.csproj\", which does not resolve to a path (Null character in path",
        nameof(SolutionWideCause.Unread))]
    [InlineData("unevaluable include", "C.csproj declares Compile Include \"@(Shared)\", which needs MSBuild to evaluate", nameof(SolutionWideCause.Unread))]
    [InlineData("escaped link", "\"A/Foo.cs\": C/C.csproj may compile it too, through Compile Include \"../A/Foo%2Ecs\"", nameof(SolutionWideCause.File))]
    [InlineData("hooked targets file", "\"A/Foo.cs\": C/C.csproj may compile it too, through Compile Include \"../A/Foo.cs\"", nameof(SolutionWideCause.File))]
    [InlineData("default items cleared", "\"A/Foo.cs\": A/A.csproj sets EnableDefaultCompileItems to \"\", so its directory may not say what it compiles", nameof(SolutionWideCause.File))]
    [InlineData("package import", "C.csproj imports \"$(NuGetPackageRoot)x/build/x.targets\" from the package folder, which is not read", nameof(SolutionWideCause.Unread))]
    [InlineData("razor file", "\"A/Counter.razor\": only a .cs file is compiled through the Compile items of A/A.csproj, the only items read to prove its owner", nameof(SolutionWideCause.File))]
    [InlineData("vb file under a C# project", "\"A/Foo.vb\": only a .cs file is compiled through the Compile items of A/A.csproj, the only items read to prove its owner", nameof(SolutionWideCause.File))]
    [InlineData("F# owner", "\"A/Foo.cs\": A/A.fsproj is not a C# or Visual Basic project, whose default Compile items are the only ones read", nameof(SolutionWideCause.File))]
    [InlineData(
        "semicolon in the path",
        "the solution's directory has \";\" in its path, which jb reads as the separator between include patterns",
        nameof(SolutionWideCause.Standing))]
    [InlineData(
        "semicolon in the path and a wildcard",
        "the solution's directory has \";\" in its path, which jb reads as the separator between include patterns",
        nameof(SolutionWideCause.Standing))]
    // The switch and the caller's filter are given ahead of the semicolon: renaming the directory changes neither.
    [InlineData("switched off under a semicolon path", "RESHARPER_MCP_CLEANUP_FILTER is off", nameof(SolutionWideCause.Standing))]
    [InlineData("already a filter under a semicolon path", "the solution is already a solution filter", nameof(SolutionWideCause.SolutionFilter))]
    [InlineData(
        "bracket in the path",
        "the solution's directory has \"*\", \"?\" or \"[\" in its path, each of which this server counts as a wildcard in an include pattern",
        nameof(SolutionWideCause.Standing))]
    [InlineData(
        "bracket in the path and the file named absolutely",
        "the solution's directory has \"*\", \"?\" or \"[\" in its path, each of which this server counts as a wildcard in an include pattern",
        nameof(SolutionWideCause.Standing))]
    [InlineData(
        "bracket in the path and a wildcard",
        "the solution's directory has \"*\", \"?\" or \"[\" in its path, each of which this server counts as a wildcard in an include pattern",
        nameof(SolutionWideCause.Standing))]
    // The semicolon's reason comes first, and so do the switch's and the caller's filter's.
    [InlineData(
        "semicolon and bracket in the path",
        "the solution's directory has \";\" in its path, which jb reads as the separator between include patterns",
        nameof(SolutionWideCause.Standing))]
    [InlineData("switched off under a bracket path", "RESHARPER_MCP_CLEANUP_FILTER is off", nameof(SolutionWideCause.Standing))]
    [InlineData("already a filter under a bracket path", "the solution is already a solution filter", nameof(SolutionWideCause.SolutionFilter))]
    public void Decide_NoFilterCouldNarrowIt_RunsSolutionWideSayingWhy(string shape, string reason, string cause)
    {
        // Arrange
        string solution = SolutionFiles.PlantThreeProjects(_root);
        IReadOnlyList<string> files = ["A/Foo.cs"];
        CleanupFilter filter = _filter;
        string? callersFilter = null;

        switch (shape)
        {
            case "switched off":
                filter = JbRunners.Filter(_environment.CreateTempDirectory(), false);
                break;
            case "already a filter":
                callersFilter = SolutionFiles.PlantFilter(_environment.CreateTempDirectory(), solution);
                break;
            case "semicolon in the path":
                solution = SolutionFiles.PlantThreeProjects(Path.Combine(_root, "work;v2"));
                break;
            case "semicolon in the path and a wildcard":
                solution = SolutionFiles.PlantThreeProjects(Path.Combine(_root, "work;v2"));
                files = ["A/Foo.cs", "A/*.cs"];
                break;
            case "switched off under a semicolon path":
                solution = SolutionFiles.PlantThreeProjects(Path.Combine(_root, "work;v2"));
                filter = JbRunners.Filter(_environment.CreateTempDirectory(), false);
                break;
            case "already a filter under a semicolon path":
                callersFilter = SolutionFiles.PlantFilter(Path.Combine(_root, "work;v2"), solution);
                break;
            case "bracket in the path":
                solution = SolutionFiles.PlantThreeProjects(Path.Combine(_root, "repo[1]"));
                break;
            case "bracket in the path and the file named absolutely":
                solution = SolutionFiles.PlantThreeProjects(Path.Combine(_root, "repo[1]"));
                files = [Path.Combine(_root, "repo[1]", "A", "Foo.cs")];
                break;
            case "bracket in the path and a wildcard":
                solution = SolutionFiles.PlantThreeProjects(Path.Combine(_root, "repo[1]"));
                files = ["A/Foo.cs", "A/*.cs"];
                break;
            case "semicolon and bracket in the path":
                solution = SolutionFiles.PlantThreeProjects(Path.Combine(_root, "work;v2[1]"));
                break;
            case "switched off under a bracket path":
                solution = SolutionFiles.PlantThreeProjects(Path.Combine(_root, "repo[1]"));
                filter = JbRunners.Filter(_environment.CreateTempDirectory(), false);
                break;
            case "already a filter under a bracket path":
                callersFilter = SolutionFiles.PlantFilter(Path.Combine(_root, "repo[1]"), solution);
                break;
            case "wildcard":
                files = ["A/Foo.cs", "A/*.cs"];
                break;
            case "no owner":
                SolutionFiles.Plant(_root, "Loose.cs");
                files = ["Loose.cs"];
                break;
            case "two owners":
                SolutionFiles.PlantProject(_root, "A/Twin.csproj");
                solution = SolutionFiles.PlantSlnx(_root, "App.slnx", "A/A.csproj", "A/Twin.csproj", "B/B.csproj");
                break;
            case "unreadable solution":
                solution = SolutionFiles.Plant(_root, "App.slnx", "<Solution>");
                break;
            case "unreadable reference":
                SolutionFiles.PlantProject(_root, "A/A.csproj", "$(Root)/B/B.csproj");
                break;
            case "reference through a Configuration its project sets":
                SolutionFiles.PlantSdkProject(
                    _root,
                    "A/A.csproj",
                    """<PropertyGroup><Configuration>B</Configuration></PropertyGroup><ItemGroup><ProjectReference Include="../$(Configuration)/B.csproj" /></ItemGroup>""");
                break;
            case "every project":
                solution = SolutionFiles.PlantSlnx(_root, "App.slnx", "A/A.csproj", "B/B.csproj");
                break;
            case "linked":
                SolutionFiles.PlantSdkProject(_root, "C/C.csproj", """<ItemGroup><Compile Include="../A/Foo.cs" Link="Foo.cs" /></ItemGroup>""");
                break;
            case "linked by glob":
                SolutionFiles.PlantSdkProject(_root, "C/C.csproj", """<ItemGroup><Compile Include="../A/**/*.cs" /></ItemGroup>""");
                break;
            case "conditional prefix":
                // Set only under a condition, so unset is a spelling too, and that one names A's file.
                SolutionFiles.PlantSdkProject(
                    _root,
                    "C/C.csproj",
                    """
                    <PropertyGroup Condition="'$(Mode)' == 'other'"><Prefix>Other</Prefix></PropertyGroup>
                    <ItemGroup><Compile Include="../$(Prefix)A/Foo.cs" /></ItemGroup>
                    """);
                break;
            case "compile remove":
                PlantAWith("""<Compile Remove="Foo.cs" />""");
                break;
            case "compile update":
                PlantAWith("""<Compile Update="Foo.cs" DependentUpon="Bar.cs" />""");
                break;
            case "default items off":
                SolutionFiles.PlantSdkProject(
                    _root,
                    "A/A.csproj",
                    """
                    <PropertyGroup><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup>
                    <ItemGroup><ProjectReference Include="../B/B.csproj" /><Compile Include="Foo.cs" /></ItemGroup>
                    """);
                break;
            case "non-SDK owner":
                SolutionFiles.Plant(
                    _root,
                    "A/A.csproj",
                    """
                    <Project ToolsVersion="15.0">
                      <ItemGroup><ProjectReference Include="../B/B.csproj" /><Compile Include="Foo.cs" /></ItemGroup>
                      <Import Project="$(MSBuildToolsPath)\Microsoft.CSharp.targets" />
                    </Project>
                    """);
                break;
            case "nested under another project":
                SolutionFiles.PlantProject(_root, "Root.csproj");
                solution = SolutionFiles.PlantSlnx(_root, "App.slnx", "A/A.csproj", "B/B.csproj", "C/C.csproj", "Root.csproj");
                break;
            case "unreadable other project":
                SolutionFiles.Plant(_root, "C/C.csproj", "<Project>");
                break;
            case "unreadable owner":
                SolutionFiles.Plant(_root, "A/A.csproj", "<Project>");
                break;
            case "item path that does not resolve":
                SolutionFiles.PlantSdkProject(_root, "C/C.csproj", """<ItemGroup><Compile Include="%00.cs" /></ItemGroup>""");
                break;
            case "reference path that does not resolve":
                SolutionFiles.PlantSdkProject(_root, "A/A.csproj", """<ItemGroup><ProjectReference Include="%00/B.csproj" /></ItemGroup>""");
                break;
            case "unevaluable include":
                SolutionFiles.PlantSdkProject(_root, "C/C.csproj", """<ItemGroup><Compile Include="@(Shared)" /></ItemGroup>""");
                break;
            case "escaped link":
                SolutionFiles.PlantSdkProject(_root, "C/C.csproj", """<ItemGroup><Compile Include="../A/Foo%2Ecs" /></ItemGroup>""");
                break;
            case "hooked targets file":
                SolutionFiles.PlantSdkProject(
                    _root,
                    "C/C.csproj",
                    """<PropertyGroup><DirectoryBuildTargetsPath>$(MSBuildProjectDirectory)/../build/C.targets</DirectoryBuildTargetsPath></PropertyGroup>""");
                SolutionFiles.Plant(_root, "build/C.targets", """<Project><ItemGroup><Compile Include="../A/Foo.cs" /></ItemGroup></Project>""");
                break;
            case "default items cleared":
                SolutionFiles.PlantSdkProject(
                    _root,
                    "A/A.csproj",
                    """
                    <PropertyGroup><EnableDefaultCompileItems></EnableDefaultCompileItems></PropertyGroup>
                    <ItemGroup><ProjectReference Include="../B/B.csproj" /></ItemGroup>
                    """);
                break;
            case "package import":
                SolutionFiles.PlantSdkProject(_root, "C/C.csproj", """<Import Project="$(NuGetPackageRoot)x/build/x.targets" />""");
                break;
            case "razor file":
                SolutionFiles.Plant(_root, "A/Counter.razor");
                files = ["A/Counter.razor"];
                break;
            case "vb file under a C# project":
                SolutionFiles.Plant(_root, "A/Foo.vb");
                files = ["A/Foo.vb"];
                break;
            case "F# owner":
                SolutionFiles.PlantProject(_root, "A/A.fsproj", "../B/B.csproj");
                solution = SolutionFiles.PlantSlnx(_root, "App.slnx", "A/A.fsproj", "B/B.csproj", "C/C.csproj");
                break;
        }

        // Act
        ResolvedConfig config = Configs.With(solution, _environment.CreateTempDirectory(), solutionFilterPath: callersFilter);
        CleanupScope scope = filter.Decide(config, files);

        // Assert
        scope.Filter.ShouldBeNull();
        scope.SolutionWideBecause.ShouldNotBeNull().ShouldContain(reason);
        scope.Cause.ShouldBe(Enum.Parse<SolutionWideCause>(cause));
    }

    [Theory]
    [InlineData("A/*.cs", "\"A/*.cs\" is a wildcard, which only jb can expand", "<Project>")]
    [InlineData("A/*.cs", "\"A/*.cs\" is a wildcard, which only jb can expand", """<Project Sdk="Microsoft.NET.Sdk"><Import Project="$(NuGetPackageRoot)x/build/x.targets" /></Project>""")]
    [InlineData("A/*.cs", "\"A/*.cs\" is a wildcard, which only jb can expand", """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><Compile Include="%00.cs" /></ItemGroup></Project>""")]
    [InlineData("A/*.cs", "\"A/*.cs\" is a wildcard, which only jb can expand", """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="$(Root)/B/B.csproj" /></ItemGroup></Project>""")]
    [InlineData("Loose.cs", "\"Loose.cs\": no project of the solution is in a directory above it", "<Project>")]
    [InlineData("A/Counter.razor", "\"A/Counter.razor\": only a .cs file is compiled through the Compile items of A/A.csproj, the only items read to prove its owner", "<Project>")]
    public void Decide_AnEntryDeclinesBesideAProjectNotReadInFull_LeavesWhatANarrowerCallLoadsUnknown(string entry, string reason, string unread)
    {
        // The entry declines before project C is read, and a call without the entry meets C all the same.
        string solution = SolutionFiles.PlantThreeProjects(_root);
        SolutionFiles.Plant(_root, "Loose.cs");
        SolutionFiles.Plant(_root, "A/Counter.razor");
        SolutionFiles.Plant(_root, "C/C.csproj", unread);

        CleanupScope scope = _filter.Decide(Configs.Bare(solution, _environment.CreateTempDirectory()), [entry, "B/Bar.cs"]);

        scope.SolutionWideBecause.ShouldBe(reason);
        scope.Cause.ShouldBe(SolutionWideCause.Unread);
    }

    [Fact]
    public void Decide_OwnerWithDefaultItemsOffAndAnItemThatDoesNotResolve_LeavesWhatANarrowerCallLoadsUnknown()
    {
        // The call without A's file is the narrower one, and A's item stops the proof of B's file too.
        string solution = SolutionFiles.PlantThreeProjects(_root);
        SolutionFiles.Plant(_root, "B/Bar.cs");
        SolutionFiles.PlantSdkProject(
            _root,
            "A/A.csproj",
            """
            <PropertyGroup><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup>
            <ItemGroup><Compile Include="%00.cs" Condition="'a' == 'b'" /></ItemGroup>
            """);
        ResolvedConfig config = Configs.Bare(solution, _environment.CreateTempDirectory());

        CleanupScope both = _filter.Decide(config, ["A/Foo.cs", "B/Bar.cs"]);
        CleanupScope withoutA = _filter.Decide(config, ["B/Bar.cs"]);

        both.SolutionWideBecause.ShouldBe("\"A/Foo.cs\": A/A.csproj sets EnableDefaultCompileItems to \"false\", so its directory may not say what it compiles");
        both.Cause.ShouldBe(SolutionWideCause.Unread);
        withoutA.Filter.ShouldBeNull();
        withoutA.Cause.ShouldBe(SolutionWideCause.Unread);
    }

    [Fact]
    public void Decide_WildcardInASolutionThatCannotBeRead_LeavesWhatANarrowerCallLoadsUnknown()
    {
        string solution = SolutionFiles.Plant(_root, "App.slnx", "<Solution>");

        CleanupScope scope = _filter.Decide(Configs.Bare(solution, _environment.CreateTempDirectory()), ["A/*.cs"]);

        scope.SolutionWideBecause.ShouldBe("\"A/*.cs\" is a wildcard, which only jb can expand");
        scope.Cause.ShouldBe(SolutionWideCause.Unread);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Decide_SolutionIsAlreadyAFilter_SaysSoWhetherOrNotTheFilterIsSwitchedOn(bool enabled)
    {
        string solution = SolutionFiles.PlantThreeProjects(_root);
        string callersFilter = SolutionFiles.PlantFilter(_root, solution);
        using CapturingLoggerProvider logs = new();
        CleanupFilter filter = new(_environment.CreateTempDirectory(), enabled, Logs.For<CleanupFilter>(logs));

        ResolvedConfig config = Configs.With(solution, _environment.CreateTempDirectory(), solutionFilterPath: callersFilter);
        CleanupScope scope = filter.Decide(config, ["A/Foo.cs"]);

        scope.Cause.ShouldBe(SolutionWideCause.SolutionFilter);
        scope.SolutionWideBecause.ShouldBe("the solution is already a solution filter");
        logs.ShouldHaveSingleLineWith("SolutionPath").Message.ShouldBe($"Cleanup of {callersFilter} loads every project that solution filter selects");
    }

    [Theory]
    [InlineData("A/A.csproj", """<ItemGroup><ProjectReference Include="../B/B.csproj" /><Compile Remove="Other/**" /></ItemGroup>""")]
    [InlineData("C/C.csproj", """<ItemGroup><Compile Include="../A/Bar.cs" Link="Bar.cs" /></ItemGroup>""")]
    public void Decide_CompileItemsThatCannotNameTheFile_StillFilter(string project, string body)
    {
        // A's removal and C's link each name a file beside Foo.cs, never Foo.cs itself.
        string solution = SolutionFiles.PlantThreeProjects(_root);
        SolutionFiles.PlantSdkProject(_root, project, body);

        CleanupScope scope = _filter.Decide(Configs.Bare(solution, _environment.CreateTempDirectory()), ["A/Foo.cs"]);

        scope.Filter.ShouldNotBeNull(scope.SolutionWideBecause).ProjectCount.ShouldBe(2);
    }

    [Theory]
    [InlineData("%00/B.csproj")]
    [InlineData("$(Root)/B/B.csproj")]
    public void Decide_ReferenceThatCannotBeReadInAProjectTheFilesDoNotReach_StillFilters(string reference)
    {
        // C neither owns the file nor is referenced from A, so its references are never followed.
        string solution = SolutionFiles.PlantThreeProjects(_root);
        SolutionFiles.PlantProject(_root, "C/C.csproj", reference);

        CleanupScope scope = _filter.Decide(Configs.Bare(solution, _environment.CreateTempDirectory()), ["A/Foo.cs"]);

        scope.Filter.ShouldNotBeNull(scope.SolutionWideBecause).ProjectCount.ShouldBe(2);
    }

    [Theory]
    [InlineData("A/A.csproj", "A/Bar.CS")]
    [InlineData("A/A.vbproj", "A/Foo.vb")]
    public void Decide_ASourceFileInItsProjectsLanguage_Filters(string project, string file)
    {
        // Project A in the row's language, still referencing B.
        SolutionFiles.PlantThreeProjects(_root);
        SolutionFiles.PlantProject(_root, project, "../B/B.csproj");
        string solution = SolutionFiles.PlantSlnx(_root, "App.slnx", project, "B/B.csproj", "C/C.csproj");
        SolutionFiles.Plant(_root, file);

        CleanupScope scope = _filter.Decide(Configs.Bare(solution, _environment.CreateTempDirectory()), [file]);

        scope.Filter.ShouldNotBeNull(scope.SolutionWideBecause).ProjectCount.ShouldBe(2);
    }

    [Theory]
    [InlineData("/x[1]/../A/Foo.cs")]
    [InlineData("/x*/../A/Foo.cs")]
    public void Decide_AnAbsoluteEntryWhoseWildcardAParentSegmentLeaves_FiltersForTheFileItNames(string belowTheRoot)
    {
        // The wildcard is in the entry and not in the path relative to the solution's directory, whose own path
        // has none, so validation held the entry to naming the file.
        string solution = SolutionFiles.PlantThreeProjects(_root);

        CleanupScope scope = _filter.Decide(Configs.Bare(solution, _environment.CreateTempDirectory()), [_root + belowTheRoot]);

        scope.Filter.ShouldNotBeNull(scope.SolutionWideBecause).ProjectCount.ShouldBe(2);
    }

    [Fact(Skip = "Windows reads a backslash as a separator, so no file name holds one.", SkipWhen = nameof(OnWindows))]
    public void Decide_ABackslashInTheSolutionDirectorysPath_RunsSolutionWide()
    {
        string solution = SolutionFiles.PlantThreeProjects(Path.Combine(_root, @"repo\part"));

        CleanupScope scope = _filter.Decide(Configs.Bare(solution, _environment.CreateTempDirectory()), ["A/Foo.cs"]);

        scope.Filter.ShouldBeNull();
        scope.SolutionWideBecause.ShouldBe("the solution's directory has \"\\\" in its path, which would reach jb as \"/\" in an include pattern");
        scope.Cause.ShouldBe(SolutionWideCause.Standing);
    }

    [Fact(Skip = "Windows reads a backslash as a separator, so no file name holds one.", SkipWhen = nameof(OnWindows))]
    public void Decide_AFileWithABackslashInItsName_RunsSolutionWideForThatFile()
    {
        string solution = SolutionFiles.PlantThreeProjects(_root);
        SolutionFiles.Plant(_root, @"A/src\A.cs");

        CleanupScope scope = _filter.Decide(Configs.Bare(solution, _environment.CreateTempDirectory()), [@"A/src\A.cs"]);

        scope.Filter.ShouldBeNull();
        scope.SolutionWideBecause.ShouldBe("\"A/src\\A.cs\": its path has a \"\\\", which would reach jb as \"/\" in the pattern a filter needs");
        scope.Cause.ShouldBe(SolutionWideCause.File);
    }

    /// <summary>Replaces project A with one that keeps its reference to B and adds <paramref name="items" />.</summary>
    private void PlantAWith(string items)
    {
        SolutionFiles.PlantSdkProject(_root, "A/A.csproj", $"""<ItemGroup><ProjectReference Include="../B/B.csproj" />{items}</ItemGroup>""");
    }

    [Fact]
    public void PathFor_OneSolutionSpeltInTwoCasesOnWindows_IsOneFilter()
    {
        // A filter is named with the key of the run lock it is written under.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the run lock folds case on Windows only");
        string cacheHome = _environment.CreateTempDirectory();

        string upper = _filter.PathFor(@"C:\Repo\App.slnx", cacheHome);
        string lower = _filter.PathFor(@"c:\repo\app.slnx", cacheHome);

        // Only the display name keeps the caller's casing.
        lower.ShouldBe(upper, StringCompareShould.IgnoreCase);
    }

    [Fact]
    public void PathFor_TwoCheckoutsOfOneSolution_AreTwoFilters()
    {
        string cacheHome = _environment.CreateTempDirectory();

        string first = _filter.PathFor(Path.Combine(_root, "one", "App.slnx"), cacheHome);
        string second = _filter.PathFor(Path.Combine(_root, "two", "App.slnx"), cacheHome);

        Path.GetFileName(first).ShouldNotBe(Path.GetFileName(second));
    }

    [Fact]
    public void PathFor_OneCheckoutUnderTwoCacheHomes_IsTwoFilters()
    {
        // Two sessions on one checkout with different cache homes queue on different locks, so one
        // file between them could be rewritten by either while the other's jb reads it.
        string solution = Path.Combine(_root, "App.slnx");

        string first = _filter.PathFor(solution, _environment.CreateTempDirectory());
        string second = _filter.PathFor(solution, _environment.CreateTempDirectory());

        Path.GetFileName(first).ShouldNotBe(Path.GetFileName(second));
    }
}