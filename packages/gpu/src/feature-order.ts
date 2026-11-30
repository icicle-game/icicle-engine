export interface Anchored {
  readonly id: string;
  readonly before?: readonly string[];
  readonly after?: readonly string[];
}

/**
 * Orders registered features by their `before`/`after` anchors, ties by registration order.
 * Anchors to unregistered ids are ignored.
 */
export function orderFeatures<F extends Anchored>(features: readonly F[]): F[] {
  const index = new Map(features.map((f, i) => [f.id, i]));
  if (index.size !== features.length) {
    const duplicate = features.find((f, i) => index.get(f.id) !== i);
    throw new Error(`Render Feature "${duplicate?.id}" is registered twice`);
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
  return order.map((i) => features[i] as F);
}
