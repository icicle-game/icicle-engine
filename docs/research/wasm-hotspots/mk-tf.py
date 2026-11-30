# TS fix of propagate: `any` once per run and World tick, not per Slice.
p = "core/src/query.ts"
s = read(p)
s = s.replace("""      for (const [archetype, match] of archetypes()) {
        for (const chunk of archetype.chunks) {
          if (chunk.length > 0 && passesChanged(chunk, match)) return true;
        }
      }
      return false;
    },
  };
  return q;""", """      if (anyTick === world.tick) return anyResult;
      anyTick = world.tick;
      anyResult = false;
      for (const [archetype, match] of archetypes()) {
        for (const chunk of archetype.chunks) {
          if (chunk.length > 0 && passesChanged(chunk, match)) return (anyResult = true);
        }
      }
      return false;
    },
  };
  let anyTick: Optional<number>;
  let anyResult = false;
  return q;""")
write("ts", p, s)
