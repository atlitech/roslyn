#!/usr/bin/env bash
# Publishes the Atli C# compiler for linux-x64 and packs it with its SHA-256.
#
#   eng/atli/build-compiler.sh [revision]
#
# The revision (default 0) counts Atli releases on one SDK version.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$root"
# shellcheck source=eng/atli/sdk.env
source eng/atli/sdk.env
revision="${1:-0}"
name="atli-csc-${ATLI_SDK_VERSION}-${revision}-linux-x64"
out="$root/artifacts/atli/$name"
rm -rf "$out"

dotnet publish src/Compilers/CSharp/csc/AnyCpu/csc.csproj \
    -c Release -f net10.0 -r linux-x64 --self-contained false -p:PublishReadyToRun=true -o "$out" \
    -m:4 -nodeReuse:false -p:UseSharedCompilation=false \
    -p:OfficialBuildId="$OFFICIAL_BUILD_ID" -p:DotNetSignType=real -p:SourceRevisionId="$SOURCE_REVISION_ID" -v:q

# The SDK's compiler runs on the newest installed runtime; so does this one.
sed -i 's/"rollForward": *"[A-Za-z]*"/"rollForward": "LatestMajor"/' "$out/csc.runtimeconfig.json"
grep -q '"rollForward": "LatestMajor"' "$out/csc.runtimeconfig.json"
find "$out" -name '*.pdb' -delete -o -name '*.xml' -delete

version="$("$out/csc" -version)"
if [[ "$version" != "$ATLI_COMPILER_VERSION" ]]; then
    echo "the built compiler reports '$version', not the SDK compiler's '$ATLI_COMPILER_VERSION'" >&2
    exit 1
fi

# A compile that must succeed, and one the compiler must refuse.
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
framework="$(dirname "$(dotnet --list-runtimes | awk '$1 == "Microsoft.NETCore.App" { path = $3; version = $2 } END { gsub(/[][]/, "", path); print path "/" version "/x" }')")"
echo 'System.Console.WriteLine("ok");' >"$work/ok.cs"
echo 'class C { int M() => "not an int"; }' >"$work/bad.cs"
references=(-r:"$framework/System.Private.CoreLib.dll" -r:"$framework/System.Runtime.dll" -r:"$framework/System.Console.dll")
"$out/csc" -nologo "${references[@]}" -out:"$work/ok.dll" "$work/ok.cs"
if "$out/csc" -nologo "${references[@]}" -t:library -out:"$work/bad.dll" "$work/bad.cs" >/dev/null; then
    echo "the built compiler accepted code it must refuse" >&2
    exit 1
fi

tar -C "$root/artifacts/atli" -czf "$root/artifacts/atli/$name.tar.gz" "$name"
(cd "$root/artifacts/atli" && sha256sum "$name.tar.gz" >"$name.tar.gz.sha256")
echo "$root/artifacts/atli/$name.tar.gz"
cat "$root/artifacts/atli/$name.tar.gz.sha256"
