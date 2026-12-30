using Shouldly;
using Xunit;
using Zphil.ReSharperCli.Formatting;
using Zphil.ReSharperCli.Services;

namespace Zphil.ReSharperCli.Tests.Formatting;

public sealed class CacheResetFormatterTests
{
    private const string SolutionPath = "/repo/App.sln";
    private const string CacheHome = "/home/u/.jb-cache";

    private const string NothingFound =
        $"No ReSharper cache generation for \"{SolutionPath}\" was found under \"{CacheHome}\". "
        + "Nothing to drop, so the next inspect or cleanup builds the cache from cold anyway.";

    private const string NothingFoundForARemovedCheckout =
        $"No ReSharper cache generation for \"{SolutionPath}\" was found under \"{CacheHome}\". Nothing to drop.";

    private const string NothingRebuildsThis =
        "The solution file does not exist, so nothing rebuilds this cache. A checkout created at that path "
        + "later starts like any other new one, seeded from a sibling checkout where one is warm.";

    private const string NotFullyReset =
        "A generation that was not dropped may still be on disk, so the next inspect or cleanup may reopen it rather "
        + "than rebuild the cache from cold.";

    private const string LeftOneAlone =
        "Left 1 generation(s) alone, whose names hash to a different solution path — another checkout or copy "
        + "of a solution with this file name:";

    private const string ReclaimHint =
        "To reclaim the cache of a checkout that has been deleted, call this tool again with solutionPath "
        + "set to the path it had.";

    private const string GoneFilterHint =
        "A solution filter that no longer exists cannot be followed to its solution, and a cache is filed "
        + "under the solution: call this tool again with solutionPath set to the solution the filter named.";

    private static readonly LeftAloneGeneration LiveNeighbour = new(
        "_App.999.00", LeftAloneAttribution.CheckoutPresent, "/repo2/App.sln");

    [Fact]
    public void Format_GenerationsDropped_ListsThemAndWarnsTheNextCallIsCold()
    {
        CacheResetOutcome outcome = new(SolutionPath, CacheHome, ["_App.123.00", "_App.123.01"], [], []);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldBe(
            $"Dropped 2 ReSharper cache generation(s) for \"{SolutionPath}\" under \"{CacheHome}\":\n"
            + "  - _App.123.00\n"
            + "  - _App.123.01\n"
            + "The next inspect or cleanup against this solution rebuilds the cache from cold, which can take minutes.");
    }

    [Fact]
    public void Format_GenerationsDroppedForARemovedCheckout_SaysNothingRebuildsThem()
    {
        // The reclaim. The cold-cost warning is the one line that would be false here: there is no
        // checkout at that path to make the next call, and a caller told to expect a slow rebuild would be
        // waiting for a run that cannot happen.
        CacheResetOutcome outcome = new(SolutionPath, CacheHome, ["_App.123.00"], [], [], false);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldBe(
            $"Dropped 1 ReSharper cache generation(s) for \"{SolutionPath}\" under \"{CacheHome}\":\n"
            + "  - _App.123.00\n"
            + NothingRebuildsThis);
    }

    [Fact]
    public void Format_NothingCachedForARemovedCheckout_StopsAtNothingToDrop()
    {
        // A path guessed at, or one already reclaimed. The ordinary wording closes by saying the
        // next call builds the cache from cold anyway, which is a claim about a call nobody can make.
        CacheResetOutcome outcome = new(SolutionPath, CacheHome, [], [], [], false);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldBe(NothingFoundForARemovedCheckout);
    }

    [Fact]
    public void Format_NothingCachedForASolutionFilterThatIsGone_SaysToPassTheSolution()
    {
        // The cache is filed under the solution the filter named, which the missing file cannot say, so
        // "nothing to drop" alone would read as a clean cache.
        CacheResetOutcome outcome = new("/repo/App.slnf", CacheHome, [], [], [], false);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldBe(
            $"No ReSharper cache generation for \"/repo/App.slnf\" was found under \"{CacheHome}\". Nothing to drop. "
            + GoneFilterHint);
    }

    [Fact]
    public void Format_GenerationsDroppedForASolutionFilterThatIsGone_SaysToPassTheSolution()
    {
        // The dropped generation is filed under the filter's own path, so the cache of the solution the filter
        // named is still there, and a report that closed on the drop would read as having dropped that cache.
        CacheResetOutcome outcome = new("/repo/App.slnf", CacheHome, ["_App.123.00"], [], [], false);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldBe(
            $"Dropped 1 ReSharper cache generation(s) for \"/repo/App.slnf\" under \"{CacheHome}\":\n"
            + "  - _App.123.00\n"
            + GoneFilterHint);
    }

