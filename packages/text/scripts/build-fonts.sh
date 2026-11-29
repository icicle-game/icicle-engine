#!/usr/bin/env bash
# Rebuilds packages/text/fonts from pinned google/fonts sources. Run by hand when a font or
# fontTools is upgraded; needs curl, sha256sum and uv. Downloads go to the repo's ignored .icicle/.
set -euo pipefail

text_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
fonts_dir="$text_dir/fonts"
work="$text_dir/../../.icicle/scratch/build-fonts"
commit=5026800714d07231937d92eb4cceabf06e05d74e
base="https://raw.githubusercontent.com/google/fonts/$commit/ofl"
mkdir -p "$work"

fetch() { # <path under ofl/> <local name> <sha256>
  curl -fsSL -o "$work/$2" "$base/$1"
  echo "$3  $work/$2" | sha256sum -c --quiet
}

fetch "inter/Inter%5Bopsz,wght%5D.ttf" Inter.ttf \
  29160a80ff49ddcab2c97711247e08b1fab27a484a329ce8b813d820dc559031
fetch "jetbrainsmono/JetBrainsMono%5Bwght%5D.ttf" JetBrainsMono.ttf \
  48715a42ec242c21e9f02692891e147d022299a52e48d5e413e1a942193ffeda
fetch "notosanssc/NotoSansSC%5Bwght%5D.ttf" NotoSansSC.ttf \
  a3041811a78c361b1de50f953c805e0244951c21c5bd412f7232ef0d899af0da

cp "$work/Inter.ttf" "$work/JetBrainsMono.ttf" "$fonts_dir/"

SOURCE_DATE_EPOCH=0 uv run --no-project --with fonttools==4.68.0 \
  python -I "$text_dir/scripts/subset_cjk.py" "$work/NotoSansSC.ttf" "$fonts_dir/NotoSansSC-GB2312.ttf"
echo "e08d72c850de99066807547678660be49a522663b305a1964cfa30715be663e8  $fonts_dir/NotoSansSC-GB2312.ttf" |
  sha256sum -c
