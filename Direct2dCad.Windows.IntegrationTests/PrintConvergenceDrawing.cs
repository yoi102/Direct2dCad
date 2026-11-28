using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.ViewModels.Services.Platform.Printing;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// The drawing the print convergence tests print: lines, arcs, a hatch, text, a block, an image and an OLE
/// object, in a layout viewport and on paper, on an 800 x 600 DIP page with a 12 DIP unprintable margin.
/// </summary>
internal static class PrintConvergenceDrawing
{
    public const double PageWidth = 800, PageHeight = 600;
    public static CadRectD Printable { get; } = CadRectD.FromXYWH(12, 12, 776, 576);

    public static CadPrintRequest Create(bool includeHatch = true)
    {
        var document = CadDocument.Create("Print convergence");
        var layoutId = document.CreateLayout("Sheet", 200, 150, createDefaultViewport: false);
        var layout = document.GetLayout(layoutId);
        document.AddLayoutViewport(layoutId, CadRectD.FromXYWH(10, 40, 120, 100), new CadPointD(0, 0), 1);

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
        Paper(document.AddPolyline([new(5, 5), new(195, 5), new(195, 145), new(5, 145)], true));
        Paper(document.AddText("Sheet title", new CadPointD(12, 20), 6));
        Paper(document.AddImage(CadRectD.FromXYWH(140, 90, 45, 45), 4, 4, 16, Checker()));
        Paper(document.AddOleObject(CadRectD.FromXYWH(140, 40, 45, 35), [1, 2, 3, 4]));
        // The application measures text before it is shown or printed; do the same here.
        using (var writeFactory = Vortice.DirectWrite.DWrite.DWriteCreateFactory<Vortice.DirectWrite.IDWriteFactory>())
            foreach (var text in document.Entities.Values.OfType<Direct2dCad.Db.Data.Entities.CadText>().ToArray())
                if (Direct2dCad.Rendering.Direct2D.Resources.Direct2DTextServices.TryMeasureTextBounds(writeFactory, document, text, out var bounds))
                    text.SetLocalBounds(bounds);
        return new CadPrintRequest("Print convergence", document, layout.PaperBounds, layoutId, DrawOle);

        void Paper(Direct2dCad.Db.Data.Entities.CadEntity entity) => document.MoveEntityToBlock(entity.Id, layout.PaperSpaceBlockId);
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
