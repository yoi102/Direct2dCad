using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.ViewModels.Start;

/// <summary>
/// The drawing behind "Open sample drawing": a small mounting plate built in code, so the first run has something
/// to explore (layers, selection, properties, zoom) without a file shipped next to the program.
/// </summary>
public static class CadSampleDrawing
{
    public const string OutlineLayer = "Outline";
    public const string HolesLayer = "Holes";
    public const string CenterLinesLayer = "Center lines";
    public const string AnnotationLayer = "Annotation";

    public const double PlateWidth = 160;
    public const double PlateHeight = 100;

    public static CadDocument Create(string name)
    {
        var document = CadDocument.Create(name);
        document.DocumentSettings.SetUnit(CadUnit.Millimeter);

        var outline = document.CreateLayer(OutlineLayer, CadColor.FromRgb(236, 239, 241), new CadLineWeight(0.5));
        var holes = document.CreateLayer(HolesLayer, CadColor.FromRgb(79, 195, 247), new CadLineWeight(0.35));
        var centerLines = document.CreateLayer(CenterLinesLayer, CadColor.FromRgb(239, 83, 80), new CadLineWeight(0.18));
        var annotation = document.CreateLayer(AnnotationLayer, CadColor.FromRgb(255, 213, 79), CadLineWeight.Default);

        // The plate, with rounded corners and a slot along its top edge.
        document.AddRectangle(CadRectD.FromCenter(CadPointD.Origin, PlateWidth, PlateHeight), 8, 8, outline, name: "Plate");
        document.AddPolyline(
        [
            new CadPointD(-30, 28), new CadPointD(30, 28), new CadPointD(30, 38), new CadPointD(-30, 38)
        ], isClosed: true, layerId: outline, name: "Slot");

        // Four mounting holes and the bore, each with its center mark.
        var mountingHoles = new[]
        {
            new CadPointD(-62, -32), new CadPointD(62, -32), new CadPointD(-62, 32), new CadPointD(62, 32)
        };
        foreach (var center in mountingHoles)
        {
            document.AddCircle(center, 5, holes, name: "Mounting hole");
            AddCenterMark(document, center, 8, centerLines);
        }
        document.AddCircle(CadPointD.Origin, 18, holes, name: "Bore");
        document.AddArcDegrees(CadPointD.Origin, 26, 200, 140, holes, name: "Relief");
        document.AddLine(new CadPointD(-PlateWidth / 2 - 6, 0), new CadPointD(PlateWidth / 2 + 6, 0), centerLines, name: "Center line");
        document.AddLine(new CadPointD(0, -PlateHeight / 2 - 6), new CadPointD(0, PlateHeight / 2 + 6), centerLines, name: "Center line");

        document.AddText("MOUNTING PLATE  160 x 100  t=5", new CadPointD(-PlateWidth / 2, -PlateHeight / 2 - 14), 5, layerId: annotation, name: "Title");
        document.AddText("4 x Ø10 THRU", new CadPointD(46, -46), 3.5, layerId: annotation, name: "Hole note");
        return document;
    }

    private static void AddCenterMark(CadDocument document, CadPointD center, double size, Db.LayerId layer)
    {
        document.AddLine(new CadPointD(center.X - size, center.Y), new CadPointD(center.X + size, center.Y), layer, name: "Center mark");
        document.AddLine(new CadPointD(center.X, center.Y - size), new CadPointD(center.X, center.Y + size), layer, name: "Center mark");
    }
}
