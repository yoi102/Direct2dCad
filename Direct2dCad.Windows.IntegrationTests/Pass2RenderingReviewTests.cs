using Direct2dCad.ChangeTracking;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using SharpGen.Runtime;
using Vortice.DXGI;

namespace Direct2dCad.Windows.IntegrationTests;

[Trait("Category", "WindowsIntegration")]
public sealed class Pass2RenderingReviewTests
{
    [Fact]
    public void SetSize_RecoverableDeviceLoss_RebindsRendererAndDrawsPixels()
    {
        using var host = new Direct2DImageRenderHost();
        var imageSource = new FakeImageSource(64, 64);
        host.AttachImageSource(imageSource);
        host.SetSize(64, 64);

        var document = CadDocument.Create("SetSize device loss");
        document.AddLine(new CadPointD(-20, -20), new CadPointD(20, 20));
        var viewport = new CadViewport();
        viewport.SetSize(64, 64);
        viewport.SetView(1, new CadPointD(32, 32));
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions { DrawGrid = false, DrawOrigin = false, DrawGripHandles = false });
        host.Render(CadRenderInvalidation.Full);

        var throwOnce = true;
        host.Target.BeforeSetSizeTextureCreationForTesting = () =>
        {
            if (!throwOnce)
                return;
            throwOnce = false;
            throw new SharpGenException(ResultCode.DeviceRemoved);
        };

        viewport.SetSize(80, 80);
        viewport.SetView(1, new CadPointD(40, 40));
        host.SetSize(80, 80);
        Assert.False(host.Target.NeedsDeviceRecovery);

