using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;
using SkiaSharp;

namespace Direct2dCad.Rendering.Skia.Tests;

public sealed class SkiaRenderSessionTests
{
    [Fact]
    public void RendersCorePrimitivesAndProducesNonBackgroundPixels()
    {
        var doc = CadDocument.Create("skia-primitives");
        doc.ViewSettings.BackgroundColor = CadColor.Black;
        doc.ViewSettings.Grid.Type = CadGridType.Lines;

        var layerId = doc.CreateLayer("Geom", CadColor.FromRgb(255, 80, 60), CadLineWeight.Default);
        doc.AddLine(new(-40, 0), new(40, 0), layerId);
        var solidFill = doc.CreateSolidFillStyle("SolidBlue", CadColor.FromArgb(200, 40, 120, 255));
        doc.AddCircle(new(0, 0), 25, layerId, fillStyleId: solidFill);
        doc.AddArc(new(30, 10), 15, 0, Math.PI, layerId);
        doc.AddRectangle(CadRectD.FromLTRB(-30, -25, -10, -5), layerId: layerId);
        doc.AddPolyline([new(-20, 20), new(0, 35), new(20, 20)], isClosed: false, layerId);
        doc.AddSpline([new(-30, -30), new(0, -10), new(30, -30)], closed: false, layerId);
        doc.AddText("Direct2dCad Web", new(-25, 30), 8, layerId: layerId);

        var viewport = new CadViewport();
        viewport.SetSize(320, 240);
        viewport.SetView(2.5, new(160, 120));

        using var session = new SkiaCadRenderSession();
        session.SetSize(320, 240, 1.0);
        session.SetScene(doc, viewport);
        session.SetRenderOptions(new CadRenderOptions { DrawGrid = true, DrawOrigin = true });

        var frame = session.RenderOffscreenPixels();
        Assert.NotNull(frame);
        Assert.Equal(320, frame.PixelWidth);
        Assert.Equal(240, frame.PixelHeight);

        var nonBlackPixels = CountNonColorPixels(frame, 0, 0, 0);
        Assert.True(nonBlackPixels > 500, $"Expected visible drawn pixels, found {nonBlackPixels}.");
        Assert.True(session.HasPresentedScene);
        Assert.True(session.RenderStatistics.VisibleEntityCount >= 7);
    }

    [Fact]
    public void RendersHatchGradientBlocksTransientsAndHandles()
    {
        var doc = CadDocument.Create("skia-complex");
        doc.ViewSettings.BackgroundColor = CadColor.Black;
        doc.ViewSettings.Grid.Type = CadGridType.None;
        doc.ViewSettings.Origin.DisplayType = CadOriginDisplayType.None;

        var layerId = doc.CreateLayer("Accent", CadColor.FromRgb(0, 220, 180), CadLineWeight.Default);
        var patternId = doc.CreateHatchPattern("Diag", CadHatchPatternLines.Cross45(6.0));
        var hatchId = doc.CreateHatchFillStyle("CrossHatch", patternId, CadColor.FromRgb(255, 200, 40), hatchScale: 1.0, hatchAngle: 0.0);
        var rect = doc.AddRectangle(CadRectD.FromLTRB(-30, -20, 30, 20), layerId: layerId, fillStyleId: hatchId);

        var gradId = doc.CreateGradientFillStyle(
            "RadialGrad",
            CadGradientKind.Radial,
            [new CadGradientStop(0.0, CadColor.FromRgb(255, 255, 0)), new CadGradientStop(1.0, CadColor.FromRgb(255, 0, 0))]);
        doc.AddCircle(new(60, 0), 20, layerId, fillStyleId: gradId);

        var member = doc.AddLine(new(-10, -10), new(10, 10), layerId);
        var createBlock = new CreateBlockCommand([member.Id], "Symbol", CadPointD.Origin, BlockId.ModelSpace, layerId);
        createBlock.Execute(doc);
        var blockId = createBlock.CreatedBlockId!.Value;
        doc.AddBlockReference(blockId, new(-60, 0), rotationRadians: Math.PI / 4, scaleX: 1.5, scaleY: 1.5, layerId: layerId);

        var transientScene = new CadTransientScene();
        transientScene.Replace([
            new CadTransientLine(new(-50, 30), new(50, 30), CadTransientStyle.Construction),
            new CadTransientRectangle(CadRectD.FromLTRB(-10, -10, 10, 10), CadTransientStyle.SelectionWindow)
        ]);

        var handleScene = new CadHandleScene();
        handleScene.Replace([
            new CadSelectionEntityReference(rect.Id, rect.Bounds, CadVectorD.Zero, CadHandleStyle.SelectionOutline),
            new CadGripHandle(rect.Id, new(-30, -20), CadHandleType.BoundsCorner, CadHandleStyle.Grip),
            new CadGripHandle(rect.Id, new(30, 20), CadHandleType.BoundsSide, CadHandleStyle.Grip with { Shape = CadHandleShape.Circle }),
            new CadGripHandle(rect.Id, new(0, 20), CadHandleType.Rotation, CadHandleStyle.Grip with { Shape = CadHandleShape.Diamond })
        ]);

        var viewport = new CadViewport();
        viewport.SetSize(400, 300);
        viewport.SetView(2.0, new(200, 150));

        using var session = new SkiaCadRenderSession();
        session.SetSize(400, 300, 1.0);
        session.SetScene(doc, viewport);
        session.SetTransientScene(transientScene);
        session.SetHandleScene(handleScene);

        var frame = session.RenderOffscreenPixels();
        Assert.NotNull(frame);
        var nonBlackPixels = CountNonColorPixels(frame, 0, 0, 0);
        Assert.True(nonBlackPixels > 1000, $"Expected rich complex scene pixels, found {nonBlackPixels}.");
        Assert.Equal(2, session.RenderStatistics.BlockReferenceCount);
    }

