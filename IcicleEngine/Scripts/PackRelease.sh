#!/usr/bin/env bash
# Packs a portable Icicle Editor bundle for the platform this runs on.
# usage: PackRelease.sh <version> <linux-x64|win-x64> <jit|aot> <out-dir>
#   jit: self-contained .NET runtime with the Roslyn compiler (loads and hot-reloads Project C# code).
#   aot: one Native AOT executable without Roslyn (starts faster; cannot compile Project C# code).
# Needs the native libraries already built into Native/Build (BuildNative.sh) for this platform.
set -euo pipefail

if [[ $# -ne 4 ]]; then
  echo "usage: $0 <version> <linux-x64|win-x64> <jit|aot> <out-dir>" >&2
  exit 2
fi
VERSION="$1"; RID="$2"; FLAVOR="$3"; OUT="$4"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

if [[ ! "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]]; then
  echo "error: version \"$VERSION\" is not MAJOR.MINOR.PATCH[-suffix]" >&2
  exit 2
fi
case "$FLAVOR" in jit|aot) ;; *) echo "error: flavor must be jit or aot, got \"$FLAVOR\"" >&2; exit 2 ;; esac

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
[[ "$FLAVOR" == aot ]] && name="$name-aot"
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"
stage="$OUT/stage/$name"
rm -rf "$stage"
mkdir -p "$stage"

publish=(-c Release -r "$RID" --self-contained true -p:Version="$VERSION" -o "$stage")
# Without Roslyn the engine has no dynamic compilation to keep out of the AOT image.
[[ "$FLAVOR" == aot ]] && publish+=(-p:IcicleAot=true -p:IcicleExcludeRoslyn=true)
dotnet publish "$ROOT/Src/Icicle.Cli/Icicle.Cli.csproj" "${publish[@]}"
# Debug symbols stay out of the bundle (a Native AOT symbol file alone is hundreds of MB).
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

mkdir -p "$stage/Templates" "$stage/wasm" "$stage/LICENSES"
git -C "$ROOT/.." archive --format=tar --prefix=Templates/ HEAD:IcicleEngine/Templates | tar -x -C "$stage"
[[ -f "$stage/Templates/Template3D/project.icicle" ]] || { echo "error: no Templates were packed" >&2; exit 1; }
cp "$ROOT/Native/Wasm/icicle-text.wasm" "$ROOT/Native/Wasm/icicle-jolt.wasm" "$stage/wasm/"
cp "$ROOT/Native/WebGpu/LICENSE.wgpu-native-APACHE" "$ROOT/Native/WebGpu/LICENSE.wgpu-native-MIT" \
   "$ROOT/Native/Desktop/Licenses/"*.txt "$ROOT/Native/Text/Licenses/"*.txt "$ROOT/Native/Jolt/Licenses/"*.txt \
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
