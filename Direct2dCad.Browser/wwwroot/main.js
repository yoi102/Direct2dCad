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

  // Boot the .NET WebAssembly runtime and fetch the Pan-CJK fallback font in parallel.
  // loadAllSatelliteResources ensures zh-CN and ja-JP localized resources are always available
  // for dynamic language switching regardless of the browser's initial locale.
  const [runtime, cjkBytes] = await Promise.all([
    dotnet
      .withDiagnosticTracing(false)
      .withConfig({ loadAllSatelliteResources: true })
      .withApplicationArgumentsFromQuery()
      .create(),
    fetchCjkFallbackFont()
  ]);

  if (cjkBytes) {
    cadInterop.setCjkFontBytes(cjkBytes);
  }

  const { setModuleImports, runMain, getConfig } = runtime;
  setModuleImports('cad-interop.js', cadInterop);
  setStatus('正在启动 Direct2dCad 界面…');

  const config = getConfig();
  await runMain(config.mainAssemblyName, [globalThis.location.href]);
} catch (err) {
  console.error('[Direct2dCad.Browser] Boot failed:', err);
  setStatus('启动失败：' + (err?.message ?? String(err)));
}
