using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using Shouldly;
using Zphil.ReSharperCli.Services;
using Zphil.ReSharperCli.Tests.TestDoubles;
using Zphil.ReSharperCli.Tests.TestSupport;

namespace Zphil.ReSharperCli.Tests.Services;

/// <summary>
///     Pins the <see cref="FilePathList" /> members whose contract a table of examples cannot state.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="FilePathList.Split" /> builds a new list only from the first entry that needs splitting,
///         grafting the entries it walked past onto the front. That optimisation has to agree with the obvious
///         model (expand every entry, concatenate) for any arrangement, and an example test catches a
///         disagreement only if it guessed where the first split falls.
///     </para>
///     <para>
///         <see cref="FilePathList.ToIncludePattern" />, <see cref="FilePathList.LeavesDirectory" /> and
///         <see cref="FilePathList.ToCallerFilterIncludePattern" /> have to be total, and which strings a path API
///         refuses is what a generator finds and a reader does not.
///         <see cref="FilePathList.ThrowIfUnpassable" /> has to accept an entry or refuse it by name, whatever the
///         path APIs make of it.
///     </para>
///     <para>
///         Every fragment the splitting generators produce is relative, and the solution directory is a freshly
///         created empty one, so nothing an entry names can exist. That keeps the existing-file guard, which
///         keeps a real <c>Foo,Bar.cs</c> verbatim, out of the comparison, because it is a fact about the disk
///         rather than about the splitting rule under test. The totality generator is free of that constraint:
///         it names nothing that could exist either, and what it draws is aimed at the path APIs.
///     </para>
/// </remarks>
public sealed class FilePathListPropertyTests : IDisposable
{
    private readonly FakeEnvironment _environment = new();
    private readonly string _solutionDirectory;

    public FilePathListPropertyTests()
    {
        _solutionDirectory = _environment.CurrentDirectory;
    }

    public void Dispose()
    {
        _environment.Dispose();
    }

    [Property]
    public Property Split_AnyEntryArrangement_MatchesTheNaiveFragmentExpansion()
    {
        return Prop.ForAll(
            EntryList().ToArbitrary(),
            files =>
            {
                IReadOnlyList<string> split = FilePathList.Split(files, _solutionDirectory);

                split.ShouldBe(
                    NaiveExpansion(files),
                    $"Splitting [{string.Join(" | ", files)}] must agree with expanding every entry and "
                    + "concatenating. Where they differ, the copy-on-first-split has lost or duplicated an "
                    + "entry it walked past before the first split.");
            });
    }

    [Property]
    public Property Split_AnAlreadySplitList_IsReturnedAsItIs()
    {
        return Prop.ForAll(
            EntryList().ToArbitrary(),
            files =>
            {
                IReadOnlyList<string> split = FilePathList.Split(files, _solutionDirectory);

                IReadOnlyList<string> resplit = FilePathList.Split(split, _solutionDirectory);

                // The same list instance, not an equal copy. "Returns files itself when nothing needed
                // splitting" is the documented signal that a second pass changed nothing, and a caller that
                // normalizes twice must not pay a copy for the second.
                resplit.ShouldBeSameAs(
                    split,
                    $"[{string.Join(" | ", files)}] split to [{string.Join(" | ", split)}], in which no entry "
                    + "carries a delimiter left to act on, so splitting that must hand back the very list.");
            });
    }

    [Property]
    public Property ToIncludePattern_AnyEntryIncludingOnesThePathApisReject_NeverThrows()
    {
        return Prop.ForAll(
            HostileEntry().ToArbitrary(),
            entry =>
            {
                // An entry the path APIs refuse has to be left for the error that names it rather than crash the
                // call.
                Should.NotThrow(
                    () => FilePathList.ToIncludePattern(entry, _solutionDirectory),
                    $"An entry of {entry.Length} characters, \"{HostileStrings.Excerpt(entry)}\", must translate or be kept "
                    + "verbatim, never throw.");
            });
    }

    [Property]
    public Property LeavesDirectory_AnyEntryIncludingOnesThePathApisReject_NeverThrows()
    {
        return Prop.ForAll(
            HostileEntry().ToArbitrary(),
            entry =>
            {
                // It decides whether a cleanup is refused, and a throw would replace that answer with an
                // unexpected error naming no entry.
                Should.NotThrow(
                    () => FilePathList.LeavesDirectory(entry, _solutionDirectory),
                    $"An entry of {entry.Length} characters, \"{HostileStrings.Excerpt(entry)}\", must be judged inside or "
                    + "outside, never throw.");
            });
    }

