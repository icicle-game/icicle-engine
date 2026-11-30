import { existsSync } from "node:fs";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { expect, onTestFinished, test } from "vitest";
import { type Launch, systemFiles } from "./system-files.ts";

/** A launcher that records each command and answers with `answer`, never starting a process. */
function recorder(
  answer: (command: string, args: readonly string[]) => Awaited<ReturnType<Launch>>,
) {
  const ran: string[][] = [];
  const launch: Launch = async (command, args) => {
    ran.push([command, ...args]);
    return answer(command, args);
  };
  return { ran, launch };
}
const ok = (stdout = "") => ({ code: 0, stdout });
const missing = () => {
  throw Object.assign(new Error("spawn ENOENT"), { code: "ENOENT" });
};

test("on Linux a file shows selected through the FileManager1 portal, and its folder opens with xdg-open when no file manager answers", async () => {
  const { ran, launch } = recorder(() => ok());
  await systemFiles("linux", launch).reveal("/p/assets/a b.png", false);
  expect(ran).toEqual([
    [
      "dbus-send",
      "--session",
      "--print-reply",
      "--dest=org.freedesktop.FileManager1",
      "/org/freedesktop/FileManager1",
      "org.freedesktop.FileManager1.ShowItems",
      "array:string:file:///p/assets/a%20b.png",
      "string:",
    ],
  ]);
  const none = recorder((command) => (command === "dbus-send" ? { code: 1, stdout: "" } : ok()));
  await systemFiles("linux", none.launch).reveal("/p/assets/a.png", false);
  expect(none.ran.at(-1)).toEqual(["xdg-open", "/p/assets"]);
  const folder = recorder(() => ok());
  await systemFiles("linux", folder.launch).reveal("/p", true);
  expect(folder.ran).toEqual([["xdg-open", "/p"]]);
});

test("code opens in the program the user named, else in Visual Studio Code, else as the system has it", async () => {
  const named = recorder(() => ok());
  await systemFiles("linux", named.launch, "zed").openCode("/p/src/a.ts", "/p");
  expect(named.ran).toEqual([["zed", "/p/src/a.ts"]]);
  const code = recorder(() => ok());
  await systemFiles("linux", code.launch, "").openCode("/p/src/a.ts", "/p");
  expect(code.ran).toEqual([["code", "/p", "/p/src/a.ts"]]);
  const none = (platform: NodeJS.Platform) =>
    recorder((command) => (command === "code" ? missing() : ok(platform)));
  const linux = none("linux");
  await systemFiles("linux", linux.launch, "").openCode("/p/src/a.ts", "/p");
  expect(linux.ran.at(-1)).toEqual(["xdg-open", "/p/src/a.ts"]);
  const mac = none("darwin");
  await systemFiles("darwin", mac.launch, "").openCode("/p/src/a.ts", "/p");
  expect(mac.ran.at(-1)).toEqual(["open", "-t", "/p/src/a.ts"]);
  const win = recorder(() => ok());
  await systemFiles("win32", win.launch, "").openCode("C:\\p\\a.js", "C:\\p");
  expect(win.ran).toEqual([["rundll32.exe", "shell32.dll,OpenAs_RunDLL", "C:\\p\\a.js"]]);
});

test("code that opens in a program is opened, though the program runs on", async () => {
  const dir = await mkdtemp(join(tmpdir(), "icicle-code-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  const editor = join(dir, "editor.sh");
  const closed = join(dir, "closed");
  await writeFile(editor, `#!/bin/sh\nsleep 1\ntouch "${closed}"\n`, { mode: 0o755 });
  await systemFiles("linux", undefined, editor).openCode("/p/a.ts", "/p");
  expect(existsSync(closed)).toBe(false);
  await expect.poll(() => existsSync(closed), { timeout: 10_000 }).toBe(true);
  await expect(
    systemFiles("linux", undefined, join(dir, "none")).openCode("/p/a.ts", "/p"),
  ).rejects.toMatchObject({ code: "ENOENT" });
});

test("on Windows Explorer selects a file and opens a folder; on macOS Finder does", async () => {
  // Explorer answers 1 even when it shows the file.
  const win = recorder(() => ({ code: 1, stdout: "" }));
  await systemFiles("win32", win.launch).reveal("C:\\p\\a.png", false);
  await systemFiles("win32", win.launch).reveal("C:\\p", true);
  expect(win.ran).toEqual([
    ["explorer.exe", "/select,", "C:\\p\\a.png"],
    ["explorer.exe", "C:\\p"],
  ]);
  const mac = recorder(() => ok());
  await systemFiles("darwin", mac.launch).reveal("/p/a.png", false);
  await systemFiles("darwin", mac.launch).reveal("/p", true);
  expect(mac.ran).toEqual([
    ["open", "-R", "/p/a.png"],
    ["open", "/p"],
  ]);
});

test("on Linux the file dialog is zenity's, or kdialog's without zenity; a cancel picks nothing", async () => {
  const zenity = recorder(() => ok("/home/ada/a.png\n/home/ada/b.png\n"));
  expect(await systemFiles("linux", zenity.launch).pick({ folder: false, multiple: true })).toEqual(
    ["/home/ada/a.png", "/home/ada/b.png"],
  );
  expect(zenity.ran).toEqual([["zenity", "--file-selection", "--multiple", "--separator=\n"]]);
  const kdialog = recorder((command) => (command === "zenity" ? missing() : ok("/home/ada\n")));
  expect(
    await systemFiles("linux", kdialog.launch).pick({ folder: true, multiple: false }),
  ).toEqual(["/home/ada"]);
  expect(kdialog.ran.at(-1)).toEqual(["kdialog", "--getexistingdirectory", "."]);
  const cancel = recorder(() => ({ code: 1, stdout: "" }));
  expect(await systemFiles("linux", cancel.launch).pick({ folder: true, multiple: false })).toEqual(
    [],
  );
  expect(cancel.ran).toEqual([["zenity", "--file-selection", "--directory"]]);
});

test("without a file dialog to run, picking fails and says what to install", async () => {
  const { launch } = recorder(missing);
  await expect(
    systemFiles("linux", launch).pick({ folder: false, multiple: false }),
  ).rejects.toMatchObject({
    kind: "icicle.bad_state",
    message: expect.stringContaining("zenity"),
  });
});

test("on Windows and macOS the file dialog is the system's own, through PowerShell and osascript", async () => {
  const win = recorder(() => ok("C:\\a.png\r\nC:\\b.png\r\n"));
  expect(await systemFiles("win32", win.launch).pick({ folder: false, multiple: true })).toEqual([
    "C:\\a.png",
    "C:\\b.png",
  ]);
  expect(win.ran[0]?.slice(0, 3)).toEqual(["powershell.exe", "-NoProfile", "-STA"]);
  expect(win.ran[0]?.at(-1)).toContain("OpenFileDialog");
  const mac = recorder(() => ok("/Users/ada/\n"));
  expect(await systemFiles("darwin", mac.launch).pick({ folder: true, multiple: false })).toEqual([
    "/Users/ada/",
  ]);
  expect(mac.ran[0]?.[0]).toBe("osascript");
  expect(mac.ran[0]?.join(" ")).toContain("choose folder");
});
