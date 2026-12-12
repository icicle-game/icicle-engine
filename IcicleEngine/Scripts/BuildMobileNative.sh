#!/usr/bin/env bash
set -euo pipefail

root="$(realpath "$(dirname "${BASH_SOURCE[0]}")/..")"
rid="${1:-}"
scratch="${ICICLE_MOBILE_BUILD:-$root/.icicle/scratch/mobile/$rid}"
output="$root/Native/Build/$rid"
jobs="${CMAKE_BUILD_PARALLEL_LEVEL:-4}"

case "$rid" in
  android-x64|android-arm64)
    ndk="${ANDROID_NDK_ROOT:-${ANDROID_NDK_HOME:-}}"
    if [[ ! -f "$ndk/build/cmake/android.toolchain.cmake" ]]; then
      echo "Set ANDROID_NDK_ROOT to an Android NDK r27 or newer with the CMake toolchain." >&2
      exit 2
    fi
    if [[ "$rid" == android-x64 ]]; then
      abi=x86_64
      rust=x86_64-linux-android
    else
      abi=arm64-v8a
      rust=aarch64-linux-android
    fi
    args=("-DCMAKE_TOOLCHAIN_FILE=$ndk/build/cmake/android.toolchain.cmake"
      "-DANDROID_ABI=$abi" -DANDROID_PLATFORM=android-28 -DANDROID_SUPPORT_FLEXIBLE_PAGE_SIZES=ON)
    ext=so
    ;;
  ios-arm64|iossimulator-arm64)
    if [[ "$(uname -s)" != Darwin ]] || ! command -v xcrun >/dev/null; then
      echo "Building $rid requires macOS with Xcode and the iOS SDK." >&2
      exit 2
    fi
    if [[ "$rid" == ios-arm64 ]]; then
      sdk=iphoneos
      rust=aarch64-apple-ios
    else
      sdk=iphonesimulator
      rust=aarch64-apple-ios-sim
    fi
    args=(-DCMAKE_SYSTEM_NAME=iOS -DCMAKE_OSX_ARCHITECTURES=arm64 "-DCMAKE_OSX_SYSROOT=$(xcrun --sdk "$sdk" --show-sdk-path)" -DCMAKE_OSX_DEPLOYMENT_TARGET=16.0)
    ext=a
    ;;
  *)
    echo "Usage: BuildMobileNative.sh android-x64|android-arm64|ios-arm64|iossimulator-arm64" >&2
    exit 2
    ;;
esac
if ! rustup target list --installed | grep -Fxq "$rust"; then
  echo "Missing Rust target. Run rustup target add $rust" >&2
  exit 2
fi

build_mobile_library() {
  local source="$1" library="$2"
  local build="$scratch/$source"
  shift 2
  cmake -S "$root/Native/$source" -B "$build" -DCMAKE_BUILD_TYPE=Release "${args[@]}" "$@"
  CARGO_BUILD_JOBS="$jobs" cmake --build "$build" --config Release -j"$jobs"
  if [[ "$ext" == a && "$source" == Jolt ]]; then
    xcrun libtool -static -o "$stage/$library.a" "$build/$library.a" "$build/jolt/libJolt.a"
  else
    cp "$build/$library.$ext" "$stage/"
  fi
}

mkdir -p "$scratch" "$output"
stage="$(mktemp -d "$scratch/Install.XXXXXXXX")"
trap 'rm -rf "$stage"' EXIT
build_mobile_library WebGpu libwgpu_native
build_mobile_library Text libicicle_text
build_mobile_library Desktop libicicle_mobile_audio
build_mobile_library Jolt libicicle_jolt
cp "$stage"/*."$ext" "$output/"
printf 'Built %s in %s\n' "$rid" "$output"
