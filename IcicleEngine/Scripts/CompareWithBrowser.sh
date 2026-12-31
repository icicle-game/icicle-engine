#!/usr/bin/env bash
# Plays Projects with the same input on the desktop, published with NativeAOT and in a headless browser, and compares their World Hashes.
# usage: CHROMIUM=<browser> CompareWithBrowser.sh [project]...     by default the Templates and Examples with the most physics
# Publishing takes about two minutes for each. Needs what `icicle publish --target web` and `--profile aot` need.
set -euo pipefail

engine="$(cd "$(dirname "$0")/.." && pwd)"
if [[ -z "${CHROMIUM:-}" ]]; then
  echo "usage: CHROMIUM=<browser> $0 [project]..." >&2
  exit 2
fi
[[ $# -gt 0 ]] || set -- "$engine/Templates/ThirdPerson" "$engine/Templates/Platformer" "$engine/Examples/PhysicsPile"
steps=360
work="$(mktemp -d)"
trap 'kill $(jobs -p) 2> /dev/null || true; rm -rf "$work"' EXIT
dotnet build "$engine/Src/Icicle.Cli" -c Release -v quiet
cli="$engine/Src/Icicle.Cli/bin/Release/net11.0/icicle.dll"
icicle() { dotnet "$cli" "$@"; }

# The game of a copy starts with this in place of its own: it makes the Steps by itself, as fast as Assets come, and draws none.
compare() {
  cat << 'CS'
using System;
using System.Linq;
using Icicle.Core;
using Icicle.Core.Protocol;

public static class Compare
{
    private sealed class Walk(World world) : IStepSource
    {
        private readonly RunScriptStep[] _inputs = [.. RunScriptCodec.Read(Script).Steps.Where(static step => step.Call == "input.send")];
        private int _done;

        public void Advance(double elapsed, MakeStep step)
        {
            var assets = world.Resource<AssetStore>();
            for (var i = 0; i < 10 && _done <= STEPS && assets.SettledAsync().IsCompleted; i++)
            {
                if (_done % 30 == 0) Console.WriteLine($"HASH {_done} {WorldHasher.Compute(world, assets.ResolveCanonicalForHash).Hash}");
                foreach (var input in _inputs.Where(input => input.Frame == _done))
                    world.Resource<InputFrameStore>().Queue([.. new JsonFields(input.Params!).Objects("events").Select(HostInputCodec.Decode)]);
                _done++;
                step(1.0 / 60, draw: false);
            }
        }
    }

    public static IPlugin CreatePlugin() => new PluginDefinition("compare", requires: [PluginRef.From(GAME)],
        startSync: static (ctx, _) => ctx.World.InsertObjectResource(CoreResources.StepSource, new Walk(ctx.World)));

    private const string Script = """
CS
  cat "$engine/Tests/Icicle.Cli.Tests/Walk.run"
  echo '""";'
  echo '}'
}

hashes() { { grep -oE 'HASH [0-9]+ [0-9a-f]{16}' || true; } | sort -u -k2,2n; }

failed=0
for project in "$@"; do
  name="$(basename "$project")"
  copy="$work/$name"
  cp -r "$project" "$copy"
  compare | sed "s/STEPS/$steps/; s/GAME/Game.CreatePlugin()/" > "$copy/Src/Compare.cs"
  mv "$copy/Src/Game.cs.uid" "$copy/Src/Compare.cs.uid"
  sed -i "s|\.\./\.\./|$engine/|g" "$copy"/*.csproj
  icicle ids "$copy" --fix > /dev/null

  icicle desktop "$copy" --headless --adapter software --frames 400 2>&1 | hashes > "$work/project.txt"
  icicle publish "$copy" --target desktop --profile aot --name compare --out "$work/desktop" > "$work/publish.txt" 2>&1 || { cat "$work/publish.txt"; exit 1; }
  "$(find "$work/desktop" -type f -name compare | head -1)" --headless --adapter software --frames 400 2>&1 | hashes > "$work/aot.txt"
  icicle publish "$copy" --target web --name compare --out "$work/web" > "$work/publish.txt" 2>&1 || { cat "$work/publish.txt"; exit 1; }
  dotnet "$cli" preview "$(dirname "$(find "$work/web" -name index.html | head -1)")" --port 0 > "$work/preview.txt" 2>&1 &
  server=$!
  until url="$(grep -oE 'http://[^"]+' "$work/preview.txt" 2> /dev/null | head -1)"; do
    kill -0 "$server" || { cat "$work/preview.txt"; exit 1; }
    sleep 1
  done
  "$CHROMIUM" --headless=new --user-data-dir="$work/browser" --no-first-run --enable-logging=stderr --enable-unsafe-webgpu \
    --enable-features=Vulkan --use-angle=swiftshader --use-webgpu-adapter=swiftshader "$url" > "$work/console.txt" 2>&1 &
  browser=$!
  for ((i = 0; i < 120; i++)); do
    grep -q "HASH $steps " "$work/console.txt" && break
    sleep 1
  done
  kill "$browser" 2> /dev/null || true
  wait "$browser" 2> /dev/null || true
  hashes < "$work/console.txt" > "$work/web.txt"
  kill "$server"
  wait "$server" 2> /dev/null || true

  expected=$((steps / 30 + 1))
  for other in aot web; do
    if [[ $(wc -l < "$work/project.txt") -eq $expected ]] && cmp -s "$work/project.txt" "$work/$other.txt"; then
      echo "$name, $other: the same in $steps Steps"
    else
      echo "$name, $other: differs"
      diff "$work/project.txt" "$work/$other.txt" | head -6 || true
      failed=1
    fi
  done
  rm -rf "$copy" "$work/desktop" "$work/web" "$work/browser"
done
exit $failed
