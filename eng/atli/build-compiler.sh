#!/usr/bin/env bash
# Publishes the Atli compiler toolset for linux-x64 and packs it with its SHA-256.
#
#   eng/atli/build-compiler.sh [revision]
#
# The revision (default 0) counts Atli releases on one SDK version. The toolset has the layout of
# the SDK's Roslyn directory, so MSBuild uses it as it uses the SDK's own:
#
#   Microsoft.Build.Tasks.CodeAnalysis.dll   the Csc build task
#   bincore/csc, bincore/VBCSCompiler        the compiler and the compiler server
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$root"
# shellcheck source=eng/atli/sdk.env
source eng/atli/sdk.env
revision="${1:-0}"
name="atli-compiler-${ATLI_SDK_VERSION}-${revision}-linux-x64"
out="$root/artifacts/atli/$name"
stage="$root/artifacts/atli/stage"
rm -rf "$out" "$stage"
mkdir -p "$out/bincore"

build=(-c Release -f net10.0 -m:4 -nodeReuse:false -p:UseSharedCompilation=false
    -p:OfficialBuildId="$OFFICIAL_BUILD_ID" -p:DotNetSignType=real -p:SourceRevisionId="$SOURCE_REVISION_ID" -v:q)
for project in src/Compilers/CSharp/csc/AnyCpu/csc.csproj src/Compilers/Server/VBCSCompiler/AnyCpu/VBCSCompiler.csproj; do
    dotnet publish "$project" "${build[@]}" -r linux-x64 --self-contained false -p:PublishReadyToRun=false -o "$out/bincore"
done

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# The compiler's code is compiled ahead of time for the runtime it runs on, $ATLI_RUNTIME_VERSION,
# and for no other: the runtime throws away most code that was compiled for another version and
# compiles it again, with the JIT, in every compiler process. PublishReadyToRun compiles for the
# project's target framework (net10.0), so the publish above leaves IL and this step compiles it,
# with the compiler and the runtime pack of that one version.
mkdir "$work/packs"
cat >"$work/packs/packs.csproj" <<PROJECT
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net${ATLI_RUNTIME_VERSION%.*}</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageDownload Include="Microsoft.NETCore.App.Crossgen2.linux-x64" Version="[$ATLI_RUNTIME_VERSION]" />
    <PackageDownload Include="Microsoft.NETCore.App.Runtime.linux-x64" Version="[$ATLI_RUNTIME_VERSION]" />
  </ItemGroup>
</Project>
PROJECT
for empty in Directory.Build.props Directory.Build.targets Directory.Packages.props; do
    echo '<Project />' >"$work/packs/$empty"
done
echo '{ "sdk": { "version": "'"$ATLI_SDK_VERSION"'", "rollForward": "disable" } }' >"$work/packs/global.json"
(cd "$work/packs" && dotnet restore packs.csproj --packages "$work/packs/packages" -v:q)
crossgen="$work/packs/packages/microsoft.netcore.app.crossgen2.linux-x64/$ATLI_RUNTIME_VERSION/tools/crossgen2"
runtime_pack="$work/packs/packages/microsoft.netcore.app.runtime.linux-x64/$ATLI_RUNTIME_VERSION/runtimes/linux-x64/lib/net${ATLI_RUNTIME_VERSION%.*}"
chmod +x "$crossgen"
mkdir "$work/il"
for assembly in "$out"/bincore/*.dll; do
    case "$(basename "$assembly")" in
        Microsoft.DiaSymReader.Native.*) continue ;; # native code already
    esac
    mv "$assembly" "$work/il/"
done
for assembly in "$work"/il/*.dll; do
    "$crossgen" "$assembly" -o "$out/bincore/$(basename "$assembly")" -r "$runtime_pack/*.dll" -r "$work/il/*.dll" \
        --targetos:linux --targetarch:x64 -O >"$work/crossgen.log" 2>&1 || {
        cat "$work/crossgen.log" >&2
        echo "could not compile $(basename "$assembly") ahead of time" >&2
        exit 1
    }
done
dotnet publish src/Compilers/Core/MSBuildTask/MSBuild/Microsoft.Build.Tasks.CodeAnalysis.csproj "${build[@]}" -o "$stage"

# Of the task's publish output the SDK ships the task, its deps file and its resources; MSBuild
# provides everything else the task loads.
cp "$stage/Microsoft.Build.Tasks.CodeAnalysis.dll" "$stage/Microsoft.Build.Tasks.CodeAnalysis.deps.json" "$out/"
for resources in "$stage"/*/Microsoft.Build.Tasks.CodeAnalysis.resources.dll; do
    locale="$(basename "$(dirname "$resources")")"
    mkdir -p "$out/$locale"
    cp "$resources" "$out/$locale/"
done
rm -rf "$stage"

