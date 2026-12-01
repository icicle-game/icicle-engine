import { k } from "./lib.mts";
const { createApp } = k;
for (let i = 0; i <= 400; i++) { const a = createApp({ plugins: [k.TransformPlugin] }); await a.start(); a.world.spawn([k.Transform]); a.step(0.016); await a.dispose(); if (i % 100 === 0) console.log(i, Math.round(process.memoryUsage().rss / 5e7) * 50); }
