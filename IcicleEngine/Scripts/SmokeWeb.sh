#!/usr/bin/env bash
# Publishes a web game as a player gets it, from the smallest template: nothing else compiles the entry point of a web
# release and the engine for a browser.
# usage: SmokeWeb.sh <icicle>
# Publishing needs the .NET SDK on PATH, with the workloads wasm-tools and wasm-experimental.
set -euo pipefail

if [[ $# -ne 1 || ! -x "$1" ]]; then
  echo "usage: $0 <icicle>" >&2
  exit 2
fi
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

"$1" new "$work/game" --template empty
# These bring files and a start line of their own.
printf '\n[plugins."%s"]\n' icicle.physics.jolt icicle.net icicle.ui >> "$work/game/project.icicle"
"$1" publish "$work/game" --target web
