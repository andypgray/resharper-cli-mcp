# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [1.10.0] - 2026-12-31

### Added

- `llms-install.md` gives the commands that install the server as a Codex plugin and update it, beside
  `codex mcp add`. Codex starts a plugin's server outside the project, so each call needs an absolute
  `solutionPath`.
- The results of `resharper_inspect` and `resharper_cleanup` open with a `WARNING:` when the settings file the
  default cleanup profile is read from exists and cannot be read. `jb` can finish a run without such a file: it
  exited 0 with none of the file's settings applied for one with merge conflict markers, a locked one and a link
  whose target is gone, and with the entry before the cut applied for one cut short (observed 2026-12-30 with `jb`
  2026.3.0). An inspection then reports under severities the file does not set, and nothing said so. A report file written
  with `report=Markdown` carries the warning too, and so it does for a `JB_SETTINGS_PATH` that names no file. A
  fault in a settings file only `jb` reads, such as a project's own `.DotSettings` that `JB_SETTINGS_PATH`
  does not name, is not reported.
- `resharper_cleanup` says to build first when it rewrote, or could not hash, a file more than one project may
  compile. `jb` cleans such a file as one project sees it, and `Built-in: Full Cleanup` can remove a `using`
  only another project needs (measured 2026-11-14 with `jb` 2026.2.4.1 and 2026.3.0). The result carries a
  `NOTE`, above its list of files, that lists up to ten such files, each with up to two of the projects that may compile it (one whose
  directory holds the file, or one with a `Compile Include` that could name it), and counts the rest. The
  reading covers named `.cs` and `.vb` files, with the cleanup filter on or off. Where the solution is a
  `.slnf`, it covers the solution the filter names, and the note names that solution as the one to build.
  Wildcard entries and files it could not read the projects of are counted in the note as not checked, and a
  result with no note says nothing about them. A cleanup with `Built-in: Reformat Code`, which leaves usings
  alone, carries no note. A cleanup stopped at the cap returns no result, so its timeout message says to build
  before relying on the files it reached.

### Changed

- A cleanup through a solution filter marks the solution's cache warm only where it already was. The filter
  loads the projects that own the files being cleaned and no others, yet the run left the same marker as a
  whole-solution analysis: the next inspection was reported as warm while doing most of a cold run's work,
  the pre-warm was skipped for an hour, and a new worktree could be seeded from a cache holding a few
  projects. Such a cache stays unmarked and reads as `part-built` until an inspection or a solution-wide
  cleanup of the solution itself succeeds, and a reset stays in force until then. Set `RESHARPER_MCP_CLEANUP_FILTER=off` to have the
  server write no filter, so that every call loads the solution as it was given.
- `resharper_cleanup` fails a call that passes no `profile` when the settings file it reads the default
  profile from exists and cannot be read: a file that is locked or denied, a link whose target is gone, or XML
  that does not parse (a `--` inside a comment is still tolerated). Such a call ran `Built-in: Full Cleanup`
  and led its result with a warning, after the files had been rewritten with the broadest built-in profile
  where the solution may have declared a narrower one. It fails before the cleanup starts, the error names the
  file and the fault, and no file is touched. Repair the file, or pass `profile`. A call that passes `profile` still
  runs, and so does `resharper_inspect`, each with the warning above. A file another process holds locked fails one call, and the
  next call reads it again.
- The server instructions and the Claude Desktop bundle's description no longer say that a cleanup never
  changes behavior. The instructions say to re-build where the result carries the note above.
- The server instructions fit in 1,000 bytes, down from the 1,200 they were held to. Codex keeps that much of
  the instructions of a server installed as a plugin and drops the rest, where the pointers to both guides are.
- Each log entry's opening line carries the id of the server process that wrote it, in a new column after the
  session id: `[timestamp] [level] [session] [pid] [run] [source] message`. One client session can have
  several server processes, one after another across a reconnect or two at once, and each numbers its runs
  from `0001`, so the session column did not separate them as the setup guide said. A script that reads the
  log by column position has one more column to pass.

### Fixed

- A server started inside its plugin's own directory no longer takes a solution it finds there. A host that
  follows the Agent Plugins specification, Codex among them, starts a plugin's server in that directory unless
  the plugin names one below it, and the directory holds a copy of this repository. A call that named no solution
  was resolved to the copy's `Zphil.ReSharperCli.slnx`, so its result described this server's code rather than
  the caller's, and the pre-warm analysed the copy. A call that gives no absolute path fails there, before `jb`
  runs on a solution, and the error says to pass one as `solutionPath`. This holds in the directory the host names
  in `PLUGIN_ROOT` and in every directory below it; a server started anywhere else is unaffected.
- The Codex plugin starts on a machine whose only .NET SDK is newer than 10. `dotnet dnx` runs under the nearest
  `global.json`, and the plugin's directory carries the one that pins this repository's build to SDK 10, so with
  only SDK 11 the launcher stopped at `A compatible .NET SDK was not found` (reproduced 2026-12-30 with SDK
  11.0.100). `mcp.json` now starts the server in the plugin's `launch` directory, whose own `global.json` accepts
  SDK 10.0.100 or later. A relative `JB_SETTINGS_PATH` or `JB_CACHE_HOME` resolves against that directory, so give
  the plugin absolute paths.
- The root `plugin.json` declares the release version. Codex reports that field for an installed plugin and
  reads a manifest without one as `1.0.0`, so every release was listed under that version.
- The reclaim of a deleted checkout's cache leaves alone a path on a removable volume that is not mounted.
  macOS removes `/Volumes/<name>` on unmount and Linux removes the mount point under `/media` or `/run/media`,
  so an unplugged drive listed exactly as a deleted checkout does, and its cache was deleted 24 hours after
  its last run. A path whose first missing directory is in one of those places is kept. A mount elsewhere that
  removes its own mount point still reads as gone; `RESHARPER_MCP_CACHE_RECLAIM=off` covers it.
- `resharper_reset_cache` withdraws the solution's warm marker before it deletes anything. The marker was
  cleared after the deletes, so a call cancelled while a delete was being retried, or a marker another process
  held open, left a partly deleted cache on record as warm, and a new worktree of the same solution could be
  seeded from it. A marker that cannot be deleted is emptied of the cache's name instead, and where it can be
  neither deleted nor emptied the reset deletes nothing and reports each generation with that reason.
- A `JB_SETTINGS_PATH` file that declares no cleanup profile no longer hides the one the solution declares.
  `resharper_cleanup` read its default profile from the `JB_SETTINGS_PATH` file alone, so pointing the variable
  at a file with no `SilentCleanupProfile` entry ran `Built-in: Full Cleanup` over a solution whose own
  `.DotSettings` named a narrower profile. Where the named file declares none, the default is read from the
  file settings resolution lands on without the variable: `{solution}.DotSettings`, else the global file.
  `jb` applies the named file together with the solution's settings, not in place of them.
- `resharper_cleanup` no longer fails before `jb` starts when a project of the solution declares a path that
  cannot be resolved, such as a `Compile` item holding `%00`. The cleanup filter reads that `Compile` item,
  `ProjectReference` or import as one it could not read, and loads the whole solution wherever it needed that
  reading. Such an item or reference hides nothing else the project declares from the build-first note.
- The timeout message of a `resharper_cleanup` that loaded the whole solution on a cold cache no longer says
  that scoping the next call with `files` will not help when it can. It names why the cleanup loaded the whole
  solution and, where the reason is a wildcard entry, one file, or files whose projects reach every project,
  what a narrower call can load. Where the solution or any of its projects could not be read in full, it names
  the reason alone. With `RESHARPER_MCP_CLEANUP_FILTER=off` the message names the switch and still says
  scoping will not help. With a `.slnf` as the solution, the log, and the message of a cleanup stopped on a cold
  cache, say that the cleanup loaded every project the filter selects, where they said it loaded the whole
  solution, and they say so with the switch off too. A warm run's message is unchanged. The Claude Desktop
  bundle's description no longer says that narrowing a cleanup leaves what is analysed unchanged.
- A `severity`, `detail` or `report` argument is read as one value name. A comma-separated list was read as a
  combination, so `severity: "Suggestion, Error"` ran at `Error` and could come back clean over a solution
  with warnings, and a signed number such as `+2` was accepted under a culture whose plus sign is not `+`.
  Both get the error that lists the valid values. A name still matches in any letter case.
- `RESHARPER_MCP_LOG_LEVEL` falls back to `Warning` for a number or a comma-separated list, as for any other
  value that is not a level name. `Debug,Error` selected `Fatal`, which dropped warnings and errors from the
  log, and `0` selected `Verbose`.
- The log file stays out of the working directory on a machine with no local application data folder. On
  Linux with no `~/.local/share`, as in a new container or CI account, the server created
  `Zphil.ReSharperCli/logs` inside the directory it was started in, which is usually the checkout. The log
  directory is created where the platform places it, and where the platform reports no such folder the
  server writes no log file.
- The ReSharper cache, the `~/.dotnet/tools/jb` lookup and the global settings file stay out of the working
  directory for an account whose home directory does not exist. The default cache directory became
  `.jb-cache` inside the directory the server was started in, and the other two could be looked up there.
  The paths are built from the home directory the platform names, whether or not it exists. Where the
  platform reports no home directory, the `~/.dotnet/tools/jb` candidate is not tried, and the global settings
  file is read only where its location does not depend on the home directory, which is `%APPDATA%` on Windows.
  With `JB_CACHE_HOME` unset as well, a tool call that has found `jb` and its solution fails with an error that
  names the variable; setting it to a directory cures that.
- The error for a call that timed out waiting for a solution's cache said the holder was another session. A
  `resharper_reset_cache` issued while this server's own inspect or cleanup of the same solution was still
  running got that message too. The error says which wait ran out: the one behind this server's own work, or
  the one on the cache's lock file, which will not open while another process holds it. Neither says that a
  `jb` run holds the cache, because a reset takes the same lock and runs none, and nor does the log line for a
  wait that ended in time.
- The log line for a run killed at the cap said `having reached 0 file(s)` when nothing had counted the
  run's files: a cleanup, a pre-warm, or a call whose client asked for no progress. That line ends
  `with no file count on record`, and the count, which is of the sweep `jb` was in, appears where that sweep
  had named a file.
- `resharper_reset_cache` no longer closes its report by promising a cold rebuild when it dropped some of the
  solution's cache generations and could not delete the rest. `jb` may reopen a generation that is still on
  disk, so the report says that one may be there, under the line that says to retry, and the log line for the
  reset says the same wherever a generation could not be deleted. For a checkout that no longer exists, that log
  line said the cache was reclaimed whatever had happened; it says so only when every generation went.
- The log entries for an unhandled exception and an unobserved task exception carry a source. They were
  written through the static logger and rendered with an empty source field, which the 1.5.0 entry said no
  line did.
- The setup guide, the README, `PRIVACY.md` and the `report` parameter's description said an inspection
  report is deleted once it is seven days old. No timer deletes one: the server tries to delete the reports
  more than seven days old just before it writes a new one, whether or not that write then succeeds, so the last
  ones written stay until then, and one that will not delete stays until a later attempt. All four say when the
  delete happens, and the 1.5.0 and 1.7.1 entries below are corrected to match.
- The setup guide and the registry manifest said every `JB_SETTINGS_PATH` file is passed to `jb` as
  `--settings` and mounted as a Custom layer. A value that resolves to the path of the solution's own
  `.DotSettings` or of the global settings file is not: `jb` mounts those itself, and the server adds no
  `--settings` for them. Every other file is passed, a project's own `.csproj.DotSettings` included. Both
  say so, and the README's row names the two exceptions.
