import {
  type AssetKind,
  AssetKindKind,
  AssetsResource,
  asset,
  ComponentKind,
  component,
  definePlugin,
  type Importer,
  ImporterKind,
  type Plugin,
  query,
  res,
  schema,
  system,
  Update,
  u32,
  write,
} from "@icicle-engine/core";

/** How many times the Importer ran in this process. */
export const imports = { count: 0 };

const text: AssetKind<string> = {
  id: "game.text",
  decode: (bytes) => new TextDecoder().decode(bytes),
};

/** A `.pair` file `a|b` imports to `#left` (`a`) and `#right` (`b`); `fail` makes it throw. */
const pair: Importer<{ fail: boolean }> = {
  id: "game.pair",
  version: 1,
  extensions: [".pair"],
  produces: ["game.text"],
  settings: schema.object({ fail: schema.boolean() }),
  defaults: { fail: false },
  async import(ctx) {
    imports.count++;
    if (ctx.settings.fail) throw new Error("This pair is set to fail.");
    const [left = "", right = ""] = new TextDecoder().decode(await ctx.read(ctx.path)).split("|");
    const utf8 = new TextEncoder();
    return { left: utf8.encode(left), right: utf8.encode(right) };
  },
};

/** Holds a text Asset and, once it is ready, its length, so the World Hash covers its data. */
const Label = component("game.Label", 1, { text: asset("game.text"), length: u32 });

/** A Game for bake tests: `.pair` files import to text Assets that Labels measure. */
const game: Plugin = definePlugin({
  name: "game",
  build(app) {
    app
      .add(AssetKindKind, text)
      .add(ImporterKind, pair)
      .add(ComponentKind, Label)
      .addSystems(Update, [
        system(
          "game.measure",
          { labels: query([write(Label)]), assets: res(AssetsResource) },
          ({ labels, assets }) => {
            labels.forEach((label) => {
              if (label.text === 0 || assets.info(label.text).state !== "ready") return;
              label.length = (assets.get(label.text) as string).length;
            });
          },
        ),
      ]);
  },
});
export default game;
