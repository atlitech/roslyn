# Atli compiler

This fork of dotnet/roslyn builds the C# compiler Atli's builds use in place of the one inside the
.NET SDK. The branch `atli/sdk-<version>` starts at the exact Roslyn commit that SDK ships and
carries Atli's changes as commits on top.

## The rule every change keeps

For the same inputs the compiler writes the same bytes as the SDK's compiler. A change may make the
compiler do less work, or refuse code; it never changes what a successful compile emits. Atli's CI
compiles with both compilers on a sample of builds and compares the outputs.

Two things are part of that:

- The version string is the SDK compiler's own (`OFFICIAL_BUILD_ID` and `SOURCE_REVISION_ID` in
  `sdk.env`): a compile embeds it in its output.
- The compiler and the compiler server ask for the runtime the SDK's do (`ATLI_RUNTIME_VERSION` in
  `sdk.env`, with `rollForward: Major`): the runtime is part of what a compile produces.

## What it changes

- **Analysis reuse** (`AtliAnalysisReuse`). A syntax tree whose analysis cannot have changed since an
  earlier clean compile of the same project runs no analyzer that looks at one piece of code at a
  time. The binder records the declarations each tree binds to, so a tree is analyzed again when its
  text, a name it mentions, or the shape of a declaration it bound to changes, in its own project or
  in a referenced one.

  A tree can be reused only when the earlier compile printed nothing for it: no warning and no
  error. Messages and suppressed diagnostics do not count, because a build does not print them, so
  reusing the tree loses nothing a build shows. A compile that writes an error log (`/errorlog`)
  does list them, so there a tree with any diagnostic is analyzed every time.

  The compile decides what to reuse before its analyzers run anything, and the binder's record of
  what each tree binds to starts before anything binds. The analyzer driver asks once for each tree
  which analyzers it skips and keeps the answer, so a driver that started earlier would run every
  analyzer on the trees it reached first: reuse lost there without a sign, and, when such a tree is
  one file of a type whose other file is skipped, a type-following analyzer that sees half of the
  type (revisions 4 and 5 at tier 2 reported members as unused that the other file uses). The `log`
  file says what happened: each compile's `reused=` is the trees it decided to reuse, and
  `skipped=` on its `SAVED` line is the trees the driver did skip.

  It is on for a compilation when the directory `<output file>.atli-reuse` exists beside the output
  (`obj/.../App.dll.atli-reuse` for `obj/.../App.dll`). Nothing comes from the environment or the
  command line, so the compiler and the compiler server behave the same, and the same command line
  compiles with or without reuse. The directory holds:

  | File         | Written by   | What it is                                                             |
  | ------------ | ------------ | ---------------------------------------------------------------------- |
  | `state`      | the compiler | The state of the last successful compile here. Replaced by each one.   |
  | `baseline-*` | the build    | States of other compiles of the same project, at most three, by name.  |
  | `options`    | the build    | Optional `key=value` lines: `tier`, `verify`, `debug`, `log`, `names`. |

  A state is one compile's record: its trees' checksums, its declared names, the shapes of the
  definitions its trees bound to, and each project reference's declarations under the names the
  project mentions. It is complete in itself and nothing in it depends on where it was written, so a
  state from another checkout or machine is a valid baseline for the same project built at the same
  paths. A compile reads `state` and the `baseline-*` files and reuses a tree when any one of them
  allows it. A baseline that does not fit (other options, analyzers or packages, or an unreadable
  file) allows nothing and costs only its reading.

  `names=<directory>` keeps the names each version of a project reference declares, for every
  compile that uses the same compiler. Its files are named by what they describe and never change,
  so builds in any number of checkouts can share one directory. `verify=1` skips nothing and writes
  to the `log` file every tree where reuse would have been wrong: one where full analysis reports
  other diagnostics than the baseline that allowed its reuse. It costs little more than a compile
  without reuse. `verify=semantics` also hashes everything each tree binds to and compares that with
  the baseline's, which measures how exact the reuse rule is and about doubles the compile.

## Measuring a change

A change is measured before it is released, on Atli's own compiles: the workload is Atli's code,
which is private, so the harness and the workflow that runs it live in the Atli repository
(`.NET · Measure Atli compiler`, described in its `docs/architecture/atli-compiler.md`). It builds a
branch or tag of this fork with `build-compiler.sh dev` and times it against the pinned release.

## Building a release

`eng/atli/build-compiler.sh` publishes the toolset for linux-x64 and writes
`artifacts/atli/atli-compiler-<sdk>-<revision>-linux-x64.tar.gz` with its SHA-256. Pushing a tag
`atli-<sdk>-<revision>` runs it in the `Atli compiler` workflow and attaches both to a release.

The toolset has the layout of the SDK's `Roslyn` directory: the Csc build task
(`Microsoft.Build.Tasks.CodeAnalysis.dll`) beside `bincore/`, which holds the compiler (`csc`) and
the compiler server (`VBCSCompiler`). A build uses it by setting two MSBuild properties after the
SDK's own, for example in `Directory.Build.targets`:

```xml
<RoslynTasksAssembly>$(Toolset)/Microsoft.Build.Tasks.CodeAnalysis.dll</RoslynTasksAssembly>
<RoslynAssembliesPath>$(Toolset)/bincore</RoslynAssembliesPath>
```

The task finds the compiler beside itself, so the compiler server keeps working. Setting
`CscToolPath` instead would run the compiler but turn the server off.

Two things in the build are about how fast the compiler starts, and neither changes what it
writes:

- **Its code is compiled ahead of time for the runtime it runs on.** The projects target net10.0
  and the tools run on the SDK's runtime (`ATLI_RUNTIME_VERSION`). Ahead-of-time code compiled for
  another runtime version is mostly rejected at startup and compiled again by the JIT in every
  compiler process, so the script publishes IL and compiles it itself, with the `crossgen2` and the
  runtime pack of exactly that version. Revisions 1 to 4 compiled for .NET 10: they JIT-compiled
  about 48 000 methods in one compile of a 280-file project where the SDK's compiler compiles
  23 000, and used about 40% more CPU.
- **Tiered PGO is off** in both `runtimeconfig.json` files. It instruments code so the runtime can
  optimize it again later, and a compiler process ends before that pays.

The script checks the first: a startup hook counts the methods the JIT compiles in one small
compile, for the SDK's compiler and for the built one, and the build fails when the built one
compiles more than a tenth more.

## Moving to a new SDK

`csc -version` of the new SDK prints the compiler version and, in parentheses, the dotnet/dotnet
commit the SDK was built from. That commit's `src/source-manifest.json` names the Roslyn commit.
Create `atli/sdk-<version>` there, replay the Atli commits, update `sdk.env` from the version
string and the SDK's `Roslyn/bincore/csc.runtimeconfig.json`, and rebuild. `ATLI_RUNTIME_VERSION` is
also the version the compiler's code is compiled ahead of time for, so a release for a new SDK
is always a new build, never a repack.
