"""Drive a focused 960 x 540 Lantern Trail X11 window. Run on a dedicated test display with Pillow, xwd and xdotool."""
import argparse
import struct
import subprocess
from pathlib import Path
from time import monotonic

from PIL import Image


def capture():
    blob = subprocess.check_output(["xwd", "-silent", "-root"])
    header = struct.unpack_from(">25I", blob)
    if header[4:6] != (960, 540) or header[11] != 32 or header[7] != 0:
        raise RuntimeError("Expected a 960 x 540 little-endian 32-bit test display")
    offset = header[0] + header[19] * 12
    return Image.frombytes("RGB", (960, 540), blob[offset:], "raw", "BGRX", header[12], 1)


def near(image, x, y, color):
    return sum(abs(a - b) for a, b in zip(image.getpixel((x, y)), color)) < 18


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--title", default="TestTrail")
    args = parser.parse_args()
    args.out.mkdir(parents=True, exist_ok=True)
    window = subprocess.check_output(["xdotool", "search", "--sync", "--name", "^" + args.title + "$"],
                                     timeout=30, text=True).strip()
    subprocess.run(["xdotool", "windowfocus", window], check=True)

    def key(name):
        if subprocess.check_output(["xdotool", "getwindowfocus"], text=True).strip() != window:
            raise RuntimeError("The game lost focus")
        subprocess.run(["xdotool", "key", name], check=True)

    def wait(name, check):
        until = monotonic() + 35
        while True:
            image = capture()
            if check(image):
                image.save(args.out / (name + ".png"))
                return
            if monotonic() > until:
                image.save(args.out / (name + "-failed.png"))
                raise RuntimeError("Missing " + name)

    def keeper(name, x, y, night):
        def check(image):
            if not near(image, 10, 5, (21, 40, 64) if night else (45, 89, 118)):
                return False
            cx, cy = 116 + 91 * x, 106 + 91 * y
            return any(all(near(image, cx - dx, cy + i, (239, 82, 68)) for dx in (0, 18))
                       for i in range(-3, 9))
        wait(name, check)

    def walk(level, route, night):
        x, y = 0, 2
        keeper(level, x, y, night)
        for i, direction in enumerate(route):
            name, dx, dy = {"L": ("Left", -1, 0), "R": ("Right", 1, 0),
                            "U": ("Up", 0, -1), "D": ("Down", 0, 1)}[direction]
            key(name)
            x, y = x + dx, y + dy
            if (x, y) != (8, 2):
                keeper(level + str(i + 1), x, y, night)

    def menu(image):
        return near(image, 10, 5, (45, 89, 118)) and near(image, 250, 280, (255, 204, 82))

    wait("Menu", menu)
    key("n")
    keeper("New", 0, 2, False)
    key("Escape")
    wait("Paused", lambda image: near(image, 250, 230, (255, 204, 82)))
    key("Return")
    walk("Cove", "UURRRRRDRDDDLLLRRRURRU", False)
    walk("Summit", "DRRDUUURRURRRRDD", True)
    wait("Won", lambda image: near(image, 10, 5, (21, 40, 64)) and near(image, 250, 308, (255, 204, 82)))
    key("Return")
    wait("MenuAgain", menu)
    print("Passed both levels, pause, resume and return to menu.")


if __name__ == "__main__":
    main()
