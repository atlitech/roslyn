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

- **Analysis reuse** (`AtliAnalysisReuse`, on when `ATLI_ANALYSIS_REUSE_DIR` names a directory for
  its state). A syntax tree whose analysis cannot have changed since an earlier clean compile of the
  same project runs no analyzer that looks at one piece of code at a time. The binder records the
  declarations each tree binds to, so a tree is analyzed again when its text, a name it mentions, or
  the shape of a declaration it bound to changes, in its own project or in a referenced one.
  `ATLI_ANALYSIS_REUSE_VERIFY=1` skips nothing and logs every tree where reuse would have been wrong.

  The compiler server runs several compilations in one process and never reuses analysis.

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
