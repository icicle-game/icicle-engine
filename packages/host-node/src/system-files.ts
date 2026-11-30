import { spawn } from "node:child_process";
import { dirname } from "node:path";
import { pathToFileURL } from "node:url";
import { IcicleError, type Nullable, type Optional } from "@icicle-engine/core";

/**
 * Runs a program and answers its exit code and standard output once it exits, or with `stay` once it
 * has started, neither known then; throws when it cannot start, such as when it is not installed.
 */
export type Launch = (
  command: string,
  args: readonly string[],
  options?: { readonly stay: true },
) => Promise<{ readonly code: Nullable<number>; readonly stdout: string }>;

/** The system's file manager, code editor and file dialog, as `host.reveal`, `host.open_code` and `host.pick_files` use them. */
export interface SystemFiles {
  /** Shows the file at the absolute `path` selected in its folder, or the folder `path` open. */
  reveal(path: string, directory: boolean): Promise<void>;
  /** Opens the file of code at the absolute `path`, of the Project at `root`, in the user's code editor. */
  openCode(path: string, root: string): Promise<void>;
  /** The absolute paths the user picks: files, or one folder; none when they cancel. */
  pick(options: { readonly folder: boolean; readonly multiple: boolean }): Promise<string[]>;
}

/** Starts the program, its window on the user's screen, without a shell. */
const spawnLaunch: Launch = (command, args, options) =>
  new Promise((resolve, reject) => {
    if (options?.stay) {
      const child = spawn(command, args, { stdio: "ignore", detached: true });
      child.on("error", reject);
      child.on("spawn", () => {
        child.unref();
        resolve({ code: null, stdout: "" });
      });
      return;
    }
    const child = spawn(command, args, { stdio: ["ignore", "pipe", "ignore"] });
    let stdout = "";
    child.stdout.setEncoding("utf8").on("data", (chunk: string) => {
      stdout += chunk;
    });
    child.on("error", reject);
    child.on("close", (code) => resolve({ code, stdout }));
  });

const notInstalled = (e: unknown) => (e as NodeJS.ErrnoException).code === "ENOENT";
const lines = (stdout: string) => stdout.split(/\r?\n/).filter((line) => line !== "");

/** What the PowerShell dialog prints: one path a line, nothing on cancel. */
const powershellDialog = (folder: boolean, multiple: boolean) =>
  [
    "Add-Type -AssemblyName System.Windows.Forms;",
    folder
      ? "$d = New-Object System.Windows.Forms.FolderBrowserDialog; if ($d.ShowDialog() -eq 'OK') { $d.SelectedPath }"
      : `$d = New-Object System.Windows.Forms.OpenFileDialog; $d.Multiselect = $${multiple}; if ($d.ShowDialog() -eq 'OK') { $d.FileNames }`,
  ].join(" ");

/** What osascript prints: one POSIX path a line; it exits with 1 on cancel. */
const appleScriptDialog = (folder: boolean, multiple: boolean) => [
  "-e",
  folder
    ? "set picked to {choose folder}"
    : `set picked to (choose file${multiple ? " with multiple selections allowed" : ""})`,
  "-e",
  "if class of picked is not list then set picked to {picked}",
  "-e",
  'set out to ""',
  "-e",
  "repeat with p in picked",
  "-e",
  "set out to out & POSIX path of p & linefeed",
  "-e",
  "end repeat",
  "-e",
  "out",
];

/**
 * The file manager, code editor and file dialog of `platform`, its programs started by `launch`;
 * `editor` is the program code opens in, if the user named one.
 */
export function systemFiles(
  platform: NodeJS.Platform,
  launch: Launch = spawnLaunch,
  editor: Optional<string> = process.env.ICICLE_CODE_EDITOR,
): SystemFiles {
  /** The picked paths of a dialog that exits 0 with them, and non-zero on cancel. */
  async function dialog(command: string, args: readonly string[]): Promise<string[]> {
    const { code, stdout } = await launch(command, args);
    return code === 0 ? lines(stdout) : [];
  }

  return {
    async reveal(path, directory) {
      if (platform === "win32") {
        // Explorer exits 1 even when it shows the file.
        await launch("explorer.exe", directory ? [path] : ["/select,", path]);
      } else if (platform === "darwin") {
        await launch("open", directory ? [path] : ["-R", path]);
      } else {
        if (!directory) {
          const shown = await launch("dbus-send", [
            "--session",
            "--print-reply",
            "--dest=org.freedesktop.FileManager1",
            "/org/freedesktop/FileManager1",
            "org.freedesktop.FileManager1.ShowItems",
            `array:string:${pathToFileURL(path).href}`,
            "string:",
          ]).catch(() => undefined);
          if (shown?.code === 0) return;
        }
        await launch("xdg-open", [directory ? path : dirname(path)]);
      }
    },

    async openCode(path, root) {
      if (editor) {
        await launch(editor, [path], { stay: true });
        return;
      }
      if (platform === "win32") {
        // The user picks the program: a script's own opening runs it, and Code's is a batch file.
        await launch("rundll32.exe", ["shell32.dll,OpenAs_RunDLL", path], { stay: true });
        return;
      }
      try {
        await launch("code", [root, path], { stay: true });
      } catch (e) {
        if (!notInstalled(e)) throw e;
        await (platform === "darwin"
          ? launch("open", ["-t", path], { stay: true })
          : launch("xdg-open", [path], { stay: true }));
      }
    },

    async pick({ folder, multiple }) {
      if (platform === "win32") {
        return dialog("powershell.exe", [
          "-NoProfile",
          "-STA",
          "-Command",
          powershellDialog(folder, multiple),
        ]);
      }
      if (platform === "darwin") return dialog("osascript", appleScriptDialog(folder, multiple));
      try {
        return await dialog("zenity", [
          "--file-selection",
          ...(folder ? ["--directory"] : multiple ? ["--multiple", "--separator=\n"] : []),
        ]);
      } catch (e) {
        if (!notInstalled(e)) throw e;
      }
      try {
        return await dialog(
          "kdialog",
          folder
            ? ["--getexistingdirectory", "."]
            : ["--getopenfilename", ".", ...(multiple ? ["--multiple", "--separate-output"] : [])],
        );
      } catch (e) {
        if (!notInstalled(e)) throw e;
        throw new IcicleError(
          "icicle.bad_state",
          "The system has no file dialog to show: install zenity or kdialog.",
          { hint: "host.import_files copies files in by their paths without a dialog." },
        );
      }
    },
  };
}