        host.Render(CadRenderInvalidation.Full);
        var pixels = host.CaptureBackBufferPixels();
        Assert.Equal(80 * 80 * 4, pixels.Length);
        Assert.Contains(pixels.Where((_, index) => index % 4 != 3), value => value > 0);
    }

    [Fact]
    public void HatchWithAllSubThresholdDashes_TerminatesAndRenders()
    {
        var document = CadDocument.Create("Micro dash hatch");
        var patternId = document.CreateHatchPattern(
            "MicroDash",
            [new CadHatchLineDefinition(0, default, new CadVectorD(0, 5), [5e-7, -5e-7, 5e-7, -5e-7])]);
        var fillId = document.CreateHatchFillStyle("MicroDashFill", patternId, CadColor.White, hatchScale: 1.0);
        document.AddRectangle(CadRectD.FromXYWH(0, 0, 40, 40), fillStyleId: fillId);

        var viewport = new CadViewport();
        viewport.SetSize(128, 128);
        viewport.SetView(2, new CadPointD(24, 104));

        var frame = Direct2DOffscreenRenderer.Render(
            document,
            viewport,
            new CadRenderOptions
            {
                DrawGrid = false,
                DrawOrigin = false,
                DrawGripHandles = false,
                IsLevelOfDetailEnabled = false
            },
            128,
            128);

        Assert.Contains(frame.Pixels.Where((_, index) => index % 4 != 3), value => value > 0);
    }

    [Fact]
    public void ItalicTrueTypeText_MeasuresRightOverhangAndDrawsUnclipped()
    {
        const int width = 240;
        const int height = 160;
        var document = CadDocument.Create("Italic overhang");
        var regularStyleId = document.CreateTextStyle("Regular", "Times New Roman", 28, isBold: false, isItalic: false);
        var italicStyleId = document.CreateTextStyle("Italic", "Times New Roman", 28, isBold: false, isItalic: true);
        var regularText = document.AddText("fffff", new CadPointD(30, 80), 28, textStyleId: regularStyleId);
        var italicText = document.AddText("fffff", new CadPointD(30, 20), 28, textStyleId: italicStyleId);

        var viewport = new CadViewport();
        viewport.SetSize(width, height);
        viewport.SetView(1, new CadPointD(0, height));
        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new FakeImageSource(width, height));
        host.SetSize(width, height);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions
        {
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = false,
            IsAntialiasingEnabled = false,
            IsTextAntialiasingEnabled = false,
            IsLevelOfDetailEnabled = false
        });

        new CadEditor(document).ApplyDerivedTextBounds(host.MeasurePendingTextBounds(document));
        host.RebuildAll(document);
        host.Render(CadRenderInvalidation.Full);

        var pixels = host.CaptureBackBufferPixels();
        var italicBounds = italicText.Bounds;
        var boundsLeft = (int)Math.Floor(italicBounds.MinX) - 1;
        var boundsRight = (int)Math.Ceiling(italicBounds.MaxX) + 1;
        var boundsTop = (int)Math.Floor(height - italicBounds.MaxY) - 1;
        var boundsBottom = (int)Math.Ceiling(height - italicBounds.MinY) + 1;
        var inkInsideItalic = 0;
        var inkOutsideItalic = 0;
        for (var y = Math.Max(0, boundsTop - 16); y < Math.Min(height, boundsBottom + 16); y++)
        {
            for (var x = 0; x < width; x++)
            {
                var idx = (y * width + x) * 4;
                if (Math.Abs(pixels[idx] - pixels[0]) +
                    Math.Abs(pixels[idx + 1] - pixels[1]) +
                    Math.Abs(pixels[idx + 2] - pixels[2]) < 96)
                {
                    continue;
                }

                if (x >= boundsLeft && x <= boundsRight && y >= boundsTop && y <= boundsBottom)
                    inkInsideItalic++;
                else if (y >= Math.Max(0, boundsTop - 4))
                    inkOutsideItalic++;
            }
        }

        Assert.True(regularText.Bounds.Width > 0);
        Assert.True(inkInsideItalic > 0);
        Assert.Equal(0, inkOutsideItalic);
    }

    [Fact]
    public void RotatedBlockOleObject_DrawsInRotatedOrientationAndPreservesLocalAspectRatio()
    {
        const int width = 200;
        const int height = 200;
        var document = CadDocument.Create("Rotated OLE");
        // Wide 40 x 10 OLE object inside block; rotating the block 90 degrees makes it 10 wide x 40 tall.
        var ole = document.AddOleObject(CadRectD.FromXYWH(0, 0, 40, 10), [1, 2, 3]);
        var blockId = document.CreateBlockDefinition("OleBlock", CadPointD.Origin);
        document.MoveEntityToBlock(ole.Id, blockId);
        document.AddBlockReference(blockId, new CadPointD(100, 50), rotationRadians: Math.PI / 2.0);

        var viewport = new CadViewport();
        viewport.SetSize(width, height);
        viewport.SetView(1.0, new CadPointD(0, height));

        CadOleRenderRequest? lastRequest = null;
        CadOleRenderData DrawRed(CadOleRenderRequest request)
        {
            lastRequest = request;
            var stride = request.PixelWidth * 4;
            var pixels = new byte[stride * request.PixelHeight];
            for (var index = 0; index < pixels.Length; index += 4)
            {
                pixels[index + 2] = 255;
                pixels[index + 3] = 255;
            }
            return new CadOleRenderData(request.PixelWidth, request.PixelHeight, stride, pixels);
        }

        var frame = Direct2DOffscreenRenderer.Render(
            document,
            viewport,
            new CadRenderOptions
            {
                DrawGrid = false,
                DrawOrigin = false,
                DrawGripHandles = false,
                IsLevelOfDetailEnabled = false,
                BackgroundColorOverride = CadColor.Black
            },
            width,
            height,
            DrawRed);

        Assert.NotNull(lastRequest);
        // Local aspect ratio is 40x10 (wider than tall), even when rotated 90 degrees on screen.
        Assert.True(lastRequest!.FullPixelWidth > lastRequest.FullPixelHeight);

        int minX = width, maxX = -1, minY = height, maxY = -1;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var idx = (y * width + x) * 4;
                if (frame.Pixels[idx + 2] > 200 && frame.Pixels[idx] < 50 && frame.Pixels[idx + 1] < 50)
                {
                    minX = Math.Min(minX, x);
                    maxX = Math.Max(maxX, x);
                    minY = Math.Min(minY, y);
                    maxY = Math.Max(maxY, y);
                }
            }
        }

        Assert.True(maxX >= minX && maxY >= minY, "Expected rotated red OLE pixels.");
        var drawnWidth = maxX - minX + 1;
        var drawnHeight = maxY - minY + 1;
        Assert.True(drawnHeight > drawnWidth * 2, $"Expected rotated tall OLE (10x40), got {drawnWidth}x{drawnHeight}.");
    }

    [Fact]
    public void BlockDefinitionCache_InvalidatesWhenDocumentBackgroundColorChanges()
    {
        const int width = 160;
        const int height = 120;
        var document = CadDocument.Create("Inverted text in block");
        document.ViewSettings.BackgroundColor = CadColor.FromRgb(10, 20, 30);
        var text = document.AddText("A", new CadPointD(10, 10), 24);
        text.SetInverted(true);
        var blockId = document.CreateBlockDefinition("InvBlock", CadPointD.Origin);
        document.MoveEntityToBlock(text.Id, blockId);
        document.AddBlockReference(blockId, new CadPointD(10, 10));
        document.AddBlockReference(blockId, new CadPointD(80, 10));

        var viewport = new CadViewport();
        viewport.SetSize(width, height);
        viewport.SetView(1.0, new CadPointD(0, height));
        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new FakeImageSource(width, height));
        host.SetSize(width, height);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions
        {
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = false,
            IsLevelOfDetailEnabled = false
        });
        new CadEditor(document).ApplyDerivedTextBounds(host.MeasurePendingTextBounds(document));
        host.RebuildAll(document);
        while (host.PrepareRenderCacheStep()) { }
        host.Render(CadRenderInvalidation.Full);

        // Switch background color to bright blue and apply view-settings change.
        document.ViewSettings.BackgroundColor = CadColor.FromRgb(0, 0, 255);
        host.ApplyChanges(document, CadDocumentChangeSet.Empty.WithViewSettingsChanged());
        while (host.PrepareRenderCacheStep()) { }
        host.Render(CadRenderInvalidation.Full);

        var pixels = host.CaptureBackBufferPixels();
        var oldDarkBackgroundPixels = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            // BGRA: old dark background (10, 20, 30) should no longer appear inside the inverted text knockout.
            if (Math.Abs(pixels[i] - 30) <= 4 &&
                Math.Abs(pixels[i + 1] - 20) <= 4 &&
                Math.Abs(pixels[i + 2] - 10) <= 4)
            {
                oldDarkBackgroundPixels++;
            }
        }

        Assert.Equal(0, oldDarkBackgroundPixels);
    }

    private sealed class FakeImageSource(int width, int height) : ID3D11ImageSource
    {
        public int SurfaceWidth { get; private set; } = width;
        public int SurfaceHeight { get; private set; } = height;
        public void SetSize(int width, int height) => (SurfaceWidth, SurfaceHeight) = (width, height);
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}
