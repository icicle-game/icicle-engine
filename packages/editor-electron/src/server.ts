import { createRequire } from "node:module";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { icicle } from "@icicle-engine/vite";
import solid from "@solidjs/vite-plugin";
import {
  createServer,
  normalizePath,
  type Plugin,
  searchForWorkspaceRoot,
  type ViteDevServer,
} from "vite";

/** Where the dev server serves the Editor page. */
export const editorPath = "/__icicle/editor/";

const pageDir = fileURLToPath(new URL("./page/", import.meta.url));
const editorSrc = normalizePath(
  dirname(fileURLToPath(import.meta.resolve("@icicle-engine/editor"))),
);

/**
 * Serves the Editor page at `/__icicle/editor/` from this package, next to the Project's own files,
 * with the Editor's TSX compiled by Solid; the Game's modules and the Project's pages are left as
 * they are.
 */
export function editorPage(): Plugin[] {
  const page: Plugin = {
    name: "icicle-editor",
    config: (config) => ({
      // The page's modules live in this package, which may sit outside the Project's workspace.
      server: {
        fs: {
          allow: [
            searchForWorkspaceRoot(config.root ?? process.cwd()),
            searchForWorkspaceRoot(fileURLToPath(new URL(".", import.meta.url))),
          ],
        },
      },
      // The App Worker and the Game must use the same Registry kinds and Components.
      resolve: {
        alias: [
          {
            find: /^@icicle-engine\/core$/,
            replacement: normalizePath(
              createRequire(import.meta.url).resolve("@icicle-engine/core"),
            ),
          },
        ],
      },
      // Pre-bundles the page's dependencies at start, like the Project's own pages: one found
      // mid-session would re-bundle them all and fail the App Worker importing the Game.
      optimizeDeps: { entries: [normalizePath(join(pageDir, "index.html"))] },
    }),
    configureServer(server) {
      // Vite then serves the page's files itself, with the Project's headers and HMR client.
      server.middlewares.use((req, _res, next) => {
        if (req.url?.startsWith(editorPath)) {
          const file = req.url.slice(editorPath.length);
          req.url = `/@fs${pageDir}${file === "" || file.startsWith("?") ? `index.html${file}` : file}`;
        }
        next();
      });
    },
  };
  return [
    page,
    // Performance tracks would go into every page the server serves, the Project's too.
    ...solid({
      // @lucide/solid is published as uncompiled JSX for Solid to compile.
      include: [`${editorSrc}/**/*.tsx`, "**/node_modules/@lucide/solid/dist/source/**/*.jsx"],
      performanceTracks: false,
      refresh: false,
    }),
  ];
}

/** Starts a dev server on the Project directory that serves the Editor page; local clients only. */
export async function serveProject(projectDir: string): Promise<ViteDevServer> {
  const server = await createServer({
    root: projectDir,
    configFile: false,
    plugins: [icicle(), editorPage()],
    server: { host: "127.0.0.1", port: 0 },
  });
  return server.listen();
}
