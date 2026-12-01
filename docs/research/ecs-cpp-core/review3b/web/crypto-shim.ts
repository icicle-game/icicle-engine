export function createHash(_: string) { let a = 0x811c9dc5, b = 0x1000193;
  const add = (n: number) => { a = Math.imul(a ^ n, 0x1000193); b = Math.imul(b ^ (n + 1), 0x5bd1e995); };
  const h = { update(x: any) { if (typeof x === "string") for (let i = 0; i < x.length; i++) add(x.charCodeAt(i)); else for (const n of x) add(n); return h; },
    digest: () => [a, b].map((n) => (n >>> 0).toString(16).padStart(8, "0")).join("") }; return h; }
export const randomUUID = () => crypto.randomUUID();