    [Property]
    public Property ToCallerFilterIncludePattern_AnyEntryIncludingOnesThePathApisReject_NeverThrows()
    {
        return Prop.ForAll(
            HostileEntry().ToArbitrary(),
            entry =>
            {
                // ToFilterIncludePattern throws on an entry that does not resolve, so this holds only while such
                // an entry is never handed to it.
                Should.NotThrow(
                    () => FilePathList.ToCallerFilterIncludePattern(entry, _solutionDirectory),
                    $"An entry of {entry.Length} characters, \"{HostileStrings.Excerpt(entry)}\", must translate or be kept "
                    + "verbatim, never throw.");
            });
    }

    [Property]
    public Property ThrowIfUnpassable_AnySplitList_IsAcceptedExactlyWhenItsEntriesJoinBackWhole()
    {
        return Prop.ForAll(
            EntryListEndingInAnAwkwardOne().ToArbitrary(),
            files =>
            {
                IReadOnlyList<string> split = FilePathList.Split(files, _solutionDirectory);

                // Every entry drawn is relative, so its pattern is the entry itself.
                string joined = string.Join(";", split);
                bool carriedWhole = !joined.Contains('\0') && joined.Split(';').SequenceEqual(split);

                IsAccepted(split).ShouldBe(
                    carriedWhole,
                    $"[{string.Join(" | ", files)}] split to [{string.Join(" | ", split)}], which must be accepted "
                    + "exactly when jb, splitting the joined patterns at \";\", reads back the same entries and no "
                    + "NUL cuts them short.");
            });
    }

    [Property]
    public Property ThrowIfUnpassable_AnyEntryIncludingOnesThePathApisReject_RefusesOrAcceptsAndNothingElse()
    {
        Gen<(string Entry, bool ThroughCallersFilter)> cases = HostileEntry().SelectMany(
            _ => Gen.Elements(true, false),
            (entry, throughCallersFilter) => (entry, throughCallersFilter));

        return Prop.ForAll(
            cases.ToArbitrary(),
            drawn =>
            {
                // A refusal names the entry. Any other exception would reach the caller as an unexpected error
                // that names none.
                Should.NotThrow(
                    () => RefuseOrAccept(drawn.Entry, drawn.ThroughCallersFilter),
                    $"An entry of {drawn.Entry.Length} characters, \"{HostileStrings.Excerpt(drawn.Entry)}\", must be accepted "
                    + "or refused by name, never fail another way.");
            });

        void RefuseOrAccept(string entry, bool throughCallersFilter)
        {
            try
            {
                FilePathList.ThrowIfUnpassable([entry], _solutionDirectory, throughCallersFilter);
            }
            catch (UserErrorException)
            {
                // The refusal is one of the two answers allowed.
            }
        }
    }