    [Fact]
    public void MeasuresPendingTextBoundsAndMatchesDirectMeasurement()
    {
        var doc = CadDocument.Create("skia-text");
        var text = doc.AddText("Hello CAD 世界", new(10, 20), 12);
        Assert.True(text.RequiresBoundsMeasurement);

        var viewport = new CadViewport();
        viewport.SetSize(200, 200);

        using var session = new SkiaCadRenderSession();
        session.SetScene(doc, viewport);

        var pending = session.MeasurePendingTextBounds(doc);
        var measurement = Assert.Single(pending);
        Assert.Equal(text.Id, measurement.EntityId);
        Assert.True(measurement.LocalBounds.Width > 5);
        Assert.True(measurement.LocalBounds.Height >= 12);

        Assert.True(session.TryMeasureTextBounds(doc, "Hello CAD 世界", new(10, 20), 12, text.TextStyleId, out var directBounds));
        Assert.Equal(measurement.LocalBounds.Width, directBounds.Width, 3);
        Assert.Equal(measurement.LocalBounds.Height, directBounds.Height, 3);
    }

    [Fact]
    public void OffscreenRendererDrawsLayoutPaperAndViewport()
    {
        var doc = CadDocument.Create("skia-layout");
        var layerId = doc.CreateLayer("Model", CadColor.FromRgb(20, 20, 200), CadLineWeight.Default);
        doc.AddCircle(new(0, 0), 30, layerId);
        var layoutId = doc.CreateLayout("Sheet1", 210, 297);
        doc.AddLayoutViewport(layoutId, CadRectD.FromLTRB(20, 20, 190, 200), CadPointD.Origin, 1.0);

        var viewport = new CadViewport();
        viewport.SetSize(300, 400);
        viewport.SetView(1.0, new(45, 350));

        var frame = SkiaOffscreenRenderer.Render(
            doc,
            viewport,
            new CadRenderOptions { ActiveLayoutId = layoutId, DrawLayoutGuides = true },
            300,
            400);

        Assert.Equal(300, frame.PixelWidth);
        Assert.Equal(400, frame.PixelHeight);
        var whitePixels = CountExactRgbPixels(frame, 255, 255, 255);
        Assert.True(whitePixels > 10_000, $"Expected white paper pixels, found {whitePixels}.");
    }

