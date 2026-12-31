"""Write Native/Desktop/Src/audio_heads.h from the measured heads that browsers play. Needs numpy.

The input is IRC_Composite_C_R0195-incl.cpp of Firefox (dom/media/webaudio/blink), of which only the numbers are taken. Each of
them is what the left ear hears of a click from one direction: 256 samples at 44.1 kHz. What comes out is shorter and at 48 kHz:
the time that the sound takes to the ear as a delay, and the rest without it (the minimum phase) as 64 taps.
"""
import argparse
import re
from pathlib import Path

import numpy as np

TAPS = 64
FADE = 8  # The last taps go to zero, for a sudden end would ring.
STEPS = 8  # Parts of a sample in which a delay is counted.


def read(source):
    heads = {}
    for ring in re.finditer(r"const int16_t irc_composite_c_r0195_p(\d+)\[\]\[256\] =\s*\{(.*?)\};", source, re.S):
        elevation = (int(ring[1]) + 180) % 360 - 180
        for azimuth, row in re.findall(r"/\*\s*IRC_Composite_C_R0195_T(\d+)_P\d+\.wav\s*\*/\s*\{([^}]*)\}", ring[2]):
            heads[elevation, int(azimuth)] = np.array([int(v) for v in row.split(",") if v.strip()]) / 32768
    return heads


def at_48_khz(click, span=2048):
    before = span * 44100 // 100
    after = span * 48000 // 100
    tones = np.zeros(after // 2 + 1, complex)
    found = np.fft.rfft(click, before)
    tones[:len(found)] = found
    return np.fft.irfft(tones, after)[:512] * (after / before)


def minimum_phase(click, span=4096):
    cepstrum = np.fft.ifft(np.log(np.maximum(np.abs(np.fft.fft(click, span)), 1e-6))).real
    cepstrum[1:span // 2] *= 2
    cepstrum[span // 2 + 1:] = 0
    return np.fft.ifft(np.exp(np.fft.fft(cepstrum))).real


def delay(click):
    """In STEPS of a sample: where the click is most like its own minimum phase, by the tones up to 3 kHz."""
    alike = np.fft.rfft(click, 1024) * np.conj(np.fft.rfft(minimum_phase(click)[:256], 1024))
    alike[1024 * 3000 // 48000 + 1:] = 0
    return int(np.argmax(np.fft.irfft(alike, 1024 * STEPS)[:300 * STEPS]))


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("source", type=Path)
    heads = {at: at_48_khz(click) for at, click in read(parser.parse_args().source.read_text()).items()}
    if len(heads) != 187:
        raise SystemExit(f"Expected 187 directions, found {len(heads)}")

    delays = {at: delay(click) for at, click in heads.items()}
    first = min(delays.values())
    rows = []
    for at in sorted(heads):
        taps = minimum_phase(heads[at])[:TAPS]
        taps[-FADE:] *= np.cos(np.linspace(0, np.pi / 2, FADE)) ** 2
        rows.append((delays[at] - first, taps))
    unit = max(np.abs(taps).max() for _, taps in rows) / 32767

    out = ["// Made by Scripts/MakeAudioHeads.py. Where the numbers come from is told in Licenses/IRC_Composite-PublicDomain.txt.",
           "#pragma once", "", "#include <cstdint>", "", "namespace icicle::desktop {", "",
           f"constexpr int kHeadTaps = {TAPS}, kHeadDelay = {-(-max(row[0] for row in rows) // STEPS)};  // The longest delay in samples.",
           f"constexpr float kHeadStep = {1 / STEPS}f, kHeadUnit = {unit:.9g}f;", "",
           "// What the left ear hears of a click from each direction at 48 kHz: how much later it comes than from the nearest one, times",
           "// kHeadStep, and the samples, times kHeadUnit. Rings from 45 degrees below the ears to straight above, 15 degrees apart;",
           "// in each the directions go around evenly from ahead by the left, the side of the ear.",
           f"constexpr int kHeadRing[] = {{{', '.join(str(sum(e == ring for e, _ in heads)) for ring in sorted({e for e, _ in heads}))}}};",
           f"constexpr int16_t kHeads[{len(rows)}][1 + kHeadTaps] = {{"]
    for late, taps in rows:
        out.append("    {" + ",".join(str(v) for v in [late, *np.rint(taps / unit).astype(int)]) + "},")
    out += ["};", "", "}  // namespace icicle::desktop", ""]
    (Path(__file__).parent.parent / "Native/Desktop/Src/audio_heads.h").write_text("\n".join(out))


if __name__ == "__main__":
    main()
