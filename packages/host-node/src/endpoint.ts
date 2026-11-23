import { mkdir, readFile, rm } from "node:fs/promises";
import { dirname, join, resolve } from "node:path";
import { type EndpointFile, endpointFile, IcicleError } from "@icicle-engine/core";
import { writeWhole } from "./file-asset-source.ts";

/**
 * `url` with a leading `auto` swapped for the endpoint in the Endpoint File of the Project
 * directory `project`: `auto` for the latest App, `auto/<appId>` for one. Any other url is as given.
 */
export async function endpointUrl(url: string, project: string): Promise<string> {
  const auto = /^auto(\/.*)?$/.exec(url);
  if (!auto) return url;
  const file = join(resolve(project), endpointFile);
  const text = await readFile(file, "utf8").catch((e: NodeJS.ErrnoException) => {
    throw new IcicleError(
      "icicle.disconnected",
      `No server of the Project is running: ${e.message}`,
      {
        hint: "Start the Editor, a dev server or icicle serve --http on the Project, or give the url.",
      },
    );
  });
  return `${(JSON.parse(text) as EndpointFile).url}${auto[1] ?? ""}`;
}

/**
 * Writes the Endpoint File of the Project at `root`. Resolves to what removes it, unless another
 * server of the Project has written its own since.
 */
export async function writeEndpointFile(
  root: string,
  endpoint: EndpointFile,
): Promise<() => Promise<void>> {
  const file = join(root, endpointFile);
  await mkdir(dirname(file), { recursive: true });
  await writeWhole(file, new TextEncoder().encode(`${JSON.stringify(endpoint, null, 2)}\n`));
  return async () => {
    const now = await readFile(file, "utf8").catch(() => "{}");
    if (JSON.parse(now).url === endpoint.url) await rm(file, { force: true });
  };
}
