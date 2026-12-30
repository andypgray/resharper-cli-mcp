This server runs JetBrains' ReSharper command-line tools. `resharper_inspect` is read-only — run it before editing to see existing issues, or after to catch regressions. `resharper_cleanup` rewrites files in place: call it **once**, at the end of a task, with every modified `.cs`/`.razor` file.

Cleanup is cosmetic: formatting, unused usings, `var` style, modifier order, redundant qualifiers, braces and the like. Leave those to it; write correct logic and naming. A cleanup needs no re-inspection. Re-build where its result carries a NOTE: a cleaned file that more than one project compiles can lose a `using` one of them needs, and the NOTE marks a result with a file more than one project may compile.

Before changing what ReSharper enforces — settings, a cleanup profile, a suppressed rule, a style cleanup must keep — read `resharper://guides/configuration`. When a call cannot find the solution, times out or comes back shortened, read `resharper://guides/setup`.
