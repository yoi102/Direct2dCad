using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.ViewModels.Services.Platform.Printing;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// The drawings the shared print page tests print, on an 800 x 600 DIP page with a 12 DIP unprintable margin.
/// <see cref="Create"/> holds lines, arcs, a hatch, text, a block, an image and an OLE object, in a layout
/// viewport and on paper; the others each hold one kind of content the printed page must keep (they were the
/// drawings WPF's own print renderer and the shared page were compared on before WPF moved onto that page).
/// </summary>
internal static class PrintConvergenceDrawing
{
    public const double PageWidth = 800, PageHeight = 600;
    public static CadRectD Printable { get; } = CadRectD.FromXYWH(12, 12, 776, 576);

    public static CadPrintRequest Create(bool includeHatch = true)
    {
        var (document, layout) = CreateSheet("Print convergence");
        document.AddLayoutViewport(layout.Id, CadRectD.FromXYWH(10, 40, 120, 100), new CadPointD(0, 0), 1);

        // Model space, seen through the viewport.
        document.AddLine(new CadPointD(-50, -40), new CadPointD(50, 40));
        document.AddLine(new CadPointD(-50, 40), new CadPointD(50, -40));
        document.AddCircle(new CadPointD(-25, 10), 12);
        document.AddArc(new CadPointD(25, 10), 15, 0.3, 2.6);
        var pattern = document.CreateHatchPattern("Print grid", CadHatchPatternLines.Grid(3));
        var hatch = document.CreateHatchFillStyle("Print hatch", pattern, CadColor.Green);
        if (includeHatch)
            document.AddRectangle(CadRectD.FromXYWH(-40, -35, 30, 20), fillStyleId: hatch);
        var solid = document.CreateSolidFillStyle("Print fill", CadColor.Blue);
        document.AddRectangle(CadRectD.FromXYWH(15, -35, 25, 15), fillStyleId: solid);
        document.AddText("Model text", new CadPointD(-45, 30), 5);
        var blockId = document.CreateBlockDefinition("Print block", CadPointD.Origin);
        var blockLine = document.AddLine(new CadPointD(-4, -4), new CadPointD(4, 4));
        var blockCircle = document.AddCircle(CadPointD.Origin, 3);
        document.MoveEntityToBlock(blockLine.Id, blockId);
        document.MoveEntityToBlock(blockCircle.Id, blockId);
        document.AddBlockReference(blockId, new CadPointD(0, -10), rotationRadians: 0.4, scaleX: 1.5, scaleY: 1.5);

        // Paper space: a border, a title, an image and an OLE object.
        OnPaper(document, layout, document.AddPolyline([new(5, 5), new(195, 5), new(195, 145), new(5, 145)], true));
        OnPaper(document, layout, document.AddText("Sheet title", new CadPointD(12, 20), 6));
        OnPaper(document, layout, document.AddImage(CadRectD.FromXYWH(140, 90, 45, 45), 4, 4, 16, Checker()));
        OnPaper(document, layout, document.AddOleObject(CadRectD.FromXYWH(140, 40, 45, 35), [1, 2, 3, 4]));
        return Request(document, layout);
    }

    /// <summary>Rotated, slanted, widened and CJK text on paper, and text and lines in a rotated layout viewport.</summary>
    public static CadPrintRequest CreateText()
    {
        var (document, layout) = CreateSheet("Print text");
        document.AddLayoutViewport(layout.Id, CadRectD.FromXYWH(100, 10, 95, 90), new CadPointD(0, 0), 1, rotationRadians: 0.4);
        document.AddLine(new CadPointD(-40, -30), new CadPointD(40, 30));
        document.AddCircle(CadPointD.Origin, 20);
        document.AddText("Viewport text", new CadPointD(-35, 15), 5);

        var slanted = document.CreateTextStyle("Slanted", "Arial", 6, widthFactor: 1.5, obliqueAngle: 0.3);
        OnPaper(document, layout, document.AddText("Rotated text", new CadPointD(15, 20), 6, rotationRadians: Math.PI / 6));
        OnPaper(document, layout, document.AddText("Wide slanted", new CadPointD(10, 70), 6, textStyleId: slanted));
        OnPaper(document, layout, document.AddText("日本語の図面 中文字符", new CadPointD(10, 120), 7));
        return Request(document, layout);
    }

