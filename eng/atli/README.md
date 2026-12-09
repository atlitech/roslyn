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
- The compiler runs on the newest installed .NET runtime, as the SDK's does
  (`rollForward: LatestMajor` in `csc.runtimeconfig.json`): the runtime is part of what a compile
  produces.

## What it changes

- **Analysis reuse** (`AtliAnalysisReuse`, on when `ATLI_ANALYSIS_REUSE_DIR` names a directory for
  its state). A syntax tree whose analysis cannot have changed since an earlier clean compile of the
  same project runs no analyzer that looks at one piece of code at a time. The binder records the
  declarations each tree binds to, so a tree is analyzed again when its text, a name it mentions, or
  the shape of a declaration it bound to changes, in its own project or in a referenced one.
  `ATLI_ANALYSIS_REUSE_VERIFY=1` skips nothing and logs every tree where reuse would have been wrong.

## Building a release

`eng/atli/build-compiler.sh` publishes the compiler for linux-x64 and writes
`artifacts/atli/atli-csc-<sdk>-<revision>-linux-x64.tar.gz` with its SHA-256. Pushing a tag
`atli-<sdk>-<revision>` runs it in the `Atli compiler` workflow and attaches both to a release.

## Moving to a new SDK

Find the Roslyn commit of the new SDK (`src/source-manifest.json` in dotnet/dotnet at the SDK's
tag), create `atli/sdk-<version>` there, replay the commits, update `sdk.env` from
`csc -version` of the new SDK, and rebuild.
