import { dotnet } from './_framework/dotnet.js';
import * as cadInterop from './cad-interop.js';

const statusEl = document.getElementById('cad-splash-status');
const setStatus = (text) => {
  if (statusEl) statusEl.textContent = text;
};

async function fetchCjkFallbackFont() {
  try {
    const response = await fetch('./fonts/NotoSansCJK-Regular.otf', { cache: 'force-cache' });
    if (!response.ok) return null;
    const buffer = await response.arrayBuffer();
    return buffer.byteLength > 0 ? new Uint8Array(buffer) : null;
  } catch (err) {
    console.warn('[Direct2dCad.Browser] Optional CJK fallback font unavailable:', err);
    return null;
  }
}

try {
  const isBrowser = typeof window !== 'undefined';
  if (!isBrowser) throw new Error('Expected browser environment.');

  cadInterop.installBrowserInputGuards();

  // Start fetching the Pan-CJK fallback font in parallel with the .NET WebAssembly runtime.
  // Never block first paint on a slow WAN font download: if the font resolves from browser cache
  // or fast LAN before runtime boot finishes, it is ready on frame 0; otherwise it finishes loading
  // asynchronously in the background and upgrades Avalonia/Skia live without stalling startup.
  const cjkPromise = fetchCjkFallbackFont().then((bytes) => {
    if (bytes) cadInterop.setCjkFontBytes(bytes);
    return bytes;
  });
  cadInterop.setCjkFontPromise(cjkPromise);

  // loadAllSatelliteResources ensures zh-CN and ja-JP localized resources are always available
  // for dynamic language switching regardless of the browser's initial locale.
  const runtime = await dotnet
    .withDiagnosticTracing(false)
    .withConfig({ loadAllSatelliteResources: true })
    .withApplicationArgumentsFromQuery()
    .create();

  // Give browser-cached / LAN font fetches a brief 120 ms window so frame 0 renders with CJK ready
  // without ever stalling slow connections.
  await Promise.race([cjkPromise, new Promise((resolve) => setTimeout(resolve, 120))]);

  const { setModuleImports, runMain, getConfig } = runtime;
  setModuleImports('cad-interop.js', cadInterop);
  setStatus('正在启动 Direct2dCad 界面…');

  const config = getConfig();
  await runMain(config.mainAssemblyName, [globalThis.location.href]);
} catch (err) {
  console.error('[Direct2dCad.Browser] Boot failed:', err);
  setStatus('启动失败：' + (err?.message ?? String(err)));
}