    [Fact]
    public void Format_NothingDeletedForASolutionFilterThatIsGone_SaysToPassTheSolutionToo()
    {
        CacheResetOutcome outcome = new(
            "/repo/App.slnf", CacheHome, [], [], [new CacheResetFailure("_App.123.00", "The process cannot access the file.")], false);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldBe(
            "Could not drop 1 generation(s):\n"
            + "  - _App.123.00: The process cannot access the file.\n"
            + "A generation that will not delete is usually one another jb still has open. Retry once it has "
            + "finished; this tool is safe to run again.\n"
            + GoneFilterHint);
    }

    [Fact]
    public void Format_NothingCachedForASolutionFilterPathThatExists_SaysNothingOfFollowingIt()
    {
        CacheResetOutcome outcome = new("/repo/App.slnf", CacheHome, [], [], []);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldBe(
            $"No ReSharper cache generation for \"/repo/App.slnf\" was found under \"{CacheHome}\". "
            + "Nothing to drop, so the next inspect or cleanup builds the cache from cold anyway.");
    }

    [Fact]
    public void Format_NothingCached_SaysSoWithoutPromisingAnythingChanged()
    {
        CacheResetOutcome outcome = new(SolutionPath, CacheHome, [], [], []);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldBe(NothingFound);
    }

    [Fact]
    public void Format_EverythingFailedToDelete_DoesNotClaimTheNextCallIsCold()
    {
        // The cache is still there and still warm. Telling the caller to expect a slow rebuild would
        // send them to wait out a cold run that is not going to happen.
        CacheResetOutcome outcome = new(
            SolutionPath, CacheHome, [], [], [new CacheResetFailure("_App.123.00", "The process cannot access the file.")]);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldNotContain("rebuilds the cache from cold");
        result.ShouldBe(
            "Could not drop 1 generation(s):\n"
            + "  - _App.123.00: The process cannot access the file.\n"
            + "A generation that will not delete is usually one another jb still has open. Retry once it has "
            + "finished; this tool is safe to run again.");
    }

    [Fact]
    public void Format_AReasonSpanningLines_FlattensItOntoItsOneListItem()
    {
        // A filesystem reason is carried raw in the outcome; some of those messages span lines, and a
        // failure's list item must not spill into the report as body text.
        CacheResetOutcome outcome = new(
            SolutionPath, CacheHome, [], [], [new CacheResetFailure("_App.123.00", "The process\r\ncannot access the file.")]);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldContain("  - _App.123.00: The process cannot access the file.");
    }

    [Fact]
    public void Format_PartialSuccess_ReportsBothHalves()
    {
        CacheResetOutcome outcome = new(
            SolutionPath, CacheHome, ["_App.123.00"], [], [new CacheResetFailure("_App.123.01", "Access to the path is denied.")]);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldBe(
            $"Dropped 1 ReSharper cache generation(s) for \"{SolutionPath}\" under \"{CacheHome}\":\n"
            + "  - _App.123.00\n"
            + "Could not drop 1 generation(s):\n"
            + "  - _App.123.01: Access to the path is denied.\n"
            + "A generation that will not delete is usually one another jb still has open. Retry once it has "
            + "finished; this tool is safe to run again.\n"
            + NotFullyReset);
    }

    [Fact]
    public void Format_ForkDroppedAndPrimaryLeft_PromisesNoColdRebuild()
    {
        // The split that leaves jb the index the caller meant to discard: the fork went, and the primary
        // generation is still there to reopen.
        CacheResetOutcome outcome = new(
            SolutionPath, CacheHome, ["_App.123.01"], [], [new CacheResetFailure("_App.123.00", "Access to the path is denied.")]);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldBe(
            $"Dropped 1 ReSharper cache generation(s) for \"{SolutionPath}\" under \"{CacheHome}\":\n"
            + "  - _App.123.01\n"
            + "Could not drop 1 generation(s):\n"
            + "  - _App.123.00: Access to the path is denied.\n"
            + "A generation that will not delete is usually one another jb still has open. Retry once it has "
            + "finished; this tool is safe to run again.\n"
            + NotFullyReset);
    }

    [Fact]
    public void Format_PartialSuccessForARemovedCheckout_SaysNothingRebuildsThem()
    {
        // No checkout is at that path to run against, so a sentence about what the next call reopens would
        // be about a call nobody can make.
        CacheResetOutcome outcome = new(
            SolutionPath, CacheHome, ["_App.123.00"], [], [new CacheResetFailure("_App.123.01", "Access to the path is denied.")], false);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldBe(
            $"Dropped 1 ReSharper cache generation(s) for \"{SolutionPath}\" under \"{CacheHome}\":\n"
            + "  - _App.123.00\n"
            + "Could not drop 1 generation(s):\n"
            + "  - _App.123.01: Access to the path is denied.\n"
            + "A generation that will not delete is usually one another jb still has open. Retry once it has "
            + "finished; this tool is safe to run again.\n"
            + NothingRebuildsThis);
    }

