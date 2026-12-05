import { dotnet } from './_framework/dotnet.js';

try {
  const { getAssemblyExports, getConfig } = await dotnet.create();
  const config = getConfig();
  const exports = await getAssemblyExports(config.mainAssemblyName);
  const bridgeUrl = new URL('./icicle-browser.js', import.meta.url).href;
  const textWasmUrl = new URL('./icicle-text.wasm', import.meta.url).href;
  const json = await exports.Icicle.WebRunner.WebBoot.BootAsync(bridgeUrl, textWasmUrl);
  const parsed = JSON.parse(json);
  window.__icicleBootResult = parsed;
  document.documentElement.dataset.icicleBoot = parsed.ok ? 'ok' : 'error';
  console.log('[icicle-webrunner] boot result:', json);
} catch (err) {
  const message = err instanceof Error ? `${err.name}: ${err.message}\n${err.stack ?? ''}` : String(err);
  window.__icicleBootResult = { ok: false, error: message };
  document.documentElement.dataset.icicleBoot = 'error';
  console.error('[icicle-webrunner] boot failed:', err);
}