    /// <summary>
    /// A hatch with rotated, scaled and dashed lines, dashed line types, line weights and rotated and translucent
    /// images, on paper and in a layout viewport at half scale.
    /// </summary>
    public static CadPrintRequest CreateStyles()
    {
        var (document, layout) = CreateSheet("Print styles");
        document.AddLayoutViewport(layout.Id, CadRectD.FromXYWH(110, 10, 85, 130), new CadPointD(0, 0), 0.5);
        var pattern = document.CreateHatchPattern("Print pattern", [
            new CadHatchLineDefinition(0, default, new(0, 3)),
            new CadHatchLineDefinition(90, default, new(0, 4), [3, -1.5])]);
        var hatch = document.CreateHatchFillStyle("Print hatch", pattern, CadColor.Green, hatchScale: 1.5, hatchAngle: Math.PI / 6);
        var dashed = document.CreateLineType("Print dashed", [6, -3]);
        var dashDot = document.CreateLineType("Print dash dot", [8, -2, 0.5, -2]);
        var weights = new[] { 0.13, 0.5, 1.0 };
        for (var index = 0; index < weights.Length; index++)
        {
            var lineType = index switch { 0 => LineTypeId.Continuous, 1 => dashed, _ => dashDot };
            var style = document.CreateGraphicStyle($"Print weight {index}", CadColor.Black, new CadLineWeight(weights[index]), lineType);
            OnPaper(document, layout, document.AddLine(new CadPointD(10, 10 + index * 8), new CadPointD(100, 10 + index * 8), graphicStyleId: style));
            document.AddLine(new CadPointD(-70, -110 + index * 20), new CadPointD(70, -110 + index * 20), graphicStyleId: style);
        }

        OnPaper(document, layout, document.AddRectangle(CadRectD.FromXYWH(10, 40, 40, 30), fillStyleId: hatch));
        document.AddCircle(new CadPointD(0, 60), 50, fillStyleId: hatch);
        OnPaper(document, layout, document.AddImage(CadRectD.FromXYWH(15, 90, 30, 30), 4, 4, 16, Checker(), rotationRadians: 0.5));
        OnPaper(document, layout, document.AddImage(CadRectD.FromXYWH(60, 90, 30, 30), 4, 4, 16, Checker(), opacity: 0.5));
        return Request(document, layout);
    }