- The setup guide said a solution's cache is never seeded after a reset. The reset is recorded in a file,
  and where that file could not be written or cannot be looked up, the next run may be seeded from another
  checkout. The guide says so.
- The setup guide said the `High` level keeps every line number, that a solution-wide inspection lands on
  `High` by construction, and that only `off` turns off the pre-warm, the cache reclaim and the cleanup
  filter. `High` lists the first twelve line entries of a group and counts the rest, a response is rendered
  at the first level that fits the output budget, and `false`, `0`, `no` and `disabled` turn each switch off
  as `off` does.
- A solution filter (`.slnf`) passed as `solutionPath` or `JB_SOLUTION_PATH` shares the cache of the solution
  it names. The server filed its queue lock and cache records under the filter's own path while `jb` opened
  the solution's cache, so a run through the filter did not queue with a run against the solution and the two
  could fork the cache, the cache state read `cold` over a warm cache, and `resharper_reset_cache` given the
  filter dropped nothing. Both now use the solution's lock and records, and a reset given the filter drops
  the solution's cache. A run through a filter loads some of the projects, so it marks the cache warm only
  where it already was, as a cleanup through the server's own filter does; with `JB_SOLUTION_PATH` naming a
  filter, the pre-warm over a cache not yet marked therefore runs at each server start until a run against
  the solution itself succeeds (`RESHARPER_MCP_PREWARM=off` stops it), and the log says `Partial` for such a
  pass in place of `Warmed`. A filter edited to name another
  solution while its call waits in the queue fails that call, which a retry cures. A `files` entry outside the
  directory of such a filter was passed to `jb` as a `../` path, which `jb` does not match through a filter, so
  the call failed as if the file were in no project. `resharper_inspect` passes it by its whole path, a pattern
  that also matches any other loaded file whose path ends the same way, and `resharper_cleanup` fails the call
  before `jb` runs, naming the files and the solution to pass instead. Through such a filter both tools also
  refuse an entry with a `..` after a wildcard, and a file with `;` in its name, which `jb` would read as two
  patterns.
- `resharper_cleanup` and `resharper_inspect` refuse a `files` entry that `jb` could not take as one pattern.
  `jb` reads `;` as the separator between `--include` patterns, and an entry that names a file on disk is
  passed whole, so a file named `A.cs;B.cs` reached `jb` as the `--include` a request for `A.cs` and `B.cs`
  sends: a cleanup of it asked `jb` to rewrite those two files, and the result reported on the one named. An
  entry holding a NUL character could be handed to process creation unchecked. Both calls fail before the
  inspection or the cleanup starts, and the error names the entry. Joined paths that name no such file are
  split as before, except absolute ones below a directory with `;` or `,` in its name, which the entry on such
  directories covers. An entry of nothing but separators that holds `;` is refused the same way. The
  `--include` argument is checked again where it is built, so a pattern that holds `;` for any other reason
  fails the call before `jb` runs.
- The server writes no solution filter for a cleanup of a solution whose directory has `;` in its path.
  Through that filter a file reaches `jb` by its whole path, and `jb` reads `;` as the separator between
  `--include` patterns, so it was given two patterns for one file. Such a cleanup loads the whole solution,
  as it does with `RESHARPER_MCP_CLEANUP_FILTER` off, and names each file relative to the solution's
  directory. The log, and the timeout message of a cleanup stopped on a cold cache, give that reason. A
  cleanup with the filter already off, or of a solution that is itself a solution filter, runs and reports
  as before.
- The server writes no solution filter for a cleanup of a solution whose directory has `*`, `?` or `[` in its
  path. Through that filter a file reaches `jb` by its whole path, and `jb` expands wildcards in an
  `--include` pattern, so the pattern could match a file the call did not name. The server counts `[` as a
  wildcard character there, as it does in a `files` entry. Such a cleanup loads the whole solution and names
  each file relative to the solution's directory. The log, and the timeout message of a cleanup stopped on a
  cold cache, give that reason, or the `;` where the path holds one as well. A cleanup with the filter already
  off, or of a solution that is itself a solution filter, loads the same projects as before and gives the same
  reason.
- A report file written by `resharper_inspect` no longer lists a `files` entry that named no file as scope it
  covered. The response already leads with a note naming such entries, but the report's `Scope` line listed
  every entry, above `No issues found.` where the rest was clean. The `Scope` line lists the other entries,
  and a `Named no file before the run` line names the ones the server found no file for when it checked. A
  line break inside an entry is written as `{CR}` or `{LF}`, so an entry stays on its header line.
- An absolute `files` entry is no longer split inside the name of a directory that holds `;` or `,`. An
  entry is split at those characters unless it names a file on disk, so for a solution below such a
  directory an absolute wildcard, or the absolute path of a file that does not exist, was cut in two inside
  the directory's name: a cleanup failed naming the first piece as a missing file, and an inspection sent
  `jb` the pieces as its patterns. Such an entry is kept whole. Unless it names a file on disk, both tools
  refuse it by name, before the inspection or the cleanup starts, where its path relative to the solution's
  directory still holds `;` or `,`, as that of several joined paths does, or may not name the same files, as
  with a `..` after a wildcard, a shared directory spelt in another letter case on Windows or macOS, or a name
  ending in a dot on Windows. Below such a directory, pass each path as an entry of its own. The `files`
  descriptions of both tools name the exception.
- An absolute `files` entry is checked as a file where the only `*`, `?` or `[` in it is not in the path `jb` is
  given, as with a `[` in the name of the solution's own directory. Such an entry was taken for a wildcard, so
  `resharper_cleanup` did not fail on one that named no file and could clean the other files of the call, and
  `resharper_inspect` did not name it as missing.
  `resharper_cleanup` also hashes such a file as it does any other it is given by name, so its result lists
  the file as `changed`, `unchanged` or `status unknown` where it listed `(pattern, not hashed)`.
- An absolute `files` entry is refused on a run against the solution where the path `jb` is given for it does
  not say what the entry says. `jb` is given such an entry relative to the solution's directory, and working
  that path out resolves the entry: `<solution directory>/Missing*/../**/*.cs` reached `jb` as `**/*.cs`, so a
  cleanup could rewrite every C# file the solution loads, and off Windows a file named `src\A.cs` reached it as
  `src/A.cs`, which is another file. Both tools refuse an absolute entry whose relative path holds a backslash
  off Windows, and one whose relative path still holds a wildcard where the entry has a `..` after a wildcard
  or would lose text after its first wildcard, as a name ending in a dot does on Windows. The call fails before
  the inspection or the cleanup starts, and the error names the entry and the path. A relative entry is passed
  as it is written, and an entry whose relative path holds no wildcard is still checked as the file it names.
  Both tools already refused such an entry through a solution filter.