    [Fact]
    public void Format_AGenerationLeftAlone_NamesItAndWhyItIsStillThere()
    {
        // A second checkout's cache, sharing the solution file name. A caller looking at the cache
        // home afterwards sees a directory that was not dropped, so the report has to account for it.
        CacheResetOutcome outcome = new(SolutionPath, CacheHome, ["_App.123.00"], [LiveNeighbour], []);

        string result = CacheResetFormatter.Format(outcome);

        // No reclaim hint follows, because there is nothing here to reclaim.
        result.ShouldBe(
            $"Dropped 1 ReSharper cache generation(s) for \"{SolutionPath}\" under \"{CacheHome}\":\n"
            + "  - _App.123.00\n"
            + LeftOneAlone + "\n"
            + "  - _App.999.00: last warmed for \"/repo2/App.sln\"\n"
            + "The next inspect or cleanup against this solution rebuilds the cache from cold, which can take minutes.");
    }

    [Fact]
    public void Format_AGenerationWarmedForAPathThatIsGone_SaysSoAndNamesTheReclaim()
    {
        // The case the attribution exists for. A directory name cannot say whose it is, because the
        // hash jb names it by is one-way, so without the recorded path this reads as another live checkout's
        // cache and is left alone for ever.
        CacheResetOutcome outcome = new(
            SolutionPath,
            CacheHome,
            [],
            [new LeftAloneGeneration("_App.999.00", LeftAloneAttribution.CheckoutGone, "/gone/App.sln")],
            []);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldBe(
            NothingFound + "\n"
                         + LeftOneAlone + "\n"
                         + "  - _App.999.00: last warmed for \"/gone/App.sln\", which no longer exists\n"
                         + ReclaimHint);
    }

    [Fact]
    public void Format_AGenerationWarmedBeforePathsWereRecorded_SaysThatRatherThanGuessing()
    {
        // A marker left by a build that recorded no path. The next clean run against that
        // generation rewrites it, so this shape is temporary and says nothing more than it can.
        CacheResetOutcome outcome = new(
            SolutionPath, CacheHome, [], [new LeftAloneGeneration("_App.999.00", LeftAloneAttribution.PathNotRecorded)], []);

        string result = CacheResetFormatter.Format(outcome);

        // The hint appears: this server cannot name the checkout, and the caller might.
        result.ShouldBe(
            NothingFound + "\n"
                         + LeftOneAlone + "\n"
                         + "  - _App.999.00: last warmed by a run that recorded no path\n"
                         + ReclaimHint);
    }

    [Fact]
    public void Format_AGenerationNoSuccessfulRunEverStamped_SaysThereIsNoRunOnRecord()
    {
        // A run killed at the cap, or a jb started outside this server's queue. Kept apart from the
        // shape above because that one fixes itself and this one does not.
        CacheResetOutcome outcome = new(
            SolutionPath, CacheHome, [], [new LeftAloneGeneration("_App.999.00", LeftAloneAttribution.NoRunOnRecord)], []);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldBe(
            NothingFound + "\n"
                         + LeftOneAlone + "\n"
                         + "  - _App.999.00: no successful run on record\n"
                         + ReclaimHint);
    }

    [Fact]
    public void Format_EveryNeighbourStillInUse_LeavesTheReclaimHintOut()
    {
        // Two live checkouts beside this one, which is the ordinary shared cache home. A cure
        // printed under every report is one that stops being read by the time it matters.
        CacheResetOutcome outcome = new(
            SolutionPath,
            CacheHome,
            [],
            [LiveNeighbour, new LeftAloneGeneration("_App.888.00", LeftAloneAttribution.CheckoutPresent, "/repo3/App.sln")],
            []);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldNotContain(ReclaimHint);
        result.ShouldEndWith("  - _App.888.00: last warmed for \"/repo3/App.sln\"");
    }

    [Fact]
    public void Format_OnlyAnotherCheckoutsGeneration_SaysNothingOfOursWasFoundRatherThanNothingAtAll()
    {
        // Nothing was deleted and the cache home is not empty. Reporting only the first half
        // would read as a tool that could not see what the caller can.
        CacheResetOutcome outcome = new(SolutionPath, CacheHome, [], [LiveNeighbour], []);

        string result = CacheResetFormatter.Format(outcome);

        result.ShouldBe(
            NothingFound + "\n"
                         + LeftOneAlone + "\n"
                         + "  - _App.999.00: last warmed for \"/repo2/App.sln\"");
    }
}