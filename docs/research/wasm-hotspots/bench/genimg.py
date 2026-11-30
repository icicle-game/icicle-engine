import os
import numpy as np
from PIL import Image

D = os.path.expanduser("~/.cache/icicle-wasm/data/")
rng = np.random.default_rng(1)


def tex(n, alpha):
    y, x = np.mgrid[0:n, 0:n].astype(np.float32) / n
    out = np.zeros((n, n, 4 if alpha else 3), np.float32)
    for c in range(3):
        v = 0.5 + 0.25 * np.sin(20 * x + c) * np.cos(17 * y - c) + 0.15 * np.sin(140 * x * y + c)
        # multi-octave value noise
        for o in (4, 16, 64, 256):
            g = rng.random((o + 1, o + 1)).astype(np.float32)
            im = np.asarray(Image.fromarray(g).resize((n, n), Image.BICUBIC))
            v = v + (im - 0.5) * (0.6 / (1 + np.log2(o)))
        v = v + (rng.random((n, n)) - 0.5) * 0.02
        out[..., c] = v
    if alpha:
        out[..., 3] = 1
    return Image.fromarray((np.clip(out, 0, 1) * 255).astype(np.uint8))


for n in (1024, 2048, 4096):
    im = tex(n, False)
    im.save(f"{D}t{n}.png", compress_level=6)
    im.save(f"{D}t{n}.jpg", quality=90)
im = tex(1500, False)
im.save(f"{D}t1500.png", compress_level=6)
im = tex(2048, True)
im.save(f"{D}t2048a.png", compress_level=6)