    /// <summary>
    /// Linear and radial gradient fills on paper, turned with a rectangle and with a mirrored, rotated block
    /// reference, and three-stop gradients in a rotated layout viewport.
    /// </summary>
    public static CadPrintRequest CreateGradients()
    {
        var (document, layout) = CreateSheet("Print gradients");
        var linear = document.CreateGradientFillStyle(
            "Print linear", CadGradientKind.Linear, [new(0, CadColor.Red), new(1, CadColor.Blue)], gradientAngle: Math.PI / 4);
        var radial = document.CreateGradientFillStyle(
            "Print radial", CadGradientKind.Radial, [new(0, CadColor.White), new(1, CadColor.Green)]);
        var stops = document.CreateGradientFillStyle(
            "Print stops", CadGradientKind.Linear, [new(0, CadColor.Red), new(0.3, CadColor.White), new(1, CadColor.Blue)], gradientAngle: -0.4);
        var radialStops = document.CreateGradientFillStyle(
            "Print radial stops", CadGradientKind.Radial, [new(0, CadColor.Blue), new(0.6, CadColor.Red), new(1, CadColor.White)]);
        OnPaper(document, layout, document.AddRectangle(CadRectD.FromXYWH(10, 20, 80, 60), fillStyleId: linear));
        OnPaper(document, layout, document.AddCircle(new CadPointD(140, 60), 40, fillStyleId: radial));
        var turned = document.AddRectangle(CadRectD.FromXYWH(15, 100, 50, 25), fillStyleId: linear);
        turned.SetRotation(0.5);
        OnPaper(document, layout, turned);

        var blockId = document.CreateBlockDefinition("Print gradient block", CadPointD.Origin);
        var blockEllipse = document.AddEllipse(CadPointD.Origin, 12, 7, fillStyleId: stops);
        blockEllipse.SetRotation(0.3);
        document.MoveEntityToBlock(blockEllipse.Id, blockId);
        OnPaper(document, layout, document.AddBlockReference(blockId, new CadPointD(95, 120), rotationRadians: 0.6, scaleX: -1.2, scaleY: 1.2));

        document.AddLayoutViewport(layout.Id, CadRectD.FromXYWH(120, 105, 75, 40), new CadPointD(0, 0), 0.5, rotationRadians: 0.3);
        document.AddPolyline([new(-60, -30), new(60, -30), new(40, 30), new(-60, 30)], true, fillStyleId: stops);
        document.AddEllipse(new CadPointD(30, 0), 25, 15, fillStyleId: radialStops);
        return Request(document, layout);
    }

    /// <summary>A hatch on a rotated rectangle and on a rotated ellipse, on paper.</summary>
    public static CadPrintRequest CreateRotatedHatches()
    {
        var (document, layout) = CreateSheet("Print rotated hatches");
        var pattern = document.CreateHatchPattern("Print lines", [new CadHatchLineDefinition(0, default, new(0, 3))]);
        var hatch = document.CreateHatchFillStyle("Print hatch", pattern, CadColor.Green);
        var rectangle = document.AddRectangle(CadRectD.FromXYWH(20, 30, 70, 40), fillStyleId: hatch);
        rectangle.SetRotation(0.5);
        OnPaper(document, layout, rectangle);
        var ellipse = document.AddEllipse(new CadPointD(140, 70), 40, 20, fillStyleId: hatch);
        ellipse.SetRotation(-0.6);
        OnPaper(document, layout, ellipse);
        return Request(document, layout);
    }

    /// <summary>
    /// Inverted text on a cream sheet, on paper and in a layout viewport: its letters take the paper colour.
    /// </summary>
    public static CadPrintRequest CreateInvertedText()
    {
        var (document, layout) = CreateSheet("Print inverted text");
        layout.SetPaperColor(CadColor.FromRgb(250, 240, 200));
        OnPaper(document, layout, document.AddText("Inverted text", new CadPointD(20, 60), 12, isInverted: true));
        document.AddLayoutViewport(layout.Id, CadRectD.FromXYWH(20, 90, 160, 50), new CadPointD(0, 0), 1);
        document.AddText("Model inverted", new CadPointD(-70, -5), 10, isInverted: true);
        return Request(document, layout);
    }

    /// <summary>
    /// Line weights on an A3 sheet, on paper and in a layout viewport at half scale, to print scaled to fit or to a
    /// custom size: they keep their plotted width.
    /// </summary>
    public static CadPrintRequest CreateSheetLineWeights()
    {
        var document = CadDocument.Create("Print sheet line weights");
        var layoutId = document.CreateLayout("Sheet", 420, 297, createDefaultViewport: false);
        var layout = document.GetLayout(layoutId);
        document.AddLayoutViewport(layout.Id, CadRectD.FromXYWH(220, 20, 180, 250), new CadPointD(0, 0), 0.5);
        var weights = new[] { 1.0, 2.0, 3.0 };
        for (var index = 0; index < weights.Length; index++)
        {
            var style = document.CreateGraphicStyle($"Print weight {index}", CadColor.Black, new CadLineWeight(weights[index]), LineTypeId.Continuous);
            OnPaper(document, layout, document.AddLine(new CadPointD(20, 40 + index * 60), new CadPointD(200, 70 + index * 60), graphicStyleId: style));
            document.AddLine(new CadPointD(-150, -200 + index * 150), new CadPointD(150, -150 + index * 150), graphicStyleId: style);
            document.AddCircle(new CadPointD(0, -150 + index * 150), 40, graphicStyleId: style);
        }
        return Request(document, layout);
    }

