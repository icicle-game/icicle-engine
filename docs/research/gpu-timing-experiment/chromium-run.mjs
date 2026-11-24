// node chromium-run.mjs <repoRoot> <label> [chromium flags...]
import { createRequire } from "node:module";
import { serve } from "./serve.mjs";

const require = createRequire(`${process.argv[2]}/`);
const { chromium } = require("playwright");
const label = process.argv[3];
const args = process.argv.slice(4);
const server = await serve(18765);
const browser = await chromium.launch({ headless: true, args });
const page = await browser.newPage();
page.on("console", (m) => process.stderr.write(`[console] ${m.text()}\n`));
await page.goto("http://127.0.0.1:18765/page.html");
await page.waitForFunction(() => window.__ready);
const r = await page.evaluate(() => window.__run());
console.log(JSON.stringify({ label, args, ...r }));
await browser.close();
server.close();