- Off Windows, the server no longer writes a solution filter of its own for a cleanup of a file whose path
  holds a backslash. Through that filter a file reaches `jb` by its whole path with each `\` written as `/`.
  Off Windows a `\` is part of a name, so that pattern named another path: the cleanup missed the named file,
  or rewrote one at the other path where the solution loads one. A cleanup that names such a file by a
  relative path, or whose solution is in a directory with a `\` in its path, now loads the whole solution
  instead, at the cost of loading every project. An absolute entry whose path relative to the solution holds
  a `\` is refused, as above. A cleanup through a solution filter passed as the solution still loads the
  projects that filter selects.
- An absolute `files` entry that spells a directory it shares with the solution in another letter case is
  checked against the disk. On Windows and macOS the path `jb` is given is worked out without regard to case,
  and a directory there can keep `Team` and `team` apart: one marked case-sensitive on Windows, or any on a
  case-sensitive macOS volume. For a solution in `Team`, the absolute path of `team/A.cs` reached `jb` as
  `A.cs`, so a cleanup rewrote `Team/A.cs` and reported the named file unchanged, and an inspection reported on
  the wrong file. For each directory spelt differently, the server lists the directory above it and looks for
  a directory under both spellings. Where the listing holds one name that matches without regard to case or
  Unicode normalization and both spellings find a directory, they are one directory and the call runs as
  before. That is the case in a directory that is not case-sensitive, unless it holds the name in two
  normalization forms, as a Windows directory can. Otherwise the call fails before the inspection or the
  cleanup starts, and the error names the directory to respell. In .NET's invariant globalization mode the
  server cannot compare normalization forms, so the call also fails where the listing holds another name and
  that name or the directory's own is not ASCII. A solution filter passed as the solution is held to the
  same check for an entry at or below its directory.
- The cleanup filter reads a project's files closer to the way MSBuild does. Each of these differences could
  leave a referenced project out of the filter, to be resolved from build output that a stale build makes
  wrong, or use the filter for a file a second project compiles, and nothing said so. An `Import` that lists
  several files separated by semicolons is read as an import of each. A path written through
  `$(MSBuildThisFileDirectory)`, `$(MSBuildProjectDirectory)` or `$(SolutionDir)` counts as one that needs
  MSBuild to evaluate it where that directory's path holds `;` or `%`, because MSBuild reads either character as
  part of the name in one of them and as a separator or an escape in another, or `$(`, which the filter read as
  the start of a property. `ProjectReference` and `Compile`
  items are matched without regard to letter case. A property whose name starts with `CustomBefore` or
  `CustomAfter` is read as an import of its value, and so are `DirectoryPackagesPropsPath`,
  `AfterMicrosoftNetSdkProps`, `BeforeTargetFrameworkInferenceTargets` and
  `AfterTargetFrameworkInferenceTargets`. The file such a property names is read as one MSBuild may not import,
  since the value can be replaced before the SDK reads it, and a path that uses a property set in that file
  counts as one that needs MSBuild to evaluate it. An import whose property is first defined by a file read
  after it is read under the unset value as well. A path that uses a property whose value uses one that only a
  later file defines counts as one that needs MSBuild to evaluate it, and so does the value of a property the SDK
  imports where that value uses one. An import whose path does not finish expanding, as one that uses a property
  defined in terms of itself does not, loads the whole solution wherever the path starts.
  Two other layouts load the whole solution, because in each the filter read a property as set where MSBuild
  may leave it unset. One is a project that switches off, renames or moves the SDK's import of a
  `Directory.Build.props`, `Directory.Build.targets` or `Directory.Packages.props`, or that redirects it while a
  file of that name is above the project. The other is an import read as one MSBuild always takes, whose path
  gains a second spelling from a file read after the import was followed. `Directory.Build.props`,
  `Directory.Packages.props`, the project, its `.user` file and `Directory.Build.targets` are read in that order,
  which is MSBuild's. An import whose path uses a property that a later file sets is followed after that file is
  read, and the order inside one file and its imports is not followed. The setup guide states the order and its
  limits, and `RESHARPER_MCP_CLEANUP_FILTER=off` covers a solution that depends on them.
- A `jb` run whose call is already cancelled when the process runner is reached starts no process. A pre-warm
  stood down after its last check, while it read the cache state, started `jb` and killed it at once, and the
  call that stood it down waited for that kill before it could take the cache.
- A run stopped at the cap is reported as timed out when its caller cancels while the server waits for the
  `jb` process it started to exit after the kill. It was reported as cancelled: the log recorded a
  cancellation where the cap had fired, and the pre-warm that follows a timed-out call was not started.
- A `jb` run whose process tree cannot be killed, at the cap or when its call is cancelled, is reported as
  that. A cancelled call ends as cancelled, and a run at the cap fails with an error that names the cap and
  says the tree could not be killed, so a process it started may still be running. The failed kill is logged
  as a warning that names the command. The call failed with the kill's own error, which named neither the cap
  nor the cancellation, and the `jb` process the server started was not waited for. The wait covers that one
  process and none of the processes it started.
- The error for a `jb` that reported no version no longer gives the install command when a version probe
  was still running at its 30-second cap and its process tree could not be killed. That probe had started,
  so `jb` is installed, but it was read as a candidate that could not be started: with the other candidate
  missing, the error said `jb` was not found. The error says `jb` is installed, lists the failed kill under
  `Tried`, and says that a process the probe started may still be running.
- The cleanup filter no longer takes the value a project's files give `Configuration` or `Platform` as the
  whole reading of a path. `jb` loads a project with the solution's `Configuration` and `Platform` as MSBuild
  global properties, which override an assignment in a file (observed 2026-12-30 with `jb` 2026.3 on Windows,
  under `inspectcode` and `cleanupcode`) unless the project names the property in `TreatAsLocalProperty`, and
  where no assignment applies the SDK gives both a default. A reference such as
  `../$(Configuration)/B.csproj` could name a project the filter left out, to be resolved from build output
  that a stale build makes wrong. A path that uses either property where a file read sets it also counts as one
  that needs MSBuild to evaluate it, and the setup guide lists when such a path loads the whole solution. Other
  properties the SDK defaults are still read as unset where no assignment applies.
  An `Import` under the MSBuild toolset with no `Sdk` attribute is no longer passed over where its path uses a
  property function, such as `$(Configuration.ToLowerInvariant())`, of a property a file read sets or of a
  directory property: the value can hold a `;` and name a second file, so the whole solution loads.
- A response cut by the last-resort `RESPONSE TRUNCATED` backstop stays within the output budget, footer
  included. The cut was taken at the budget and the footer was added after it, so such a response ran over by
  up to the length of the footer and its hint. The cut leaves room for the footer, so it can fall earlier and
  the count of characters omitted can be larger. A budget smaller than the footer itself returns the footer
  alone, which is longer than the budget.
- A response cut by the `RESPONSE TRUNCATED` backstop does not end its kept text on half of a surrogate pair.
  A cut with no line boundary to fall on is taken at a count of UTF-16 code units, so it could land between
  the two that encode one character outside the Basic Multilingual Plane, an emoji for example, and keep the
  first. Such a cut moves one code unit back: the character is omitted whole, and the count of characters
  omitted includes both of its code units.
- The standard error quoted in the error for a failed `jb` run does not begin on half of a surrogate pair.
  The quote is the end of the standard error the server captured, cut at a count of UTF-16 code units, so it
  could begin between the two that encode one character outside the Basic Multilingual Plane and keep the
  second. Such a cut moves one code unit forward, and the quote begins after the pair.
- `resharper_inspect`'s one-line `Minimal` summary counts a rule once when its issues carry more than one
  severity. Such a rule was listed once per severity, ranked by each part of its count, and counted once per
  severity in `(+N rule(s) not listed)`. Its issues are summed under one entry. The `Low` rollup, which
  prints the severity beside each rule, still lists it once per severity.
- The cleanup filter leaves a `GetPathOfFileAbove` lookup of `Directory.Build.props` or
  `Directory.Build.targets` unfollowed only where the import shows that the lookup starts at the project's
  directory or one above it. Such an import, written in a project file or a `Directory.Build` file above it,
  was left unfollowed wherever it started, on the ground that the files above a project are read anyway. A
  lookup from a sibling directory returns a file that was never read, and a `ProjectReference` declared there
  was missing from the filter. The start is shown where the import's `Project` is the lookup alone, both of
  its arguments are in single quotes and the second is an absolute path to such a directory, in the letter
  case the project's path has, once `$(MSBuildThisFileDirectory)` and `$(MSBuildProjectDirectory)` are
  substituted. A relative start, a start through any other property, a start that holds a `;` or uses
  `$(MSBuildProjectDirectory)` more often than the filter expands, a lookup with no second argument, an
  argument without single quotes, a lookup kept in a property, a file or directory name in another letter case
  and anything written beside the lookup load the whole solution. So do a lookup of `Directory.Build.targets`
  written anywhere but a `Directory.Build.targets` file, which MSBuild evaluates ahead of its usual place,
  and, off Windows, a start that holds a backslash.
- The setup guide described a cache with no marker as the remnant of a run that did not finish or that went
  through a solution filter. It can also be the work of a run that finished: a `jb` started outside the server,
  or a run whose marker could not be written. The guide says so, and says that seeding replaces such a cache
  too. It also says that a pre-warm stopped at the cap, or cancelled, leaves a marker that was already there in
  place.

### Security

- The log no longer records the value of `JB_EXTENSION_SOURCE`. With `RESHARPER_MCP_LOG_LEVEL` at `Debug` or
  `Verbose`, the line that logs each `jb` command line wrote the feed URL as given, and a feed URL can carry a
  credential in its user-info, its query or its path. The line shows `--source=***`. Log files written before
  this change keep what they recorded until the sink deletes them, which it does once 31 newer daily files
  exist; deleting the log directory removes them at once.

## [1.9.0] - 2026-12-14

### Added

- The server deletes the ReSharper cache of a checkout that no longer exists. A deleted worktree or clone
  used to leave its cache generation in the cache home until `resharper_reset_cache` was called with the old
  solution path. When a client connects, the server reads the solution paths its successful runs recorded and
  removes the generations, forks included, of each checkout it can prove is gone.
  `RESHARPER_MCP_CACHE_RECLAIM=off` turns it off. A missing solution file is not the proof: the solution's
  directory must be absent, the nearest directory above it that still exists must list at least one entry, no
  spelling of the path that differs only in case may reach the missing directory, since `jb` gives such paths
  one cache, and the last successful run against the path must be at least 24 hours old.
  An unmounted drive, a disconnected share or an unreadable directory therefore leaves the cache alone. A
  generation whose run recorded no path is still reclaimed only by `resharper_reset_cache`. A cache home shared
  between machines can read another machine's checkout as gone, which costs that machine a cold or seeded
  run; the setup guide names the limit and the two ways round it.

### Fixed

- Seeding a new checkout's cache reads the donor's record again once it holds the donor's lock, and declines
  a donor that record no longer names. A donor chosen just before a cache reset took that lock could
  otherwise be copied after the reset had deleted part of it.

## [1.8.1] - 2026-11-15

### Changed

- The install docs name .NET 10 or later as the requirement. The package targets .NET 10 with
  `RollForward=Major`, so a machine with only a newer major runtime runs it on that one, and CI runs the test
  suite on .NET 11 as well as .NET 10.
- The README and `llms-install.md` name a limit of the Claude Code plugin. In a repository whose
  `global.json` pins an SDK older than .NET 10, `dotnet dnx` runs under that SDK, which has no `dnx` command,
  so the server does not start. The global tool, installed from a directory outside the repository, starts
  there.
- The file log keeps 31 daily files rather than 7. The limit counts files, not days: a day on which nothing
  is logged writes no file, so the files on disk can span more than 31 days.
- A failure writing a cleanup's solution filter is logged at `Warning`, with the filter's path and the
  exception. Before, only the tool result recorded it; that result is unchanged.

### Fixed

- The setup guide names the file as the server's only log. It said diagnostics also go to stderr, where the
  server has never written a line.
- The server no longer reads or watches `appsettings.json` and the host's other default settings files in
  the directory it is started from, which for an MCP client is the repository. The host starts with its
  defaults off, since the server reads none of that configuration. The watch was a recursive file watcher
  over that directory, and a burst of writes there could make it raise an unobserved
  `InvalidOperationException` ("Somebody else set the _disposable field"), which the log recorded as an
  error.
- The note on an inspect that reports compilation errors names a third cause: a `jb` older than the project's
  C# version reports the newer syntax as `.CSharpErrors` the compiler does not. The note names the `jb`
  version in use and gives updating it as the cure (`dotnet tool update -g JetBrains.ReSharper.GlobalTools`
  for the global tool), ahead of `resharper_reset_cache`, which cannot help there; the reset tool's
  description says the same. On a net11.0 project using C# 15, `jb` 2026.2.4.1 reported
  nine such errors and 2026.3.0 none (measured 2026-11-14).
- `resharper_cleanup` loads the whole solution when a file's directory does not prove which project compiles
  it: another project compiles it too (a linked file, a shared project, a glob, or a project in a directory
  above), its own project removes or updates it with a `Compile` item, turns default items off or is not an
  SDK project, the file is not a `.cs` file under a `.csproj` or a `.vb` file under a `.vbproj` (a `.razor`
  file reaches compilation through `Content` items, which are not read), or a project imports a file from the
  NuGet package folder. A filtered cleanup of such a file could load a project that does not compile it and
  rewrite nothing. The setup guide lists every case, and
  notes that a cleanup of a file two projects compile can still remove a `using` only one of them needs.

## [1.8.0] - 2026-10-31

### Added

- `resharper_cleanup` loads only the projects its files belong to and every project those reference, through a
  solution filter the server writes, rather than the whole solution. The rewritten bytes are the same, and the
  load is smaller: measured on one machine on 2026-10-30, a warm one-file cleanup of a 25-project solution that
  loaded 4 projects took a median of 30 s against 38 s for the whole solution, over four alternating runs of
  each. `RESHARPER_MCP_CLEANUP_FILTER=off` turns it off. A cleanup with a wildcard entry, a file no project
  owns, or a project reference or import that needs MSBuild to evaluate still loads the whole solution; the setup guide
  lists every such case.

### Fixed

- A solution filter (`.slnf`) given as `solutionPath` or `JB_SOLUTION_PATH` reads its settings file and
  declared cleanup profile from the solution its `solution.path` names, which is the solution whose settings
  `jb` mounts. It used to look for a `.slnf.DotSettings` that never exists, so cleanup fell back to
  `Built-in: Full Cleanup`, which strips named arguments. A filter that will not parse, or that names a
  solution that is not there, is now an error naming the file. Working-directory discovery still picks only a
  `.sln` or `.slnx`.

- The duration a run's progress and timeout messages quote for the last cold or seeded run comes from a run of
  the same tool. A cold cleanup's duration used to be quoted to a cold inspection and the other way round,
  though the two differ by minutes on the same solution. A cleanup through a solution filter records and
  quotes no duration, since the projects it loads change from call to call. Durations recorded by earlier
  versions are read as an inspection's.

- An inspection report's `Generated` line is written in the invariant culture, so it reads the same on every
  machine. Under th-TH it gave the year in the Buddhist calendar (2569 for 2026), and under da-DK and fi-FI it
  gave the time as `09.30.15`. The character counts in the detail-reduction and truncation notes and the
  timestamps in the diagnostic log are also written in the invariant culture. Under da-DK the notes gave the
  default 25,000-character limit as `25.000`.

## [1.7.2] - 2026-10-21

### Changed

- The `resharper_inspect` and `resharper_cleanup` descriptions name the work each tool does in the words a
  request uses: warnings, errors, suggestions and lint for inspect; formatting, code style and unused usings
  for cleanup. Claude Code loads tool schemas on demand and finds a tool by searching its name and
  description, so a request worded that way now reaches the right tool.

- `resharper_cleanup`'s description no longer says a call costs the same whatever the file count, and the
  README and the setup guide no longer say `files` never changes what a run costs. Every cleanup pays for the
  solution-wide analysis, and on a warm cache its time then grows with the files it rewrites. Measured over
  100 warm cleanups of one solution on one machine at 1.7.1, the median was 50 s for one to three files,
  105 s for 11 to 30 and 160 s for more than 30, and a cleanup of every file in the solution took 779 s. The
  one-call-per-task rule stands.

### Fixed

- A run killed at the cap on a warm cache was told that the cause was almost always a cold cache, that
  scoping the next call would not help, and that a retry would resume. A warm `resharper_inspect` is now
  told that its analysis outgrew the cap and that raising the cap is the fix. A warm `resharper_cleanup` is
  told that its time grows with the files it rewrites, to narrow or split `files` before raising the cap.
  A `resharper_cleanup` killed at the cap on any cache state is now told that files it reached before it was
  stopped may already have been rewritten. The cold-cache diagnosis is otherwise unchanged.

- A `resharper_cleanup` call that leaves out `files` is refused with
  `Missing required parameter "files" on "resharper_cleanup". Valid: files, profile, solutionPath.` Such a
  call failed with the MCP SDK's missing-parameter error, which the server logged as an unexpected failure.
  The check reads the tool's `required` list from the same input schema the unknown-key check reads, and runs
  after it, so a misspelt `file` is still named as the unknown key. `files: []` and `files: null` still get
  `At least one file must be specified.`

## [1.7.1] - 2026-10-05

### Changed

- `resharper_cleanup` labels a wildcard entry `(pattern, not hashed)` where 1.7.0 said
  `(pattern, not tracked)`. Next to a file path, `not tracked` read as git's untracked state. The summary's
  header counts `hashed file(s)`, the files the server compared before and after the run, and a wildcard is
  never one of them.

- The README opens with what the server adds over running `jb` from a shell, then states run times and
  their limits, and lists the MCP clients in one table of where the entry goes. The full entry for every
  client, now including Visual Studio, Rider and Junie, and the Codex CLI, is in `llms-install.md`. The
  Cursor and LM Studio install buttons are now shields.io badges. nuget.org renders images only from an
  allowlist of hosts, and it showed neither of the earlier button images on the package page.

### Fixed

- `PRIVACY.md` and the README's Privacy Policy said the diagnostic log was the only thing the server
  writes. It also writes the inspection reports that a `report` argument asks for, and tries to delete those
  more than seven days old just before it writes another. It also keeps bookkeeping files in ReSharper's cache
  directory, which record each solution's path, the `jb` build that ran it and how long its runs took. Both
  texts now name all three. Nothing leaves the machine, as before.

- The README and the setup guide said a reduced inspection result still names every file. From the
  `Medium` level down it names only the files with the most issues. Every issue and every file is still
  counted at every level, which is what the guide now says. The Claude Desktop bundle's description said
  runs after the first take tens of seconds. It now says they are several times faster, as the README does,
  because a warm run's time depends on the machine and the solution.

- An argument key that differs from a parameter name only in case is refused instead of dropped. The server
  refuses a `tools/call` argument whose key matches no parameter, and names the valid ones. It compared keys
  without regard to case, but the MCP SDK binds each argument by its exact name. So a key such as `Files`
  passed the check and was never bound. `resharper_cleanup` then failed with the SDK's missing-parameter
  error, which the server logged as an unexpected failure. `Severity` on `resharper_inspect` was ignored, and
  the run used the default. Keys must now match a parameter name exactly, and `Files` is refused with
  `Valid: files, profile, solutionPath.` A tool name in the wrong case now always gets the SDK's unknown-tool
  error, which reaches the client as a JSON-RPC error rather than a tool result, and the server no longer logs
  it as a tool failure.

- `resharper_cleanup`'s one-line summary no longer prints a zero count. The summary takes that form when a
  per-file list does not fit the output budget. A run given only wildcards read
  `(0 unchanged, 0 unknown, 2 pattern(s) not listed.)` there, and now reads `(2 pattern(s) not listed.)`. When
  cleanup changed every named file, the line now ends at the count. The forms that list files already left a
  zero count out.

- `resharper_cleanup` no longer counts a file it could not read as one it compared. A named file that another
  process held locked, or that was otherwise unreadable before or after the run, was counted in the total.
  Three such files reported `0 of 3 file(s) changed on disk` about files the server never compared. The count
  now covers only the files hashed both times. When wildcards or unreadable files leave it short of the entries
  given, the header says `hashed file(s)` where 1.7.0 said `named file(s)`. When no named file could be read,
  the header gives no count and says the server cannot tell whether `jb` changed them.

- The pre-warm now runs when the warm marker is under an hour old but names a different `jb` build. It
  checked only the marker's age, so after a `jb` update it skipped a cache that `jb` had to rebuild. The first
  call then paid for the rebuild. It now applies the build check that the cache-state line and the choice of
  seeding donor already use.

- A running server now notices a `jb` updated in place and reports the new build. The server ran
  `jb inspectcode --version` once per process. On a standard install, both places it looks for `jb` lead to
  the `dotnet tool` shim, which starts whichever build is installed. After
  `dotnet tool update -g JetBrains.ReSharper.GlobalTools`, a running server ran the new `jb` under the old
  version. Its cache-state line read `warm` while `jb` rebuilt the cache, and it recorded the old version
  against the cache the new build wrote. A server started later then read that cache as `stale` and recorded
  a warm run as the solution's cold duration. Each call now compares the write time and size of
  `~/.dotnet/tools/jb` and of the first `jb` on `PATH` with their values at the last probe, and probes again
  when either has changed. A call already queued when `jb` is replaced still records the build its own probe
  reported, so the call after it can report the cache as `stale` once.

- The server now keeps the output it read from `jb` when a process that `jb` started still holds that output
  open after `jb` exits. The server waits for that output until the call's time limit, and at the limit it
  dropped what it had already read. A failed run's error then quoted nothing that `jb` wrote to standard
  error. The `jb inspectcode --version` probe rejected a working `jb` as reporting no version. The call still
  waits until that limit, which is the run cap for a run and 30 seconds for the probe.

## [1.7.0] - 2026-09-08

### Added

- `resharper_reset_cache` reclaims the cache of a checkout that has been deleted. A cache generation is
  addressed by the hash of the solution's absolute path, so a removed worktree, clone or copied directory
  leaves one behind that nothing rebuilds and nothing reuses; passing that old path as `solutionPath` now
  drops it, where before the call failed because no file was there. The ownership proof is unchanged — the
  same hash of the same string — and generations belonging to other checkouts are still named and left where
  they are. A reclaim writes no cold-rebuild record, since there is no next run against that path to keep
  cold and the record would deny the seeding to a checkout created there later. `JB_SOLUTION_PATH` and
  working-directory discovery still require a file that exists, and so do `resharper_inspect` and
  `resharper_cleanup`.

### Changed

- `resharper_reset_cache` names the checkout each cache generation it left alone belongs to. A generation is
  named by a one-way hash of a solution path, so a report listing the ones it did not touch was listing
  directories nobody could act on. The warm marker now records the solution path its run was against, as a
  third line, and the report reads that back: `last warmed for "<path>"`, with `, which no longer exists`
  where the checkout is gone, followed by the call that reclaims it. A generation stamped by an earlier
  release reads as `last warmed by a run that recorded no path` until the next successful run against it
  rewrites the marker, and one no successful run ever stamped — a run killed at the cap, or a `jb` started
  outside this server's queue — reads as `no successful run on record`.

- A warm run's opening line, progress message and timeout message no longer quote what the last warm run
  took, and no warm figure is recorded. Measured over 31 warm runs on two solutions between 2026-08-22 and
  2026-08-28: the quoted figure correlated with the next run's actual duration at 0.02, landed within a
  factor of two 9 times in 31, and was out by a median of 119 s against a median actual of 78 s — the error
  is the size of the quantity. The cause is structural rather than tuning, since a warm run's cost is set by
  how much source changed since the last one and nothing here observes that; a running median over the same
  data was no better. Cold and seeded are unchanged, the gap there being minutes against seconds. A `warm`
  line an earlier release wrote into the cost record is left where it is and ignored.

- The setup guide records what a pre-warm running in *another* server process costs a call queued behind
  it, because the number on its own reads worse than it is. Measured once in seven days of two sessions on
  one repository: a call queued 168 s behind the other session's pre-warm of the same solution, then ran
  warm in 54 s. The pass was building the very cache the call then used, so what the call paid over running
  cold itself was at most that warm run, less whatever in-flight work a cancel would have thrown away —
  which is why there is no cross-process stand-down, only the in-process one that has always been there.

- `resharper_cleanup`'s description now states why one batched call is the rule: every call analyses the
  whole solution before it rewrites anything, whatever the file count. `resharper_inspect`'s `files`
  argument no longer describes itself as scoping the analysis, which it does not — it narrows the findings,
  and the analysis behind them stays solution-wide. Measured over eight days of ordinary use on two
  solutions on one machine at 1.6.0, a scoped inspect ran to a median of 269 s (n=10) against 272 s
  solution-wide (n=27), and a one-file cleanup to 102 s (n=14) against 113 s for ten files or more (n=19).
  The setup guide carries the same figures.

- The configuration guide now states the rule behind cleanup's silent reverts — a formatting choice no
  settings layer records is not protected — and adds line joining beside named arguments as its second
  worked instance. Measured 2026-09-07 against JetBrains Cleanup Code 2026.2.1 under `Built-in: Full
  Cleanup`: a hand-wrapped single-argument lambda call came back as one 123-character line, and setting
  `WRAP_LINES` to `False` did not prevent it, because that setting governs whether the formatter adds
  breaks at the margin rather than whether it keeps the ones already written. The join proved
  intermittent — four consecutive runs joined, twenty-one later ones across every settings combination
  tried did not — so the guide names no knob for it. The two levers that held in every run are documented
  instead: `// @formatter:off` … `// @formatter:on` around the region, and extracting the argument to a
  local so there is no break left to revert. The README carries the rule for readers.

### Fixed

- Calls against different solutions in one server process no longer run their `jb` processes side by side.
  A run is a whole-solution, multi-core analysis however narrow the report is, so two of them share the
  machine rather than the work — and the cross-process cache lock cannot see it, because two solutions are
  two cache generations and it lets both through. Measured on one machine on 2026-09-04: four cleanups
  issued a second apart against four solutions ran 367, 413, 476 and 616 seconds, where three were one-file
  cleanups that take 24 to 50 seconds alone and the slowest crossed the 600-second default cap. Calls are
  now admitted in arrival order, so a fan-out completes in the order it was issued, and the wait has no cap
  of its own — the run ahead is one of this server's own and is already ended by the run cap. A call
  serving that wait out reports it as `waiting for this server's other jb run to finish (it runs one at a
  time)`. Two limits: it reaches no further than the process, so another session's server and a `jb` you
  start yourself still run beside it; and `resharper_reset_cache` is deliberately outside it, since it
  spawns no `jb` at all.

- A `jb` that is installed but too slow to answer is no longer reported as one that is missing. Each
  candidate is probed with `jb inspectcode --version` under a 30-second cap, and a machine loaded enough —
  several large solutions analysed at once — can push a probe past it. The cause is contention rather than
  a broken candidate, so it tends to reach every candidate at once, and the install instructions that
  followed named a remedy that could not work. Any candidate that starts proves the tool is installed,
  whether it was killed at the cap or exited non-zero, so those instructions now appear only when no
  candidate could be started at all. A timed-out probe reports the cap it hit and that retrying is the
  remedy; one that ran and failed points at the probe command to run by hand. The cap is unchanged at 30
  seconds, and the setup guide states the same split.

- `resharper_inspect` now names a `files` entry that resolves to no file, instead of answering as though the
  whole scope had been inspected. It reports rather than fails: the tool is read-only, nothing was mutated,
  and a scoped run is measured to take about as long as a solution-wide one, so failing the call would charge
  a second full run for what a note gives away free. `jb`'s own behaviour when *every* entry misses has
  changed between releases; what no release reports is the partial case, where some entries match, `jb` exits
  0 with their findings, and says nothing about the rest. The note vouches for nothing beyond that: a path
  that does exist can still match nothing, because `jb` matches the files that belong to a project in the
  solution, and it says so.

- The note `resharper_inspect` leads with when it reports compilation errors now leads with the build, and
  makes the cache reset conditional on what the build says. Two things produce those errors and the cheaper
  one is much the commoner: a checkout that was never built, or whose packages were never restored, where
  every unresolved reference reports at once. The note used to spend most of itself on the other branch, a
  stale ReSharper index, and closed with the reset as an unconditional instruction — which on an unbuilt
  checkout drops the cache, blocks the seeding a sibling checkout would have provided, and buys a cold
  analysis on top of the build that was needed anyway. The reset's own cost is now stated where it is
  offered. `resharper_reset_cache`'s description carries the same gate, and the setup guide names the
  unrestored-package origin beside the stale-index one.

- `resharper_inspect` no longer appends a `DETAIL REDUCED` note to a run that found nothing. The listing
  is `No issues found.` at every detail level, so passing `detail` reduced nothing — but the note fired on
  the level rather than on the reduction, and told the caller that totals and the top rules were all that
  survived a listing that never existed, closing with an offer to write the findings to a file when there
  are none. Asking for a report on the same run still writes and names the file, without the claim that the
  response below it was shortened to fit a budget.

- `resharper_cleanup` no longer reports `0 of 0 file(s) changed on disk` when every `files` entry is a
  wildcard. A count is a measurement: the server hashes each named file before and after the run, and a
  pattern is expanded by `jb` against the solution model, so there is nothing to hash and nothing to
  count. An all-wildcard run now says so and confirms that `jb` cleaned what the patterns matched;
  a run mixing the two counts the named files and says the count is over those. A run of named files
  only reads exactly as it always has.

- A `files` entry longer than the operating system's path limit is now reported as naming no file,
  rather than failing the call with an error that names nothing. Every entry is resolved to decide
  whether it exists and translated into the relative spelling `jb`'s `--include` matches, and both
  steps already passed a string the path APIs refuse through to the validation that reports it — but
  only for an embedded null, which raises a different exception type from an over-long path. A call
  carrying one failed where the same call one character shorter reported the entry. Windows only: on
  Unix the same resolution is managed code with no length to fail on.

### Security

- The Dockerfile's two base images are pinned by digest, so a build of it resolves to the
  `mcr.microsoft.com/dotnet/sdk` and `dotnet/runtime` layers the pin names rather than to whatever the
  `10.0` tag points at that day. A digest goes stale silently, so `.github/dependabot.yml` gained a
  `docker` ecosystem entry that bumps both weekly — without it the pin would freeze the image on an
  unpatched base. This is the introspection image MCP directories build to read `tools/list`; the .NET
  global tool is packed and published without it.

## [1.6.0] - 2026-08-30

### Added

- An MCP Bundle (`.mcpb`) for Claude Desktop, attached to each release alongside the package. Claude
  Desktop installs local MCP servers from a bundle rather than from a config file: download it, double
  click it, and set Solution file to the `.sln` or `.slnx` to analyse, which is what tells the server
  where to look when it is started outside your repository. The bundle holds the server as a
  framework-dependent publish, 1.6 MB packed at 1.5.0, and still needs the .NET 10 runtime and the
  ReSharper Command Line Tools installed: a self-contained publish would carry the runtime to remove a
  prerequisite that installing `jb` already implies, since `jb` is itself a .NET global tool. The bundle
  ships with the same SLSA build provenance as the package, verifiable with `gh attestation verify`.

- A Privacy Policy section in the README, and a Retention section in `PRIVACY.md`. The README section
  states what the server collects (nothing), where the results go, and what the local log holds; the
  retention statement names the 7-file rolling window on its own rather than inside the paragraph about
  where logs live. `PRIVACY.md` now covers all three distribution channels, the new bundle included.

- The project icon in the three channels that render one. The NuGet package now sets `PackageIcon` and
  packs the 512 px render, which nuget.org draws in listings and serves as the page's `og:image`;
  `.mcp/server.json` declares an `icons` array pointing at the same renders in this repository, for the
  MCP registry and the directories that read it; and the server sends an icon in `serverInfo` on
  `initialize`, which clients supporting the 2025-11-25 icons specification display beside the server.
  None of the three substitutes for another — a NuGet icon reaches neither the registry nor a client's
  MCP UI. The handshake icon is the 128 px render embedded in the assembly and sent as a `data:` URI:
  this server speaks stdio, so it listens on no authority for a client to match a remote icon against,
  and it has no install path that survives a tool install, a `dnx` cache and a container image alike.
  It costs about 2.5 KB of base64 once per session and no network fetch.

- A Cline block in the README's "Other clients" section. Cline stores its servers in
  `cline_mcp_settings.json`, which its MCP Servers panel opens under Configure MCP Servers, and runs the
  same command with no arguments as every other client documented there. `llms-install.md` already
  carried the block; the README did not.

- A `.cursor-plugin/plugin.json`, the manifest Cursor reads. It names the project icon already committed
  in `assets/`, which is what a directory or marketplace listing renders. The icon cannot travel in the
  root `plugin.json`: the Agent Plugins schema that file declares sets `additionalProperties: false` and
  defines no `logo` property, so a logo there would make the manifest invalid against its own `$schema`.
  Cursor's schema defines one, taking a path relative to the repository root. The new manifest declares a
  `version` as well, and the release workflow now checks it against the tag, because cursor.directory
  imports a missing version as `1.0.0` rather than leaving it blank. Cursor reads the launcher from the
  root `mcp.json`, which is unchanged, and the Claude Code manifest under `.claude-plugin/` is untouched.

- A `--stdio` argument, for launchers that allocate a terminal. The server reads stdin being a terminal
  as "a person ran this at a prompt" and prints a short message instead of starting, which is right for
  a person and wrong for a harness that allocates a pseudo-terminal around the pipe it then speaks MCP
  over. Measured in a container whose stdin was a pseudo-terminal: the message, an exit code of 0 and no
  MCP output at all, so the run looks successful from outside while the handshake never happened.
  `--stdio` states the intent the terminal check reads wrongly, and the message now names it. Nothing
  changes for a client that starts the server over pipes, which is every client the README documents.

- A `Dockerfile` and a `glama.json` at the repository root. The image builds the server and speaks
  stdio, so a directory that introspects a server by running it can complete an MCP handshake and read
  `tools/list`, `resources/list` and `prompts/list`. It installs no JetBrains software: the ReSharper
  command-line tools are not redistributable, so `jb` is absent from the image and every tool call in it
  reports that. It is not a way to run the server against a solution — the global tool in the Quickstart
  is. `glama.json` names the repository's maintainer for the listing at glama.ai.

- An [Agent Plugins](https://agent-plugins.org) manifest pair at the repository root, `plugin.json` and
  `mcp.json`, so hosts that read that specification — Cursor among them — can install the server without
  hand-written configuration. The launcher names an exact version the way the Claude Code plugin's does,
  and the release workflow now checks that pin against the tag alongside the five version fields it
  already checked. The root `plugin.json` deliberately declares no `version`: the schema makes it
  optional, nothing installs from it, and a field nothing reads is a field that drifts. Claude Code
  users are unaffected — its own manifest under `.claude-plugin/` is unchanged, and the two live side
  by side.

- A `gemini-extension.json`, so the server installs as a [Gemini CLI](https://google-gemini.github.io/gemini-cli/)
  extension. Its launcher names the same exact package version the other manifests name, and both its
  fields join the set the release workflow checks against the tag. The extension name has to equal the
  repository directory name, which is why it reads `resharper-cli-mcp` rather than the shorter server
  key the configuration examples use.

- README setup for Visual Studio, Rider and Junie, and the Codex CLI, in a new "Other clients"
  section. Visual Studio reads an `.mcp.json` beside the solution, so a checked-in file registers the
  server for everyone working on it; Junie reads `~/.junie/mcp/mcp.json`, and Rider's AI Assistant
  takes the same JSON. JetBrains ships no MCP directory anywhere in its ecosystem, so for the IDEs
  this server's users are most likely to be running, the README is the whole route. The one-click row
  gains Visual Studio and LM Studio buttons beside the VS Code and Cursor ones.

- An `lhm.plugin.json`, the manifest a [LobeHub](https://lobehub.com) listing is published from. It
  records the three tools with their titles, hints and argument schemas, both guide resources and the
  `derive_style_guide` prompt, captured from the running server rather than transcribed. Its `version`
  is the listing's own and does not track the server's: the format carries no launcher, so there is no
  package version in it to keep in step with a release.

- An `llms-install.md` at the repository root: the install path written as a checklist, from the two
  `dotnet tool install` commands through a configuration block for Claude Code, VS Code, Cursor and
  Cline, to what to do when a call is slow. Point an agent at it and it can install and register the
  server without a human reading the README first. It is also the file the Cline marketplace requires
  by that exact name. The README keeps the short version and now links it.

- The MCP registry manifest declares the nine environment variables the server reads, each with the
  description the README carries, and links the project website. Directories that render a server's
  configuration surface had nothing to render before, so a reader arriving from one had no way to see
  that the cache directory or the run cap could be moved without opening the README. Nothing about
  running the server changes: the file is published by `mcp-publisher`, so the additions reach the
  registry with the next release rather than immediately.

### Changed

- The Claude Code plugin launches an exact server version rather than whatever NuGet holds at the
  time. Its `dotnet dnx` argument now names `Zphil.ReSharperCli@<version>`, so the marketplace commit
  a user installs determines the server code that runs; two installs of one commit, weeks apart, no
  longer execute different builds. The plugin manifest's own `version` moves with it, because Claude
  Code ships an installed plugin an update only when that field changes — pinning the launcher alone
  would have stranded every existing install on its install-time version. Run
  `claude plugin update resharper-cli-mcp@resharper-cli-mcp` to pick up a newer server. Both fields
  are release-time version sites now, checked against the tag before anything reaches NuGet.

### Fixed

- Progress notifications now carry counters that increase in the order the notifications were written.
  The counter was assigned before the send, and the send was started without being awaited, so two
  notifications milliseconds apart could race for the transport and arrive with their numbers
  transposed. MCP asks one thing of `progress`: that it increase, so a client enforcing that was
  within its rights to reject or mis-render the pair. A client that renders the message text and
  ignores the counter, which is the common case today, saw nothing wrong. Each notification is now
  numbered inside the send that carries it, and one send finishes before the next starts. The
  ten-second heartbeat behind them emits one beat at a time as well: .NET's timer does not serialize
  its own callbacks, so a loaded machine could run two at once and report a run's elapsed time going
  backwards.

- `resharper_inspect` no longer fails a whole run over a single malformed file path in `jb`'s report.
  A SARIF result whose `file://` URI the runtime cannot parse — a malformed host, an embedded null —
  raised an error that reached the caller as a fault in this server, discarding every issue the run had
  found after the minutes it took to find them. Such a URI is now passed through as written, the same
  way a plain path already was, and the result is reported alongside the rest.

## [1.5.0] - 2026-08-26

### Added

- MCP progress notifications from `resharper_inspect` and `resharper_cleanup`. A run in flight reports
  itself every ten seconds: the wait for another run on the same cache, then the cache state `jb` opened,
  then a running count of the files it has analysed, each message carrying the elapsed time and the run cap.
  A caller can now see a run approaching the cap and raise `RESHARPER_MCP_TIMEOUT_SECS` before the call
  fails. Both the ten-second beat and the per-file count come off one timer, so a cold run that names 1,332
  files sends about fifty notifications rather than 1,332, and the interior gaps in `jb`'s own output —
  measured at up to 42 seconds mid-stream — are covered by the same mechanism. Notifications reach only a
  client that sends a `progressToken`; one that does not gets an unchanged result, and the parameter stays
  out of the advertised tool schema. There is no percentage: `jb` announces no file count up front and its
  two sweeps report different totals for one solution, so a bar would be measuring the cap rather than the
  work. The background pre-warm reports nothing, having no caller to report to.

- `resharper_reset_cache` reports its queue wait as MCP progress. A reset takes the same per-solution run
  lock a `jb` run does, so it can queue behind another session's analysis for up to the full wait budget —
  and until now it did so silently, since a reset spawns no `jb` to stream. It now sends the same
  ten-second heartbeat the analysis tools send while queued, reading `cache reset on App.slnx: waiting for
  another run on this solution's ReSharper cache — 2 minutes 3 seconds`, and goes quiet once it holds the
  lock, because the deletes take moments and a beat past that point would describe a wait that had ended.
  The messages name no run cap, since a reset spends none of the run budget. Notifications reach only a
  client that sends a `progressToken`; the tool's schema, its result, and its log line are unchanged.

- A run's progress lines and its timeout message can name what the last comparable run of this solution
  cost. The heartbeat says how long a run has been going against the cap, but nothing said how long
  this solution usually takes — the other half of telling slow from stuck. A `jb` run that exits
  cleanly now records its duration in a sidecar beside the warm marker, keyed by the cache state it
  started from — `cold`, `seeded`, or `warm` — because one remembered number would lie: a single
  measured solution ran 497 seconds cold, 456 seeded, and 39 warm. Where a figure is recorded, the
  cache-state clause carries it — `cold (none on disk; the last cold run took 8 minutes 17 seconds)` —
  on both the opening log line and the progress messages sent while `jb` loads the solution, and the
  timeout message adds `The last cold run of this solution took 8 minutes 17 seconds.` beside the
  advice it already gives. Queue time is excluded from the recorded duration; a run against a
  part-built cache records and quotes nothing, since two resumptions of differently killed runs are not
  comparable; a freshly seeded checkout quotes nothing until a run of its own finishes; and
  `resharper_reset_cache` clears the record along with the warm marker. With no figure recorded, every
  line reads byte-for-byte as it did.

- The warm marker records the `jb` build that wrote it, and a cache another build wrote reads as `stale`
  rather than `warm`. Measured across the 2026.2.0.2 → 2026.2.1 patch bump, on a static tree and a fresh
  cache home: the old build's cold run took 116 seconds, the new build's first run over that same
  generation took 220, and its immediate second run took 64 — `jb` gets no warm-run value from an earlier
  build's cache and does cold-shaped work rebuilding it in place, while the cache-state line promised a
  minute. The line now reads `stale (cache written by jb 2026.2.0.2, this is 2026.2.1, and jb rebuilds it)`,
  the recorded-cost quote switches to the cold figure for the same reason, and a sibling checkout whose
  cache an earlier build wrote is passed over as a seeding donor. A marker written before this release
  names no build and reads as stale until the next clean run rewrites it. JetBrains ships roughly thirty
  stable releases a year, so an upgrade is routine rather than rare.

- A `report` argument on `resharper_inspect`. Set it to `Markdown` and the complete itemised findings are
  written to a file, which the response names above the summary it already returned. This is the way to get
  every finding with its own message out of a solution-wide run: such a run always exceeds the output budget,
  and the rendering that fits collapses issues repeating a rule within a file to one example. It is off by
  default, and markdown is the only format — `jb` writes one report per run and this server needs the SARIF
  to build the summary, so XML, HTML or raw SARIF would each cost a second full run. The file lands under the
  system temp directory, in a directory the server owns, and once it is more than 7 days old the server tries to
  delete it just before writing another.

- A `detail` argument on `resharper_inspect`, naming the most detailed level its response may use — `Full`
  down to a one-line `Minimal`. Until now the only way to reach the rollup was to overflow the output
  budget and let the ladder fall into it. It caps rather than pins: rendering starts at the level named and
  still steps below it when the result does not fit, so nothing is chopped mid-line, and the
  `DETAIL REDUCED` note says which of the two happened. A level that was asked for no longer suggests
  narrowing the scan, since the caller has just done that. The `jb` run is unaffected — the same analysis,
  the same issues, fewer of them spelt out — and `Full`, the default, leaves every existing response
  byte-for-byte as it was. Pairs with `report`: `detail=Minimal report=Markdown` gives a one-line verdict
  in the response and every finding in the file.

- The file log records what each call did to the ReSharper cache. At `Information`, a `jb` run is bracketed by
  two lines: one as it starts, naming whether the cache was warm, cold, part-built or dropped by a reset and
  how long the run queued behind another, and one as it ends, with the exit code and the duration. Cache
  transplants state whether they seeded and why not when they declined, and a seeded run reports the donor's
  size and how long the copy took. A cache reset says what it dropped. A pre-warm names how its pass ended —
  `Warmed`, `Failed`, `Capped` for one killed at the run cap, `Cancelled` for one a tool call took the cache
  generation back from, and `Skipped` only when no `jb` started at all. Raise the level with
  `RESHARPER_MCP_LOG_LEVEL=Information`; the default stays `Warning`.
- A startup line naming the version, process id, cache home, resolved run cap and pre-warm setting, so the
  configuration a server is actually running under can be read rather than inferred.
- A `run` column: a four-digit counter over one process, carried by every line one tool call or one pre-warm
  pass causes. Concurrent work shares the daily log file, and this is what reads it apart. Lines belonging to
  no run — startup, shutdown — show `----`.
- One `Debug` line per `jb` candidate probed during discovery, naming the candidate, what it answered and how
  long the probe took. A candidate that fails before a later one succeeds left no trace at any level: the
  common case is `jb` missing from the `PATH` an MCP client hands its child, so discovery falls through to
  `~/.dotnet/tools`, and the probe that failed first escapes before the process lines are written. Its cost
  reached the reader only as an unexplained delay ahead of the first call.
- A README badge naming the latest stable ReSharper command-line tools release the daily contract check
  verified. The check publishes the version it tested as Shields endpoint JSON on a workflow-owned `badges`
  branch — green when the run held on every runner, red naming the version that did not — and a dispatch
  that pins a version or opts into prereleases leaves the badge alone.

### Changed

- The timeout message no longer promises that a retry "resumes rather than starting over" without evidence.
  A run killed having analysed forty files and one killed at 1,200 read identically before; the message now
  names the count when it has one, and keeps the general wording when it does not. The log line for a run
  killed at the cap carries the same count.
- The pre-warm's outcome moved from `Debug` to `Information`, pairing with the start it already logged. At
  `Information` a log previously showed pre-warms beginning and never ending.
- `ModelContextProtocol` and `Microsoft.Hosting` are held at `Warning`, so `Information` carries what this
  server did rather than framework chatter. The per-request timing the MCP SDK used to supply is replaced by
  this server's own run lines.
- Every log line now carries the class that wrote it. Most previously came from a static logger that bypassed
  the logging pipeline and rendered with an empty source field.
- The README opens with the cache lifecycle the server runs over `jb` (the run queue, checkout seeding, the
  background pre-warm, cache reset, and output sizing) before installation, and drops the detail the
  `resharper://guides/setup` and `resharper://guides/configuration` resources already carry.
- The README and the setup guide no longer claim warm runs "finish in seconds", which no measured run
  supported. Cache durations are stated as properties of the machine and the solution (cold takes minutes,
  warm is several times faster, and warm cost does not track file count), with the guidance to time your own
  solution rather than extrapolate from its size. The seeded-cache premium is likewise stated as a cost that
  grows with the donor's size and the checkouts' drift, not as a number.

### Fixed

- A server killed outright — as happens when the tool binary is replaced under a running session — no longer
  strands the `jb` it had going. A stranded `jb` keeps the ReSharper cache generation open after the OS has
  released the dead server's queue lock, so the next run reads the queue as free, starts anyway, and `jb`
  forks a second empty generation rather than waiting: that run does cold-cache work, and the fork stays on
  disk and is counted in the cache from then on. A shutdown the client asks for was never affected — the
  server already waits for a speculative `jb` to let go before exiting. Each platform now gets the strongest
  primitive it offers, and they are not equivalent. On Windows a job object with `KILL_ON_JOB_CLOSE` covers
  `jb` and everything `jb` starts, and holds through a kill no in-process handler can intercept. On Linux
  `setpriv --pdeathsig SIGKILL` covers `jb` itself but not a worker it forks afterwards, and needs util-linux
  2.33 or later. macOS has no equivalent and keeps the previous behaviour, as does any machine where the
  primitive cannot be set up. The startup line names the guarantee in force as `orphan guard`, and
  `resharper_reset_cache` still clears a fork already on disk.

## [1.4.0] - 2026-08-16

### Changed

- Seeding a fresh checkout's cache from a warm copy of the same repository now also fires where the
  checkout holds the **part-built remnant of a run that never finished** — until now the deliberate rule
  was that any existing generation is left alone, and in the field that rule meant the feature never fired
  at all. The shape is circular: the first run on a new checkout is exactly the one long enough to hit the
  cap, and the moment it is killed it leaves a stunted cache behind; from then on there is a generation
  there, so every later call declines to seed and resumes the stunted one instead. A reset was no remedy
  either, since it records that the next run is meant to be cold. What separates a cache worth keeping from
  those leftovers is the marker every successful run leaves beside its generation: **a marker means hands
  off** — any marker, including the empty form older versions wrote — and no marker at all means no run
  against that path ever finished. Nothing is deleted until the whole copy has been made and is standing
  beside the remnant, so a copy that fails or is cancelled leaves the remnant exactly where it was and the
  run resumes it as before. `resharper_reset_cache` is unchanged and still outranks all of this: a reset is
  a request for a cold rebuild, and it is honoured until a run against that solution succeeds. One bounded
  residual: a checkout analysed only by `jb` directly, never through this server, has no marker for the
  server to read, so its cache reads as leftovers and can be replaced by a copy — costing one re-key, once.
  Measured on a real remnant: a 21 MB generation left by a run killed two days earlier was replaced by a
  277 MB copy of the warm checkout beside it, and the call it had been blocking returned in 456 s where the
  same call had previously been killed at the cap having produced nothing.

### Fixed

- `--settings` is no longer passed for a settings file `jb` discovers on its own — the
  `{solution}.DotSettings` beside the solution, or the machine-wide `GlobalSettingsStorage.DotSettings`
  when no adjacent file exists. The flag is not additive: it mounts its file as a Custom layer above
  ReSharper's whole layer stack, so passing an already-discovered file silently demoted every project's
  own `{project}.csproj.DotSettings` — the layer that outranks the solution's on a direct `jb` run, and
  exactly how a repo narrows a rule for one project. Measured on a solution carrying such a layer: a
  direct `jb` run reported 0 findings and this server reported 83, every one of them scoped away by the
  project layer it had demoted. The global case was the same bug one level up, and worse for being
  personal configuration: in a repo with no `.sln.DotSettings`, a machine-wide IDE preferences file
  outranked every layer the repo checked in. Both tools now agree with a direct run, and `--settings` is
  reserved for the case it exists for — a `JB_SETTINGS_PATH` naming a file `jb` cannot find itself. One
  visible side effect: a `{solution}.DotSettings.user` now outranks `{solution}.DotSettings`, which is
  `jb`'s own default and matches the IDE.
- `resharper_reset_cache` no longer queues behind the background cache pre-warm. The rule that a call
  you are waiting on outranks speculative work was written into the code that runs `jb`, so the one tool
  that runs no `jb` at all was the one it never covered: a reset took the queue lock directly and waited
  its turn — for up to the whole run cap, behind a pass rebuilding exactly what it had been called to
  delete. That precedence now belongs to the callers rather than to the spawn, and is taken by
  everything you are waiting on whether or not it runs `jb`. Reclaiming is faster than queueing but not
  instant: the cache generation comes free only once the cancelled `jb` has been killed and reaped, so a
  reset can still spend a second or two on the lock — against minutes before. Admitted that quickly, it
  can also meet a dying `jb` still holding memory-mapped cache files, so a delete the filesystem refuses
  is now retried briefly before being reported.
- A call that cancels the background pre-warm is no longer denied the warm cache it was about to be seeded
  from. Cancelling kills the speculative `jb` and the killed run keeps its place in the queue until that
  process tree has been reaped — up to five seconds — while the call went looking for a cache to copy after
  waiting only two. Where the two are different solutions the call's own queue place is uncontended and
  granted at once, so it arrived early, found the cache it wanted still held by the run it had just killed,
  and did what it does at any other doubt: declined silently and took the cold run seeding exists to avoid.
  That is the fresh-worktree case the seeding was built for. The wait is now derived from the reap rather
  than set beside it, so the two cannot drift apart again.
- A `files` entry written as an absolute path now reaches `jb` in a spelling it can match. `--include`
  takes "a set of relative paths" and wildcards — `jb`'s own help text — and matches them against the
  solution model rather than against the disk, so an absolute path arrived as a pattern that could never
  hit. `resharper_cleanup` showed it as exit code 3 and `No items were found to cleanup`; measured in the
  field, 27 absolute paths cleaned nothing while the same 27 passed relative to the solution root cleaned
  every one. `resharper_inspect` was quieter and worse: `jb` exits 0 having matched nothing, so a scan that
  looked at no file at all came back as `No issues found.` Both tools now translate an absolute entry
  against the solution root on the way to `jb`, which is what makes the documented "relative to the solution
  root, or absolute" true rather than aspirational. An entry with no relative form — one on another volume —
  is passed as it was written, and cleanup's report still echoes the path you asked for rather than the
  translated one.
- A `resharper_cleanup` run that `jb` exits non-zero on is now reported as a failed pass. The wording is
  the fix: `jb`'s own is `No items were found to cleanup`, and an error quoting that verbatim reads as
  "nothing needed changing" to an agent that has just edited the files it named — which is how a whole
  cleanup pass came to be skipped after 27 edits. The error now says outright that no file was cleaned up,
  lists the `--include` patterns `jb` was given (the translated spelling, which is the one thing the caller
  cannot otherwise see), and names what still causes a run to match nothing: a file that is on disk but
  belongs to no project in the solution. A run killed at the ten-minute cap keeps its own message — it may
  already have rewritten files, so it cannot claim otherwise.

## [1.3.0] - 2026-08-13

### Added

- `resharper_reset_cache` drops the solution's ReSharper cache generations, so the next inspection or
  cleanup rebuilds its analysis from cold. ReSharper's solution-wide index can miss invalidating the
  consumers of a declaration you reshaped, and it then reports `Cannot resolve symbol` in files nobody
  edited while the compiler and the test suite stay green — indefinitely, because re-running returns the
  identical set. The ReSharper CLI exposes no cache-invalidation option of its own (`--caches-home` only
  chooses where caches live), and this server picks that directory, so the operation belongs here. It takes
  the same queue lock the analysis tools take, and holds it across the delete: a reset waits for a `jb` run
  in flight rather than deleting the cache underneath it, and a run starting meanwhile waits for the reset —
  which deleting the directories by hand cannot do. It also reclaims the cold generations a concurrent `jb`
  forks and abandons. It drops only what provably belongs to the solution it was pointed at: `jb`'s directory
  names record a hash of the solution's full path, which the server reproduces, so a cache home shared by two
  checkouts of one repository is ordinary — the generations carrying another path's hash are named in the
  report and left where they are, and a hash matching nothing deletes nothing.
- A solution with no ReSharper cache is now seeded from a warm one belonging to another copy of the same
  solution, before the run that would otherwise build it from cold. `jb` keys a cache generation by the
  solution's absolute path, so every fresh `git worktree` — or clone, or copied directory — is cold however
  much analysis of the same code sits beside it in the cache home, and the pre-warm cannot cover it: it warms
  whatever solution the *server's* directory resolves, while a session working in a worktree passes its own
  `solutionPath` on every call. That leaves the one case where a cold run is guaranteed as also the one most
  likely to exceed the cap and come back as a timeout. Nothing inside a cache binds it to a path — `jb`
  validates a generation against its own format version and rebuilds it in place when that does not match —
  so the copy is either accepted and re-keyed by the run that opens it or discarded exactly as an absent
  cache would be. Re-keying is not free: it costs `jb` about a minute, near enough the same on a small
  solution as on a large one, in exchange for the difference between a cold analysis and a warm one. That
  makes this a decisive win where a cold run would have passed the cap and a poor trade on a solution that
  goes cold in a minute anyway, which is worth knowing before reading the copy as free speed. Two guardrails
  keep it honest. The generation to copy is named by the marker a successful run writes rather than derived
  from `jb`'s undocumented directory naming, so if that naming ever changes there is no name to record, no
  donor to find, and the feature switches itself off instead of copying to a directory nothing will read.
  And a reset still means cold: `resharper_reset_cache` leaves a record that suppresses seeding entirely
  until a run against that solution succeeds, so the tool for getting rid of a bad index cannot be undone by
  an optimisation. Everything else about it is best-effort and silent — no donor, a donor another `jb`
  currently holds, a copy that fails part way, or a generation already in place (a stunted one included)
  all end in the cold run the call was going to have.
- An inspection result that contains compilation errors now leads with a note saying how to read them:
  build the solution, and if the compiler accepts the code the index is stale and the errors are phantoms
  that will repeat on every re-run. It names the resolved cache directory, which the caller cannot derive,
  and the tool that clears it. The note states the discriminator rather than a conclusion — this server
  cannot tell a phantom from a genuine compilation error, and an agent mid-edit usually has the real kind.
  Like the configuration warnings, it is charged to the output budget before the result is rendered, so it
  survives every step of detail reduction.
- The `resharper://guides/setup` resource gains a "Phantom compilation errors" section covering the same
  ground at length: the signature, the build test that identifies it, the cure, and why `--no-build` is not
  the cause — `jb` builds its solution model from source for a solution's own projects and resolves
  declarations added since the last build without one.

### Changed

- Each `jb` run is now capped at **10 minutes** rather than 5, and the new `RESHARPER_MCP_TIMEOUT_SECS`
  moves that cap (in seconds, default `600`, clamped to 60–86,400; anything unreadable falls back to the
  default). It takes the server's own prefix rather than `JB_`, because that is the line the existing
  variables already draw: every `JB_` one becomes something `jb` is told, and this one arms a kill timer
  `jb` never learns about. Seconds rather than minutes so a cap can be pitched just above a run you have
  timed, and a cap that is not a round number of minutes is reported back the way you set it — a run
  stopped at 455 seconds says "7 minutes 35 seconds", not "8 minutes". The old cap sat inside the
  normal working range of a cold whole-solution analysis rather than beyond it, so it killed runs that were
  making steady progress. Nothing outside this server ever asked for it either — an MCP client's own
  tool-call limit is far longer — which means a timeout here has always been this server's own choice, and
  is now one you can change. The same value bounds the queue wait, so a call stays bounded by wait + run.
- A run that hits the cap now says whose cap it is, names the variable that raises it, and heads off the
  retry that cannot work: `jb` analyses the whole solution whatever the report is scoped to, so narrowing a
  retry with `files` makes it no faster. The setup guide previously advised exactly that; it no longer does.
- A tool call that hits the run cap now arms another background cache pre-warm, against the solution that
  timed out. Previously the first tool call to reach the runner retired speculative work for the life of the
  process, so the moment it was worth most — the cache part-built, the error advising a retry, the user idle
  reading it — was exactly the moment the server had guaranteed it would never run again. Measurement
  settled the assumption that advice rests on: a run killed at the cap does leave a cache a retry resumes
  from, and the resumed run reports the same issues a clean cold run does. It does not resume from exactly
  where it stopped, though — whatever was in flight when it was killed is redone — so several capped runs
  still cost appreciably more than one run allowed to finish, and raising `RESHARPER_MCP_TIMEOUT_SECS`
  remains the fix when a cold analysis simply takes longer than the cap. The pre-warm still runs one pass at
  a time, still stands down while a real call is in flight, and re-arms on nothing else: not a timer, not
  each message, and never on its own timeout.

### Fixed

- A background cache pre-warm that runs out of that budget is an ordinary skip rather than an unexpected
  failure. Speculative work has nobody waiting on it, and a solution large enough to exceed the cap from
  cold is precisely the one pre-warming exists for, so it no longer logs a warning for its own best case.

## [1.2.1] - 2026-08-07

### Fixed

- A `.DotSettings` file that ReSharper reads happily no longer turns the declared-cleanup-profile feature
  off. The profile a solution declares was read with a strict XML parser, and ReSharper's own settings
  reader is more forgiving than the XML spec — most visibly about comment content, where a `--` inside
  `<!-- … -->` is illegal XML that ReSharper and `jb` accept without complaint. One such comment in a
  settings file meant every `resharper_cleanup` call that omitted `profile` silently applied
  `Built-in: Full Cleanup` instead of the profile the repo had declared — measured in the field, and the
  broader profile strips exactly the named arguments a narrowed profile is usually defined to protect. A
  file that fails a strict parse is now retried with its comments discarded, so it reads as `jb` reads it.
  A well-formed file takes the same path it always did and cannot be affected by the retry.
- Configuration that was silently dropped is now reported in the tool result instead of only in a log file.
  A settings file this server cannot read at all makes `resharper_cleanup` lead with a warning naming the
  file and the fault: the fallback profile has already rewritten the files by the time the result is
  rendered, so it is not something to leave in a log. `resharper_inspect` stays quiet about that one — `jb`
  received the settings file and parses it itself, so inspection severities are unaffected. The other
  case, `JB_SETTINGS_PATH` naming a file that does not exist, drops the settings from the run entirely and
  so is reported by both tools. The warning is charged to the output budget before the result is rendered,
  so it survives every step of detail reduction and the total stays within budget as before.
- A `files` element that joins several paths — `["a.cs, b.cs"]` where `["a.cs", "b.cs"]` was meant — now
  works on both tools instead of throwing the call away. It is a mistake the array parameter invites, and it
  failed in two different ways: `resharper_cleanup` rejected the joined string as a file that does not exist,
  while `resharper_inspect` handed it to `jb` as one pattern, matched nothing, and reported "No issues
  found." — a clean bill of health for a scan that never looked at the files asked for. Elements are now
  split on `;` and `,` at the tool edge, with surrounding whitespace trimmed. An element that names a file
  that really is on disk is never reinterpreted, so a legitimate `Foo,Bar.cs` still cleans up and splitting
  can only rescue a call that was otherwise certain to fail; and when a fragment does not exist, the error
  names that fragment rather than the whole joined string.

## [1.2.0] - 2026-08-05

### Added

- The server now warms the ReSharper cache in the background as soon as a client connects, so the cold
  run a session's first call would otherwise pay for happens during the idle minutes before it. It targets
  exactly the solution a call with no `solutionPath` would find and does nothing when there is none, runs
  at most once per session, and is skipped when any `jb` run against that solution's cache succeeded within
  the last hour — a real tool call refreshes that just as a pre-warm does, so working in a repo does not
  earn its next session a redundant analysis. A tool call arriving while one is in flight **cancels** it and
  takes the cache, waiting only for `jb` to be killed and reaped rather than for the run to finish, so
  within one server process pre-warming can never make a call slower. Across processes it can: a pre-warm in
  another server cannot be cancelled, so a call there queues behind it exactly as it queues behind another
  session's real call. It is a full solution analysis, and `RESHARPER_MCP_PREWARM=off` turns it off. Being
  honest about the size of this: it does not make warm runs faster — 1.1.1's run serialization did that —
  it moves the cold cost off the first call and onto session start.

### Changed

- A solution-wide `resharper_inspect` now comes back complete instead of cut off. Previously a result
  over the output budget was chopped at a line boundary, so the tail of the list simply vanished and the
  only remedy was to re-run more narrowly — and the budget was usually spent on near-duplicates: one real
  run returned 150 issues across 24 files, **120 of them the same rule** repeated across four DTO files,
  each message naming a different property. That run now returns complete at about 30% of its former size,
  every issue counted and every file named. Issues repeating a rule within a file collapse to one line
  carrying their line numbers and one example message
  (`` `NotAccessedPositionalProperty.Global` [WARNING] x30, lines 13-42 ``), and if that is still too
  large the response steps down further — the eight most-affected files, then a rules-and-files rollup,
  then a one-line summary — each step naming itself in a `DETAIL REDUCED` note. **A truncated result was
  an incomplete list of issues; a reduced one is complete but less detailed**, so it is safe to conclude
  from. A scan already within budget is byte-for-byte unchanged, and hard truncation remains only as a
  last-resort backstop. `resharper_cleanup`, which has degraded this way since 1.0.2, now describes its own
  reduction per level in the same note rather than a generic one.

### Fixed

- Two sessions working on one solution no longer make each other slow, or leave stale caches behind.
  ReSharper lets only one `jb` at a time use a solution's cache, and a second one that tries does not
  wait — it silently forks an empty copy of the cache and starts from cold. Both runs then pay the
  cold-cache cost, and the one that lost the race usually times out: in a measured case it had covered 79
  of a solution's 208 files by the time the run holding the warm cache had finished all 208. The forked
  copy is permanent, too, at a few hundred megabytes each. Calls against one solution now queue for the
  warm cache instead of forking, across every client on the machine, since it is the cache that is
  contended rather than the server. A call waits up to 5 minutes for a run already in flight before
  starting its own 5-minute run; if that wait runs out, the error says a run against that solution is
  already going rather than starting a second one. Nothing changes when only one call is running.
- A broken `jb` installation is no longer mistaken for a working one, and no longer stops the search.
  An installation was accepted on the strength of its probe exiting cleanly, so one that exited 0 without
  printing a version was adopted and then failed on the first real call; worse, one that printed nothing
  at all ended discovery with an unhandled error rather than moving on. Both now count as a failed
  candidate, so the search continues to the next location and, when none work, ends at the same message
  naming everything it tried and how to install the ReSharper command line tools.

## [1.1.1] - 2026-08-01

### Changed

- Moved to version 2.0.0 of the MCP C# SDK, which implements the 2026-07-28 protocol revision. A client
  that speaks it discovers the server through `server/discover` rather than the `initialize` handshake
  and holds no session, reaching the same two tools, prompt, and guide resources with the same schemas
  and the same argument handling. Clients on earlier revisions are unaffected: an `initialize` handshake
  returns exactly what it returned before.

## [1.1.0] - 2026-07-27

### Added

- Claude Code plugin install. This repository doubles as a single-plugin marketplace, so
  `/plugin marketplace add andypgray/resharper-cli-mcp` followed by
  `/plugin install resharper-cli-mcp@resharper-cli-mcp` brings up both tools, the
  `derive_style_guide` prompt, and both guide resources without hand-editing `.mcp.json`. The plugin
  starts the server with `dotnet dnx`, which fetches the package from NuGet on first use, so there
  is no `dotnet tool install` step for the wrapper itself, and it points ReSharper's caches at the
  plugin's own data directory rather than your source tree. A new
  [PRIVACY.md](https://github.com/andypgray/resharper-cli-mcp/blob/main/PRIVACY.md) states what the
  server does and does not send anywhere: nothing leaves the machine.
- `resharper://guides/setup` MCP resource — an on-demand guide to *running* the server, as opposed to
  configuring ReSharper: installing and locating `jb` (`PATH`, then `~/.dotnet/tools`, because the child
  process an MCP client starts often does not inherit the shell's `PATH`), which solution a call runs
  against and why discovery is top-level-only with no parent walk, why the first call is slow and what the
  5-minute cap means, how `MAX_MCP_OUTPUT_TOKENS` caps output and why a truncated inspection is an
  incomplete list of issues rather than a clean solution, every environment variable, and where logs go.
  Two guides rather than one broadened one: each names a single routing condition, so a "why did this time
  out?" pull does not also load 8 KB of `.DotSettings` prose, and vice versa.

### Changed

- The always-loaded server instructions are down from 1,960 to 992 bytes (−49%) — a **measured 262 fewer
  resident tokens in every session** that connects this server, including the majority that never call a
  tool. Clients that defer tool schemas (Claude Code 2.1.220 and later) keep only tool *names* resident and
  fetch each schema on demand, but server instructions still ride verbatim in every session's system
  prompt, so the instructions now carry only the cross-tool routing that no single schema can state: which
  tool is read-only, the call-cleanup-once-at-the-end batching rule, that cleanup cannot change behavior
  and so needs no re-inspect or rebuild, and one conditional signpost per guide resource. The per-tool
  restatements, the `files` glob syntax, the `severity` value list (already carried by the schema's `enum`
  array), solution discovery, the cold-cache note, and the timeout all moved into the tool schemas and the
  two guide resources. The unofficial-wrapper notice moved too: it stays where a human reads it — the
  NuGet description, the README's first paragraph, and `.mcp/server.json` — and still travels to agents in
  both guide resources and in the server title negotiated on `initialize`. No behavior change.
- Tool parameter descriptions gained the gotchas that left the instructions, at per-fetch instead of
  per-session cost: `solutionPath` now records that it overrides `JB_SOLUTION_PATH` and working-directory
  discovery (and no longer says "to analyze", which was never right for the mutating tool),
  `resharper_inspect`'s `files` shows the glob format, its `severity` warns that `Error` is ReSharper's
  compilation-error level rather than a tier of high-priority warnings so raising to it usually reports
  nothing, and `resharper_cleanup`'s `files` records that a non-wildcard path that does not exist fails the
  whole call before anything is rewritten.
- The `resharper://guides/configuration` resource and its description now scope themselves explicitly to
  what ReSharper *enforces* and point onward to `resharper://guides/setup` for anything about running the
  server.
- `resharper_cleanup` now takes its default profile from the solution instead of always falling back to
  `Built-in: Full Cleanup`. With no `profile` argument it uses the profile named under
  `/Default/CodeStyle/CodeCleanup/SilentCleanupProfile/@EntryValue` in the resolved settings file —
  ReSharper's own "profile to use when nobody picks one" — and `Built-in: Full Cleanup` only when no
  settings file declares one. This is what makes a repo-wide narrowing stick: a repo that defined a
  profile to protect a deliberate style had to get every caller to pass its name, and an agent that did
  not know the profile existed silently got Full Cleanup and the rewrite the profile was meant to
  prevent. The `profile` argument still overrides, per call. An unreadable or malformed settings file
  degrades to the built-in default with a warning rather than failing the call.
- The `resharper://guides/configuration` resource gains the profile-resolution order, the fact that a
  cleanup profile is a full enumeration rather than a diff against a built-in (an omitted task reads as
  off), why an inspection severity provably cannot reach cleanup (cleanup overrides the severity of
  every rule its enabled modules need), and that the trailing newline at EOF is an editorconfig-only
  knob with no `.DotSettings` equivalent.
- Solution, settings, and cleanup-profile discovery now runs on every call instead of being cached per
  solution for the life of the server process. Without this the declared-profile feature above could not
  be adopted in the session that adopts it: an agent following the configuration guide would write the
  `SilentCleanupProfile` entry, call `resharper_cleanup`, and still get Full Cleanup from the cached
  pre-edit config — the exact rewrite the profile was defined to prevent — until the client restarted the
  server. The `jb inspectcode --version` probe, the one genuinely expensive step, is still cached for the
  process; what now repeats is a directory enumeration, a few existence checks, and a small XML read,
  against a `jb` run that takes seconds to minutes.
- The `derive_style_guide` prompt teaches declaring the profile under `SilentCleanupProfile` rather than
  passing `profile` on every call, and warns that a profile is a full enumeration of tasks rather than a
  diff against a built-in — it is the surface most likely to author the `.sln.DotSettings` the rest of
  this release reads.

### Fixed

- A blank `profile` argument (`""` or whitespace) no longer reaches jb as `--profile=` and fails the run.
  It now reads as unspecified and falls through to the solution's declared profile, matching how a blank
  *declared* profile already read; a padded name is trimmed. The rule has one definition, shared by both
  entry points.
- A blank entry in `resharper_cleanup`'s `files` now fails as a user error naming the offending position,
  instead of surfacing an `ArgumentException` from path resolution as an internal server error.

## [1.0.2] - 2026-07-15

### Added

- `resharper://guides/configuration` MCP resource — an on-demand guide to how ReSharper configuration
  works: inspection severities drive `resharper_inspect` while the cleanup profile drives
  `resharper_cleanup` (two independent axes — hiding an inspection does not stop cleanup), how to protect
  a deliberate style from cleanup, settings and `.editorconfig` discovery, and the `.DotSettings` key
  shapes. The always-loaded server instructions carry only a short signpost pointing at it.

### Changed

- `resharper_cleanup` now reports which files it actually changed on disk, hashing each concrete file
  before and after the run and classifying it as changed, unchanged, status-unknown, or a wildcard
  pattern — instead of a bare "completed" line that hid whether cleanup rewrote a file. Solution-wide
  runs degrade the per-file detail progressively to stay within the output budget. Purely observational:
  the cleanup itself is unchanged.

## [1.0.1] - 2026-07-10

### Fixed

- Package the MCP manifest at `.mcp/server.json`. It was landing at `.mcp//server.json` (a double
  slash) because the csproj `PackagePath` used a backslash and packing runs on Linux, so nuget.org
  could not generate the VS Code MCP server configuration. No change to server behavior.

## [1.0.0] - 2026-07-09

Initial public release — an MCP stdio server wrapping JetBrains' ReSharper Command Line Tools.
Unofficial; not affiliated with or endorsed by JetBrains.

### Added

- `resharper_inspect` tool — runs ReSharper InspectCode over the solution and returns the issues
  grouped by file (read-only). Scope with a `files` glob and filter by `severity`.
- `resharper_cleanup` tool — runs ReSharper CleanupCode to reformat and normalize the given files
  in place, using a named cleanup `profile`.
- `derive_style_guide` prompt — walks an agent through deriving an intentional, `.editorconfig`-first
  ReSharper/StyleCop style guide for a legacy codebase, validated with `resharper_inspect`.
- Solution, settings, and `jb` discovery from the working directory or the `JB_SOLUTION_PATH`,
  `JB_SETTINGS_PATH`, `JB_CACHE_HOME`, `JB_EXTENSIONS`, and `JB_EXTENSION_SOURCE` environment
  variables.
- Output truncation honoring the client's `MAX_MCP_OUTPUT_TOKENS` budget.
- Ships as a .NET global tool and MCP server (`PackAsTool` + `PackageType=McpServer`), published to
  NuGet with SLSA build provenance and registered on the MCP registry.

[Unreleased]: https://github.com/andypgray/resharper-cli-mcp/compare/v1.10.0...HEAD
[1.10.0]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.10.0
[1.9.0]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.9.0
[1.8.1]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.8.1
[1.8.0]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.8.0
[1.7.2]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.7.2
[1.7.1]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.7.1
[1.7.0]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.7.0
[1.6.0]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.6.0
[1.5.0]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.5.0
[1.4.0]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.4.0
[1.3.0]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.3.0
[1.2.1]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.2.1
[1.2.0]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.2.0
[1.1.1]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.1.1
[1.1.0]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.1.0
[1.0.2]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.0.2
[1.0.1]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.0.1
[1.0.0]: https://github.com/andypgray/resharper-cli-mcp/releases/tag/v1.0.0