# The SDK's compiler and server ask for the SDK's own runtime; so do these. The runtime is part
# of what a compile produces. Tiered PGO is off: it instruments code to optimize it again later, and
# a compiler process ends before that pays. It changes how fast the compiler runs and nothing it
# writes.
for tool in csc VBCSCompiler; do
    config="$out/bincore/$tool.runtimeconfig.json"
    sed -i -e 's/"version": *"[0-9.]*"/"version": "'"$ATLI_RUNTIME_VERSION"'"/' \
        -e 's/"rollForward": *"[A-Za-z]*"/"rollForward": "Major"/' \
        -e 's/"configProperties": *{/"configProperties": {\n      "System.Runtime.TieredPGO": false,/' "$config"
    grep -q "\"version\": \"$ATLI_RUNTIME_VERSION\"" "$config"
    grep -q '"rollForward": "Major"' "$config"
    grep -q '"System.Runtime.TieredPGO": false' "$config"
done
find "$out" \( -name '*.pdb' -o -name '*.xml' \) -delete

version="$("$out/bincore/csc" -version)"
if [[ "$version" != "$ATLI_COMPILER_VERSION" ]]; then
    echo "the built compiler reports '$version', not the SDK compiler's '$ATLI_COMPILER_VERSION'" >&2
    exit 1
fi

# A compile that must succeed, and one the compiler must refuse.
framework="$(dirname "$(dotnet --list-runtimes | awk '$1 == "Microsoft.NETCore.App" { path = $3; version = $2 } END { gsub(/[][]/, "", path); print path "/" version "/x" }')")"
echo 'System.Console.WriteLine("ok");' >"$work/ok.cs"
echo 'class C { int M() => "not an int"; }' >"$work/bad.cs"
references=(-r:"$framework/System.Private.CoreLib.dll" -r:"$framework/System.Runtime.dll" -r:"$framework/System.Console.dll")
"$out/bincore/csc" -nologo "${references[@]}" -out:"$work/ok.dll" "$work/ok.cs"
if "$out/bincore/csc" -nologo "${references[@]}" -t:library -out:"$work/bad.dll" "$work/bad.cs" >/dev/null; then
    echo "the built compiler accepted code it must refuse" >&2
    exit 1
fi

# The built compiler must start as the SDK's does. A startup hook counts the methods the JIT
# compiles in one small compile, for the SDK's compiler and for this one: ahead-of-time code the
# runtime rejects shows up as several times the SDK's count (revisions 1 to 4: 8 700 against 2 200).
cat >"$work/hook.cs" <<'SOURCE'
internal class StartupHook
{
    public static void Initialize()
    {
        var output = System.Environment.GetEnvironmentVariable("ATLI_JIT_COUNT");
        if (!string.IsNullOrEmpty(output))
        {
            System.AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                System.IO.File.WriteAllText(output, System.Runtime.JitInfo.GetCompiledMethodCount().ToString());
        }
    }
}
SOURCE
"$out/bincore/csc" -nologo "${references[@]}" -t:library -out:"$work/hook.dll" "$work/hook.cs"
sdk_compiler="$(dotnet --list-sdks | awk -v version="$ATLI_SDK_VERSION" '$1 == version { gsub(/[][]/, "", $2); print $2 "/" version "/Roslyn/bincore/csc.dll" }')"
[[ -f "$sdk_compiler" ]] || { echo "the SDK's compiler is not at '$sdk_compiler'" >&2; exit 1; }
DOTNET_STARTUP_HOOKS="$work/hook.dll" ATLI_JIT_COUNT="$work/jit-sdk" dotnet exec "$sdk_compiler" -nologo "${references[@]}" -out:"$work/ok-sdk.dll" "$work/ok.cs"
DOTNET_STARTUP_HOOKS="$work/hook.dll" ATLI_JIT_COUNT="$work/jit-built" "$out/bincore/csc" -nologo "${references[@]}" -out:"$work/ok-built.dll" "$work/ok.cs"
jit_sdk="$(cat "$work/jit-sdk")"
jit_built="$(cat "$work/jit-built")"
echo "methods the JIT compiled in one small compile: $jit_built (the SDK's compiler: $jit_sdk)"
if ((jit_built * 10 > jit_sdk * 11)); then
    echo "the built compiler compiles more of itself at startup than the SDK's: its ahead-of-time code does not fit the runtime" >&2
    exit 1
fi

# A project built through the task and the compiler server, as MSBuild will use the toolset.
mkdir "$work/app"
cat >"$work/app/app.csproj" <<'PROJECT'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
</Project>
PROJECT
cat >"$work/app/Directory.Build.targets" <<PROJECT
<Project>
  <PropertyGroup>
    <RoslynTasksAssembly>$out/Microsoft.Build.Tasks.CodeAnalysis.dll</RoslynTasksAssembly>
    <RoslynAssembliesPath>$out/bincore</RoslynAssembliesPath>
  </PropertyGroup>
