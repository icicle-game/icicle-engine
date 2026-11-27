// Stands in for the Host in the Material editor's tests: an App with a Material-like authored
// Asset Kind, stepped in real time and served to the Editor's client.
import {
  type App,
  type AssetKind,
  AssetKindKind,
  AssetSourceKind,
  type AssetStore,
  AssetsResource,
  createApp,
  createInspectionClient,
  definePlugin,
  drive,
  IcicleError,
  type InspectionClient,
  InspectionMethodKind,
  InspectionPlugin,
  inspectionMethod,
  type JsonObject,
  memoryAssetSource,
  type Optional,
  parseDocument,
  schema,
  serveInspection,
  stopDriver,
  tomlText,
} from "@icicle-engine/core";
import type { Session } from "../app-sessions.ts";

/** Decodes JSON or TOML; a `params.bad` param is an issue, as a Material's bad param is. */
const material: AssetKind<JsonObject> = {
  id: "icicle.material",
  extensions: [".imaterial"],
  decode(bytes) {
    const json = parseDocument(new TextDecoder().decode(bytes)) as JsonObject;
    if ((json.params as Optional<JsonObject>)?.bad !== undefined) {
      throw Object.assign(new Error("params.bad: is bad"), {
        issues: [{ path: "params.bad", message: "is bad" }],
      });
    }
    return json;
  },
  author: (json) => new TextEncoder().encode(tomlText(json as JsonObject)),
};

/** Stands in for RenderPlugin's `render.thumbnail`: a ready Material's Thumbnail is its JSON. */
const thumbnail = inspectionMethod({
  id: "render.thumbnail",
  summary: "Draws a ready Asset as a Thumbnail.",
  effect: "read",
  params: schema.object({
    ref: schema.string(),
    size: schema.optional(schema.integer()),
    inline: schema.optional(schema.literal("preview")),
    file: schema.optional(schema.literal(false)),
  }),
  result: schema.raw<unknown>({}),
  handle({ ref }, app) {
    const handle = (app.world.resource(AssetsResource) as AssetStore).refs().indexOf(ref) + 1;
    const info = handle > 0 ? app.assets.info(handle) : undefined;
    if (info?.state !== "ready" || info.pending) {
      throw new IcicleError("icicle.bad_state", "Not ready.");
    }
    const base64 = btoa(JSON.stringify(app.assets.get(handle)));
    return { ref, generation: info.generation, preview: { width: 1, height: 1, base64 } };
  },
});

const color4 = {
  type: "array",
  minItems: 4,
  maxItems: 4,
  items: { type: "number", minimum: 0, maximum: 1 },
  "x-icicle": { color: { space: "linear", premultiplied: false } },
};
const texture = {
  type: ["string", "null"],
  pattern: "^icicle\\.(texture|image):",
  "x-icicle": { asset: "icicle.texture" },
};
/** A Material JSON Schema of `id` with these params and switches. */
const model = (id: string, params: JsonObject, switches: string[]): JsonObject => ({
  type: "object",
  properties: {
    shadingModel: { const: id },
    params: { type: "object", properties: params },
    renderState: {
      type: "object",
      properties: {
        alphaMode: { enum: ["opaque", "mask"], default: "opaque" },
        doubleSided: { type: "boolean", default: false },
      },
    },
    switches: {
      type: "object",
      properties: Object.fromEntries(switches.map((s) => [s, { type: "boolean", default: false }])),
    },
  },
});

