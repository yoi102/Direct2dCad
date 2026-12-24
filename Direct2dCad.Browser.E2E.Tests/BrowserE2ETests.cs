using Microsoft.Playwright;
using SkiaSharp;

namespace Direct2dCad.Browser.E2E.Tests;

[Trait("Category", "BrowserE2E")]
public sealed class BrowserE2ETests
{
    [Fact]
    public async Task WebCadBootsDrawsAlignedCircleGuardsBrowserInputsSwitchesLanguagesAndOpensCloudWorkspace()
    {
        await using var fixture = new BrowserE2EFixture();
        await fixture.StartAsync();

        var screenshotDir = Environment.GetEnvironmentVariable("DIRECT2DCAD_E2E_SCREENSHOT_DIR");
        if (!string.IsNullOrWhiteSpace(screenshotDir))
            Directory.CreateDirectory(screenshotDir);

        await using var context = await fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            // Browser is launched with --window-size=1280,800 --force-device-scale-factor=1.5 and NoViewport so
            // Playwright does not inject CDP Emulation.setDeviceMetricsOverride (preserving native 150% DPI ResizeObserver).
            ViewportSize = ViewportSize.NoViewport,
            Locale = "en-US"
        });
        var page = await context.NewPageAsync();

        var pageErrors = new List<string>();
        var consoleErrors = new List<string>();
        var cjkFontStatus = 0;

        page.PageError += (_, err) => pageErrors.Add(err);
        page.Console += (_, msg) =>
        {
            if (string.Equals(msg.Type, "error", StringComparison.OrdinalIgnoreCase))
                consoleErrors.Add(msg.Text);
        };
        page.Response += (_, resp) =>
        {
            if (resp.Url.Contains("NotoSansCJK-Regular.otf", StringComparison.OrdinalIgnoreCase))
                cjkFontStatus = resp.Status;
        };

        await page.GotoAsync(fixture.BrowserUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.DOMContentLoaded,
            Timeout = 60_000
        });

        // 1. Wait until the WebAssembly + WebGL2/Skia Avalonia shell finishes booting and hides the splash screen.
        await page.Locator("#cad-splash").WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Detached,
            Timeout = 90_000
        });
        await page.WaitForTimeoutAsync(800);

        Assert.Equal(200, cjkFontStatus);
        Assert.Empty(pageErrors);

        var canvasBox = await page.Locator("#out canvas").First.BoundingBoxAsync();
        Assert.NotNull(canvasBox);
        var vw = canvasBox!.Width;
        var vh = canvasBox.Height;
        Assert.True(vw >= 1200 && vh >= 740,
            $"Expected full-viewport Avalonia canvas, got {vw}x{vh}.");

        // Confirm true 150% HiDPI backing store (backing canvas pixels == CSS pixels * 1.5).
        var dprMetrics = await page.EvaluateAsync<double[]>("""
            () => {
              const c = document.querySelector('#out canvas');
              return [window.devicePixelRatio, c.width, c.height, c.clientWidth, c.clientHeight];
            }
            """);
        Assert.Equal(1.5, dprMetrics[0], 2);
        Assert.InRange(dprMetrics[1] / dprMetrics[3], 1.45, 1.55);

        await SaveShotAsync(page, screenshotDir, "01-welcome.png");

        // 2. Verify browser input guards suppress native contextmenu, Ctrl+S/O/P/F, and Ctrl+Wheel zoom.
        var guardsWork = await page.EvaluateAsync<bool>("""
            () => {
              const host = document.getElementById('out');
              const ctx = new MouseEvent('contextmenu', { bubbles: true, cancelable: true });
              host.dispatchEvent(ctx);
              const save = new KeyboardEvent('keydown', { key: 's', ctrlKey: true, bubbles: true, cancelable: true });
              window.dispatchEvent(save);
              const printEvt = new KeyboardEvent('keydown', { key: 'p', ctrlKey: true, bubbles: true, cancelable: true });
              window.dispatchEvent(printEvt);
              const zoom = new WheelEvent('wheel', { ctrlKey: true, deltaY: -100, bubbles: true, cancelable: true });
              host.dispatchEvent(zoom);
              return ctx.defaultPrevented && save.defaultPrevented && printEvt.defaultPrevented && zoom.defaultPrevented;
            }
            """);
        Assert.True(guardsWork, "Expected browser input guards to prevent native context menu, Ctrl+S/P, and Ctrl+Wheel.");

        // 3. Create a new drawing via File -> New (browser reserves Ctrl+N for new browser window),
        //    wait for Skia canvas render, and inspect right/bottom canvas coverage strictly inside the CAD canvas.
        await page.Mouse.ClickAsync(56, 16);
        await page.WaitForTimeoutAsync(350);
        await page.Mouse.ClickAsync(72, 52);
        await page.WaitForTimeoutAsync(1200);

        var newDrawingPng = await SaveShotAsync(page, screenshotDir, "02-new-drawing.png");
        AssertCanvasFillsRightAndBottomEdges(newDrawingPng, vw, vh);

        // 4. Switch to the Draw ribbon tab, wait for initial vector-icon template realization under WASM interpreter,
        //    activate Circle (Center/Radius), and draw a circle in the canvas center.
        var cx = vw * 0.49f;
        var cy = vh * 0.49f;
        await page.Mouse.MoveAsync(50, 168);
        await page.Mouse.ClickAsync(50, 168);
        await page.WaitForTimeoutAsync(650);
        await page.Mouse.MoveAsync(128, 55);
        await page.WaitForTimeoutAsync(100);
        await page.Mouse.ClickAsync(128, 55);
        await page.WaitForTimeoutAsync(450);
        await page.Mouse.MoveAsync(cx, cy);
        await page.WaitForTimeoutAsync(100);
        await page.Mouse.ClickAsync(cx, cy);
        await page.WaitForTimeoutAsync(250);
        await page.Mouse.MoveAsync(cx + 90f, cy + 60f);
        await page.WaitForTimeoutAsync(500);

        var circlePreviewPng = await SaveShotAsync(page, screenshotDir, "03-drawing-circle.png");
        // Verify drawing a circle actually changed pixels in the center of the CAD canvas.
        var centerDiffPixels = CountRegionDiffPixels(newDrawingPng, circlePreviewPng, vw, vh, cx - 120f, cy - 110f, 320f, 250f);
        Assert.True(centerDiffPixels > 200,
            $"Expected visible circle preview & dynamic HUD at canvas center, only {centerDiffPixels} pixels changed.");

        // Commit the circle so it persists on the canvas.
        await page.Mouse.ClickAsync(cx + 90f, cy + 60f);
        await page.WaitForTimeoutAsync(300);
        await page.Keyboard.PressAsync("Escape");
        await page.WaitForTimeoutAsync(250);

        // 5. Open top-right Language menu -> capture screenshot -> switch to 中文 -> then 日本語.
        await page.Mouse.ClickAsync(vw - 38f, 16f);
        await page.WaitForTimeoutAsync(450);
        var langMenuPng = await SaveShotAsync(page, screenshotDir, "04-language-menu.png");

        // Click "中文" (3rd menu item in dropdown) and verify top bar/ribbon re-render in Chinese.
        await page.Mouse.ClickAsync(vw - 55f, 116f);
        await page.WaitForTimeoutAsync(600);
        var chinesePng = await SaveShotAsync(page, screenshotDir, "05-chinese-ui.png");

        var titleBarDiff = CountRegionDiffPixels(newDrawingPng, chinesePng, vw, vh, 36f, 2f, 160f, 28f);
        Assert.True(titleBarDiff > 40,
            $"Expected switching language to Chinese to re-render top menu bar text, only {titleBarDiff} pixels changed.");

        // Open Language menu again and switch to "日本語" (2nd menu item).
        await page.Mouse.ClickAsync(vw - 38f, 16f);
        await page.WaitForTimeoutAsync(450);
        await page.Mouse.ClickAsync(vw - 55f, 84f);
        await page.WaitForTimeoutAsync(600);
        var japanesePng = await SaveShotAsync(page, screenshotDir, "06-japanese-ui.png");
        Assert.True(CountRegionDiffPixels(chinesePng, japanesePng, vw, vh, 36f, 2f, 160f, 28f) > 30,
            "Expected switching language from Chinese to Japanese to update menu bar text.");

        // 6. Open Cloud Workspace dialog from top-right Cloud button and verify DialogHost modal renders.
        await page.Mouse.ClickAsync(vw - 150f, 16f);
        await page.WaitForTimeoutAsync(600);
        var cloudDialogPng = await SaveShotAsync(page, screenshotDir, "07-cloud-dialog.png");
        var modalDiff = CountRegionDiffPixels(japanesePng, cloudDialogPng, vw, vh, vw * 0.22f, vh * 0.14f, vw * 0.56f, vh * 0.70f);
        Assert.True(modalDiff > 5000, $"Expected Cloud Workspace modal dialog to appear, only {modalDiff} pixels changed.");

        // Ensure menu + app produced zero uncaught JS/WASM page errors.
        Assert.Empty(pageErrors);
        Assert.DoesNotContain(consoleErrors, e => e.Contains("Unhandled", StringComparison.OrdinalIgnoreCase));
        _ = langMenuPng;
    }

    [Fact]
    public async Task WebCadOpensDroppedDxfFileAndIgnoresUnsupportedDrops()
    {
        await using var fixture = new BrowserE2EFixture();
        await fixture.StartAsync();

        await using var context = await fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = ViewportSize.NoViewport,
            Locale = "en-US"
        });
        var page = await context.NewPageAsync();

        var pageErrors = new List<string>();
        var consoleErrors = new List<string>();
        var consoleAll = new List<string>();
        page.PageError += (_, err) => pageErrors.Add(err);
        page.Console += (_, msg) =>
        {
            consoleAll.Add($"[{msg.Type}] {msg.Text}");
            if (string.Equals(msg.Type, "error", StringComparison.OrdinalIgnoreCase))
                consoleErrors.Add(msg.Text);
        };

        await page.GotoAsync(fixture.BrowserUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.DOMContentLoaded,
            Timeout = 60_000
        });
        await page.Locator("#cad-splash").WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Detached,
            Timeout = 90_000
        });
        await page.WaitForTimeoutAsync(800);

        var canvasBox = await page.Locator("#out canvas").First.BoundingBoxAsync();
        Assert.NotNull(canvasBox);
        var vw = (float)canvasBox!.Width;
        var vh = (float)canvasBox.Height;

        var welcomePng = await page.ScreenshotAsync(new PageScreenshotOptions { Type = ScreenshotType.Png });

        // 1. Dropping an unsupported file (.png) must be prevented from navigating and leave the welcome screen open.
        var ignoredDropResult = await page.EvaluateAsync<string>("""
            async () => {
              const target = document.querySelector('#out canvas') || document.getElementById('out');
              const rect = target.getBoundingClientRect();
              const cx = rect.left + rect.width * 0.5;
              const cy = rect.top + rect.height * 0.5;
              const dt = new DataTransfer();
              dt.items.add(new File([new Uint8Array([1, 2, 3, 4])], 'photo.png', { type: 'image/png' }));
              let dropEffect = 'none';
              Object.defineProperty(dt, 'effectAllowed', { value: 'copy', configurable: true });
              Object.defineProperty(dt, 'dropEffect', { get: () => dropEffect, set: v => { dropEffect = v; }, configurable: true });
              const enter = new DragEvent('dragenter', { bubbles: true, cancelable: true, clientX: cx, clientY: cy, dataTransfer: dt });
              const over = new DragEvent('dragover', { bubbles: true, cancelable: true, clientX: cx, clientY: cy, dataTransfer: dt });
              target.dispatchEvent(enter);
              target.dispatchEvent(over);
              await new Promise(r => setTimeout(r, 150));
              const drop = new DragEvent('drop', { bubbles: true, cancelable: true, clientX: cx, clientY: cy, dataTransfer: dt });
              target.dispatchEvent(drop);
              return JSON.stringify({ overPrevented: over.defaultPrevented, dropPrevented: drop.defaultPrevented, dropEffect });
            }
            """);
        Assert.Contains("\"overPrevented\":true", ignoredDropResult);
        Assert.Contains("\"dropPrevented\":true", ignoredDropResult);
        Assert.Contains("\"dropEffect\":\"none\"", ignoredDropResult);
        await page.WaitForTimeoutAsync(500);
        var afterIgnoredPng = await page.ScreenshotAsync(new PageScreenshotOptions { Type = ScreenshotType.Png });
        Assert.True(CountRegionDiffPixels(welcomePng, afterIgnoredPng, vw, vh, vw * 0.28f, vh * 0.30f, vw * 0.44f, vh * 0.42f) < 200,
            $"Dropping an unsupported .png file should not switch away from the welcome view. ignored={ignoredDropResult}");

        // 2. Dropping a valid DXF drawing onto the canvas must stage it into WASM FS and open the CAD editor tab.
        const string sampleDxf =
            "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1015\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n" +
            "0\nSECTION\n2\nENTITIES\n" +
            "0\nCIRCLE\n8\n0\n10\n0\n20\n0\n30\n0\n40\n60\n" +
            "0\nLINE\n8\n0\n10\n-80\n20\n-80\n30\n0\n11\n80\n21\n80\n31\n0\n" +
            "0\nENDSEC\n0\nEOF\n";

        var dxfDropResult = await page.EvaluateAsync<string>("""
            async (dxfText) => {
              const target = document.querySelector('#out canvas') || document.getElementById('out');
              const rect = target.getBoundingClientRect();
              const cx = rect.left + rect.width * 0.5;
              const cy = rect.top + rect.height * 0.5;
              const dt = new DataTransfer();
              dt.items.add(new File([dxfText], 'dropped-bracket.dxf', { type: 'application/dxf' }));
              let dropEffect = 'none';
              Object.defineProperty(dt, 'effectAllowed', { value: 'copy', configurable: true });
              Object.defineProperty(dt, 'dropEffect', { get: () => dropEffect, set: v => { dropEffect = v; }, configurable: true });
              const enter = new DragEvent('dragenter', { bubbles: true, cancelable: true, clientX: cx, clientY: cy, dataTransfer: dt });
              const over = new DragEvent('dragover', { bubbles: true, cancelable: true, clientX: cx, clientY: cy, dataTransfer: dt });
              target.dispatchEvent(enter);
              target.dispatchEvent(over);
              const overEffect = dropEffect;
              await new Promise(r => setTimeout(r, 150));
              const drop = new DragEvent('drop', { bubbles: true, cancelable: true, clientX: cx, clientY: cy, dataTransfer: dt });
              target.dispatchEvent(drop);
              return JSON.stringify({
                overPrevented: over.defaultPrevented,
                dropPrevented: drop.defaultPrevented,
                overEffect,
                dropEffect,
                effectAllowed: dt.effectAllowed
              });
            }
            """, sampleDxf);
        Assert.Contains("\"overPrevented\":true", dxfDropResult);
        Assert.Contains("\"dropPrevented\":true", dxfDropResult);
        Assert.True(dxfDropResult.Contains("\"overEffect\":\"copy\"", StringComparison.Ordinal),
            $"Expected dragover to report copy effect. drop={dxfDropResult}; pageErrors={string.Join(" | ", pageErrors)}; console={string.Join(" | ", consoleAll)}");

        await page.WaitForTimeoutAsync(2000);
        var afterDropPng = await page.ScreenshotAsync(new PageScreenshotOptions { Type = ScreenshotType.Png });

        // Opening the dropped DXF replaces the Welcome view with the dark CAD canvas and renders the imported geometry/grid.
        var workspaceDiff = CountRegionDiffPixels(welcomePng, afterDropPng, vw, vh, vw * 0.28f, vh * 0.30f, vw * 0.44f, vh * 0.42f);
        Assert.True(workspaceDiff > 4000,
            $"Expected dropping a .dxf file onto the browser canvas to open the CAD editor view, only {workspaceDiff} pixels changed. drop={dxfDropResult}; pageErrors={string.Join(" | ", pageErrors)}; console={string.Join(" | ", consoleAll)}");
        AssertCanvasFillsRightAndBottomEdges(afterDropPng, vw, vh);

        Assert.Empty(pageErrors);
        Assert.DoesNotContain(consoleErrors, e => e.Contains("Unhandled", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<byte[]> SaveShotAsync(IPage page, string? dir, string fileName)
    {
        var bytes = await page.ScreenshotAsync(new PageScreenshotOptions { Type = ScreenshotType.Png });
        if (!string.IsNullOrWhiteSpace(dir))
            await File.WriteAllBytesAsync(Path.Combine(dir, fileName), bytes);
        return bytes;
    }

    private static void AssertCanvasFillsRightAndBottomEdges(byte[] pngBytes, float vw, float vh)
    {
        using var bitmap = SKBitmap.Decode(pngBytes);
        Assert.NotNull(bitmap);

        // At true 1.5x HiDPI, CadCanvas sits inside roughly [0.24..0.76] of vw and [0.29..0.74] of vh.
        // Before the Skia baseMatrix fix, the right and bottom strips inside CadCanvas were pure solid black (0,0,0) with zero grid lines!
        var scaleX = bitmap!.Width / (double)vw;
        var scaleY = bitmap.Height / (double)vh;

        var rightStripNonBlack = CountNonBlackPixels(
            bitmap,
            (int)(vw * 0.63 * scaleX),
            (int)(vh * 0.34 * scaleY),
            (int)(vw * 0.11 * scaleX),
            (int)(vh * 0.34 * scaleY));
        var bottomStripNonBlack = CountNonBlackPixels(
            bitmap,
            (int)(vw * 0.28 * scaleX),
            (int)(vh * 0.63 * scaleY),
            (int)(vw * 0.44 * scaleX),
            (int)(vh * 0.08 * scaleY));

        Assert.True(rightStripNonBlack > 200,
            $"Right side of CAD canvas appears unrendered/black ({rightStripNonBlack} non-black pixels) — Skia matrix offset regression!");
        Assert.True(bottomStripNonBlack > 200,
            $"Bottom side of CAD canvas appears unrendered/black ({bottomStripNonBlack} non-black pixels) — Skia matrix offset regression!");
    }

    private static int CountNonBlackPixels(SKBitmap bmp, int x0, int y0, int w, int h)
    {
        var count = 0;
        var x1 = Math.Min(bmp.Width, x0 + w);
        var y1 = Math.Min(bmp.Height, y0 + h);
        for (var y = Math.Max(0, y0); y < y1; y += 2)
        {
            for (var x = Math.Max(0, x0); x < x1; x += 2)
            {
                var px = bmp.GetPixel(x, y);
                if (px.Red > 12 || px.Green > 12 || px.Blue > 12)
                    count++;
            }
        }
        return count;
    }

    private static int CountRegionDiffPixels(byte[] pngA, byte[] pngB, float vw, float vh, float dipX, float dipY, float dipW, float dipH)
    {
        using var a = SKBitmap.Decode(pngA);
        using var b = SKBitmap.Decode(pngB);
        var sx = a.Width / (double)vw;
        var sy = a.Height / (double)vh;
        var x0 = Math.Max(0, (int)(dipX * sx));
        var y0 = Math.Max(0, (int)(dipY * sy));
        var x1 = Math.Min(a.Width, (int)((dipX + dipW) * sx));
        var y1 = Math.Min(a.Height, (int)((dipY + dipH) * sy));

        var diff = 0;
        for (var y = y0; y < y1; y += 2)
        {
            for (var x = x0; x < x1; x += 2)
            {
                var pa = a.GetPixel(x, y);
                var pb = b.GetPixel(x, y);
                if (Math.Abs(pa.Red - pb.Red) + Math.Abs(pa.Green - pb.Green) + Math.Abs(pa.Blue - pb.Blue) > 24)
                    diff++;
            }
        }
        return diff;
    }
}
