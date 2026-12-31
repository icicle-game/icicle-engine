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
using Icicle.Render;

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
                if (_done == STEPS)
                    Console.WriteLine($"SIZE {(world.Resource<RenderViews>().Views is [var view, ..] ? $"--width {view.Viewport.Width} --height {view.Viewport.Height}" : "")}");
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
  # Of its own, so that nothing is read that the Project before has left.
  dir="$work/$name"
  copy="$dir/$name"
  mkdir "$dir"
  cp -r "$project" "$copy"
  compare | sed "s/STEPS/$steps/g; s/GAME/Game.CreatePlugin()/" > "$copy/Src/Compare.cs"
  mv "$copy/Src/Game.cs.uid" "$copy/Src/Compare.cs.uid"
  sed -i "s|\.\./\.\./|$engine/|g" "$copy"/*.csproj
  icicle ids "$copy" --fix > /dev/null

  icicle publish "$copy" --target web --name compare --out "$dir/web" > "$dir/publish.txt" 2>&1 || { cat "$dir/publish.txt"; exit 1; }
  dotnet "$cli" preview "$(dirname "$(find "$dir/web" -name index.html | head -1)")" --port 0 > "$dir/preview.txt" 2>&1 &
  server=$!
  until url="$(grep -oE 'http://[^"]+' "$dir/preview.txt" 2> /dev/null | head -1)"; do
    kill -0 "$server" || { cat "$dir/preview.txt"; exit 1; }
    sleep 1
  done
  "$CHROMIUM" --headless=new --user-data-dir="$dir/browser" --no-first-run --enable-logging=stderr --enable-unsafe-webgpu \
    --enable-features=Vulkan --use-angle=swiftshader --use-webgpu-adapter=swiftshader "$url" > "$dir/console.txt" 2>&1 &
  browser=$!
  for ((i = 0; i < 120; i++)); do
    grep -q "SIZE " "$dir/console.txt" 2> /dev/null && break
    sleep 1
  done
  kill "$browser" 2> /dev/null || true
  wait "$browser" 2> /dev/null || true
  hashes < "$dir/console.txt" > "$dir/web.txt"
  kill "$server"
  wait "$server" 2> /dev/null || true

  # In a window of another size, the place of a pointer would mean something else.
  size="$(grep -oE -m1 -e '--width [0-9]+ --height [0-9]+' "$dir/console.txt" || true)"
  icicle desktop "$copy" --headless --adapter software --frames 400 $size 2>&1 | hashes > "$dir/project.txt"
  icicle publish "$copy" --target desktop --profile aot --name compare --out "$dir/desktop" > "$dir/publish.txt" 2>&1 || { cat "$dir/publish.txt"; exit 1; }
  "$(find "$dir/desktop" -type f -name compare | head -1)" --headless --adapter software --frames 400 $size 2>&1 | hashes > "$dir/aot.txt"

  expected=$((steps / 30 + 1))
  for other in aot web; do
    if [[ $(wc -l < "$dir/project.txt") -eq $expected ]] && cmp -s "$dir/project.txt" "$dir/$other.txt"; then
      echo "$name, $other: the same in $steps Steps"
    else
      echo "$name, $other: differs"
      diff "$dir/project.txt" "$dir/$other.txt" | head -6 || true
      [[ $other != web || -s "$dir/web.txt" ]] || tail -20 "$dir/console.txt"
      failed=1
    fi
  done
  rm -rf "$dir"
done
exit $failed
