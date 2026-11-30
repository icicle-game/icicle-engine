import { baseName } from "../paths.ts";

const IMPORTS = [
  "defineComponent",
  "defineSystem",
  "f32",
  "query",
  "read",
  "res",
  "Time",
  "Transform",
  "Update",
  "write",
];

/** The text of a new Script at `stem`, its Asset Path without an ending: a Component and a System by its name. */
export function scriptText(stem: string): string {
  const words = baseName(stem).split(/[-_]+/).filter(Boolean);
  const name = words.map((w) => w[0]?.toUpperCase() + w.slice(1)).join("");
  const Pascal = IMPORTS.includes(name) ? `${name}Component` : name;
  const camel = Pascal[0]?.toLowerCase() + Pascal.slice(1);
  return `import {
${IMPORTS.map((i) => `  ${i},\n`).join("")}} from "@icicle-engine/core";

export const ${Pascal} = defineComponent("game.${Pascal}", {
  speed: f32,
});

/** Registered by the Game's Plugin: \`register: [${Pascal}, ${camel}System]\`. */
export const ${camel}System = defineSystem({
  id: "game.${camel}",
  on: Update,
  params: { q: query([read(${Pascal}), write(Transform)]), time: res(Time) },
  run({ q, time }) {
    q.forEach(({ speed }, t) => {
      const [x, y, z] = t.translation;
      t.translation = [x, y + speed * time.dt, z];
    });
  },
});
`;
}
