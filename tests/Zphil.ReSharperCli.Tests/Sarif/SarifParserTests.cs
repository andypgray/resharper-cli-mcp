using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Sarif;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Sarif;

public sealed class SarifParserTests
{
    [Fact]
    public void Parse_TypicalReport_ReturnsAllResultsInOrder()
    {
        string json = Fixtures.ReadSarif("inspect-sample.json");

        List<InspectIssue> issues = SarifJson.Parse(json);

        issues.Select(i => i.RuleId).ShouldBe(
            ["RedundantUsingDirective", "UnusedField.Compiler", "UnusedMember.Global"]);
    }

    [Fact]
    public void Parse_TypicalReport_MapsFirstResultFields()
    {
        string json = Fixtures.ReadSarif("inspect-sample.json");

        InspectIssue issue = SarifJson.Parse(json)[0];

        issue.Line.ShouldBe(1);
        issue.EndLine.ShouldBe(1);
        issue.Severity.ShouldBe("WARNING");
        issue.RuleId.ShouldBe("RedundantUsingDirective");
        issue.Message.ShouldBe("Using directive is not required by the code and can be safely removed");
    }

    [Fact]
    public void Parse_FileUri_ConvertsToLocalPath()
    {
        string json = Fixtures.ReadSarif("inspect-sample.json");

        InspectIssue issue = SarifJson.Parse(json)[0];

        issue.File.ShouldNotStartWith("file://");
        issue.File.ShouldEndWith("HomeController.cs");
    }

    [Fact]
    public void Parse_PercentEncodedFileUri_ConvertsToTheDecodedWindowsPath()
    {
        // A checkout under a directory whose name has a space is where a path left percent-encoded, or read
        // off the URI without converting it, would reach every heading the listing prints.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The local path pinned here is a Windows path.");

        const string json = """
                            {
                              "runs": [ { "results": [ {
                                "ruleId": "R",
                                "level": "warning",
                                "locations": [ { "physicalLocation": { "artifactLocation": { "uri": "file:///C:/work/My%20App/Home.cs" } } } ]
                              } ] } ]
                            }
                            """;

        InspectIssue issue = SarifJson.Parse(json).ShouldHaveSingleItem();

        issue.File.ShouldBe(@"C:\work\My App\Home.cs");
    }

    [Fact]
    public void Parse_NoteLevel_MapsToSuggestion()
    {
        string json = Fixtures.ReadSarif("inspect-sample.json");

        InspectIssue issue = SarifJson.Parse(json)[2];

        issue.Severity.ShouldBe("SUGGESTION");
        issue.File.ShouldEndWith("Invoice.cs");
    }

    [Fact]
    public void Parse_PlainPathUri_PassesThroughVerbatim()
    {
        string json = Fixtures.ReadSarif("plain-path.json");

        InspectIssue issue = SarifJson.Parse(json).ShouldHaveSingleItem();

        issue.File.ShouldBe("src/Models/Invoice.cs");
    }

    [Fact]
    public void Parse_ResultWithoutLocation_IsDropped()
    {
        string json = Fixtures.ReadSarif("location-less.json");

        InspectIssue issue = SarifJson.Parse(json).ShouldHaveSingleItem();

        issue.RuleId.ShouldBe("UnusedType.Global");
    }

    [Fact]
    public void Parse_MissingRegion_LineIsZeroAndEndLineNull()
    {
        string json = Fixtures.ReadSarif("missing-region.json");

        InspectIssue issue = SarifJson.Parse(json).ShouldHaveSingleItem();

        issue.Line.ShouldBe(0);
        issue.EndLine.ShouldBeNull();
    }

    [Fact]
    public void Parse_EmptyRuns_ReturnsNoIssues()
    {
        string json = Fixtures.ReadSarif("empty-runs.json");

        List<InspectIssue> issues = SarifJson.Parse(json);

        issues.ShouldBeEmpty();
    }

    [Fact]
    public void Parse_NoRunsProperty_ReturnsNoIssues()
    {
        List<InspectIssue> issues = SarifJson.Parse("{}");

        issues.ShouldBeEmpty();
    }

    [Fact]
    public void Parse_MultipleRuns_FlattensAllResults()
    {
        string json = Fixtures.ReadSarif("multiple-runs.json");

        List<InspectIssue> issues = SarifJson.Parse(json);

        issues.Select(i => i.RuleId).ShouldBe(["RedundantUsingDirective", "UnusedType.Global"]);
    }

    /// <summary>
    ///     File URIs that <see cref="Uri" /> rejects, pinned by name so the case does not depend on what the URI
    ///     property in <see cref="SarifParserPropertyTests" /> draws. <c>file://[zz]/</c> is a malformed IPv6
    ///     literal, which <see cref="Uri" /> rejects outright. A bare <c>file://</c> is not among them: it parses,
    ///     to a local path of <c>/</c>, so it is not this case.
    /// </summary>
    [Theory]
    [InlineData("file://[zz]/")]
    [InlineData("file://h^ost/p")]
    [InlineData("file://a|b")]
    public void Parse_MalformedFileUri_PassesItThroughVerbatim(string uri)
    {
        var json = $$"""
                     {
                       "runs": [ { "results": [ {
                         "ruleId": "BadUri",
                         "level": "warning",
                         "locations": [ { "physicalLocation": { "artifactLocation": { "uri": "{{uri}}" } } } ]
                       } ] } ]
                     }
                     """;

        InspectIssue issue = SarifJson.Parse(json).ShouldHaveSingleItem();

        // The result survives, carrying the URI jb wrote. Anything else discards a whole report
        // over one unparseable path, after the caller has already paid for the run.
        issue.File.ShouldBe(uri);
        issue.RuleId.ShouldBe("BadUri");
    }

    [Theory]
    [InlineData("error", "ERROR")]
    [InlineData("warning", "WARNING")]
    [InlineData("note", "SUGGESTION")]
    [InlineData("hint", "HINT")]
    [InlineData("something-else", "SOMETHING-ELSE")]
    public void MapSeverity_Level_MapsToExpectedLabel(string level, string expected)
    {
        string label = SarifParser.MapSeverity(level);

        label.ShouldBe(expected);
    }
}