</Project>
PROJECT
echo '<Project />' >"$work/app/Directory.Build.props"
echo '<Project />' >"$work/app/Directory.Packages.props"
echo '{ "sdk": { "version": "'"$ATLI_SDK_VERSION"'", "rollForward": "disable" } }' >"$work/app/global.json"
echo 'System.Console.WriteLine("ok");' >"$work/app/Program.cs"
for shared in true false; do
    log="$work/build-$shared.log"
    (cd "$work/app" && RoslynCommandLineLogFile="$work/compiler-$shared.log" \
        dotnet build -nodeReuse:false -p:UseSharedCompilation="$shared" --no-incremental -v:d >"$log" 2>&1) || {
        tail -n 40 "$log" >&2
        echo "the toolset could not build a project with UseSharedCompilation=$shared" >&2
        exit 1
    }
    grep -q "PathToTool=$out/bincore/csc" "$work/compiler-$shared.log" || {
        echo "the build with UseSharedCompilation=$shared did not use the toolset's compiler" >&2
        exit 1
    }
done
grep -q "server processed compilation" "$work/compiler-true.log" || {
    echo "the toolset's compiler server did not compile the project" >&2
    exit 1
}
grep -q "using command line tool by design" "$work/compiler-false.log" || {
    echo "the build without the compiler server did not run the compiler directly" >&2
    exit 1
}
# Analysis reuse through the compiler server: the first compile writes its state, and a compile
# after one file changes reuses the other file's analysis.
reuse="$work/app/obj/Debug/net11.0/app.dll.atli-reuse"
echo 'static class Other { internal static int Value() => 1; }' >"$work/app/Other.cs"
mkdir -p "$reuse"
echo "log=$work/reuse.log" >"$reuse/options"
for text in ok changed; do
    echo "System.Console.WriteLine(\"$text\" + Other.Value());" >"$work/app/Program.cs"
    (cd "$work/app" && dotnet build -nodeReuse:false -p:UseSharedCompilation=true -v:q >"$work/reuse-$text.log" 2>&1) || {
        tail -n 40 "$work/reuse-$text.log" >&2
        echo "the toolset could not build the project with analysis reuse on" >&2
        exit 1
    }
    [[ -s "$reuse/state" ]] || {
        echo "a compile with analysis reuse on wrote no state" >&2
        exit 1
    }
done
grep -Eq $'\treused=[1-9]' "$work/reuse.log" || {
    cat "$work/reuse.log" >&2
    echo "the second compile reused no analysis" >&2
    exit 1
}

# Verify mode must notice a record that is wrong. A file with three analyzer warnings is compiled,
# its entry in the record is rewritten to say the file was clean, and the next compile, in verify
# mode, has to report the warnings the record hides.
cat >"$work/app/Warn.cs" <<'SOURCE'
public static class Warn
{
    public static string Lower(string text) => text.ToLower();
}
SOURCE
reuse_build() {
    (cd "$work/app" && dotnet build -nodeReuse:false -p:UseSharedCompilation=true -p:AnalysisLevel=latest-all -v:q >"$work/reuse-$1.log" 2>&1) || {
        tail -n 40 "$work/reuse-$1.log" >&2
        echo "the toolset could not build the project for the verify check ($1)" >&2
        exit 1
    }
}
reuse_build warn
grep -q $'^T\t[0-9a-f]*\t0\t.*Warn\.cs\tCA' "$reuse/state" || {
    echo "the record does not hold the analyzer warnings in Warn.cs" >&2
    exit 1
}
awk -F'\t' -v OFS='\t' '$1 == "T" && $4 ~ /Warn\.cs$/ { $3 = "1"; $5 = ""; $6 = "" } { print }' "$reuse/state" >"$work/state.tampered"
cp "$work/state.tampered" "$reuse/state"
printf 'log=%s\nverify=1\n' "$work/verify.log" >"$reuse/options"
echo 'System.Console.WriteLine("verified" + Other.Value());' >"$work/app/Program.cs"
reuse_build verify
grep -q $'^MISMATCH\t.*\tskipped-analyzers\t.*Warn\.cs\t' "$work/verify.log" || {
    cat "$work/verify.log" >&2
    echo "verify mode did not report the warnings a wrong record hides" >&2
    exit 1
}

# The smoke build's server would otherwise outlive this script by its idle timeout.
pkill -f "$out/bincore/VBCSCompiler" || true

tar -C "$root/artifacts/atli" -czf "$root/artifacts/atli/$name.tar.gz" "$name"
(cd "$root/artifacts/atli" && sha256sum "$name.tar.gz" >"$name.tar.gz.sha256")
echo "$root/artifacts/atli/$name.tar.gz"
cat "$root/artifacts/atli/$name.tar.gz.sha256"
