"""Exercise an installed Lantern Trail on a portrait API 35 Pixel 4 test emulator. Requires adb and Pillow."""
import argparse
import io
import subprocess
import time
from pathlib import Path

from PIL import Image


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--serial", required=True)
    parser.add_argument("--package", required=True)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    if not args.serial.startswith("emulator-") or not all(s.isalnum() for s in args.package.split(".")):
        parser.error("Specify a test emulator and its installed application id.")
    args.out.mkdir(parents=True, exist_ok=True)

    def adb(*cmd):
        return subprocess.check_output(["adb", "-s", args.serial, *map(str, cmd)], timeout=30)

    def shell(*cmd):
        return adb("shell", *cmd).decode().strip()

    activity = shell("cmd", "package", "resolve-activity", "--brief", args.package).splitlines()[-1]
    if not activity.startswith(args.package + "/"):
        raise RuntimeError("Lantern Trail must already be installed.")

    def launch():
        shell("am", "start", "-W", "-n", activity)

    def wait(name, check):
        end = time.monotonic() + 25
        while True:
            im = Image.open(io.BytesIO(adb("exec-out", "screencap", "-p"))).convert("RGB")
            if im.size != (1080, 2280):
                raise RuntimeError("Expected a portrait Pixel 4, 1080 x 2280, 440 dpi.")
            result = check(im)
            if result:
                im.save(args.out / (name + ".png"))
                return result
            if time.monotonic() >= end:
                im.save(args.out / (name + "-failed.png"))
                raise RuntimeError("Expected " + name)

    def near(im, x, y, color):
        return sum(abs(a - b) for a, b in zip(im.getpixel((x, y)), color)) < 30

    def press(name, night=False, new_game=False, tap=True):
        def button(im):
            if not near(im, 30, 170, (21, 40, 64) if night else (45, 89, 118)):
                return None
            ys = [y for y in range(900, 1420) if near(im, 320, y, (255, 204, 82))]
            if len(ys) > 70:
                center = ys[len(ys) // 2]
                # A saved checkpoint adds Continue above New game and Controls.
                step = round(len(ys) * 40 / 33)
                if new_game and near(im, 320, center + 2 * step, (20, 36, 59)):
                    return center + step
                return center
        y = wait(name, button)
        if tap:
            shell("input", "tap", 540, y)

    def scarf(im, x, y):
        return all(near(im, x - dx, y, (239, 82, 68)) for dx in (0, 20))

    def start_board(name, night):
        def first(im):
            if near(im, 30, 170, (21, 40, 64) if night else (45, 89, 118)):
                for y in range(1040, 1340):
                    if scarf(im, 89, y):
                        return y
        return wait(name, first)

    def walk(name, y0, route, y=2, start=1):
        x = 0
        for i, direction in enumerate(route, start):
            dx, dy = {"U": (0, -1), "D": (0, 1), "L": (-1, 0), "R": (1, 0)}[direction]
            x, y = x + dx, y + dy
            a, b = 89 + 113 * x, y0 + 113 * (y - 2)
            shell("input", "tap", a, b)
            if (x, y) != (8, 2):
                wait(name + str(i), lambda im: any(scarf(im, a, b + j) for j in range(-12, 18)))

    launch()
    press("Menu", new_game=True)
    y0 = start_board("Cove0", False)
    walk("Cove", y0, "U")
    shell("input", "keyevent", "KEYCODE_HOME")
    wait("Home", lambda im: not near(im, 30, 170, (45, 89, 118)))
    launch()
    press("Paused")
    wait("Resumed", lambda im: any(scarf(im, 89, y0 - 113 + j) for j in range(-12, 18)))
    shell("am", "send-trim-memory", args.package, "RUNNING_LOW")
    walk("Cove", y0, "URRRRRDRDDDLLLRRRURRU", y=1, start=2)
    start_board("Summit0", True)
    shell("am", "force-stop", args.package)
    launch()
    press("Continue")
    y0 = start_board("SummitContinue", True)
    walk("Summit", y0, "DRRDUUURRURRRRDD")
    press("Won", night=True)
    press("MenuAgain", tap=False)
    print("Passed touch movement, pause, resume, low memory, reopen, both levels and return to menu.")


if __name__ == "__main__":
    main()