    /// <summary>Model space with line weights, to print scaled to fit.</summary>
    public static CadPrintRequest CreateModelSpaceLineWeights()
    {
        var document = CadDocument.Create("Print model line weights");
        var heavy = document.CreateGraphicStyle("Print heavy", CadColor.Black, new CadLineWeight(1.0), LineTypeId.Continuous);
        document.AddLine(new CadPointD(0, 0), new CadPointD(1000, 600), graphicStyleId: heavy);
        document.AddLine(new CadPointD(0, 600), new CadPointD(1000, 0), graphicStyleId: heavy);
        document.AddCircle(new CadPointD(500, 300), 200, graphicStyleId: heavy);
        return new CadPrintRequest(document.Name, document, CadRectD.FromXYWH(0, 0, 1000, 600), document.Layouts.Keys.First())
        {
            IsModelSpace = true
        };
    }

    // A deterministic stand-in for an OLE server: a horizontal gradient from red to yellow across the object.
    public static CadOleRenderData DrawOle(CadOleRenderRequest request)
    {
        var pixels = new byte[request.PixelWidth * request.PixelHeight * 4];
        for (var y = 0; y < request.PixelHeight; y++)
        for (var x = 0; x < request.PixelWidth; x++)
        {
            var index = (y * request.PixelWidth + x) * 4;
            pixels[index + 1] = (byte)(255 * (request.RegionX + x) / Math.Max(1, request.FullPixelWidth - 1));
            pixels[index + 2] = 255;
            pixels[index + 3] = 255;
        }
        return new CadOleRenderData(request.PixelWidth, request.PixelHeight, request.PixelWidth * 4, pixels);
    }

    private static (CadDocument Document, CadLayout Layout) CreateSheet(string name)
    {
        var document = CadDocument.Create(name);
        var layoutId = document.CreateLayout("Sheet", 200, 150, createDefaultViewport: false);
        return (document, document.GetLayout(layoutId));
    }

    private static void OnPaper(CadDocument document, CadLayout layout, CadEntity entity) =>
        document.MoveEntityToBlock(entity.Id, layout.PaperSpaceBlockId);

    private static CadPrintRequest Request(CadDocument document, CadLayout layout)
    {
        // The application measures text before it is shown or printed; do the same here.
        using (var writeFactory = Vortice.DirectWrite.DWrite.DWriteCreateFactory<Vortice.DirectWrite.IDWriteFactory>())
            foreach (var text in document.Entities.Values.OfType<CadText>().ToArray())
                if (Direct2dCad.Rendering.Direct2D.Resources.Direct2DTextServices.TryMeasureTextBounds(writeFactory, document, text, out var bounds))
                    text.SetLocalBounds(bounds);
        return new CadPrintRequest(document.Name, document, layout.PaperBounds, layout.Id, DrawOle);
    }

    // Stored bottom row first, like imported images.
    private static byte[] Checker()
    {
        var pixels = new byte[4 * 4 * 4];
        for (var row = 0; row < 4; row++)
        for (var column = 0; column < 4; column++)
        {
            var index = (row * 4 + column) * 4;
            var dark = (row + column) % 2 == 0;
            pixels[index] = dark ? (byte)40 : (byte)230;
            pixels[index + 1] = dark ? (byte)40 : (byte)200;
            pixels[index + 2] = dark ? (byte)40 : (byte)90;
            pixels[index + 3] = 255;
        }
        return pixels;
    }
}
