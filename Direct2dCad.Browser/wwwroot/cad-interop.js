let cjkFontBytes = null;
let cjkFontPromise = null;

export function setCjkFontBytes(bytes) {
  cjkFontBytes = bytes instanceof Uint8Array && bytes.byteLength > 0 ? bytes : null;
}

export function setCjkFontPromise(promise) {
  cjkFontPromise = promise || null;
}

export function getCjkFontBytes() {
  return cjkFontBytes;
}

export async function awaitCjkFontReady() {
  if (cjkFontBytes) return true;
  if (!cjkFontPromise) return false;
  try {
    const bytes = await cjkFontPromise;
    if (bytes instanceof Uint8Array && bytes.byteLength > 0) {
      cjkFontBytes = bytes;
      return true;
    }
  } catch {
    // Optional font fallback.
  }
  return false;
}

export function clearCjkFontBytes() {
  cjkFontBytes = null;
  cjkFontPromise = null;
}

export function installBrowserInputGuards() {
  const host = document.getElementById('out') || document.body;
  if (host) {
    // Suppress native browser right-click menu so CAD right-drag pan, radial menu, and CAD context menu work cleanly.
    host.addEventListener('contextmenu', (e) => {
      e.preventDefault();
    });
    // Prevent browser page pinch/zoom when holding Ctrl+Wheel over the CAD canvas.
    host.addEventListener('wheel', (e) => {
      if (e.ctrlKey || e.metaKey) {
        e.preventDefault();
      }
    }, { passive: false });
  }

  // Prevent browser default dialogs for CAD keyboard shortcuts while still letting events reach Avalonia.
  window.addEventListener('keydown', (e) => {
    if (!(e.ctrlKey || e.metaKey) || e.altKey) return;
    const key = (e.key || '').toLowerCase();
    if (key === 's' || key === 'o' || key === 'p' || key === 'f') {
      e.preventDefault();
    }
  });

  // Fallback guard so dropping a file outside the mounted Avalonia surface (e.g. over the splash screen)
  // never navigates the tab away and discards unsaved work; Avalonia's own listener runs first on #out.
  window.addEventListener('dragover', (e) => {
    if (!e.defaultPrevented) {
      e.preventDefault();
      if (e.dataTransfer) e.dataTransfer.dropEffect = 'none';
    }
  });
  window.addEventListener('drop', (e) => {
    if (!e.defaultPrevented) {
      e.preventDefault();
    }
  });
}

export function downloadFile(fileName, mimeType, bytes) {
  const blob = new Blob([bytes], { type: mimeType || 'application/octet-stream' });
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = fileName || 'drawing.d2cad';
  a.style.display = 'none';
  document.body.appendChild(a);
  a.click();
  setTimeout(() => {
    URL.revokeObjectURL(url);
    a.remove();
  }, 1500);
}

export function openPdfInTab(bytes, fileName) {
  const blob = new Blob([bytes], { type: 'application/pdf' });
  const url = URL.createObjectURL(blob);
  const opened = window.open(url, '_blank', 'noopener');
  if (!opened) {
    downloadFile(fileName || 'drawing.pdf', 'application/pdf', bytes);
    return false;
  }
  setTimeout(() => URL.revokeObjectURL(url), 60_000);
  return true;
}

export function storageGet(key) {
  try {
    return window.localStorage.getItem(key);
  } catch {
    return null;
  }
}

export function storageSet(key, value) {
  try {
    window.localStorage.setItem(key, value);
    return true;
  } catch {
    return false;
  }
}

export function openUrl(url) {
  try {
    return window.open(url, '_blank', 'noopener') !== null;
  } catch {
    return false;
  }
}

export function hideSplash() {
  const splash = document.getElementById('cad-splash');
  if (splash) splash.remove();
}

export function getOrigin() {
  try {
    return window.location.origin || 'http://127.0.0.1:5290';
  } catch {
    return 'http://127.0.0.1:5290';
  }
}