    private bool IsAccepted(IReadOnlyList<string> entries)
    {
        try
        {
            FilePathList.ThrowIfUnpassable(entries, _solutionDirectory, false);
            return true;
        }
        catch (UserErrorException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Expands each entry independently and concatenates the results: the obvious implementation, written
    ///     for clarity rather than for the allocation the real one avoids.
    /// </summary>
    private static IReadOnlyList<string> NaiveExpansion(IReadOnlyList<string> files)
    {
        List<string> expanded = [];
        foreach (string entry in files) expanded.AddRange(ExpandEntry(entry));

        return expanded;
    }

    private static IReadOnlyList<string> ExpandEntry(string entry)
    {
        if (entry.IndexOfAny([';', ',']) < 0) return [entry];

        List<string> fragments = entry.Split(';', ',')
            .Select(fragment => fragment.Trim())
            .Where(fragment => fragment.Length > 0)
            .ToList();

        return fragments.Count > 0 ? fragments : [entry];
    }

    /// <summary>
    ///     Generates a <c>files</c> argument: a short list of entries, each either a lone path or several joined
    ///     the way the mistake this rescues arrives.
    /// </summary>
    private static Gen<IReadOnlyList<string>> EntryList()
    {
        return Gen.Choose(1, 5)
            .SelectMany(count => Entry().ListOf(count))
            .Select(entries => (IReadOnlyList<string>)entries.ToList());
    }

    /// <summary>
    ///     Generates an <see cref="EntryList" /> with one more entry: one the split leaves a <c>;</c> in, one that
    ///     holds a NUL, or a plain path.
    /// </summary>
    private static Gen<IReadOnlyList<string>> EntryListEndingInAnAwkwardOne()
    {
        return EntryList().SelectMany(
            _ => Gen.Elements(";", ",;,", "src/\0.cs", "src/*.cs\0.bak", "a\0;b", "src/A.cs"),
            (entries, last) => (IReadOnlyList<string>)[.. entries, last]);
    }

    /// <summary>
    ///     Generates one entry: a lone fragment, several fragments joined by a delimiter, or an awkward
    ///     arrangement.
    /// </summary>
    /// <remarks>
    ///     The awkward arrangements (an entry that is nothing but delimiters, empty fragments between two real
    ///     ones, leading and trailing delimiters) are unioned in rather than left for a lucky draw, because they
    ///     are where the "keep it verbatim" fallbacks live.
    /// </remarks>
    private static Gen<string> Entry()
    {
        Gen<List<string>> fragments = Gen.Choose(1, 4)
            .SelectMany(count => Fragment().ListOf(count));

        Gen<string> joined = fragments.SelectMany(
            _ => Gen.Elements(",", ";", ", ", " ; ", ",,"),
            (parts, separator) => string.Join(separator, parts));

        Gen<string> awkward = Fragment().SelectMany(
            _ => Gen.Elements(",{0}", "{0},", ",", ";", ",;,", " , ", "{0}, ,{0}"),
            (fragment, shape) => string.Format(shape, fragment));

        return Gen.OneOf(Fragment(), joined, awkward);
    }

    /// <summary>
    ///     Generates a relative path naming a file that cannot exist under a fresh temp directory.
    /// </summary>
    /// <remarks>
    ///     No <c>..</c> segment is ever generated, so no entry can resolve outside that directory and
    ///     accidentally find something.
    /// </remarks>
    private static Gen<string> Fragment()
    {
        Gen<List<string>> directories = Gen.Choose(0, 2)
            .SelectMany(directoryDepth => Name().ListOf(directoryDepth));

        return directories
            .SelectMany(_ => Name(), (path, name) => (Path: path, Name: name))
            .SelectMany(
                _ => Gen.Elements(".cs", ".razor", ""),
                (fragment, extension) =>
                    string.Concat(fragment.Path.Select(directory => directory + "/"))
                    + fragment.Name
                    + extension);
    }

    private static Gen<string> Name()
    {
        return Gen.Choose(1, 6)
            .SelectMany(length => Gen.Elements("abZ09_-".ToCharArray()).ListOf(length))
            .Select(characters => new string(characters.ToArray()));
    }

    /// <summary>
    ///     Generates anything a <c>files</c> entry can arrive as, aimed at the path APIs rather than at
    ///     <c>jb</c>.
    /// </summary>
    /// <remarks>
    ///     Arbitrary strings unioned with the shapes those APIs refuse or treat specially: an embedded null, a
    ///     lone surrogate, a bare device or UNC prefix, a drive-relative entry, a stream-qualified name, and
    ///     lengths on both sides of the operating system's path limit. No UNC host name is drawn: resolving one
    ///     would put a network round trip inside every case the property draws.
    /// </remarks>
    private Gen<string> HostileEntry()
    {
        var separator = Path.DirectorySeparatorChar.ToString();
        string[] corpus =
        [
            "",
            " ",
            "\t\r\n",
            "src/\0.cs",
            _solutionDirectory + separator + "\0.cs",
            "\ud800",
            "src/\u0001\u001f.cs",
            "C:",
            "C:foo",
            "/src/x",
            @"\\",
            @"\\?\",
            @"\\?\C:\x",
            @"\\.\C:\x",
            $"..{separator}..{separator}..{separator}A.cs",
            @"C:\foo:bar",
            new string('s', 300) + ".cs",
            $"~{separator}A.cs",
            new('a', 40_000),
            _solutionDirectory + separator + new string('a', 40_000)
        ];

        return HostileStrings.AnyOr(corpus);
    }
}