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

`eng/atli/microbench.py` times the compiler alone on real command lines, so a change to analysis
reuse is measured in minutes. It needs an Atli checkout that has been built on a fixed-path host
(`MB_WORKTREE`), a toolset to measure (`MB_TOOLSET`, for example the one `build-compiler.sh dev`
writes) and a scratch directory to work in (`MB_HOME`, default the current directory).

```sh
# Keep the exact command line of one project, with and without style rules.
eng/atli/microbench.py capture tests-off   platform/x/tests/X.UnitTests/X.UnitTests.csproj
eng/atli/microbench.py capture tests-style platform/x/tests/X.UnitTests/X.UnitTests.csproj -p:EnforceCodeStyleInBuild=true

# Nine interleaved rounds of each variant, on four cores, in the build sandbox.
MB_OPTIONS_T2='tier=2' eng/atli/microbench.py run 9 off=tests-off style=tests-style t2=tests-style:reuse
```

Each variant's best CPU time is its estimate, because other work on the host only ever adds time,
and the last column compares it with the first variant's. `:reuse` gives the variant the record
its own first, unmeasured run wrote as its only baseline; `:reuse:<label>` gives it another
variant's record, which with `MB_SWAP_<LABEL>='old=>new'` (a replacement in the command line, such
as one source file or one reference) measures a compile after a change. Variants of one command
line share an output directory, as a real build's compiles do: a generated file's path is part of
its identity.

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

## Moving to a new SDK

`csc -version` of the new SDK prints the compiler version and, in parentheses, the dotnet/dotnet
commit the SDK was built from. That commit's `src/source-manifest.json` names the Roslyn commit.
Create `atli/sdk-<version>` there, replay the Atli commits, update `sdk.env` from the version
string and the SDK's `Roslyn/bincore/csc.runtimeconfig.json`, and rebuild.