/** Stands in for RenderPlugin's `render.shading_models`: pbr, toon and the depth-only model. */
const shadingModels = inspectionMethod({
  id: "render.shading_models",
  summary: "Lists the Shading Models.",
  effect: "read",
  params: schema.object({}),
  result: schema.raw<unknown>({}),
  handle: () => ({
    models: [
      model(
        "icicle.pbr@1",
        {
          baseColorFactor: { ...color4, default: [1, 1, 1, 1] },
          baseColorTexture: { ...texture, default: null },
          metallicFactor: { type: "number", minimum: 0, maximum: 1, default: 1 },
          anisotropyStrength: {
            type: "number",
            default: 0,
            description: "Not evaluated yet: stored and validated, but it changes nothing.",
            "x-icicle": { evaluated: false },
          },
        },
        [],
      ),
      model(
        "icicle.toon@1",
        {
          baseColorFactor: { ...color4, default: [1, 1, 1, 1] },
          baseColorTexture: { ...texture, default: null },
          shadeColorFactor: { ...color4, default: [0, 0, 0, 1] },
        },
        ["rim"],
      ),
      model("icicle.positionOnly@1", {}, []),
    ].map((schema) => ({
      id: ((schema.properties as JsonObject).shadingModel as JsonObject).const,
      schema,
    })),
    default: "icicle.pbr@1",
  }),
});

const stops: (() => void)[] = [];
/** Stops the Apps made so far. */
export const stopMaterialApps = (): void => {
  for (const stop of stops.splice(0)) stop();
};

export const red: JsonObject = {
  shadingModel: "icicle.pbr@1",
  params: { baseColorFactor: [1, 0, 0, 1] },
};

export interface MaterialApp {
  readonly app: App;
  readonly client: InspectionClient;
  readonly session: Session;
  readonly calls: readonly Call[];
  readonly errors: readonly Error[];
  /** The most asset.preview calls waiting for their answers at once. */
  readonly mostInFlight: () => number;
  /** How many asset.preview calls came while the one before had yet to take effect. */
  readonly early: () => number;
  readonly called: (method: string) => Call[];
}
type Call = { method: string; params: { [key: string]: unknown } };

/** A Session of a new App, stepped in real time, whose files are `files`; `calls` logs its calls. */
export async function materialApp(
  files: Record<string, string> = { "m.imaterial": tomlText(red) },
): Promise<MaterialApp> {
  const game = definePlugin({
    name: "icicle.test_material",
    build: (app) =>
      void app
        .add(AssetKindKind, material)
        .add(AssetSourceKind, memoryAssetSource("icicle.test_files", files))
        .add(InspectionMethodKind, thumbnail)
        .add(InspectionMethodKind, shadingModels),
  });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  await app.start();
  drive(app, (step) => setTimeout(() => step(performance.now()), 1));
  stops.push(() => stopDriver(app));
  const listeners = new Map<number, (result: unknown) => void>();
  const send = serveInspection(app, {
    notify(message) {
      const { params } = JSON.parse(message);
      listeners.get(params.subscription)?.(params.result);
    },
  });
  const calls: Call[] = [];
  let inFlight = 0;
  let mostInFlight = 0;
  /** The previews sent while the one before had yet to take effect. */
  let early = 0;
  let previewing: Optional<number>;
  const client = createInspectionClient(async (message) => {
    const { method, params } = JSON.parse(message);
    calls.push({ method, params });
    if (method !== "asset.preview") return send(message);
    mostInFlight = Math.max(mostInFlight, ++inFlight);
    if (previewing !== undefined && app.assets.info(previewing).pending) early++;
    try {
      const answer = (await send(message)) as string;
      previewing = JSON.parse(answer).result?.handle ?? previewing;
      return answer;
    } finally {
      inFlight--;
    }
  });
  const errors: Error[] = [];
  const session = {
    client,
    assets: {},
    report: (e: Error) => errors.push(e),
    async subscribe(method: string, listener: (result: unknown) => void) {
      const { subscription } = await client.call("rpc.subscribe", { method });
      listeners.set(subscription, listener);
      return () => listeners.delete(subscription);
    },
  } as unknown as Session;
  return {
    app,
    client,
    session,
    calls,
    errors,
    mostInFlight: () => mostInFlight,
    early: () => early,
    called: (method: string) => calls.filter((c) => c.method === method),
  };
}
