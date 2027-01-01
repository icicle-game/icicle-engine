#!/usr/bin/env bash
# Packs a portable Icicle Editor bundle for the platform this runs on.
# usage: PackRelease.sh <version> <linux-x64|win-x64> <out-dir>
# The bundle is a self-contained .NET runtime with the Roslyn compiler (loads and hot-reloads Project C# code).
# Needs the native libraries already built into Native/Build (BuildNative.sh) for this platform.
set -euo pipefail

if [[ $# -ne 3 ]]; then
  echo "usage: $0 <version> <linux-x64|win-x64> <out-dir>" >&2
  exit 2
fi
VERSION="$1"; RID="$2"; OUT="$3"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

if [[ ! "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]]; then
  echo "error: version \"$VERSION\" is not MAJOR.MINOR.PATCH[-suffix]" >&2
  exit 2
fi

case "$(uname -s)" in
  MINGW*|MSYS*|CYGWIN*) host=win-x64 ;;
  Linux) host=linux-x64 ;;
  *) host=unsupported ;;
esac
if [[ "$RID" != "$host" ]]; then
  echo "error: $RID must be packed on its own platform (this machine is $host)" >&2
  exit 2
fi
case "$RID" in
  linux-x64) libs=(libwgpu_native.so libicicle_desktop.so libicicle_text.so libicicle_jolt.so) ;;
  win-x64) libs=(wgpu_native.dll icicle_desktop.dll icicle_text.dll icicle_jolt.dll) ;;
esac
for lib in "${libs[@]}"; do
  if [[ ! -f "$ROOT/Native/Build/$lib" ]]; then
    echo "error: $ROOT/Native/Build/$lib is missing; run Scripts/BuildNative.sh first" >&2
    exit 1
  fi
done

name="icicle-editor-$VERSION-$RID"
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"
stage="$OUT/stage/$name"
rm -rf "$stage"
mkdir -p "$stage"

dotnet publish "$ROOT/Src/Icicle.Cli/Icicle.Cli.csproj" -c Release -r "$RID" --self-contained true -p:Version="$VERSION" -o "$stage"
for f in System.Text.Json.SourceGeneration.dll Icicle.Generators.dll LICENSES/dotnet-LICENSE.txt LICENSES/dotnet-ThirdPartyNotices.txt; do
  [[ -f "$stage/$f" ]] || { echo "error: missing compiler dependency or notice $f" >&2; exit 1; }
done
# Debug symbols stay out of the bundle.
find "$stage" -maxdepth 1 \( -name '*.pdb' -o -name '*.dbg' \) -delete

for lib in "${libs[@]}"; do cp "$ROOT/Native/Build/$lib" "$stage/"; done

if [[ "$RID" == win-x64 ]]; then
  # The MSVC-built native libraries need the VC++ runtime; ship it app-local so no redistributable install is needed.
  vswhere="${ProgramFiles:-C:/Program Files} (x86)/Microsoft Visual Studio/Installer/vswhere.exe"
  [[ -f "$vswhere" ]] || vswhere="C:/Program Files (x86)/Microsoft Visual Studio/Installer/vswhere.exe"
  vs="$("$vswhere" -latest -products '*' -property installationPath | tr -d '\r')"
  crt="$(find "$(cygpath -u "$vs")/VC/Redist/MSVC" -maxdepth 3 -type d -path '*/x64/Microsoft.VC*.CRT' 2>/dev/null | sort | tail -1)"
  if [[ -z "$crt" ]]; then
    echo "error: no VC++ x64 CRT redistributable found under $vs/VC/Redist/MSVC" >&2
    exit 1
  fi
  cp "$crt"/*.dll "$stage/"
fi

# Engine sources, Templates and Examples in the repository layout, so `icicle new` finds what it copies and
# `icicle publish` can build games (split or Native AOT) from the unpacked bundle.
git -C "$ROOT/.." archive --format=tar --prefix=IcicleEngine/ HEAD:IcicleEngine -- . ':(exclude)Tests' ':(exclude)Scripts' \
  | tar -x -C "$stage"
# The documents beside them, as in the repository, so their links work.
git -C "$ROOT/.." archive --format=tar HEAD README.md README.zh-CN.md GLOSSARY.md docs | tar -x -C "$stage"
for f in Src/Icicle.Core/Icicle.Core.csproj Templates/Template3D/project.icicle Examples/NightWatch/project.icicle Native/Wasm/icicle-text.wasm; do
  [[ -f "$stage/IcicleEngine/$f" ]] || { echo "error: IcicleEngine/$f was not packed" >&2; exit 1; }
done
mkdir -p "$stage/LICENSES"
cp "$ROOT/Native/WebGpu/LICENSE.wgpu-native-APACHE" "$ROOT/Native/WebGpu/LICENSE.wgpu-native-MIT" \
   "$ROOT/Native/Desktop/Licenses/"*.txt "$ROOT/Native/Text/Licenses/"*.txt "$ROOT/Native/Jolt/Licenses/"*.txt \
   "$ROOT"/Src/*/Licenses/*.txt \
   "$stage/LICENSES/"
printf '%s\n' "$VERSION" > "$stage/VERSION"

case "$RID" in
  linux-x64)
    archive="$OUT/$name.tar.xz"
    rm -f "$archive"
    tar -C "$OUT/stage" -cf - "$name" | xz -T0 -9 > "$archive"
    ;;
  win-x64)
    archive="$OUT/$name.zip"
    rm -f "$archive"
    (cd "$OUT/stage" && 7z a -tzip -mx=9 -bd "$archive" "$name" > /dev/null)
    ;;
esac
rm -rf "$stage"
echo "$archive"
