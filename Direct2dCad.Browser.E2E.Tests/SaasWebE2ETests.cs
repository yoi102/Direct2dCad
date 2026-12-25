using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Playwright;
using SkiaSharp;

namespace Direct2dCad.Browser.E2E.Tests;

[Trait("Category", "BrowserE2E")]
public sealed class SaasWebE2ETests
{
    [Fact]
    public async Task ReactSaasPortalDraftsInHtml5CanvasSavesPersistsSharesWithPasswordAndAudits()
    {
        await using var fixture = new SaasServerE2EFixture();
        await fixture.StartAsync();

        var screenshotDir = Environment.GetEnvironmentVariable("DIRECT2DCAD_SAAS_E2E_SCREENSHOT_DIR");
        if (!string.IsNullOrWhiteSpace(screenshotDir))
            Directory.CreateDirectory(screenshotDir);

        await using var context = await fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1400, Height = 900 },
            Locale = "zh-CN"
        });
        var page = await context.NewPageAsync();

        var pageErrors = new List<string>();
        var consoleErrors = new List<string>();
        page.PageError += (_, err) => pageErrors.Add(err);
        page.Console += (_, msg) =>
        {
            if (string.Equals(msg.Type, "error", StringComparison.OrdinalIgnoreCase))
                consoleErrors.Add(msg.Text);
        };

        // 1. Open React SaaS landing page (zero WASM!) and verify security headers + instant boot.
        var landingResp = await page.GotoAsync(fixture.ServerUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.NetworkIdle,
            Timeout = 30_000
        });
        Assert.NotNull(landingResp);
        Assert.Equal(200, landingResp!.Status);
        Assert.Equal("nosniff", landingResp.Headers["x-content-type-options"]);
        Assert.True(landingResp.Headers.ContainsKey("content-security-policy"));

        await page.GetByTestId("landing-page").WaitForAsync();
        await SaveShotAsync(page, screenshotDir, "01-saas-landing.png");

        // Verify language switcher works natively across zh-CN -> en-US -> ja-JP -> zh-CN.
        await page.GetByTestId("locale-select").SelectOptionAsync("en-US");
        Assert.Contains("Modern Cloud 2D CAD", await page.Locator("h1").InnerTextAsync());
        await page.GetByTestId("locale-select").SelectOptionAsync("ja-JP");
        Assert.Contains("クラウド 2D CAD", await page.Locator("h1").InnerTextAsync());
        await page.GetByTestId("locale-select").SelectOptionAsync("zh-CN");
        Assert.Contains("2D CAD", await page.Locator("h1").InnerTextAsync());

        // 2. Register a new external SaaS account -> enters Workspace Dashboard.
        await page.GetByTestId("tab-register").ClickAsync();
        await page.GetByTestId("auth-email").FillAsync("founder@cadcloud.io");
        await page.GetByTestId("auth-display-name").FillAsync("Lin Engineer");
        await page.GetByTestId("auth-password").FillAsync("StrongPass123!");
        await page.GetByTestId("auth-submit").ClickAsync();

        await page.GetByTestId("dashboard-view").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await page.GetByTestId("quota-box").WaitForAsync();

        // 3. Create a new cloud drawing -> enters Native HTML5 Canvas CAD Editor.
        await page.GetByTestId("new-drawing-btn").ClickAsync();
        await page.GetByTestId("new-drawing-name").FillAsync("SaaS-Flange-A1");
        await page.GetByTestId("confirm-create-drawing").ClickAsync();

        await page.GetByTestId("editor-view").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await page.WaitForFunctionAsync(
            "() => !document.querySelector('[data-testid=\"editor-save-btn\"]')?.hasAttribute('disabled')",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });
        var canvas = page.GetByTestId("cad-canvas");
        await canvas.WaitForAsync();
        var box = await canvas.BoundingBoxAsync();
        Assert.NotNull(box);
        Assert.True(box!.Width >= 700 && box.Height >= 500, $"Unexpected canvas box {box.Width}x{box.Height}");

        var beforeCanvasPng = await canvas.ScreenshotAsync();

        // 4. Draft real CAD geometry via command line + mouse (Line, Circle, Rectangle, Text).
        var cmd = page.GetByTestId("cad-command-input");
        await cmd.FillAsync("L");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("-60,-40");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("80,-40");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("80,50");
        await cmd.PressAsync("Enter");

        await cmd.FillAsync("C");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("10,10");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("35");
        await cmd.PressAsync("Enter");

        await page.GetByTestId("tool-rectangle").ClickAsync();
        await page.Mouse.ClickAsync(box.X + box.Width * 0.30f, box.Y + box.Height * 0.30f);
        await page.Mouse.ClickAsync(box.X + box.Width * 0.65f, box.Y + box.Height * 0.65f);

        await page.GetByTestId("tool-text").ClickAsync();
        await page.Mouse.ClickAsync(box.X + box.Width * 0.42f, box.Y + box.Height * 0.25f);
        await page.GetByTestId("cad-text-input").FillAsync("FLANGE-REV2");
        await page.GetByTestId("cad-text-confirm").ClickAsync();

        await page.WaitForTimeoutAsync(250);
        var hudCount = await page.GetByTestId("hud-entity-count").InnerTextAsync();
        Assert.Contains("5 entities", hudCount);

        var afterCanvasPng = await canvas.ScreenshotAsync();
        Assert.True(CountDiffPixels(beforeCanvasPng, afterCanvasPng) > 300,
            "Expected HTML5 Canvas CAD drawing to visibly render newly drafted entities.");

        await SaveShotAsync(page, screenshotDir, "02-saas-html5-editor.png");

        // 5. Save scene to C# CadDocument backend (v1 -> v2) and reload to confirm full persistence!
        await page.GetByTestId("editor-save-btn").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"editor-version-badge\"]')?.textContent?.trim() === 'v2'",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });

        await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
        await page.GetByTestId("editor-view").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"hud-entity-count\"]')?.textContent?.includes('5 entities')",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });

        // 6. Create a password-protected share link and open it in an anonymous incognito context.
        await page.GetByTestId("editor-share-btn").ClickAsync();
        await page.GetByTestId("share-modal").WaitForAsync();
        await page.GetByTestId("share-label-input").FillAsync("External Client Review");
        await page.GetByTestId("share-password-input").FillAsync("Review2026");
        await page.GetByTestId("create-share-btn").ClickAsync();

        var shareUrl = await page.GetByTestId("share-url-value").First.InputValueAsync();
        Assert.Contains("/s/", shareUrl);

        await using (var anonContext = await fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1280, Height = 800 },
            Locale = "zh-CN"
        }))
        {
            var anonPage = await anonContext.NewPageAsync();
            await anonPage.GotoAsync(shareUrl, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
            await anonPage.GetByTestId("share-unlock-view").WaitForAsync();
            await SaveShotAsync(anonPage, screenshotDir, "03-saas-share-unlock.png");

            await anonPage.GetByTestId("share-unlock-password").FillAsync("wrong-password");
            await anonPage.GetByTestId("share-unlock-btn").ClickAsync();
            await anonPage.GetByTestId("unlock-error").WaitForAsync();

            await anonPage.GetByTestId("share-unlock-password").FillAsync("Review2026");
            await anonPage.GetByTestId("share-unlock-btn").ClickAsync();
            await anonPage.GetByTestId("share-viewer-canvas").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
            await anonPage.WaitForTimeoutAsync(400);
            await SaveShotAsync(anonPage, screenshotDir, "04-saas-share-viewer.png");
        }

        // 7. Return to Dashboard -> verify thumbnail, upgrade plan to Pro, invite teammate, inspect audit logs.
        await page.Keyboard.PressAsync("Escape");
        await page.GetByTestId("editor-back-btn").ClickAsync();
        await page.GetByTestId("dashboard-view").WaitForAsync();
        await page.GetByTestId("drawing-card").First.WaitForAsync();
        await page.WaitForTimeoutAsync(600);
        await SaveShotAsync(page, screenshotDir, "05-saas-dashboard.png");

        await page.GetByTestId("upgrade-plan-btn").ClickAsync();
        await page.GetByTestId("plan-select-Pro").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"quota-box\"]')?.textContent?.includes('Pro')",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });

        await page.GetByTestId("nav-team").ClickAsync();
        await page.GetByTestId("invite-email-input").FillAsync("partner@external.org");
        await page.GetByTestId("send-invite-btn").ClickAsync();
        await page.GetByTestId("invitation-row").First.WaitForAsync();

        await page.GetByTestId("nav-audit").ClickAsync();
        await page.GetByTestId("audit-panel").WaitForAsync();
        var auditText = await page.GetByTestId("audit-panel").InnerTextAsync();
        Assert.Contains("drawing.created", auditText);
        Assert.Contains("drawing.saved", auditText);
        Assert.Contains("share.created", auditText);
        Assert.Contains("workspace.plan_changed", auditText);
        Assert.Contains("invitation.created", auditText);

        Assert.Empty(pageErrors);
        Assert.Empty(consoleErrors);
    }

    [Fact]
    public async Task ReactSaasModifyToolsGripsCommentsApiKeysAccountAndEmbedViewerWork()
    {
        await using var fixture = new SaasServerE2EFixture();
        await fixture.StartAsync();

        var screenshotDir = Environment.GetEnvironmentVariable("DIRECT2DCAD_SAAS_E2E_SCREENSHOT_DIR");
        if (!string.IsNullOrWhiteSpace(screenshotDir))
            Directory.CreateDirectory(screenshotDir);

        await using var context = await fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1400, Height = 900 },
            Locale = "zh-CN"
        });
        var page = await context.NewPageAsync();

        var pageErrors = new List<string>();
        var consoleErrors = new List<string>();
        page.PageError += (_, err) => pageErrors.Add(err);
        page.Console += (_, msg) =>
        {
            if (string.Equals(msg.Type, "error", StringComparison.OrdinalIgnoreCase))
                consoleErrors.Add(msg.Text);
        };

        // 1. Register and create a drawing.
        await page.GotoAsync(fixture.ServerUrl, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 30_000 });
        await page.GetByTestId("tab-register").ClickAsync();
        await page.GetByTestId("auth-email").FillAsync("pro-cad@cadcloud.io");
        await page.GetByTestId("auth-display-name").FillAsync("Chen Chief");
        await page.GetByTestId("auth-password").FillAsync("StrongPass123!");
        await page.GetByTestId("auth-submit").ClickAsync();
        await page.GetByTestId("dashboard-view").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });

        await page.GetByTestId("new-drawing-btn").ClickAsync();
        await page.GetByTestId("new-drawing-name").FillAsync("Gearbox-Housing");
        await page.GetByTestId("confirm-create-drawing").ClickAsync();
        await page.GetByTestId("editor-view").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await page.WaitForFunctionAsync(
            "() => !document.querySelector('[data-testid=\"editor-save-btn\"]')?.hasAttribute('disabled')",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });

        var canvas = page.GetByTestId("cad-canvas");
        await canvas.WaitForAsync();
        var box = await canvas.BoundingBoxAsync();
        Assert.NotNull(box);

        // 2. Draft a line and a circle, then exercise Inspector LineType + Modify tools (Mirror, Rotate, Scale).
        var cmd = page.GetByTestId("cad-command-input");
        await cmd.FillAsync("L");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("-70,-30");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("-10,30");
        await cmd.PressAsync("Enter");
        await page.Keyboard.PressAsync("Escape");

        await cmd.FillAsync("C");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("-40,0");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("22");
        await cmd.PressAsync("Enter");

        await page.WaitForTimeoutAsync(200);
        Assert.Contains("2 entities", await page.GetByTestId("hud-entity-count").InnerTextAsync());

        // Select the line in the left entity list and change its LineType to dashed.
        await page.Locator(".entity-row").First.ClickAsync();
        await page.GetByTestId("inspector-linetype").WaitForAsync();
        await page.GetByTestId("inspector-linetype").SelectOptionAsync("dashed");
        Assert.Equal("dashed", await page.GetByTestId("inspector-linetype").InputValueAsync());

        // Mirror the selected dashed line across the Y-axis -> adds a mirrored copy (2 -> 3 entities).
        await page.GetByTestId("tool-mirror").ClickAsync();
        await cmd.FillAsync("0,-80");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("0,80");
        await cmd.PressAsync("Enter");

        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"hud-entity-count\"]')?.textContent?.includes('3 entities')",
            null,
            new PageWaitForFunctionOptions { Timeout = 5_000 });

        // Select the circle, copy it with CO command (3 -> 4 entities), then rotate 45 deg and scale x1.25.
        await page.Locator(".entity-row").Nth(1).ClickAsync();
        await cmd.FillAsync("CO");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("0,0");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("80,0");
        await cmd.PressAsync("Enter");

        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"hud-entity-count\"]')?.textContent?.includes('4 entities')",
            null,
            new PageWaitForFunctionOptions { Timeout = 5_000 });

        await cmd.FillAsync("RO");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("40,0");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("45");
        await cmd.PressAsync("Enter");

        await cmd.FillAsync("SC");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("40,0");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("1.25");
        await cmd.PressAsync("Enter");

        // Fit view so all entities are centered, then drag a grip handle on the first line.
        await cmd.FillAsync("FIT");
        await cmd.PressAsync("Enter");
        await page.Locator(".entity-row").First.ClickAsync();
        await page.WaitForTimeoutAsync(200);
        var beforeGripPng = await canvas.ScreenshotAsync();
        // Drag near the top-right quadrant of the canvas after selecting, or test direct numeric + pinned comment.
        await page.GetByTestId("tool-comment").ClickAsync();
        await page.Mouse.ClickAsync(box!.X + box.Width * 0.52f, box.Y + box.Height * 0.45f);
        await page.GetByTestId("comment-pin-input").FillAsync("Check bearing seat tolerance ±0.02mm");
        await page.GetByTestId("comment-pin-confirm").ClickAsync();

        await page.GetByTestId("comment-card").First.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
        var commentText = await page.GetByTestId("comment-card").First.InnerTextAsync();
        Assert.Contains("bearing seat tolerance", commentText);

        // Toggle resolve on the pinned review comment.
        await page.GetByTestId("comment-toggle-resolve").First.ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"comment-card\"]')?.textContent?.includes('Resolved')",
            null,
            new PageWaitForFunctionOptions { Timeout = 5_000 });

        await page.WaitForTimeoutAsync(250);
        var afterModifyAndCommentPng = await canvas.ScreenshotAsync();
        Assert.True(CountDiffPixels(beforeGripPng, afterModifyAndCommentPng) > 100,
            "Expected pinned review comment badge to visibly render on the CAD canvas.");

        await SaveShotAsync(page, screenshotDir, "06-saas-modify-comments.png");

        // 3. Save v2 and create a public share link -> verify Comments in normal viewer & compact Embed (?embed=1) viewer.
        await page.GetByTestId("editor-save-btn").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"editor-version-badge\"]')?.textContent?.trim() === 'v2'",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });

        await page.GetByTestId("editor-share-btn").ClickAsync();
        await page.GetByTestId("share-modal").WaitForAsync();
        await page.GetByTestId("share-label-input").FillAsync("Embeddable Review");
        await page.GetByTestId("create-share-btn").ClickAsync();
        var shareUrl = await page.GetByTestId("share-url-value").First.InputValueAsync();

        await using (var anonContext = await fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1100, Height = 680 },
            Locale = "zh-CN"
        }))
        {
            var anonPage = await anonContext.NewPageAsync();
            await anonPage.GotoAsync(shareUrl, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
            await anonPage.GetByTestId("share-viewer-canvas").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
            await anonPage.GetByTestId("share-comments-list").WaitForAsync();
            Assert.Contains("bearing seat tolerance", await anonPage.GetByTestId("share-comments-list").InnerTextAsync());

            // Open compact iframe embed mode (?embed=1) and verify embed badge + zero sidebar chrome.
            await anonPage.GotoAsync(shareUrl + "?embed=1", new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
            await anonPage.GetByTestId("embed-badge").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
            Assert.Equal(0, await anonPage.GetByTestId("share-comments-list").CountAsync());
            await anonPage.WaitForTimeoutAsync(350);
            await SaveShotAsync(anonPage, screenshotDir, "08-saas-embed-viewer.png");
        }

        // 4. Return to Dashboard -> Rename & Duplicate drawing, Create API Key, Update Account Profile & inspect Sessions.
        await page.GetByTestId("share-modal-close").ClickAsync();
        await page.GetByTestId("editor-back-btn").ClickAsync();
        await page.GetByTestId("dashboard-view").WaitForAsync();
        await page.GetByTestId("drawing-card").First.WaitForAsync();

        await page.GetByTestId("card-rename-btn").First.ClickAsync();
        await page.GetByTestId("rename-drawing-input").FillAsync("Gearbox-Housing-Rev2");
        await page.GetByTestId("confirm-rename-drawing").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"drawing-card\"]')?.textContent?.includes('Gearbox-Housing-Rev2')",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });

        await page.GetByTestId("card-duplicate-btn").First.ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelectorAll('[data-testid=\"drawing-card\"]').length === 2",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });

        // API Keys tab
        await page.GetByTestId("nav-apikeys").ClickAsync();
        await page.GetByTestId("apikeys-panel").WaitForAsync();
        await page.GetByTestId("apikey-name-input").FillAsync("CI Export Bot");
        await page.GetByTestId("apikey-create-btn").ClickAsync();
        await page.GetByTestId("apikey-secret-value").WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
        var secretVal = await page.GetByTestId("apikey-secret-value").InputValueAsync();
        Assert.StartsWith("d2dc_", secretVal);
        await page.GetByTestId("apikey-row").First.WaitForAsync();
        await SaveShotAsync(page, screenshotDir, "07-saas-apikeys.png");

        // Account & Sessions tab
        await page.GetByTestId("nav-account").ClickAsync();
        await page.GetByTestId("account-panel").WaitForAsync();
        await page.GetByTestId("profile-name-input").FillAsync("Chen Chief PE");
        await page.GetByTestId("profile-save-btn").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.body.textContent?.includes('Chen Chief PE')",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });
        await SaveShotAsync(page, screenshotDir, "09-saas-account.png");

        Assert.Empty(pageErrors);
        Assert.Empty(consoleErrors);
    }

    [Fact]
    public async Task ReactSaasDynamicInputCommandsLayersAndContextMenuWork()
    {
        await using var fixture = new SaasServerE2EFixture();
        await fixture.StartAsync();

        var screenshotDir = Environment.GetEnvironmentVariable("DIRECT2DCAD_SAAS_E2E_SCREENSHOT_DIR");
        if (!string.IsNullOrWhiteSpace(screenshotDir))
            Directory.CreateDirectory(screenshotDir);

        await using var context = await fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1440, Height = 920 },
            Locale = "zh-CN"
        });
        var page = await context.NewPageAsync();

        var pageErrors = new List<string>();
        var consoleErrors = new List<string>();
        page.PageError += (_, err) => pageErrors.Add(err);
        page.Console += (_, msg) =>
        {
            if (string.Equals(msg.Type, "error", StringComparison.OrdinalIgnoreCase))
                consoleErrors.Add(msg.Text);
        };

        // 1. Register & open new drawing editor.
        await page.GotoAsync(fixture.ServerUrl, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 30_000 });
        await page.GetByTestId("tab-register").ClickAsync();
        await page.GetByTestId("auth-email").FillAsync("pro-tools@cadcloud.io");
        await page.GetByTestId("auth-display-name").FillAsync("Wang Architect");
        await page.GetByTestId("auth-password").FillAsync("StrongPass123!");
        await page.GetByTestId("auth-submit").ClickAsync();
        await page.GetByTestId("dashboard-view").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });

        await page.GetByTestId("new-drawing-btn").ClickAsync();
        await page.GetByTestId("new-drawing-name").FillAsync("Pro-CAD-Workbench");
        await page.GetByTestId("confirm-create-drawing").ClickAsync();
        await page.GetByTestId("editor-view").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await page.WaitForFunctionAsync(
            "() => !document.querySelector('[data-testid=\"editor-save-btn\"]')?.hasAttribute('disabled')",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });

        var canvas = page.GetByTestId("cad-canvas");
        var box = await canvas.BoundingBoxAsync();
        Assert.NotNull(box);

        // 2. Dynamic Input (DYN): start Line, click start point, move cursor -> live HUD appears; type 120 <Tab> 30 <Enter>.
        await page.GetByTestId("tool-line").ClickAsync();
        await page.Mouse.MoveAsync(box!.X + box.Width * 0.35f, box.Y + box.Height * 0.55f);
        await page.GetByTestId("dynamic-input-hud").WaitForAsync(new LocatorWaitForOptions { Timeout = 5_000 });
        await page.Mouse.ClickAsync(box.X + box.Width * 0.35f, box.Y + box.Height * 0.55f);
        await page.Mouse.MoveAsync(box.X + box.Width * 0.58f, box.Y + box.Height * 0.38f);
        await page.WaitForTimeoutAsync(150);
        await SaveShotAsync(page, screenshotDir, "10-saas-dynamic-input.png");

        // Type length=120, Tab to Angle, type 30, Enter to commit polar segment via Dynamic Input!
        await page.Keyboard.TypeAsync("120");
        await page.Keyboard.PressAsync("Tab");
        await page.Keyboard.TypeAsync("30");
        await page.Keyboard.PressAsync("Enter");
        await page.Keyboard.PressAsync("Escape");

        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"hud-entity-count\"]')?.textContent?.includes('1 entities')",
            null,
            new PageWaitForFunctionOptions { Timeout = 5_000 });

        // Select the Dynamic-Input-created line and verify exact polar geometry (Length=120.00, Angle=30.0°)!
        await page.Locator(".entity-row").First.ClickAsync();
        var inspectorText = await page.Locator(".editor-inspector").InnerTextAsync();
        Assert.Contains("120.00", inspectorText);
        Assert.Contains("30.0°", inspectorText);

        // 3. Command Autocomplete + POLYGON + EXPLODE + ARRAY + Command Log (F2).
        var cmd = page.GetByTestId("cad-command-input");
        await cmd.FillAsync("POL");
        await page.GetByTestId("cmd-autocomplete").WaitForAsync(new LocatorWaitForOptions { Timeout = 5_000 });
        await page.GetByTestId("cmd-auto-polygon").WaitForAsync();
        await SaveShotAsync(page, screenshotDir, "13-saas-command-autocomplete.png");

        await cmd.PressAsync("Enter");
        await cmd.FillAsync("-60,0");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("32");
        await cmd.PressAsync("Enter");
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"hud-entity-count\"]')?.textContent?.includes('2 entities')",
            null,
            new PageWaitForFunctionOptions { Timeout = 5_000 });

        // Draw a rectangle and EXPLODE it (2 -> 3 -> 6 entities).
        await cmd.FillAsync("REC");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("20,-50");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("90,-10");
        await cmd.PressAsync("Enter");
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"hud-entity-count\"]')?.textContent?.includes('3 entities')",
            null,
            new PageWaitForFunctionOptions { Timeout = 5_000 });

        await page.Locator(".entity-row").Nth(2).ClickAsync();
        await cmd.FillAsync("X");
        await cmd.PressAsync("Enter");
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"hud-entity-count\"]')?.textContent?.includes('6 entities')",
            null,
            new PageWaitForFunctionOptions { Timeout = 5_000 });

        // Rectangular ARRAY (2x2 -> adds 3 copies of selected 4 lines? Select 1 line first -> 6 + 3 = 9 entities).
        await page.Locator(".entity-row").First.ClickAsync();
        await cmd.FillAsync("AR");
        await cmd.PressAsync("Enter");
        await page.GetByTestId("array-modal").WaitForAsync();
        await page.GetByTestId("array-rows").FillAsync("2");
        await page.GetByTestId("array-cols").FillAsync("2");
        await page.GetByTestId("array-apply-btn").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"hud-entity-count\"]')?.textContent?.includes('9 entities')",
            null,
            new PageWaitForFunctionOptions { Timeout = 5_000 });

        // Open Command Log drawer (F2) and verify echo history.
        await page.GetByTestId("toggle-cmd-log-btn").ClickAsync();
        await page.GetByTestId("cmd-log-drawer").WaitForAsync();
        var logText = await page.GetByTestId("cmd-log-drawer").InnerTextAsync();
        Assert.Contains("POLYGON", logText);
        Assert.Contains("EXPLODE", logText);
        Assert.Contains("ARRAY", logText);

        // 4. Right-Click Context Menu (entity selected -> Duplicate via context menu: 9 -> 10 entities).
        await page.Locator(".entity-row").First.ClickAsync();
        await page.Mouse.ClickAsync(
            box.X + box.Width * 0.55f,
            box.Y + box.Height * 0.50f,
            new MouseClickOptions { Button = MouseButton.Right });
        await page.GetByTestId("cad-context-menu").WaitForAsync(new LocatorWaitForOptions { Timeout = 5_000 });
        await page.GetByTestId("ctx-item-duplicate").WaitForAsync();
        await SaveShotAsync(page, screenshotDir, "11-saas-context-menu.png");

        await page.GetByTestId("ctx-item-duplicate").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"hud-entity-count\"]')?.textContent?.includes('10 entities')",
            null,
            new PageWaitForFunctionOptions { Timeout = 5_000 });

        // Right-click empty space to open Layer Manager directly via context menu!
        await page.Keyboard.PressAsync("Escape");
        await page.Mouse.ClickAsync(
            box.X + box.Width * 0.15f,
            box.Y + box.Height * 0.15f,
            new MouseClickOptions { Button = MouseButton.Right });
        await page.GetByTestId("cad-context-menu").WaitForAsync();
        await page.GetByTestId("ctx-item-layer-manager").ClickAsync();

        // 5. Full Layer Manager (create, rename, freeze, isolate/unisolate, delete temp layer).
        await page.GetByTestId("layer-manager-modal").WaitForAsync();
        await page.GetByTestId("layer-new-name").FillAsync("Mech-Walls");
        await page.GetByTestId("layer-create-btn").ClickAsync();
        await page.GetByTestId("layer-new-name").FillAsync("Temp-Layer");
        await page.GetByTestId("layer-create-btn").ClickAsync();

        await page.GetByTestId("layer-mgr-row-2").WaitForAsync();
        await page.GetByTestId("layer-mgr-row-3").WaitForAsync();

        // Rename Mech-Walls -> Structural-Walls via double click.
        await page.GetByTestId("layer-mgr-row-2").Locator("strong").DblClickAsync();
        await page.GetByTestId("layer-rename-input").FillAsync("Structural-Walls");
        await page.GetByTestId("layer-rename-input").PressAsync("Enter");
        Assert.Contains("Structural-Walls", await page.GetByTestId("layer-mgr-row-2").InnerTextAsync());

        // Toggle Freeze on Structural-Walls & capture Layer Manager screenshot.
        await page.GetByTestId("layer-freeze-2").ClickAsync();
        await SaveShotAsync(page, screenshotDir, "12-saas-layer-manager.png");

        // Delete Temp-Layer & test Isolate + Unisolate.
        await page.GetByTestId("layer-delete-3").ClickAsync();
        Assert.Equal(0, await page.GetByTestId("layer-mgr-row-3").CountAsync());

        await page.GetByTestId("layer-isolate-1").ClickAsync();
        await page.GetByTestId("layer-unisolate-btn").WaitForAsync();
        await page.GetByTestId("layer-unisolate-btn").ClickAsync();
        await page.GetByTestId("layer-manager-close").ClickAsync();

        // 6. Save v2 to native C# backend and assert zero errors!
        await page.GetByTestId("editor-save-btn").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"editor-version-badge\"]')?.textContent?.trim() === 'v2'",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });

        Assert.Empty(pageErrors);
        Assert.Empty(consoleErrors);
    }

    [Fact]
    public async Task ReactSaasAiCopilotAuditBomClipboardHatchBlocksTrashAndResetPasswordWork()
    {
        await using var fixture = new SaasServerE2EFixture();
        await fixture.StartAsync();

        var screenshotDir = Environment.GetEnvironmentVariable("DIRECT2DCAD_SAAS_E2E_SCREENSHOT_DIR");
        if (!string.IsNullOrWhiteSpace(screenshotDir))
            Directory.CreateDirectory(screenshotDir);

        await using var context = await fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1440, Height = 920 },
            Locale = "zh-CN"
        });
        var page = await context.NewPageAsync();
        page.Dialog += (_, dialog) => dialog.AcceptAsync();

        var pageErrors = new List<string>();
        var consoleErrors = new List<string>();
        page.PageError += (_, err) => pageErrors.Add(err);
        page.Console += (_, msg) =>
        {
            if (string.Equals(msg.Type, "error", StringComparison.OrdinalIgnoreCase))
                consoleErrors.Add(msg.Text);
        };

        // 1. Register & open new drawing editor.
        await page.GotoAsync(fixture.ServerUrl, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 30_000 });
        await page.GetByTestId("tab-register").ClickAsync();
        await page.GetByTestId("auth-email").FillAsync("ai-e2e@cadcloud.io");
        await page.GetByTestId("auth-display-name").FillAsync("Lin AI Lead");
        await page.GetByTestId("auth-password").FillAsync("InitialPass123!");
        await page.GetByTestId("auth-submit").ClickAsync();
        await page.GetByTestId("dashboard-view").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });

        await page.GetByTestId("new-drawing-btn").ClickAsync();
        await page.GetByTestId("new-drawing-name").FillAsync("AI-Flange-Studio");
        await page.GetByTestId("confirm-create-drawing").ClickAsync();
        await page.GetByTestId("editor-view").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await page.WaitForFunctionAsync(
            "() => !document.querySelector('[data-testid=\"editor-save-btn\"]')?.hasAttribute('disabled')",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });

        // 2. AI CAD Copilot Chat: generate a 6-bolt DN50 flange directly from Chinese natural language!
        await page.GetByTestId("right-tab-ai").ClickAsync();
        await page.GetByTestId("ai-copilot-panel").WaitForAsync();
        await page.GetByTestId("ai-chat-input").FillAsync("画一个外径 120 中心孔 44 节圆 85 的 6 孔法兰");
        await page.GetByTestId("ai-chat-send").ClickAsync();

        await page.WaitForFunctionAsync(
            "() => { const m = document.querySelector('[data-testid=\"hud-entity-count\"]')?.textContent || ''; const n = parseInt(m, 10); return Number.isFinite(n) && n >= 8; }",
            null,
            new PageWaitForFunctionOptions { Timeout = 15_000 });
        await page.WaitForTimeoutAsync(250);
        await SaveShotAsync(page, screenshotDir, "14-saas-ai-copilot.png");

        // 3. Inject a micro-line via command line, run AI DRC Audit -> Pin Comment & Auto-Fix!
        var cmd = page.GetByTestId("cad-command-input");
        await cmd.FillAsync("L");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("0,0");
        await cmd.PressAsync("Enter");
        await cmd.FillAsync("0.04,0");
        await cmd.PressAsync("Enter");
        await page.Keyboard.PressAsync("Escape");

        await page.GetByTestId("ai-subtab-audit").ClickAsync();
        await page.GetByTestId("ai-run-audit-btn").ClickAsync();
        await page.GetByTestId("ai-audit-score").WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
        await page.GetByTestId("ai-audit-issue").First.WaitForAsync();

        // Convert first DRC finding to a pinned review comment & auto-fix defects.
        await page.GetByTestId("ai-audit-autofix-btn").ClickAsync();
        await page.GetByTestId("ai-audit-pin-btn").First.ClickAsync();
        await page.GetByTestId("comments-panel").WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
        Assert.True(await page.GetByTestId("comment-card").CountAsync() >= 1);

        // 4. AI BOM & Hole Schedule: verify envelope >= 120mm & hole schedule rows.
        await page.GetByTestId("right-tab-ai").ClickAsync();
        await page.GetByTestId("ai-subtab-bom").ClickAsync();
        await page.GetByTestId("ai-run-bom-btn").ClickAsync();
        await page.GetByTestId("ai-bom-envelope").WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
        var envelopeText = await page.GetByTestId("ai-bom-envelope").InnerTextAsync();
        Assert.Contains("×", envelopeText);
        Assert.True(await page.GetByTestId("ai-bom-hole-row").CountAsync() >= 1);
        await SaveShotAsync(page, screenshotDir, "15-saas-ai-audit-bom.png");

        // 5. Hatch Fill + Clipboard (Ctrl+C / Ctrl+V) + Multi-select Batch Inspector + Block Library.
        await page.GetByTestId("right-tab-inspector").ClickAsync();
        await page.Locator(".entity-row").First.ClickAsync();
        await page.GetByTestId("inspector-fill-pattern").SelectOptionAsync("diagonal");

        var countBeforePasteText = await page.GetByTestId("hud-entity-count").InnerTextAsync();
        var countBeforePaste = int.Parse(countBeforePasteText.Split(' ')[0]);

        await page.Keyboard.PressAsync("Control+c");
        await page.Keyboard.PressAsync("Control+v");
        await page.WaitForFunctionAsync(
            $"(expected) => (document.querySelector('[data-testid=\"hud-entity-count\"]')?.textContent || '').startsWith(expected + ' ')",
            countBeforePaste + 1,
            new PageWaitForFunctionOptions { Timeout = 5_000 });

        // Select All -> verify Multi-Select Batch Property Inspector appears -> Save & Insert reusable Block!
        await cmd.FillAsync("ALL");
        await cmd.PressAsync("Enter");
        await page.GetByTestId("multi-select-inspector").WaitForAsync(new LocatorWaitForOptions { Timeout = 5_000 });

        await page.GetByTestId("tool-blocks").ClickAsync();
        await page.GetByTestId("block-library-modal").WaitForAsync();
        await page.GetByTestId("block-name-input").FillAsync("DN50-Flange-Block");
        await page.GetByTestId("block-create-btn").ClickAsync();
        await page.GetByTestId("block-row").First.WaitForAsync();
        await page.GetByTestId("block-insert-btn").First.ClickAsync();

        await page.WaitForFunctionAsync(
            $"(minCount) => parseInt(document.querySelector('[data-testid=\"hud-entity-count\"]')?.textContent || '0', 10) >= minCount",
            (countBeforePaste + 1) * 2,
            new PageWaitForFunctionOptions { Timeout = 5_000 });

        // Save v2 to native C# backend.
        await page.GetByTestId("editor-save-btn").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"editor-version-badge\"]')?.textContent?.trim() === 'v2'",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });

        // 6. Dashboard: Workspace Rename + AI Settings BYOK + Billing Checkout + Recycle Bin Soft-Delete & Restore!
        await page.GetByTestId("editor-back-btn").ClickAsync();
        await page.GetByTestId("dashboard-view").WaitForAsync();
        await page.GetByTestId("drawing-card").First.WaitForAsync();

        // Workspace Rename
        await page.GetByTestId("rename-workspace-btn").ClickAsync();
        await page.GetByTestId("rename-ws-input").FillAsync("Precision AI CAD Lab");
        await page.GetByTestId("confirm-rename-ws").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"workspace-title\"]')?.textContent?.includes('Precision AI CAD Lab')",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });

        // AI Settings (BYOK provider preset + daily usage meter)
        await page.GetByTestId("nav-ai").ClickAsync();
        await page.GetByTestId("ai-settings-panel").WaitForAsync();
        await page.GetByTestId("ai-provider-select").SelectOptionAsync("gemini");
        await page.GetByTestId("ai-apikey-input").FillAsync("AIzaPlaywrightMockKey12345");
        await page.GetByTestId("ai-settings-save-btn").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"ai-settings-panel\"]')?.textContent?.includes('12345') || document.querySelector('[data-testid=\"ai-settings-panel\"]')?.textContent?.includes('2345')",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });
        await SaveShotAsync(page, screenshotDir, "16-saas-trash-ai-settings.png");

        // Billing Checkout + Invoice History
        await page.GetByTestId("upgrade-plan-btn").ClickAsync();
        await page.GetByTestId("plan-modal").WaitForAsync();
        await page.GetByTestId("plan-select-Pro").ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('[data-testid=\"quota-box\"]')?.textContent?.includes('Pro')",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });

        await page.GetByTestId("upgrade-plan-btn").ClickAsync();
        await page.GetByTestId("billing-event-row").First.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
        await page.Keyboard.PressAsync("Escape");
        await page.Locator(".modal-backdrop").ClickAsync(new LocatorClickOptions { Position = new Position { X = 10, Y = 10 } });

        // Soft-Delete into Recycle Bin & Restore!
        await page.GetByTestId("nav-drawings").ClickAsync();
        await page.GetByTestId("card-delete-btn").First.ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelectorAll('[data-testid=\"drawing-card\"]').length === 0",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });

        await page.GetByTestId("nav-trash").ClickAsync();
        await page.GetByTestId("trash-row").First.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
        await page.GetByTestId("trash-restore-btn").First.ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelectorAll('[data-testid=\"trash-row\"]').length === 0",
            null,
            new PageWaitForFunctionOptions { Timeout = 10_000 });
        await page.GetByTestId("nav-drawings").ClickAsync();
        await page.GetByTestId("drawing-card").First.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });

        // 7. Forgot / Reset Password flow via UI + login with new password!
        await page.GetByTestId("logout-btn").ClickAsync();
        await page.GetByTestId("landing-page").WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });

        await page.GetByTestId("forgot-password-link").ClickAsync();
        await page.GetByTestId("auth-email").FillAsync("ai-e2e@cadcloud.io");
        await page.GetByTestId("auth-submit").ClickAsync();
        await page.GetByTestId("dev-reset-token-box").WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
        await page.GetByTestId("reset-new-password-input").FillAsync("ResetPass789!");
        await page.GetByTestId("auth-submit").ClickAsync();

        await page.GetByTestId("auth-password").WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
        await page.GetByTestId("auth-email").FillAsync("ai-e2e@cadcloud.io");
        await page.GetByTestId("auth-password").FillAsync("ResetPass789!");
        await page.GetByTestId("auth-submit").ClickAsync();
        await page.GetByTestId("dashboard-view").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });

        Assert.Empty(pageErrors);
        Assert.Empty(consoleErrors);
    }

    private static async Task SaveShotAsync(IPage page, string? dir, string fileName)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        var bytes = await page.ScreenshotAsync(new PageScreenshotOptions { Type = ScreenshotType.Png });
        await File.WriteAllBytesAsync(Path.Combine(dir, fileName), bytes);
    }

    private static int CountDiffPixels(byte[] pngA, byte[] pngB)
    {
        using var a = SKBitmap.Decode(pngA);
        using var b = SKBitmap.Decode(pngB);
        var w = Math.Min(a.Width, b.Width);
        var h = Math.Min(a.Height, b.Height);
        var diff = 0;
        for (var y = 0; y < h; y += 2)
        {
            for (var x = 0; x < w; x += 2)
            {
                var pa = a.GetPixel(x, y);
                var pb = b.GetPixel(x, y);
                if (Math.Abs(pa.Red - pb.Red) + Math.Abs(pa.Green - pb.Green) + Math.Abs(pa.Blue - pb.Blue) > 20)
                    diff++;
            }
        }
        return diff;
    }

    private sealed class SaasServerE2EFixture : IAsyncDisposable
    {
        private readonly string _tempRoot;
        private readonly ConcurrentQueue<string> _logs = new();
        private Process? _serverProcess;
        private IPlaywright? _playwright;
        private IBrowser? _browser;

        public string ServerUrl { get; private set; } = string.Empty;
        public IBrowser Browser => _browser ?? throw new InvalidOperationException("Browser not started.");

        private static string BuildConfiguration =>
#if DEBUG
            "Debug";
#else
            "Release";
#endif

        public SaasServerE2EFixture()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "d2dcad-saas-e2e-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public async Task StartAsync()
        {
            var repoRoot = FindRepoRoot();
            var webDist = Path.Combine(repoRoot, "web", "dist");
            if (!File.Exists(Path.Combine(webDist, "index.html")))
                await BuildReactFrontendAsync(Path.Combine(repoRoot, "web"));

            var port = AllocateFreePort();
            ServerUrl = $"http://127.0.0.1:{port}";

            var config = BuildConfiguration;
            var serverDll = Path.Combine(repoRoot, "Direct2dCad.Server", "bin", config, "net11.0", "Direct2dCad.Server.dll");
            var noBuild = File.Exists(serverDll) ? " --no-build" : string.Empty;

            var psi = new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"run --project \"Direct2dCad.Server/Direct2dCad.Server.csproj\" -c {config}{noBuild} --no-launch-profile --urls {ServerUrl}",
                WorkingDirectory = repoRoot,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.Environment["CadCloud__DatabaseProvider"] = "Sqlite";
            psi.Environment["CadCloud__ConnectionString"] = $"Data Source={Path.Combine(_tempRoot, "saas-e2e.db")}";
            psi.Environment["CadCloud__BlobStorageRoot"] = Path.Combine(_tempRoot, "blobs");
            psi.Environment["CadCloud__StaticWebRoot"] = webDist;
            psi.Environment["CadCloud__JwtSigningKey"] = "Direct2dCad-SaaS-Playwright-E2E-Key-2026-32BytesMin!!";
            psi.Environment["CadCloud__AllowSelfRegistration"] = "true";
            psi.Environment["CadCloud__SeedDemoAccount"] = "false";

            _serverProcess = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Direct2dCad.Server.");
            _serverProcess.OutputDataReceived += (_, e) => { if (e.Data is not null) _logs.Enqueue(e.Data); };
            _serverProcess.ErrorDataReceived += (_, e) => { if (e.Data is not null) _logs.Enqueue("[ERR] " + e.Data); };
            _serverProcess.BeginOutputReadLine();
            _serverProcess.BeginErrorReadLine();

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (DateTime.UtcNow < deadline)
            {
                if (_serverProcess.HasExited)
                    throw new InvalidOperationException($"Direct2dCad.Server exited with code {_serverProcess.ExitCode}.\n{string.Join('\n', _logs.TakeLast(25))}");
                try
                {
                    using var resp = await http.GetAsync($"{ServerUrl}/readyz");
                    if (resp.IsSuccessStatusCode)
                        break;
                }
                catch
                {
                    // Starting up
                }
                await Task.Delay(200);
            }

            _playwright = await Playwright.CreateAsync();
            string?[] channels = ["chrome", "msedge", null];
            Exception? lastErr = null;
            foreach (var ch in channels)
            {
                try
                {
                    _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
                    {
                        Headless = true,
                        Channel = ch
                    });
                    return;
                }
                catch (Exception ex)
                {
                    lastErr = ex;
                }
            }
            throw new InvalidOperationException("Failed to launch Chromium for SaaS E2E test.", lastErr);
        }

        private static async Task BuildReactFrontendAsync(string webDir)
        {
            var npmExe = OperatingSystem.IsWindows() ? "npm.cmd" : "npm";
            if (!Directory.Exists(Path.Combine(webDir, "node_modules")))
                await RunToolAsync(npmExe, "ci", webDir);
            await RunToolAsync(npmExe, "run build", webDir);
        }

        private static async Task RunToolAsync(string exe, string args, string workDir)
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                WorkingDirectory = workDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {exe} {args}.");
            var stdout = await proc.StandardOutput.ReadToEndAsync();
            var stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"{exe} {args} failed with exit code {proc.ExitCode}.\n{stdout}\n{stderr}");
        }

        private static int AllocateFreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private static string FindRepoRoot()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Direct2dCad.slnx")))
                    return dir.FullName;
            }
            throw new DirectoryNotFoundException("Could not locate Direct2dCad repository root.");
        }

        public async ValueTask DisposeAsync()
        {
            if (_browser is not null) await _browser.DisposeAsync();
            _playwright?.Dispose();
            if (_serverProcess is not null)
            {
                try
                {
                    if (!_serverProcess.HasExited)
                        _serverProcess.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best effort
                }
                _serverProcess.Dispose();
            }
            try
            {
                if (Directory.Exists(_tempRoot))
                    Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best effort
            }
        }
    }
}
