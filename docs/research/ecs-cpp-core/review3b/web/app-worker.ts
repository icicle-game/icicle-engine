import { serve } from "./tests.ts";
addEventListener("message", async ({ data }: any) => postMessage({ id: data.id, r: await serve(data.name, data.arg) }));
postMessage({ id: -1 });
