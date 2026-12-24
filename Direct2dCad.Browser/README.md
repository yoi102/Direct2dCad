# Direct2dCad.Browser — WebAssembly Web CAD Client

`Direct2dCad.Browser` runs Direct2dCad directly in modern web browsers using **.NET 11 WebAssembly**, **Avalonia.Browser 12.2.1**, the shared **Direct2dCad.Avalonia.UI** workspace, and **Direct2dCad.Rendering.Skia** (WebGL2 with WebGL1 and Software2D fallbacks).

## Prerequisites

- .NET 11 SDK (`global.json` pins 11.0.100 within the same feature band)
- .NET WebAssembly build tools workload:

```powershell
dotnet workload install wasm-tools
```

## Run Locally

```powershell
# Standalone WebAssembly client (default http://127.0.0.1:5280)
dotnet run --project Direct2dCad.Browser/Direct2dCad.Browser.csproj
```

To use the **Cloud** workspace button locally, start `Direct2dCad.Server` in a second terminal (`http://127.0.0.1:5290`):

```powershell
dotnet run --project Direct2dCad.Server/Direct2dCad.Server.csproj
```

For single-origin production hosting (Docker compiles both `Direct2dCad.Browser` and `Direct2dCad.Server` into one image):

```bash
docker compose up --build -d
# Open http://localhost:5290
```

## Release Publish

Debug builds use the fast .NET WASM interpreter; Release builds enable Mono AOT (`RunAOTCompilation=true`, `WasmBuildNative=true`):

```powershell
dotnet publish Direct2dCad.Browser/Direct2dCad.Browser.csproj -c Release -o ./artifacts/browser-publish
```

Point `Direct2dCad.Server`'s `CadCloud:StaticWebRoot` to the published `wwwroot` directory to serve both UI and API from one origin.

## Capabilities & Browser Integrations

- **Rendering & HiDPI**: Uses `Direct2dCad.Rendering.Skia` via `Avalonia.Browser` (`WebGL2` → `WebGL1` → `Software2D`), preserving native `devicePixelRatio` backing resolution.
- **Multilingual UI & CJK Fonts**: Bundles `Avalonia.Fonts.Inter` and stages `NotoSansCJK-Regular.otf` (`PrintSharp.Fonts.NotoSansCjk`) as a static web asset loaded in parallel with the .NET WASM runtime (`wwwroot/main.js`). Loads full ICU data and all satellite resources so switching between English, Japanese (`日本語`), and Simplified Chinese (`中文`) works at runtime regardless of browser locale.
- **File Open, Drag-and-Drop & Export**:
  - Open `.d2cad`, `.dxf`, and images via HTML5 `IStorageProvider` file pickers (`BrowserFileDialogService`) or by **dragging and dropping `.d2cad` / `.dxf` files directly onto the browser window**.
  - Dropped or picked browser files are streamed into the WASM virtual filesystem (with a 600 MB safety cap and filename sanitization) before entering the standard `MainViewModel.OpenFilesAsync` / DXF import flow.
  - Saving or exporting (`.d2cad`, `.dxf`, `.svg`, `.pdf`, `.png`) triggers browser Blob downloads — or syncs automatically to the cloud server when the drawing was opened from Cloud Workspace (`Ctrl+S`). Printing renders vector PDF and opens it in a new browser tab (falling back to download if popups are blocked).
- **Browser Input Guards (`wwwroot/cad-interop.js`)**: Suppresses the browser's default right-click context menu (so CAD right-drag pan, radial menu, and CAD context menu work cleanly), `Ctrl+Wheel` page zoom, `Ctrl+S/O/P/F` browser dialogs, and fallback window-level drop navigation.
- **Browser Persistence**: Stores user preferences, workspace settings, toolbox/dock layout, recent file list, and cloud session tokens in `window.localStorage`.

## Differences from Windows Desktop Editions

- **No floating dock windows**: Runs in Avalonia's `ISingleViewApplicationLifetime` single-viewport shell; docked side/bottom panels and auto-hide work inside the browser tab.
- **Windows OLE objects**: Preserved untouched in `.d2cad` files and rendered with a Skia read-only placeholder frame; in-place OLE editing requires Windows desktop.
- **AI / MCP**: Local MCP listeners and local Codex CLI (`codex app-server`) are desktop-only; in Web mode, configure an HTTP OpenAI-compatible endpoint (such as LM Studio with CORS enabled) in AI settings.
- **Recovery & auto-update checks**: Disabled in the single-tab browser host.

## Testing

```powershell
# Headless Skia + CJK font + Cloud UI + drag-and-drop unit/UI tests
dotnet test Direct2dCad.Avalonia.UI.Tests/Direct2dCad.Avalonia.UI.Tests.csproj

# Real Chromium + live WASM Playwright E2E tests (boots Server + Browser automatically)
dotnet build Direct2dCad.Server/Direct2dCad.Server.csproj
dotnet build Direct2dCad.Browser/Direct2dCad.Browser.csproj
dotnet test Direct2dCad.Browser.E2E.Tests/Direct2dCad.Browser.E2E.Tests.csproj
```
