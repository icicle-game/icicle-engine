#!/bin/bash
# Third-party sources as tarballs, each in its own empty directory.
cd /home/loki/.cache/icicle-wasm/src || exit 1
get() { # name repo ref
  mkdir -p "$1"
  for i in 1 2 3 4 5; do
    curl -fsSL --max-time 90 "https://codeload.github.com/$2/tar.gz/refs/$3" -o "$1.tgz" && tar xzf "$1.tgz" -C "$1" --strip-components=1 && rm "$1.tgz" && break
    sleep 2
  done
  echo "$1: $(ls "$1" | head -4 | tr '\n' ' ')"
}
get meshoptimizer zeux/meshoptimizer tags/v1.3
get stb nothings/stb heads/master
get zlibng zlib-ng/zlib-ng tags/2.2.5
get libdeflate ebiggers/libdeflate tags/v1.25
get mikk mmikk/MikkTSpace heads/master
