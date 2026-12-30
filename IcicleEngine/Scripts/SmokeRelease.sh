#!/usr/bin/env bash
# Smoke-tests a packed Icicle Editor bundle the way a user meets it: unpacked away from any engine
# checkout, it must create one Project from an example and one from a template, run both, and publish
# the latter with both desktop profiles.
# usage: SmokeRelease.sh <bundle.tar.xz|bundle.zip>
# Publishing needs the .NET SDK on PATH; the aot profile also needs the platform's C++ toolchain.
set -euo pipefail

if [[ $# -ne 1 || ! -f "$1" ]]; then
  echo "usage: $0 <bundle.tar.xz|bundle.zip>" >&2
  exit 2
fi
archive="$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"
# Outside the checkout, so nothing above the bundle or the Project leads to engine sources.
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
case "$archive" in
  *.tar.xz) tar -xJf "$archive" -C "$work" ;;
  *.zip) 7z x -bd -o"$work" "$archive" > /dev/null ;;
  *) echo "error: $archive is neither .tar.xz nor .zip" >&2; exit 2 ;;
esac
bundle="$(find "$work" -mindepth 1 -maxdepth 1 -type d)"
icicle="$bundle/icicle"
[[ -f "$icicle.exe" ]] && icicle="$icicle.exe"

cd "$work"
step() { echo "::group::$*"; "$@"; echo "::endgroup::"; }
step "$icicle" new sample --example lantern-trail
step "$icicle" run sample --script sample/checks.run
step "$icicle" new game --template 3d
# Both the bundled compiler and the SDK must supply the generated context.
printf '%s\n' 'using System.Text.Json.Serialization;' \
  '[JsonSerializable(typeof(int))]' \
  'internal partial class SmokeJson : JsonSerializerContext { }' \
  'internal static class SmokeContext { public static SmokeJson Get() => SmokeJson.Default; }' \
  > game/Src/SmokeJson.cs
step "$icicle" run game --frames 10
for profile in split aot; do
  echo "::group::$icicle publish game --profile $profile"
  result="$("$icicle" publish game --profile "$profile" --out "out-$profile")"
  echo "$result"
  echo "::endgroup::"
  entry="$(printf '%s' "$result" | sed -n 's/.*"entry":"\([^"]*\)".*/\1/p' | sed 's/\\\\/\\/g')"
  command -v cygpath > /dev/null && [[ -n "$entry" ]] && entry="$(cygpath -u "$entry")"
  [[ -n "$entry" && -f "$entry" ]] || { echo "error: publish --profile $profile reported no executable" >&2; exit 1; }
  step "$entry" --headless --frames 10
  step "$entry" --headless --frames 2 --executor parallel --threads 2
  if "$entry" --headless --frames 2 --threads 0; then
    echo "error: $profile accepted an invalid worker count" >&2
    exit 1
  fi
done
echo "smoke ok: $(basename "$archive")"
