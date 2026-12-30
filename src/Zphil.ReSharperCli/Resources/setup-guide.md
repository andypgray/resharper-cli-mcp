# Running this server: setup, discovery, timeouts, and output limits

> Unofficial wrapper: not affiliated with or endorsed by JetBrains.

Read this when a call cannot find `jb` or the solution, times out, or comes back shortened. For what
ReSharper *enforces* — inspection severities, cleanup profiles, `.editorconfig` — read the
`resharper://guides/configuration` resource instead; the two guides do not overlap.

## Prerequisite: the ReSharper CLI

This server bundles no JetBrains software. It shells out to a `jb` you install yourself:

```bash
dotnet tool install -g JetBrains.ReSharper.GlobalTools
```

`jb` is located the first time the server needs it, by running `jb inspectcode --version` against up to two
candidates, in order:

1. `jb` on `PATH`,
2. `~/.dotnet/tools/jb` (`jb.exe` on Windows), tried only where the platform reports a home directory.

The second candidate matters because an MCP client starts this server as a child process that often does
*not* inherit your shell's `PATH` — a `jb` that works in your terminal can still be invisible here. At
`Debug` each candidate leaves a line with what it answered and how long it took, so one that fails before
a later one succeeds is accounted for rather than reading as an unexplained pause before the first call.
When every candidate fails, the error reports what each one said, and offers install guidance only when
none could be started. A probe still running at its 30-second cap, or one that runs and exits non-zero,
proves `jb` is installed; on a machine busy enough to lose that half-minute at startup the remedy is to
retry the call, not to install the tool again. Where the process tree of a probe still running at the cap
cannot be killed, the error says that a process it started may still be running. Reference:
<https://www.jetbrains.com/help/resharper/ReSharper_Command_Line_Tools.html>

Later calls reuse that answer while the `jb` files are unchanged. Each call compares the write time and size
of each candidate's file (the first `jb` on `PATH`, then `~/.dotnet/tools/jb` where that is a candidate) with
their values at the last probe, and probes again, in the order above, when one has changed.
`dotnet tool update -g JetBrains.ReSharper.GlobalTools` rewrites `~/.dotnet/tools/jb`, so where that file is
one of those compared, the next call probes again without a restart. It runs the updated build only where that
file is the `jb` that answers: a separate `jb` that comes first on `PATH` and still works is used as before.
An update of a `jb` that is not compared does not cause a probe. A call already queued or running when `jb`
was replaced keeps the version its probe reported, and so does the pre-warm such a call re-arms when it times
out.

## Which solution a call runs against

Resolved in this order:

1. the `solutionPath` argument (a relative path resolves against the server's working directory),
2. the `JB_SOLUTION_PATH` environment variable,
3. a single `.sln` or `.slnx` in the working directory — **top level only, no parent walk**.

Levels 1 and 2 are assertions, not hints: a path that does not exist is an error, never a fall-through to
the next level. Levels 1 and 2 also take a solution filter (`.slnf`): `jb` loads the projects the filter
lists, and the settings and the cache are those of the solution its `solution.path` names (see "A solution
filter you pass" below); discovery at level 3 never picks a filter. Level 3 fails when the directory holds zero or several solution files, and the error names
`JB_SOLUTION_PATH`. So a solution one directory below the server's working directory, or a directory
holding two `.sln` files, needs one of the first two levers — discovery will not find it on its own.

A server started inside its plugin's own directory takes neither level 3 nor a relative path at levels 1 and 2. A
host that follows the Agent Plugins specification, Codex among them, starts a plugin's server there rather than
in your project, and that directory holds a copy of this server's repository, solution included. The host names
it in `PLUGIN_ROOT`. While the working directory is that directory or one below it, a call that gives no
absolute path fails with an error that says so: pass the absolute path of the solution as `solutionPath` on
every call. Without an absolute `JB_SOLUTION_PATH`, the pre-warm that starts when a client connects has no
solution to warm there.

`jb` is probed again only when its files change, as described above. Everything else — the solution, its
settings file, and the cleanup profile that file declares — is resolved fresh on every call, so adding or
editing a `.sln.DotSettings` takes effect on the next call rather than after a client restart.

## Why the first call is slow, the timeout, and the queue

`resharper_inspect` and `resharper_cleanup` both run `jb` with `--no-build` against a ReSharper cache
directory — `~/.jb-cache` unless `JB_CACHE_HOME` overrides it. The first inspection or cleanup on a
solution populates that cache and can take minutes; later calls reuse it and finish several times faster,
though rarely in seconds. Both durations are properties of the machine and the solution (warm cost does not
track file count, and a larger solution can be the faster one warm), so time your own rather than
extrapolating from size.

Each `jb` run is capped at **10 minutes**, after which the process tree is killed and the call fails with a
timeout message. Where the tree cannot be killed, the call fails with an error that names the cap and says that
a process the run started may still be running, and the failed kill is logged as a warning. A cold run on a
large solution can genuinely need longer than the cap, and one killed at the cap has produced nothing.
`RESHARPER_MCP_TIMEOUT_SECS` moves that cap
(default `600`). It is named for this server rather than for `jb` because `jb` never learns of it: it arms a
kill timer here, unlike every `JB_` variable below, each of which becomes something `jb` is actually told.
Seconds rather than minutes so a cap can be pitched just above a run you have actually timed.

**The cap is this server's own, and nothing outside imposes it.** An MCP client's tool-call limit is
typically far longer — Claude Code's default is measured in hours — so a timeout here is always this
number rather than `jb` giving up or the client losing patience. Raise it for a solution that genuinely
needs longer. It stays bounded (a day at most) so that a `jb` which has truly hung cannot occupy an agent
indefinitely.

**Only one `jb` at a time may use a solution's cache**, so calls against one solution queue rather than
run together. This is not politeness: a second concurrent `jb` cannot open the warm cache, and instead of
waiting it silently forks a new, *empty* one — so both runs do cold-cache work, the slower one usually
past the timeout, and the fork is left behind taking up disk. Queueing costs a wait and nothing else. The
queue is shared by every client running this server, since it is the cache that is contended and not the
server process — but it reaches no further than that, and a `jb` you start yourself is outside it. See
*Running `jb` yourself, beside this server* below.

The queue, and every record the server keeps beside a cache, is filed under the solution's path and the
cache home's path as they are spelt, with case folded on Windows only. So name a shared cache home by one
path in every session. Reached through a link or a junction under a second name, one directory gets two
queues over one cache: two runs can overlap and fork it, a reset made under one name is not seen under the
other, and a cache marked warm under one name can be replaced by seeding under the other. Set
`JB_CACHE_HOME` to the same string in every session, or leave it unset in all of them.

**And this server runs one `jb` at a time, whatever the solutions.** A run is a whole-solution, multi-core
analysis however narrow the report is, so two of them share the machine rather than the work — the cache
lock cannot see that, because it queues by solution path and lets both through. Measured on
one machine on 2026-09-04: four cleanups issued a second apart against four solutions ran 367, 413, 476 and
616 seconds, where three of them were one-file cleanups that take 24 to 50 seconds alone and the slowest
crossed the 600-second default cap. In sequence, every one would have finished sooner. Calls are admitted in
arrival order, so a fan-out completes in the order it was issued. This wait has no cap of its own: the run
ahead is one of this server's own and is already ended by the run cap, so the wait is bounded by your own
fan-out rather than by a number that could fail the tail of it. A call serving it out reports
`waiting for this server's other jb run to finish (it runs one at a time)`. It reaches no further than the
process: another session's server, and a `jb` you start yourself, still run beside it.

So a call is bounded by its waits plus its run: this server's run ahead of it, then up to the cap for
another process's run on the same cache, then its own run. If the cache wait runs out the error says a run
against that solution is already going, and retrying shortly after is the right response. Both waits are
invisible when nothing else is running, which is the normal case.

**A run in flight reports itself every ten seconds**, as an MCP `notifications/progress` message against
the token the client sent with the call. The messages track the stages above, in order: the wait for this
server's own other run, then the wait for another run on the same cache, then the cache state `jb` opened (`cold (none on disk)`, `warm`, `stale`,
`part-built`, `seeded from a sibling checkout`), then a running count of files as `jb` analyses them.
Where the same tool has already finished a cold or seeded run of this solution, that clause names what it
cost — `cold (none on disk; the last cold run took 8 minutes 17 seconds)` — which is the other half of telling
a slow run from a stuck one. An inspection is compared only with inspections and a cleanup only with
cleanups, and a run through a solution filter quotes and records nothing, because it loads some of the
solution's projects and is no measure of a run that loads them all. A warm run quotes nothing: measured over 31 warm runs on two solutions, the last
warm run's duration predicted the next one's within a factor of two 9 times, because what a warm run costs
is set by how much source changed since the last one and nothing here observes that. Cold and seeded keep
their figure, where the claim is minutes against seconds and either answer tells you whether to wait. A
part-built cache records and quotes nothing either, since how much of the work one holds depends on where
the run that left it stopped, and `resharper_reset_cache` clears the figures along with the warm marker.
Every message sent once `jb` is running carries the elapsed time and the cap, so a call can be seen
approaching the cap rather than reported as having hit it. There is no percentage: `jb` announces no file
count up front and its analysis and inspection sweeps report different totals for the same solution, so
any bar would be measuring the cap rather than the work. `resharper_reset_cache` reports the same way
while it queues on that lock and goes quiet once it holds it — the deletes that follow take moments, and
it names no cap, because a reset spends none of the run budget.

Two things this does not do. It reaches only a client that sends a `progressToken` — one that does not
gets the same result and no notifications, with nothing to configure either way. And it does not extend
any timeout: a client that resets its own hang detection on progress will now wait on a `jb` that has
genuinely hung, so the server's cap becomes the thing that ends such a run. That cap names itself and
`RESHARPER_MCP_TIMEOUT_SECS` in the message it fails with.

A timeout with nothing else running is almost always the cold run. **Scoping an inspect retry with `files`
does not help**: `jb` analyses the whole solution whatever the report is narrowed to, so a one-file inspect
is no faster than a solution-wide one. Measured over eight days of ordinary use on two solutions on one
machine at 1.6.0, a scoped inspect ran to a median of 269 s (n=10) against 272 s solution-wide (n=27).

Cleanup is different once the cache is warm: every call pays to load the solution, or the part of it a
filter keeps (below), then its time grows with the number of files it rewrites. Measured over 100 warm
cleanups of one solution on one machine at 1.7.1, between 2026-10-05 and 2026-10-21, the median was 50 s for
one to three files, 105 s for 11 to 30 and 160 s for more than 30, and a cleanup of every file in the solution
took 779 s. When a warm cleanup hits the cap, narrow `files` to the files that changed, or split them across
several calls, before raising the cap. The timeout message says which case a run was in, and names the warm
cache when there was one.

### What a cleanup loads

A cleanup loads only what its files need. The server writes a solution filter (`.slnf`) holding the project
that owns each file and every project those reference, transitively, and runs `jb cleanupcode` against the
filter rather than the solution. Every type the files can see is still loaded from source, and each file is
compiled by no project but its owner, so the rewritten bytes are the same, and the load is smaller. Measured on one machine on 2026-10-30, a warm one-file cleanup of
a 25-project solution that loaded 4 projects through the filter took a median of 30 s, against 38 s for the
whole solution, over four alternating runs of each, with the same bytes written every time.

The filter is one file per solution and cache home, under the temp directory in
`Zphil.ReSharperCli/cleanup-filters/`, rewritten on each call with that call's projects. `jb` opens the cache
of the solution a filter names, so a filtered cleanup shares the solution's cache: it queues behind any other
run against the solution, and `resharper_reset_cache` drops what it built along with everything else. It
does not make that cache warm. Where no inspection or solution-wide cleanup has marked the cache, a filtered
cleanup leaves it unmarked: the next run against it reports it as `part-built`, or replaces it by seeding
where a same-named checkout has a warm cache to copy (see "Worktrees, clones, and copies of one
repository"), the pre-warm is not skipped on its account, and no other checkout is seeded from it. Where a
marker names the cache but the cleanup did not find it warm and leave it as it was, the cleanup takes the
name out of the marker, or deletes the marker, so no checkout is seeded from it either. A marker that can be
neither rewritten nor deleted, because another process holds it open, it is read-only, or the server is
denied access to it, keeps the name and can still offer the cache to checkouts on the `jb` build it records,
and the server logs a warning. Once the marker can be changed again, `resharper_reset_cache` drops the cache;
until then a reset leaves the cache whole and reports why.

A file's owner is the one project in the nearest directory above it that holds any, and the filter is used
only when that project is provably the only one compiling the file. Every project's `Compile` items are read
for that proof, and so are the owner's switches for default items. References and items are read from each
project file, its `.user` file, every `Directory.Build.props`, `Directory.Build.targets` and
`Directory.Packages.props` above it, every file those import, and the file a property names where the SDK
imports that property's value: `DirectoryBuildPropsPath`, `DirectoryBuildTargetsPath`,
`DirectoryPackagesPropsPath`, `BeforeMicrosoftNETSdkTargets`, `AfterMicrosoftNETSdkTargets`,
`AfterMicrosoftNetSdkProps`, `BeforeTargetFrameworkInferenceTargets`, `AfterTargetFrameworkInferenceTargets`,
and any property whose name starts with `CustomBefore` or `CustomAfter`. Such a file counts as one MSBuild may
not import, because the value can be replaced before the SDK reads it, or set after. A property that names one of
the SDK's own files by default, such as `LanguageTargets`, is not read this way. A path may use `$(MSBuildThisFileDirectory)`, `$(MSBuildProjectDirectory)`, `$(SolutionDir)`, and any
property the files read define in a `PropertyGroup`. Conditions are ignored, so a reference only some
configuration takes is loaded anyway, a property given two values names both, and a property set only under a
condition, in a file imported under one or by a path with several spellings, or in a file above the nearest of
its name, also names the spelling it has unset. A default the SDK would give the property there is not read.
`Configuration` and `Platform` are not read from the files alone: `jb` loads a project with the solution's
`Configuration` and `Platform` as MSBuild global properties, which override an assignment in a file (observed
2026-12-30 with `jb` 2026.3 on Windows), except in a project that names the property in `TreatAsLocalProperty`,
an attribute the filter does not read. A path that uses either where a file read sets it, with or without a
condition, directly, in a property function such as `$(Configuration.ToLowerInvariant())` or through another
property's value, also counts as one that needs MSBuild to evaluate it, and an `Import` with such a path and no
`Sdk` attribute loads the whole solution even under the NuGet package folder or the MSBuild toolset. An `Import`
with an `Sdk` attribute names a file of that SDK and is not read. A
path that uses a property set in the file of an import hook, in one entry of an `Import` that lists several
files, or in a file an `Import` names only where no file read before it defines a property in its path, counts as
one that needs MSBuild to evaluate it, because the property may hold such a default. So does a path that uses one
of the three directory properties where that directory's path holds `;`, `%` or `$(`. MSBuild may read `;` as a
separator and `%` as an escape, and which it does differs by property. The filter would read `$(` as the start of
a property, where MSBuild takes it as part of the name. A value a file assigns to `MSBuildProjectDirectory` or
`SolutionDir` is not read where that directory's path holds one of the three, and one a file assigns to
`MSBuildThisFileDirectory` is not read in any directory.
These files are read in the order MSBuild evaluates them: `Directory.Build.props`, `Directory.Packages.props`,
the project, its `.user` file, then `Directory.Build.targets`. The files one of them imports are read before the
next, except where an import's path uses a property that a later file defines or gives another value: the file
that value names is read after the later file. Where several directories above the project hold a file of one
name, those files are read together, nearest first, and then the files they import. A property counts as defined
wherever a path uses it, with two exceptions. An `Import` met before any file read defines its property is read
under the unset value too. A property whose value uses one that only a later file in that order defines is not
known, so a path that uses it counts as one that needs MSBuild to evaluate it, and so does the value itself where
the SDK imports what the property names.
The order inside one of those files and its imports, or among the files of one name, is not followed, so an
import or a value above the definition of the property it uses, in the same file, is read as if the property
were set. For a solution that relies on a property being unset there, set `RESHARPER_MCP_CLEANUP_FILTER=off`.
A `Compile` item with a wildcard counts as naming every file
under the directory before its first wildcard, and its `Exclude` is ignored. An import under the NuGet package
folder or the MSBuild toolset (`$(NuGetPackageRoot)`, `$(MSBuildExtensionsPath)`, `$(MSBuildToolsPath)`,
`$(MSBuildBinPath)`, `$(MSBuildSDKsPath)`, `$(VSToolsPath)`) is not followed, since neither holds a solution's
projects.
An import that is a `GetPathOfFileAbove` lookup of `Directory.Build.props` or `Directory.Build.targets`,
written in the project file or in a `Directory.Build.props`, `Directory.Build.targets` or
`Directory.Packages.props` above it, is not followed either, where both of its arguments are in single quotes
and the second is an absolute path to the project's directory or one above it, in the letter case the
project's path has, once `$(MSBuildThisFileDirectory)` and `$(MSBuildProjectDirectory)` are substituted, and
the directory a property there stands for has no `;`, `%` or `$(` in its path: the files such a lookup can find are
read already. A lookup of `Directory.Build.targets` qualifies only in a `Directory.Build.targets` file, since
anywhere else MSBuild evaluates the file it finds ahead of its usual place. Any other property in the second
argument, more uses of `$(MSBuildProjectDirectory)` there than the filter expands, a `;` in it, a relative
path, a directory name in another letter case, a backslash in it off Windows, a lookup with no second
argument, an argument without single quotes, a lookup kept in a property, a file name in another letter case,
anything written beside the lookup, and the same lookup in any other file count as an import that needs
MSBuild to evaluate it.

Where the solution is itself a `.slnf`, the server writes no filter of its own: the cleanup loads every
project that filter selects, whatever `files` names and whatever `RESHARPER_MCP_CLEANUP_FILTER` is set to.

Otherwise, a cleanup loads the whole solution when:

- `RESHARPER_MCP_CLEANUP_FILTER` is `off`,
- the path of the solution's directory holds `;`: through a filter a file reaches `jb` by its whole path,
  and `jb` reads `;` as the separator between `--include` patterns,
- the path of the solution's directory holds `*`, `?` or `[`, which the server counts as wildcard
  characters: through a filter a file reaches `jb` by its whole path, and the pattern could match a file the
  call did not name,
- off Windows, the path of the solution's directory or of a named file holds `\`: through a filter a file
  reaches `jb` by its whole path with each `\` written as `/`, which there is another path,
- any `files` entry is a wildcard,
- a file has no owning project, or its nearest project directory holds more than one,
- a file is not a `.cs` file under a `.csproj` or a `.vb` file under a `.vbproj`: a project's default
  `Compile` items name only its own language's files, and a `.razor`, `.cshtml` or `.xaml` file reaches
  compilation through items other than `Compile`, which are not read,
- a file's owner is not an SDK project, sets `EnableDefaultCompileItems` or `EnableDefaultItems` to anything
  but `true`, or has a `Compile Remove` or `Compile Update` that could name the file,
- another project could compile a file too: a `Compile Include` that could name it (a link, a shared
  project's `.projitems`, a glob), or a project in a directory above the owner's, whose default items could,
- any project imports a file from the NuGet package folder, which is not read and could declare a `Compile`
  item,
- the solution or a project file cannot be read, or one of the properties above whose value is read as an
  import names a relative path,
- a `Compile` item of any project needs MSBuild to evaluate it (a property none of those files defines,
  `Configuration` or `Platform`, or an item list) or names a path that does not resolve,
- a `ProjectReference` of a project the cleanup would load needs MSBuild to evaluate it (such a property, an
  item list or a wildcard) or names a path that does not resolve; the references of the other projects are not
  followed,
- an import in any project, other than an `Import` with an `Sdk` attribute, which is not read, needs MSBuild to
  evaluate it and is neither under the package folder or the toolset
  nor a `Directory.Build` lookup left unfollowed as described above, uses `Configuration` or `Platform` where
  a file read sets either, even under the package folder or the toolset, uses a property function of another
  property a file read sets or of one of the three directory properties, there too, uses a property
  that takes too many values or steps to expand, as one defined in terms of itself does, uses a property whose
  value uses one that only a later file defines, uses one of the three directory properties where that
  directory's path holds `;`, `%` or `$(`, or names a path that does not resolve, because a reference or item
  declared inside it could not be seen,
- the value of a property whose file the SDK imports uses a property that only a later file defines, for the
  same reason,
- a file read for any project sets a property that decides whether the SDK imports a `Directory.Build.props`,
  `Directory.Build.targets` or `Directory.Packages.props`, or which one: the switch
  (`ImportDirectoryBuildProps` and its counterparts), the SDK's private properties that rename or move the
  lookup (`_DirectoryBuildPropsFile`, `_DirectoryBuildPropsBasePath` and their counterparts), or
  `AlternateCommonProps`,
- a file read for any project redirects one of those imports (`DirectoryBuildPropsPath` and its counterparts)
  while a file of that name is above the project, because MSBuild may then not import the file that was read,
- an import in any project had one path when it was followed and has a second once a property set in a file
  read after it is known, where the first file was read as one MSBuild always imports; an import under a
  condition, or in a file MSBuild may not import, is read under both paths instead,
- the files' projects and their references are every project in the solution.

A file two projects compile is still cleaned as one of them sees it. Measured on 2026-11-14 with `jb`
2026.2.4.1 and 2026.3.0, `Built-in: Full Cleanup` removed a `using` that only the project linking the file
needed, under that project's own `#if`, whether or not the linking project was loaded. Build after cleaning a
linked or shared file, or clean it with a profile that leaves usings alone, such as `Built-in: Reformat Code`.

The result of a cleanup says when it may have rewritten such a file. For each `.cs` or `.vb` file the call
names that the run rewrote, or that could not be hashed before or after it, the server reads which of the
solution's projects in that language may compile the file: a project whose directory holds it, or one with a
`Compile Include` that could name it. Where two or more may,
the result carries a `NOTE` that says to build before relying on the result. The note sits above the list of
files, after the settings warning when there is one. It lists up to ten such files, each with up to two of its
projects, and counts the rest. The reading is made whether or not the cleanup went through a filter. For a
`.slnf` solution it covers the projects of the solution the filter names, and the note names that solution as
the one to build, since a build of the filter can leave out a project that compiles the file. The reading is
a superset: a project in a directory above that removes the file from its items is still counted, so the note
can list a file one project compiles. A wildcard entry and a file other than `.cs` or `.vb` are not checked,
and neither is a file with fewer than two such projects found while the solution or one of its projects in
that language could not be read in full. The note counts those entries when it has a file to list, and a
result with no note says nothing about them. A cleanup with `Built-in: Reformat Code` carries no note. A
cleanup stopped at the cap returns no result and so no note: its timeout message says to build before relying
on the files it reached.

With `RESHARPER_MCP_LOG_LEVEL=Information`, the log records each decision: the filter and how many of the
solution's projects it loads, or the reason the cleanup loaded the whole solution. A cleanup that loaded the
whole solution on a cold cache and was stopped at the cap names that reason in its timeout message. Where the
reason is a wildcard entry, one file, or files whose projects reach every project, the message also says what a
narrower call can load. Where it is the off switch, or a `;`, `*`, `?` or `[` in the path of the solution's
directory, the message says that scoping the next call will not help.
Where the solution or any of its projects could not be read in full, the message names the reason and says
nothing about scoping, even when the reason is a wildcard entry or one file, since a narrower call can meet the
same obstacle. For a `.slnf` solution, the log says that the cleanup loaded every project the filter selects,
and so does the timeout message of a cleanup stopped on a cold cache, which also says that scoping the next
call will not help.
A cleanup stopped on a warm cache gets the warm message above, whatever it loaded.

What a killed cold run does leave behind is a partly-built cache that a retry picks up rather than starting
over — though not from exactly where it stopped, because whatever was in flight when it was killed is
lost and gets redone. With a warm same-named
checkout in the cache home, the next call replaces that remnant with a copy of that one instead, which is
faster than resuming. Retrying therefore makes real progress, but a series of capped runs costs
appreciably more than one run allowed to finish; where a cold analysis simply takes longer than the cap,
raising `RESHARPER_MCP_TIMEOUT_SECS` is the fix and retrying is not. Your MCP
client may also enforce a tool-call timeout of its own and give up before the server's cap; raise that on
the client side too (for Claude Code, the `MCP_TOOL_TIMEOUT` environment variable, in milliseconds).

### The background pre-warm

To spend that cold run on idle time instead of yours, the server starts one speculative
`jb inspectcode` as soon as a client connects — long before the first tool call, usually. It targets
exactly the solution a call with no `solutionPath` would find, and does nothing at all when there is none,
so a server started somewhere without a solution simply never pre-warms. Nor does one with nowhere to put the
cache: no home directory, and `JB_CACHE_HOME` unset. Nothing about it is visible in a tool result.

It is never allowed to cost you anything **in this server process**: a tool call arriving mid-pre-warm
*cancels* it and takes the cache for itself, so the call waits for `jb` to be killed and reaped — a second
or two — rather than for the run to finish. That includes `resharper_reset_cache`, the member of the set
easiest to miss: it runs no `jb` of its own, yet it outranks the pass all the same — queueing would put
the call that deletes the cache behind the run busy building it. The precedence is process-wide rather
than per solution, so a call against one solution stands down a pre-warm of another: speculative work
loses to anything you are waiting on, whichever solution each is about. **A pre-warm in another server
process cannot be cancelled**, though, so a call there queues behind it exactly as it queues behind
another session's real call. That is the one case where pre-warming can make a first call slower than it
would have been.

What that costs was measured once in seven days of two sessions on one repository: a call queued 168
seconds behind the other session's pre-warm of the same solution, then ran warm in 54 seconds. The 168
seconds is not the price, though, and reading it that way is the trap. The pass was building the very cache
the call then ran warm on, so what the call paid over running cold itself was at most one warm run, less
whatever in-flight work a cancel would have thrown away. A cross-process stand-down would save that much,
once in 33 calls, and cost a polling protocol between server processes of possibly different versions —
which is why there is none.

**At most one pass runs at a time**, and a pass is skipped when a run by the same `jb` build against that
solution's cache succeeded within the last hour — a tool call counts, so working in a repo does not earn its
next session a redundant analysis. A run through a solution filter counts only where it found the cache
warm, since it loads some of the projects and leaves an unmarked cache unmarked. A run by another build does
not count, because `jb` rebuilds a cache
another build wrote. It is a full solution analysis when it does run (`--include` does not make `jb` do less
work), so set `RESHARPER_MCP_PREWARM=off` if you would rather not spend the CPU.

A pass is also **subject to the run cap** like any other `jb` run, and on a large cold solution running the
whole cap and being killed is the ordinary shape rather than a fault. The log says `Capped` for that, and
`Cancelled` for a pass that a tool call took the cache back from or that the server's shutdown ended. A cold
pass that was `Capped`, or `Cancelled` while its `jb` ran, usually leaves the generation part-built. Neither
ending stamps a marker for the solution's cache or removes one, so a cache that already had a marker is still
read by it. A pass can also be `Cancelled` before its analysis starts, as when the call arrives while the pass
is reading the state of the cache. `Skipped` means that the pass stood aside and did not try to start its
analysis. A pass whose process tree could not be killed at the cap is `Failed`. Nothing is reported to you in
any of these cases.

Exactly one thing arms another pass: **a tool call whose `jb` is killed at the run cap**. That is when
speculative work is worth most — the cache is usually part-built and you are reading the error rather than
waiting on `jb` — so the server spends the pause warming the solution that just timed out, unless a run warmed
that cache within the last hour. Nothing else re-arms it: not a timer, not each message, not a call that reached
the cap with a process tree that could not be killed, since its `jb` may still be running, and never a pre-warm
reacting to its own timeout. Recurrence only ever advances when you make another call.

One case it still cannot help, because the decision is made at connect time: a session that connects while
the cache is fresh, sits idle for hours, and only then makes its first call. The pass ran at connect, found
a recent successful run, and correctly skipped; by the time the call arrives the tree has moved on and the
call pays the cold cost anyway. Raising `RESHARPER_MCP_TIMEOUT_SECS` is the answer there.

**A solution filter you pass.** With `solutionPath` or `JB_SOLUTION_PATH` naming a `.slnf`, `jb` is run
against the filter and loads the projects it lists. A relative `files` entry resolves against the filter's
own directory. One that leaves it through `..` and comes back is passed as the path below it, and counts as
outside where it spells the directory in another case. Both tools refuse an entry with a `..` after a
wildcard, and a file with `;` in its name, which `jb` would read as two patterns. `jb` matches no `../` path
through a filter, so a
file outside that directory is handled by tool: `resharper_inspect` passes it as `**/` followed by its whole path, a pattern that also matches any
other loaded file whose path ends the same way, and `resharper_cleanup` refuses it, because it would rewrite
whatever matched. To clean such a file, pass the solution itself. The cache is that of the solution the
filter names: a run through the filter queues behind any other run against that solution, and
`resharper_reset_cache` given the filter drops that solution's cache. A filter that is no longer on disk
cannot be followed, so reclaim the cache by passing the solution's own path.

A run through a filter loads some of the solution's projects, so the server treats it as it treats a cleanup
through its own filter (see "What a cleanup loads"): the run does not make the cache warm, it quotes and
records no run cost, and it counts towards skipping the pre-warm only where it found the cache warm. With
`JB_SOLUTION_PATH` naming a filter, the pre-warm runs through the filter too. Over a cache that no run
against the solution itself has marked, it leaves the cache unmarked, so each server start pre-warms again
until an inspection or a solution-wide cleanup of the solution itself succeeds. The log says `Partial` for such
a pass, and `Warmed` for one that leaves the cache warm. Set `RESHARPER_MCP_PREWARM=off` to stop it.

### Worktrees, clones, and copies of one repository

`jb` keys a cache generation by the solution's **absolute path**, so a fresh `git worktree` — or a clone, or
a copied directory — starts cold no matter how much analysis of the same code already sits in the cache
home. It is also the case least likely to survive: a cold whole-solution run is the one that reaches the
cap, and the pre-warm cannot help, because it warms the solution the *server's* directory resolves while a
session in a worktree passes its own `solutionPath` on every call.

So when a call finds no cache generation for its solution — or only one with no marker, which is usually the
part-built remnant of runs that never finished or of runs through a solution filter — and a **same-named**
solution's last marked run recorded one, the server copies that generation under the name `jb` will look
for before starting the run.
Nothing needs configuring and nothing reports it.

**It is a trade, not a free win.** A copied cache carries the donor's absolute paths, so `jb` re-keys it on
the run that opens it, and that run also analyses whatever the donor's checkout never saw. The premium over
the warm run that follows is not a fixed cost: it grows with the donor's size and with how far the two
checkouts have drifted apart. What it buys is the difference between a cold analysis and a warm one. On a
solution large enough for cold to run past the cap, that difference is the whole result: a seeded run can
return where the same call was previously killed at the cap having produced nothing. On a small solution,
where a cold run finishes in a few minutes anyway, the premium can cost more than the rebuild it replaced.
It is aimed squarely at the first case.

It gives up at the first doubt, silently, and the call proceeds exactly as it would have: no donor recorded, a
donor a run currently holds, a copy that fails part way. It takes the same queue lock for the donor that it
holds for the target, so it does not read a cache that a run on that lock is writing. It never replaces a cache
with a marker beside it, and a marker means hands off. An inspection or a solution-wide cleanup of the solution
itself that succeeds leaves one, unless the marker could not be written; a run through a solution filter leaves
none where there was none, because it analysed the projects it loaded and no others. What seeding will replace
is a generation with no marker at all. That is usually the remnant of a first run that was killed, or of such a
run, which is otherwise the one thing that could block the copy it needs for ever. It can also be the work of a
run that finished and left no marker: a `jb` you started yourself, or a run whose marker could not be written.
Seeding replaces that too. In each case the whole copy is made and standing beside the old generation before
anything is deleted, so a copy that fails costs the copy and not the cache. Where the old generation cannot be
deleted whole, or the copy cannot be moved into its place, the copy is dropped, what is left of the old
generation stays, and the run is at worst a cold one. It does not run after a reset that is on record, because a
reset is a request for a cold rebuild and is honoured until an inspection or a solution-wide cleanup of the
solution itself succeeds. The record is a file in the cache home, so a reset is not honoured
where that record could not be written, which the log carries as a warning, or where it is there and cannot be
looked up: the next run may then be seeded. `jb` remains the judge of what it was handed: it validates a cache it
opens against its own format and rebuilds in place when it does not like it, so a copy it rejects costs the copy
and nothing more.

**The cache outlives the worktree.** Delete a `git worktree`, a clone or a copied directory and its
generation stays in the cache home, addressed by the hash of a path with nothing on it — nothing rebuilds it
and nothing reuses it. The server reclaims it on its own. When a client connects, before the pre-warm, it
reads the markers its successful runs left in the cache home and deletes the generations of every checkout it
can prove is gone, forks included, along with its own records of that path's runs. It does this once per
server process, runs no `jb` to do it, and reports through no tool result: at `Information` the log carries
one line per checkout reclaimed, naming the path, the generations dropped and any that would not delete. Set
`RESHARPER_MCP_CACHE_RECLAIM=off` to keep every such cache; the startup line names the switch's position as
`cache reclaim`.

**A missing solution file is not the proof.** An unmounted drive, a disconnected share and a directory the
server may not read all make a file that is there look absent, so absence is read from a directory listing
and never from a failed lookup. A checkout counts as gone only when all of this holds:

- its marker records a solution path, and the path is absolute on this operating system;
- the solution file and the directory that held it are both absent;
- the nearest directory above them that still exists can be listed and lists at least one entry;
- no spelling of the path, with every name compared without regard to case, reaches the first missing
  directory: `jb` hashes the lower-cased path, so on a case-sensitive filesystem a live checkout under
  `/src/Repo` shares a cache with a deleted one under `/src/repo`. Every directory on the way, under every
  spelling, has to be listable;
- the first missing directory is not where a removable volume mounts: one level below `/Volumes`, or one or
  two below `/media` or `/run/media`, where an unmount removes the mount point itself. Those three directories
  count too when one of them is the missing one;
- the run that last stamped its marker did so at least 24 hours ago. That run need not be the last one to
  succeed: like any run through a solution filter, a filtered cleanup can succeed without stamping the marker
  (see "What a cleanup loads").

An unmounted drive that leaves no surviving directory, an empty mount point, or a missing directory in one
of those three places has its caches left alone. Any other mount that removes its own mount point when it
goes, such as an automounted network share, reads as a deleted checkout once the 24 hours are up: its cache is
deleted, and the next run against it starts cold or seeded. Set `RESHARPER_MCP_CACHE_RECLAIM=off` where
checkouts live on one. The same rule keeps the cache of a checkout deleted from those levels of a mounted
volume, and `resharper_reset_cache` with its old path drops it. A solution file missing from a directory that
is still there is a moved or renamed solution, and is left alone too. The whole check is made again while
holding that path's queue lock, immediately before anything is deleted, and a path whose lock a run holds is
skipped rather than waited for.

Like the pre-warm, the reclaim is speculative: it does not start while a tool call is in flight, and a call
arriving part way stops it before the next generation. Whatever it did not finish — a generation that would
not delete, a sweep a call stood down — keeps its marker, and the next session's sweep finishes it. A
reclaimed cache is no longer there to seed a new worktree from, so the 24 hours is also how long a deleted
checkout's cache stays available as a donor.

**One limit: a cache home shared between machines or containers.** A marker written on another machine
records a path that may exist there and not here. A path another operating system wrote is not absolute here
and is left alone, but between two machines of one operating system, a path whose parent directory exists
here and which does not is read as gone: its cache is deleted, and that machine's next run against it starts
cold or seeded. Give each machine its own `JB_CACHE_HOME`, or set `RESHARPER_MCP_CACHE_RECLAIM=off` on the
ones that share.

**Another limit: two solution paths that share one cache.** `jb` names a cache from the solution's file
name and a 32-bit hash of its path, with the letters `A` to `Z` lower-cased. So two checkouts of a solution
with one file name can be given one cache: on Linux or macOS with a case-sensitive filesystem, paths that
differ only in the case of those letters, and on any system, paths whose hashes collide, which short
directory names can (as one directory in otherwise equal paths, `pr-42` and `pr-2p` hash alike, as do `v1`
and `to`). The server queues and keeps its records by path, so runs against the two paths do not wait for
each other and two at once fork the cache, a reset of one path drops the cache both use, and seeding for
one can replace the cache the other marked warm. The sweep protects a case variant, as the list above says.
It does not protect a collision: when one of two colliding checkouts is deleted, its cache is reclaimed
although the other still uses it. Each of these costs a run that starts cold or seeded; no source file is
involved. Rename one of the directories, or give each checkout its own `JB_CACHE_HOME`.

**What the sweep leaves, `resharper_reset_cache` still reclaims.** The sweep knows a path only through a
marker, so a generation no run ever marked, and one whose marker records no path, are never its to
delete; nor is anything it cannot prove gone. Call `resharper_reset_cache` with `solutionPath` set to the path
that checkout had, and it drops those generations exactly as it would for a live solution: the ownership proof
is the same hash of the same string, and the generations belonging to other checkouts are named in the report
and left where they are. A reclaim, by the tool or by the sweep, leaves no reset record, so a worktree created
at that path later is seeded from a warm sibling like any other new checkout.

That left-alone list is where you find the paths worth reclaiming next, because an entry names the path read
from its marker, where the run that last stamped it recorded its solution path —
`last warmed for "/repo/App.sln"`, or `, which no longer exists` where that path is gone. The recorded path is the only thing
that can turn a generation directory back into a checkout: `jb` names it by a hash, and the hash is one-way. Two
kinds of entry name no path. `last warmed by a run that recorded no path` is a marker from a release before this
one, which the next run to stamp it rewrites; `no successful run on record` is a generation no marker that could
be read names. Its marker may be there and unreadable, and is read again at the next reset. Otherwise nothing
here ever stamped it — a run killed at the cap, a run through a solution filter over a cache that was not yet
warm, a run whose marker could not be written, or a `jb` started outside this server's queue — or its marker
stopped naming it: a run through a solution filter that did not keep the cache warm, and a reset or a reclaim
that stopped part way, each take the name out of the marker or delete the marker, and a later run can stamp the
marker with another generation of the same solution. A generation with no marker stays that way until an
inspection or a solution-wide cleanup of its solution succeeds and names it. Both are reclaimed the same way as
any other, by naming the path if you know it.

Upgrading `jb` is the routine case of that rebuild — JetBrains ships roughly thirty stable releases a year —
so a generation the current build did not write is passed over as a donor, and one belonging to this
solution reads as `stale (cache written by jb 2026.2.0.2, this is 2026.2.1, and jb rebuilds it)` rather
than `warm`: the run about to start does cold-shaped work whatever the directory on disk suggests.

### Running `jb` yourself, beside this server

**The queue is a lock file in the cache home that this server's own callers take, and nothing else takes
it.** A `jb` you start yourself — from a terminal, a script, a CI step — never touches that file, and
pointing it at the same `JB_CACHE_HOME` does not enrol it. So your run and a call through here can reach
one solution's cache at the same moment, and from there `jb`'s own lock decides: the second to arrive forks
a new, *empty* generation rather than waiting for the first, which is the outcome the queue exists to
prevent. Both runs then do cold-cache work, and the fork is left behind taking up disk.

**Point a run of your own at its own `--caches-home` and it cannot collide.** There are things these tools
do not expose — an XML or HTML report, a sweep at a severity they do not offer, a probe of which settings
layer `jb` actually mounts — and running `jb` directly for those is reasonable. A separate cache home is a
separate set of generations, so nothing in it is contended and neither run can fork the other's. It costs
that run a cold cache of its own, which is the price of working outside the queue.

The complete itemised findings of a solution-wide run are no longer one of those things:
`resharper_inspect`'s `report=Markdown` writes them to a file from inside the queue. See "Output size"
below.

**A forked generation is a directory whose name ends `.01` or higher, beside the `.00`.**
`resharper_reset_cache` drops it with the rest, because a fork of one solution carries the same path hash
as the generation it forked from — run it with no `jb` live, your own included. Worth knowing too: a run
you start yourself stamps no warm marker, so its work is invisible to the pre-warm's freshness check and
to the seeding above. A checkout that only ever saw a `jb` of your own reads here as one no run has
finished.

### A server killed outright, and the `jb` it was running

The queue is a lock file, and the OS releases a dead holder's handle — but not the `jb` that holder
started. So a client that kills the server rather than shutting it down (replacing the tool binary during
an upgrade is the usual way) used to leave a `jb` running against a generation the next server would read
as free, and that next run forked. A shutdown the client asks for seldom has this problem: the server
cancels a speculative `jb` and waits a few seconds for it to let go before exiting. A `jb` that takes longer
can still be running then, and so can one whose pre-warm started just as the one before it was ending.

The server now binds each `jb` it starts to its own lifetime, with the strongest primitive the platform
offers — and they are not equivalent. On **Windows** a job object with `KILL_ON_JOB_CLOSE` covers `jb` and
everything `jb` starts, and it holds through a kill no code inside the process can intercept. On **Linux**
`setpriv --pdeathsig SIGKILL` covers `jb` itself but not a worker `jb` forks afterwards, and it needs
util-linux 2.33 or later. On **macOS** there is no equivalent, and the behaviour is unchanged. The startup
line names the one in force as `orphan guard` — `kill-on-job-close`, `parent-death-signal` or `none` — and
where it reads `none`, runs behave exactly as they did before. For a fork already on disk, the remedy is
the same as for any other: `resharper_reset_cache`.

## Phantom compilation errors, and resetting the cache

**The signature.** `resharper_inspect` reports `.CSharpErrors` issues — `Cannot resolve symbol 'Foo'`, and
knock-on "Ambiguous invocation" where an unresolved symbol was an argument — in files you did not edit,
naming symbols declared in a file you *did*. Often a whole cluster of them at once.

**The discriminator, and it is decisive: build the solution.** If the compiler and your tests are green,
those errors do not exist. ReSharper's solution-wide analysis keeps its own index in the cache, and that
index can miss invalidating the consumers of a declaration you reshaped. Once it is wrong it stays wrong:
re-running the inspection returns the identical set, scoping it with `files` returns the same, and nothing
you do in the editor clears it. Only a real compilation error survives the build test — fix that instead.

**The cure.** Call `resharper_reset_cache`. It deletes the solution's cache generation directories under
the cache home, and the next inspect or cleanup rebuilds the index from cold, as long as the server's record
of the reset holds (see "Worktrees, clones, and copies of one repository"). Where a generation will not
delete, usually because another `jb` still has it open, the report names it and promises no cold rebuild:
run the tool again once that run has finished. A very small `MAX_MCP_OUTPUT_TOKENS` can cut the report before
that name, and what is left still says that the reset completed. The tool takes the same queue lock
the analysis tools take, so it waits for a run in flight on that lock rather than deleting the cache
underneath it, and a run that starts meanwhile waits for the reset. Not every run is on that lock: a `jb`
started outside this server never is, nor is a run against another path that shares this cache (see "Another
limit" under "Worktrees, clones, and copies of one repository"), and where the cache home cannot be created or
the lock file's path or permissions are at fault, the reset goes ahead without the lock. The reset can then
delete a cache such a run is using. Any other failure to open the lock file reads as another process holding
it, so the reset waits, and fails if the file still will not open when the wait runs out. Two things it passes
by on purpose. A background pre-warm:
the reset cancels it and takes the generation once the killed `jb` has been reaped — a second or two, not
the minutes the pass had left. And this server's own run on *another* solution, since a reset spawns no
`jb` and its deletes take moments — charging it a place in that queue would put it behind minutes of
analysis it was never going to contend with. That cold rebuild costs minutes and can hit the run cap on a large
solution, so the call after a reset is the one most worth expecting to be slow — and the one most worth
raising `RESHARPER_MCP_TIMEOUT_SECS` for ahead of time.

It deletes only the generations named for this solution. `jb` names a generation directory with the
solution's file name and a hash of its **full path**, which this server reproduces, so a cache home shared by
two checkouts of one repository — or by two unrelated solutions with the same file name — is ordinary rather
than an obstacle: the generations carrying another hash are named in the report and left where they are, and a
hash matching nothing deletes nothing at all. Two paths that hash alike are the exception: they share one
cache, and a reset of either drops it for both. The solution file itself need not still be there, which is what lets the same
call reclaim the cache a deleted checkout left behind.

The stale index originates in the ReSharper CLI's incremental invalidation, not in this wrapper, so
nothing here can fix it — and `jb` exposes no cache-invalidation option of its own (`--caches-home` only
chooses *where* caches live), which is why the operation lives here at all.

**Before any of that, check the cheaper explanation: the checkout was never built.** A `--no-build`
solution model is not the cause for a solution's *own* projects — `jb` builds its model from source and
resolves declarations added since the last build without one. **Package references are the other half, and
`jb` does not restore them.** On a checkout whose packages have never been restored, every type coming from
a package is unresolved, so `.CSharpErrors` arrive in essentially every file at once — a fresh worktree
inspected before a build reported 13,990 of them among 17,971 findings. The index is not stale there; it is
correct about a reference that is genuinely absent. `dotnet restore` and a build are the whole cure, and a
reset is the wrong move: it drops the generation, blocks the seeding described under "Worktrees, clones,
and copies of one repository" — a reset on record is honoured until an inspection or a solution-wide cleanup
of the solution itself succeeds, which a run through a solution filter is not — and buys a cold rebuild on top
of the build that was needed anyway. Reach for `resharper_reset_cache` only once the build is green and an
inspect still reports the errors.

**Once the build is green, check the `jb` version.** A `jb` release reads the C# versions that existed when it
shipped, so a project using newer syntax gets `.CSharpErrors` the compiler does not report. Measured on
2026-11-14 over a net11.0 project that the .NET SDK 11.0.100 builds with no warnings, one file using each C# 15
form: `jb` 2026.2.4.1 reported nine — `; expected` and `Cannot resolve symbol` on a labeled `break` and
`continue`, a union's case types that "cannot be handled by a pattern", an extension indexer as a member "not
allowed in an extension block", and its use as indexing that cannot apply — and 2026.3.0 reported none. The
note names the `jb` version the server resolved. The cure is to update that `jb`, which for the global tool is
`dotnet tool update -g JetBrains.ReSharper.GlobalTools`. A reset does not help, because a cold index built by
the same `jb` misreads the same syntax.

## Output size: reduction, and truncation as a last resort

Responses are capped at the client's `MAX_MCP_OUTPUT_TOKENS` × 2.5 characters, or 25,000 characters when
that variable is unset or non-positive. The two analysis tools *degrade* rather than being cut: each
re-renders its result at progressively lower detail until it fits, then appends a `DETAIL REDUCED` note
naming the level it landed on and what that level gave up. (`resharper_reset_cache` has nothing to
degrade — its report is a line per cache generation.)

**The distinction that carries the meaning: a truncated result is an incomplete list of issues; a reduced
result is complete but less detailed.** Every issue and every file is still counted at every reduction
level, so a `DETAIL REDUCED` response is safe to conclude from — unlike a truncated one.

`resharper_inspect` steps down five levels:

1. **Full** — every issue on its own line with file, line, severity, rule, and message. What a scoped scan
   returns.
2. **High** — issues repeating a rule within a file collapse to one line carrying their line numbers and
   one example message (`` `NotAccessedPositionalProperty.Global` [WARNING] x30, lines 13-42 ``). This is
   where a solution-wide run usually lands. The count is exact. The line numbers are a locator: a run of
   consecutive lines is written as one range, and a group with more than twelve entries lists the first
   twelve and counts the rest as `(+N more)`. What it gives up is the individual message of each repeat,
   with one example standing for the group.
3. **Medium** — only the eight most-affected files are listed; the rest are counted.
4. **Low** — the per-file listing is replaced by a rollup of the top rules and the top files.
5. **Minimal** — one line: totals, severity counts, and the top rules.

**To land on one of those levels deliberately, pass `detail`.** It names the most detailed level the
response may use, and `Full` — the default — leaves the ladder to decide exactly as it always has. It caps
rather than pins: rendering starts at the level you name and still steps below it when the result does not
fit, so the mid-line chop the ladder exists to prevent stays prevented. The note says which of the two
happened — `Rendered at the requested detail level Low` for a level you asked for, `Output exceeded the
25,000 character limit. Reduced to Low` for one the budget forced — and on the first it drops the "narrow
the scan" remedy, because a caller that asked for less has already done that. The `jb` run is unaffected:
the same analysis runs and the same issues are parsed, and `detail` decides only how many of them the
response spells out. It will not make a call finish sooner.

**When you need every finding with its own message, pass `report=Markdown`.** It is off by default. Set it
and `resharper_inspect` writes the whole listing at Full detail to a file and names that file at the top of
its response, which still carries the summary the ladder produced. A very small `MAX_MCP_OUTPUT_TOKENS` can cut
the response before the end of that path, or before the note that the file could not be written. A file that was
written is in `resharper-cli-mcp-reports` under the system temp directory. The ladder and the report answer
different questions: the ladder is for a caller reading a verdict in the response, and a reduced verdict is safe
to conclude from;
the report is for working through findings one at a time, which the response cannot serve once the listing
is reduced, as a solution-wide run's usually is: the first level that fits the budget is the one returned,
and from High down a repeat's own message is gone. Markdown is the only format — `jb`
writes one report per run and this server needs the SARIF to build the summary, so XML, HTML or raw SARIF
would each cost a second full run of `jb`. The file is written under the system temp directory, in a
directory this server owns. No timer deletes it. The server tries to delete the reports there that are more
than 7 days old just before it writes a new one, whether or not that write then succeeds, so a report stays
until the next such attempt after that, and longer where the delete fails. A call whose inspection fails or
times out does not get as far as writing a report, so it deletes none.

The two compose, and neither subsumes the other: `detail` decides how much lands in the response, `report`
whether all of it also lands in a file. `detail=Minimal report=Markdown` surveys a legacy solution in a
single call — a one-line verdict in the response, every finding with its own message in the file — and the
response offers neither remedy, having already done both.

`resharper_cleanup` steps down the same ladder over its per-file statuses, collapsing them toward counts.
The cleanup itself always ran in full; only the report shrank. It has neither parameter: `jb cleanupcode`
writes no report of its own, and what the ladder reduces there is a status list of the files you supplied,
which you can already shorten by supplying fewer.

A `RESPONSE TRUNCATED` footer survives only as a last-resort backstop, for when even the smallest
rendering overflows the budget — a very small `MAX_MCP_OUTPUT_TOKENS`, essentially. It keeps room inside
the cap for the longest footer the response could get, one that counts all of it as omitted. The cut falls
in the rest of the cap, at the last line boundary there that keeps any text, or mid-line when there is none.
A mid-line cut that would fall between the two UTF-16 code units of a surrogate pair moves one back, so the
character they encode is omitted whole.
The footer states how much was dropped, and can be a few characters shorter than the room kept for it, so a
line that would just have fitted beside it can be cut. The cut takes text from the end of the response, so at
a budget that small it can reach the notes that lead it, the path of a written report among them. A budget
smaller than the footer itself returns the footer alone, which is then longer than the cap. If you see it, the
results above it are incomplete: re-run scoped with `files`, or raised to a higher `severity`, before
concluding anything about the remainder.

## Environment variables

Set these in the MCP client config's `env` block. They are read from the server process's own environment,
so a change takes effect once the client restarts the server. All are optional. The `JB_` ones each become
something `jb` itself is told; the `RESHARPER_MCP_` ones govern this server's own behaviour and never reach
`jb` at all.

| Variable | Effect |
|---|---|
| `JB_SOLUTION_PATH` | Solution to use when the working directory holds zero or several. The `solutionPath` argument overrides it per call. |
| `JB_SETTINGS_PATH` | Explicit `.DotSettings` file. It is passed to `jb` as `--settings`, which mounts it as a Custom layer above the solution's and every project's own settings, so its values win wherever both set one — use it only when that is the intent. Two files are the exception: a value that resolves to the path of the solution's own `{solution}.DotSettings`, or of the global `GlobalSettingsStorage.DotSettings`, adds no `--settings`, because `jb` mounts those two itself, where it always does. Every other file is passed, including one `jb` also finds itself: a project's own `{project}.csproj.DotSettings` named here outranks every other project's settings. A path that reaches either file through a symbolic link or a short (8.3) name is not recognised as that file and is passed like any other. A cleanup that names no `profile` reads its default from this file and, where this file declares none, from the settings file resolution reaches without the variable: the solution's `{solution}.DotSettings`, or the global file where the solution has none. Set but missing logs a warning and falls through to the next settings source rather than failing the call. |
| `JB_CACHE_HOME` | ReSharper cache directory (default `~/.jb-cache`). Sessions that share one name it by the same path. Where the platform reports no home directory there is no default: a tool call that has found `jb` and its solution fails with an error naming this variable until it is set. |
| `JB_EXTENSIONS` | Semicolon-separated ReSharper plugin IDs to load. |
| `JB_EXTENSION_SOURCE` | Custom NuGet source for those plugins. |
| `RESHARPER_MCP_TIMEOUT_SECS` | Cap in seconds on one `jb` run, and on the wait for one already in flight (default `600`). Clamped to 60…86,400; anything unreadable falls back to `600`. |
| `RESHARPER_MCP_PREWARM` | Set to `off` to stop the background pre-warm above. `false`, `0`, `no` and `disabled` do the same, in any letter case and with spaces around the value ignored; any other value, and unset, leaves it on. |
| `RESHARPER_MCP_CACHE_RECLAIM` | Set to `off` to keep the cache of every checkout that no longer exists, which the server otherwise deletes when a client connects — see "The cache outlives the worktree" above. The spellings that turn `RESHARPER_MCP_PREWARM` off turn this off too; any other value, and unset, leaves the reclaim on. |
| `RESHARPER_MCP_CLEANUP_FILTER` | Set to `off` to have every cleanup load the solution as it was given, with no solution filter of its files' projects written by the server — see "What a cleanup loads" above. The spellings that turn `RESHARPER_MCP_PREWARM` off turn this off too; any other value, and unset, leaves the filter on. |
| `RESHARPER_MCP_LOG_LEVEL` | Minimum level for the file log (default `Warning`). Accepts Serilog or Microsoft level names; anything unrecognised falls back to `Warning`. Set it to `Information` to record what each call did to the cache — see "Logs" below. |
| `MAX_MCP_OUTPUT_TOKENS` | Set by the MCP client, not by you — the output budget above. |
| `PLUGIN_ROOT` | Set by a plugin host, not by you — the plugin's own directory, where the server discovers no solution. See "Which solution a call runs against" above. |

## Logs

One daily-rolling file under `%LOCALAPPDATA%\Zphil.ReSharperCli\logs` on Windows, or the platform
equivalent elsewhere, keeping the last 31 files: a day on which nothing is logged writes none, so they can
span more than 31 days. The server creates the directory if it is missing; where the platform reports no
local application data folder, it writes no log file. `RESHARPER_MCP_LOG_LEVEL` chooses the level; the
default is `Warning`, which records unexpected failures only. An expected error — a missing `jb`, an undiscoverable
solution, a bad path, a non-zero `jb` exit — is returned to you in the tool result and is never written to
the log at any level.

Each entry opens with a line that reads
`[timestamp] [level] [session] [pid] [run] [source] message`; an exception's text follows on lines of its own,
which carry no columns. **Session** is `CLAUDE_CODE_SESSION_ID` when the client sets it, else a short random
id. It ties an entry to a client session, and one session can have more than one server process: a reconnect
starts a new one, and two can run at once. **Pid** is the id of the server process that wrote the entry, and
it is what separates the processes sharing the daily file. **Run** is a counter over one process, padded to
four digits: every tool call and every pre-warm pass gets one, and every entry that call or pass causes
carries it, so interleaved work can be read apart. Read it with the pid, because each process counts from
`0001`. An entry belonging to no run — startup, shutdown — reads `----`.

`Information` is what to raise the level to when a call was slower than expected. It carries what this server
did and nothing else: the MCP SDK's and .NET Hosting's own categories are held at `Warning`, and this server
emits its own startup, shutdown, and per-run lines in their place.

| Level | Carries |
|---|---|
| `Warning` (default) | Unexpected failures, plus the degradations that leave a promise unkept — a settings file named but missing, a run lock that could not be taken, a cache reset that could not be recorded. |
| `Information` | The startup fingerprint (version, pid, cache home, run cap, pre-warm on/off, cache reclaim on/off, orphan guard) · the config each call resolved and how it found its solution · one line as each `jb` run starts, naming its cache state and how long it queued · one as it ends, with its exit code and duration · every transplant decision, seeded or declined, with its reason · a notable wait for this server's own jb slot or for the cache lock · a pre-warm's start and outcome · a speculative pass stood down for a call · what a cache reset dropped · what a reclaim of a gone checkout's cache dropped. |
| `Debug` | The `jb` command line, with the value of `--source` (`JB_EXTENSION_SOURCE`) shown as `***` · one line per `jb` candidate probed, with what it answered and how long it took, including a candidate that failed before a later one succeeded · the tool-call envelope and argument shape · the detail level a response settled at, and whether it was truncated · cache generation sizes · warm-marker stamps · the declines and skips that cost nothing. |

A typical inspect costs about four `Information` lines, so a day at that level stays readable. Two of them
are the pair around the `jb` run, and the first of the pair is written *before* the run, because a `jb` run
is minutes of silence: a run with an opening line and no closing one is still going, or was killed, or could not
be started, or reached the cap with a process tree that could not be killed. The last two leave a warning in
place of the closing line. That is the log's answer after the fact. The progress notifications described above
are the answer during, for a
client that asks for them; the log is what remains for a client that did not, and for a session that has
ended. The line closing a run killed at the cap also names how many files `jb` had reached in the sweep it
was in, where the run counted any, and that is the only record of how much a capped run left behind in the
cache. The count comes from the progress an inspection reports and starts again when the inspection sweep
follows the analysis one, so the line carries none for a cleanup, for a pre-warm, for a call whose client
asked for no progress, or for a run stopped before the sweep it was in named a file.

Nothing is written to stdout, because that channel carries the MCP JSON-RPC stream and any stray write
would corrupt the protocol. The file is the server's only log. Nothing leaves the machine.
