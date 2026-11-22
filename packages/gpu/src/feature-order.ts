export interface Anchored {
  readonly id: string;
  readonly before?: readonly string[];
  readonly after?: readonly string[];
  readonly publishes?: readonly string[];
}

/** A registered feature id and the implementation that runs under it. */
export interface FeatureSlot<F> {
  readonly id: string;
  readonly feature: F;
  readonly disabled: boolean;
}

/**
 * Orders registered features by their `before`/`after` anchors, ties by registration order, then
 * applies replacements (which keep the id, position and anchors they replace) and disables.
 * Anchors to unregistered ids are ignored.
 */
export function orderFeatures<F extends Anchored>(
  features: readonly F[],
  replace: Readonly<Record<string, F>>,
  disable: readonly string[],
): FeatureSlot<F>[] {
  const index = new Map(features.map((f, i) => [f.id, i]));
  if (index.size !== features.length) {
    const duplicate = features.find((f, i) => index.get(f.id) !== i);
    throw new Error(`Render Feature "${duplicate?.id}" is registered twice`);
  }
  for (const id of [...Object.keys(replace), ...disable]) {
    if (!index.has(id)) throw new Error(`No Render Feature "${id}" is registered`);
  }
  const predecessors = features.map(() => new Set<number>());
  features.forEach((f, i) => {
    for (const id of f.after ?? []) {
      const j = index.get(id);
      if (j !== undefined) predecessors[i]?.add(j);
    }
    for (const id of f.before ?? []) {
      const j = index.get(id);
      if (j !== undefined) predecessors[j]?.add(i);
    }
  });
  const done = new Set<number>();
  const order: number[] = [];
  while (order.length < features.length) {
    const next = features.findIndex(
      (_, i) => !done.has(i) && [...(predecessors[i] ?? [])].every((j) => done.has(j)),
    );
    if (next < 0) {
      const stuck = features.filter((_, i) => !done.has(i)).map((f) => `"${f.id}"`);
      throw new Error(`Render Features ${stuck.join(", ")} have cyclic before/after anchors`);
    }
    done.add(next);
    order.push(next);
  }
  return order.map((i) => {
    const original = features[i] as F;
    const replacement = replace[original.id];
    const missing = original.publishes?.find((name) => !replacement?.publishes?.includes(name));
    if (replacement && missing !== undefined) {
      throw new Error(
        `"${replacement.id}" cannot replace Render Feature "${original.id}": it does not publish "${missing}"`,
      );
    }
    return {
      id: original.id,
      feature: replacement ?? original,
      disabled: disable.includes(original.id),
    };
  });
}