    [Fact]
    public void RenderToCanvasPreservesAvaloniaHostTranslationAndDpiScaling()
    {
        // Simulate an Avalonia WebGL2/Desktop framebuffer (800x600 physical px) where CadCanvas sits at
        // physical offset (240, 120) with RenderScaling = 1.5 and logical size 320x240 DIPs (= 480x360 px).
        var doc = CadDocument.Create("skia-host-offset");
        doc.ViewSettings.BackgroundColor = CadColor.FromRgb(20, 30, 50);
        doc.ViewSettings.Grid.Type = CadGridType.Lines;
        doc.ViewSettings.Origin.DisplayType = CadOriginDisplayType.Axes;
        doc.ViewSettings.Origin.Color = CadColor.FromRgb(0, 200, 255);
        doc.ViewSettings.Origin.StrokeWidth = 2.0;

        var layerId = doc.CreateLayer("Target", CadColor.FromRgb(255, 0, 0), CadLineWeight.Default);
        var fillId = doc.CreateSolidFillStyle("SolidRed", CadColor.FromRgb(255, 0, 0));
        // Solid red square centered at world origin (0, 0), spanning [-10..10, -10..10].
        doc.AddRectangle(CadRectD.FromLTRB(-10, -10, 10, 10), layerId: layerId, fillStyleId: fillId);

        var viewport = new CadViewport();
        viewport.SetSize(320, 240);
        // World origin (0, 0) maps to canvas-local DIP (160, 120).
        // With offset (240, 120) and DPI scale 1.5, that must land at physical pixel (240 + 240, 120 + 180) = (480, 300).
        viewport.SetView(2.0, new(160, 120));

        using var session = new SkiaCadRenderSession();
        session.SetSize(320, 240, 1.5);
        session.SetScene(doc, viewport);
        session.SetRenderOptions(new CadRenderOptions { DrawGrid = true, DrawOrigin = true });

        using var surface = SKSurface.Create(new SKImageInfo(800, 600, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        var canvas = surface!.Canvas;
        canvas.Clear(new SKColor(12, 12, 12, 255));

        canvas.Save();
        canvas.Translate(240f, 120f);
        canvas.Scale(1.5f, 1.5f);
        canvas.ClipRect(new SKRect(0, 0, 320, 240));
        session.RenderToCanvas(canvas, 480, 360, coordinateScale: 1.0, resolutionScale: 1.5);
        canvas.Restore();

        using var snapshot = surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(snapshot);

        // 1. Center of red square must hit exact physical pixel (480, 300) — NOT shifted up-left to (160, 120)!
        var centerPx = bitmap.GetPixel(480, 300);
        Assert.True(centerPx.Red > 220 && centerPx.Green < 40 && centerPx.Blue < 40,
            $"Expected red entity at host-transformed center (480, 300), got {centerPx}.");

        // 2. Origin X-axis at y = 300 must reach all the way to the right side of CadCanvas (705, 300).
        var originAxisRightPx = bitmap.GetPixel(705, 300);
        Assert.True(originAxisRightPx.Blue > 200 && originAxisRightPx.Green > 150 && originAxisRightPx.Red < 40,
            $"Expected cyan origin X-axis at right edge (705, 300), got {originAxisRightPx}.");

        // 3. Bottom-right region inside CadCanvas (700, 460) must be rendered with canvas background (not unrendered black!).
        var bottomRightPx = bitmap.GetPixel(700, 460);
        Assert.True(bottomRightPx.Blue >= 45 && bottomRightPx.Red <= 40,
            $"Expected canvas background at bottom-right (700, 460), got {bottomRightPx}.");

        // 4. Outside CadCanvas (e.g., left dock panel at (100, 100)) must remain completely untouched (12, 12, 12).
        var outsidePx = bitmap.GetPixel(100, 100);
        Assert.Equal(new SKColor(12, 12, 12, 255), outsidePx);
    }

    [Fact]
    public void RenderToCanvasPreservesHostOffsetAndDpiInPaperSpaceLayout()
    {
        var doc = CadDocument.Create("skia-layout-offset");
        doc.ViewSettings.BackgroundColor = CadColor.FromRgb(24, 24, 28);
        var layerId = doc.CreateLayer("Geom", CadColor.FromRgb(0, 220, 80), CadLineWeight.Default);
        var fillId = doc.CreateSolidFillStyle("SolidGreen", CadColor.FromRgb(0, 220, 80));
        doc.AddRectangle(CadRectD.FromLTRB(-30, -30, 30, 30), layerId: layerId, fillStyleId: fillId);

        var layoutId = doc.CreateLayout("A4", 210, 297);
        doc.AddLayoutViewport(layoutId, CadRectD.FromLTRB(20, 20, 190, 200), CadPointD.Origin, 1.0);

        var viewport = new CadViewport();
        viewport.SetSize(300, 360);
        // Paper point (105, 110) = center of model viewport [20..190, 20..200] -> canvas-local DIP (150, 180).
        viewport.SetView(1.0, new(45, 290));

        using var session = new SkiaCadRenderSession();
        session.SetSize(300, 360, 1.5);
        session.SetScene(doc, viewport);
        session.SetRenderOptions(new CadRenderOptions { ActiveLayoutId = layoutId, DrawLayoutGuides = true });

        using var surface = SKSurface.Create(new SKImageInfo(800, 700, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        var canvas = surface!.Canvas;
        canvas.Clear(new SKColor(10, 10, 10, 255));

        canvas.Save();
        canvas.Translate(200f, 80f);
        canvas.Scale(1.5f, 1.5f);
        canvas.ClipRect(new SKRect(0, 0, 300, 360));
        session.RenderToCanvas(canvas, 450, 540, coordinateScale: 1.0, resolutionScale: 1.5);
        canvas.Restore();

        using var snapshot = surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(snapshot);

        // Paper point (105, 110) maps to local DIP (150, 180) -> physical pixel (200 + 225, 80 + 270) = (425, 350).
        var centerPx = bitmap.GetPixel(425, 350);
        Assert.True(centerPx.Green > 180 && centerPx.Red < 40,
            $"Expected green model entity inside paper viewport at (425, 350), got {centerPx}.");

        // White paper sheet area above the viewport: paper (50, 250) -> local DIP (95, 40) -> physical (342, 140).
        var paperPx = bitmap.GetPixel(342, 140);
        Assert.True(paperPx.Red > 230 && paperPx.Green > 230 && paperPx.Blue > 230,
            $"Expected white layout paper at (342, 140), got {paperPx}.");

        // Left dock panel area outside CadCanvas must stay untouched.
        Assert.Equal(new SKColor(10, 10, 10, 255), bitmap.GetPixel(50, 50));
    }

    [Fact]
    public void RegisterFontMultiAliasSharesSingleTypefaceAndRendersChineseJapaneseText()
    {
        var fontPath = Path.Combine(AppContext.BaseDirectory, "Fonts", "NotoSansCJK-Regular.otf");
        Assert.True(File.Exists(fontPath), $"Bundled CJK font missing at {fontPath}.");

        var bytes = File.ReadAllBytes(fontPath);
        SkiaFontResolver.RegisterFont(bytes, ["CadTestCjkCN", "CadTestCjkJP"], setAsDefaultFallback: false);

        var cn = SkiaFontResolver.ResolveTypeface("CadTestCjkCN", false, false);
        var jp = SkiaFontResolver.ResolveTypeface("CadTestCjkJP", false, false);
        Assert.Same(cn, jp);

        foreach (var sample in new[] { '中', '文', '简', '体', '日', '本', '語', 'あ', 'ア', '図', '面' })
        {
            Assert.True(cn.ContainsGlyph(sample), $"Expected CJK typeface to contain glyph '{sample}' (U+{(int)sample:X4}).");
        }

        var doc = CadDocument.Create("skia-cjk");
        doc.ViewSettings.BackgroundColor = CadColor.Black;
        doc.ViewSettings.Grid.Type = CadGridType.None;
        doc.ViewSettings.Origin.DisplayType = CadOriginDisplayType.None;

        var layerId = doc.CreateLayer("Text", CadColor.White, CadLineWeight.Default);
        var styleId = doc.CreateTextStyle("CJK", "CadTestCjkCN", 12);
        doc.AddText("中文 日本語 CAD", new(-40, 0), 14, layerId: layerId, textStyleId: styleId);

        var viewport = new CadViewport();
        viewport.SetSize(320, 120);
        viewport.SetView(1.5, new(160, 60));

        using var session = new SkiaCadRenderSession();
        session.SetSize(320, 120, 1.0);
        session.SetScene(doc, viewport);

        var pending = session.MeasurePendingTextBounds(doc);
        var measured = Assert.Single(pending);
        Assert.True(measured.LocalBounds.Width > 60, $"Expected wide CJK text bounds, got {measured.LocalBounds.Width}.");

        var frame = session.RenderOffscreenPixels();
        Assert.NotNull(frame);
        var litPixels = CountNonColorPixels(frame, 0, 0, 0);
        Assert.True(litPixels > 300, $"Expected crisp rendered CJK text pixels, found {litPixels}.");
    }

    [Fact]
    public void BaseSceneCacheReusesSnapshotOnTransientUpdatesAndInvalidatesOnChanges()
    {
        var doc = CadDocument.Create("skia-base-cache");
        doc.ViewSettings.BackgroundColor = CadColor.FromRgb(16, 20, 28);
        doc.ViewSettings.Grid.Type = CadGridType.None;
        doc.ViewSettings.Origin.DisplayType = CadOriginDisplayType.None;

        var redLayer = doc.CreateLayer("Red", CadColor.FromRgb(255, 0, 0), CadLineWeight.Default);
        var redFill = doc.CreateSolidFillStyle("SolidRed", CadColor.FromRgb(255, 0, 0));
        doc.AddRectangle(CadRectD.FromLTRB(-12, -12, 12, 12), layerId: redLayer, fillStyleId: redFill);

        var viewport = new CadViewport();
        viewport.SetSize(320, 240);
        viewport.SetView(2.0, new(160, 120));

        var transient = new CadTransientScene();
        using var session = new SkiaCadRenderSession();
        session.SetSize(320, 240, 1.5);
        session.SetScene(doc, viewport);
        session.SetTransientScene(transient);
        session.SetRenderOptions(new CadRenderOptions { DrawGrid = false, DrawOrigin = false });

        using var surface = SKSurface.Create(new SKImageInfo(800, 600, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        var canvas = surface!.Canvas;

        void RenderWithHostOffset()
        {
            canvas.Clear(new SKColor(10, 10, 10, 255));
            canvas.Save();
            canvas.Translate(240f, 120f);
            canvas.Scale(1.5f, 1.5f);
            canvas.ClipRect(new SKRect(0, 0, 320, 240));
            session.RenderToCanvas(canvas, 480, 360, coordinateScale: 1.0, resolutionScale: 1.5);
            canvas.Restore();
        }

        // Frame 1: builds base snapshot.
        session.Render(baseSceneChanged: true);
        RenderWithHostOffset();
        Assert.True(session.RenderStatistics.IsFullFrame);
        Assert.Equal(1, session.RenderStatistics.EntitySubmissionCount);

        // Frame 2: transient lime circle added on right side -> must reuse cached base snapshot (0 entity submissions!).
        var limeStyle = new CadTransientStyle(CadColor.FromRgb(0, 255, 0), 2.0, CadTransientLinePattern.Solid, CadColor.FromRgb(0, 255, 0), true, 1.0);
        transient.Replace([new CadTransientCircle(new CadPointD(40, 0), 10, limeStyle)]);
        session.Render(baseSceneChanged: false);
        RenderWithHostOffset();
        Assert.False(session.RenderStatistics.IsFullFrame);
        Assert.Equal(0, session.RenderStatistics.EntitySubmissionCount);

        using (var snap = surface.Snapshot())
        using (var bmp = SKBitmap.FromImage(snap))
        {
            // Cached red rectangle still aligned at physical (240 + 160*1.5, 120 + 120*1.5) = (480, 300).
            var redPx = bmp.GetPixel(480, 300);
            Assert.True(redPx.Red > 220 && redPx.Green < 30, $"Expected cached red square at (480,300), got {redPx}.");

            // Transient lime circle at world (40, 0) -> local DIP (240, 120) -> physical (240 + 360, 300) = (600, 300).
            var limePx = bmp.GetPixel(600, 300);
            Assert.True(limePx.Green > 220 && limePx.Red < 30, $"Expected transient lime circle at (600,300), got {limePx}.");
        }

        // Frame 3: document changes -> cache must invalidate and re-render all entities.
        doc.AddCircle(new CadPointD(-40, 0), 10, layerId: redLayer, fillStyleId: redFill);
        session.RebuildAll(doc);
        RenderWithHostOffset();
        Assert.True(session.RenderStatistics.IsFullFrame);
        Assert.Equal(2, session.RenderStatistics.EntitySubmissionCount);
    }

    [Fact]
    public void ViewportInteractionPreviewTransformsCachedBaseSnapshotAndRestoresOnEnd()
    {
        var doc = CadDocument.Create("skia-pan-preview");
        doc.ViewSettings.BackgroundColor = CadColor.FromRgb(16, 20, 28);
        doc.ViewSettings.Grid.Type = CadGridType.None;
        doc.ViewSettings.Origin.DisplayType = CadOriginDisplayType.None;

        var redLayer = doc.CreateLayer("Red", CadColor.FromRgb(255, 0, 0), CadLineWeight.Default);
        var redFill = doc.CreateSolidFillStyle("SolidRed", CadColor.FromRgb(255, 0, 0));
        doc.AddRectangle(CadRectD.FromLTRB(-12, -12, 12, 12), layerId: redLayer, fillStyleId: redFill);

        var viewport = new CadViewport();
        viewport.SetSize(320, 240);
        viewport.SetView(2.0, new(160, 120));

        using var session = new SkiaCadRenderSession();
        session.SetSize(320, 240, 1.5);
        session.SetScene(doc, viewport);
        session.SetRenderOptions(new CadRenderOptions { DrawGrid = false, DrawOrigin = false });

        using var surface = SKSurface.Create(new SKImageInfo(800, 600, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        var canvas = surface!.Canvas;

        void RenderWithHostOffset()
        {
            canvas.Clear(new SKColor(10, 10, 10, 255));
            canvas.Save();
            canvas.Translate(240f, 120f);
            canvas.Scale(1.5f, 1.5f);
            canvas.ClipRect(new SKRect(0, 0, 320, 240));
            session.RenderToCanvas(canvas, 480, 360, coordinateScale: 1.0, resolutionScale: 1.5);
            canvas.Restore();
        }

        // Initial full frame populates base cache.
        session.Render(baseSceneChanged: true);
        RenderWithHostOffset();
        Assert.True(session.RenderStatistics.IsFullFrame);

        // Pan by +40 DIPs in X (+60 physical px at 1.5x DPI) during viewport interaction -> O(1) snapshot transform!
        Assert.True(session.BeginViewportInteraction());
        viewport.SetView(2.0, new(200, 120));
        Assert.True(session.RenderViewportInteractionPreview());
        RenderWithHostOffset();
        Assert.False(session.RenderStatistics.IsFullFrame);
        Assert.Equal(0, session.RenderStatistics.EntitySubmissionCount);

        using (var snap = surface.Snapshot())
        using (var bmp = SKBitmap.FromImage(snap))
        {
            // Shifted red square must now land at physical (480 + 60, 300) = (540, 300), and old center (480, 300) is background!
            var shiftedPx = bmp.GetPixel(540, 300);
            var oldCenterPx = bmp.GetPixel(480, 300);
            Assert.True(shiftedPx.Red > 200 && shiftedPx.Green < 30, $"Expected panned red preview at (540,300), got {shiftedPx}.");
            Assert.True(oldCenterPx.Red < 40, $"Expected background at old center (480,300), got {oldCenterPx}.");
        }

        // EndViewportInteraction must trigger a sharp full vector redraw at the new pan offset.
        session.EndViewportInteraction();
        RenderWithHostOffset();
        Assert.True(session.RenderStatistics.IsFullFrame);
        Assert.Equal(1, session.RenderStatistics.EntitySubmissionCount);
        using (var snap = surface.Snapshot())
        using (var bmp = SKBitmap.FromImage(snap))
        {
            var finalPx = bmp.GetPixel(540, 300);
            Assert.True(finalPx.Red > 220 && finalPx.Green < 30, $"Expected sharp red entity at (540,300) after EndViewportInteraction, got {finalPx}.");
        }
    }

    private static int CountNonColorPixels(SkiaOffscreenFrame frame, byte r, byte g, byte b)
    {
        var count = 0;
        var pixels = frame.Pixels;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i] != b || pixels[i + 1] != g || pixels[i + 2] != r)
                count++;
        }
        return count;
    }

    private static int CountExactRgbPixels(SkiaOffscreenFrame frame, byte r, byte g, byte b)
    {
        var count = 0;
        var pixels = frame.Pixels;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i] == b && pixels[i + 1] == g && pixels[i + 2] == r)
                count++;
        }
        return count;
    }
}
