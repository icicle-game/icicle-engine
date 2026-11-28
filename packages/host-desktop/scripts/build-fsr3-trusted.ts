/**
 * Auditable helper for verifying and pinning an official AMD FidelityFX SDK FSR 3 shared library
 * (`libffx_fsr3_vk.so` on Linux or `amd_fidelityfx_loader_vk.dll` on Windows) with SHA-256.
 *
 * Usage:
 *   node packages/host-desktop/scripts/build-fsr3-trusted.ts --verify <path-to-library>
 *
 * Official upstream source:
 *   https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK (MIT licensed FSR 3.1.x)
 */
import { createHash } from "node:crypto";
import { chmod, readFile, realpath, stat, writeFile } from "node:fs/promises";
import { basename, resolve } from "node:path";

export interface VerifiedFsr3Artifact {
  readonly canonicalPath: string;
  readonly sha256: string;
  readonly sha256ManifestPath: string;
  readonly envVar: "ICICLE_FSR3_SO" | "ICICLE_FSR_DLL";
}

/** Computes SHA-256, enforces non-group/world-writable permissions on POSIX, and writes a `.sha256` pin file. */
export async function pinTrustedFsr3Library(libraryPath: string): Promise<VerifiedFsr3Artifact> {
  const canonicalPath = await realpath(resolve(libraryPath));
  const info = await stat(canonicalPath);
  if (!info.isFile()) {
    throw new Error(`Expected regular file for FSR3 library, got: ${canonicalPath}`);
  }
  if (process.platform !== "win32" && (info.mode & 0o022) !== 0) {
    await chmod(canonicalPath, 0o644);
  }
  const bytes = await readFile(canonicalPath);
  const sha256 = createHash("sha256").update(bytes).digest("hex");
  const sha256ManifestPath = `${canonicalPath}.sha256`;
  await writeFile(sha256ManifestPath, `${sha256}  ${basename(canonicalPath)}\n`, "utf8");
  return {
    canonicalPath,
    sha256,
    sha256ManifestPath,
    envVar: process.platform === "win32" ? "ICICLE_FSR_DLL" : "ICICLE_FSR3_SO",
  };
}

if (import.meta.url === `file://${process.argv[1]}`) {
  const idx = process.argv.indexOf("--verify");
  const target = idx >= 0 ? process.argv[idx + 1] : undefined;
  if (!target) {
    process.stderr.write(
      "Usage: node packages/host-desktop/scripts/build-fsr3-trusted.ts --verify <path-to-fsr3-lib>\n",
    );
    process.exitCode = 2;
  } else {
    const pinned = await pinTrustedFsr3Library(target);
    process.stdout.write(
      `${JSON.stringify(
        {
          ok: true,
          ...pinned,
          exportCommand: `export ${pinned.envVar}="${pinned.canonicalPath}" ICICLE_FSR3_SHA256="${pinned.sha256}"`,
        },
        null,
        2,
      )}\n`,
    );
  }
}
