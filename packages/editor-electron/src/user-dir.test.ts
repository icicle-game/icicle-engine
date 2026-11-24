import { expect, test } from "vitest";
import { userConfigDir } from "./user-dir.ts";

test("ICICLE_CONFIG_DIR is the user's config directory on every platform", () => {
  const env = { ICICLE_CONFIG_DIR: "/tmp/cfg", XDG_CONFIG_HOME: "/x", APPDATA: "C:\\A" };
  for (const platform of ["linux", "win32", "darwin"] as const) {
    expect(userConfigDir(env, platform, "/home/u")).toBe("/tmp/cfg");
  }
});

test("on Linux the config directory is under XDG_CONFIG_HOME, else ~/.config", () => {
  expect(userConfigDir({ XDG_CONFIG_HOME: "/x" }, "linux", "/home/u")).toBe("/x/icicle");
  expect(userConfigDir({}, "linux", "/home/u")).toBe("/home/u/.config/icicle");
  expect(userConfigDir({}, "freebsd", "/home/u")).toBe("/home/u/.config/icicle");
});

test("on Windows the config directory is under APPDATA, else ~/AppData/Roaming", () => {
  expect(
    userConfigDir({ APPDATA: "C:\\Users\\u\\AppData\\Roaming" }, "win32", "C:\\Users\\u"),
  ).toBe("C:\\Users\\u\\AppData\\Roaming\\icicle");
  expect(userConfigDir({}, "win32", "C:\\Users\\u")).toBe("C:\\Users\\u\\AppData\\Roaming\\icicle");
});

test("on macOS the config directory is under ~/Library/Application Support", () => {
  expect(userConfigDir({ XDG_CONFIG_HOME: "/x" }, "darwin", "/Users/u")).toBe(
    "/Users/u/Library/Application Support/icicle",
  );
});
