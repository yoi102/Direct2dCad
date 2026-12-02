using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;

namespace Direct2dCad.Editor.Tests.UndoInvariants;

/// <summary>Builds the realistic starting documents the random command sequences run on.</summary>
internal static class UndoInvariantFixture
{
    public static CadDocument CreateDocument(string name = "Invariants")
    {
        var document = CadDocument.Create(name);

        var dashed = document.CreateLineType("Dashed", [5, -2.5], "Dashed line");
        document.CreateLineType("Unused dots", [0.5, -0.5]);
        document.CreateHatchPattern("Unused pattern", [new CadHatchLineDefinition(0, CadPointD.Origin, new CadVectorD(0, 2), [])]);
        var walls = document.CreateLayer("Walls", CadColor.Red, new CadLineWeight(0.35));
        var notes = document.CreateLayer("Notes", CadColor.Blue, CadLineWeight.Default);
        var locked = document.CreateLayer("Locked", CadColor.FromRgb(128, 128, 128), CadLineWeight.Default);
        var frozen = document.CreateLayer("Frozen", CadColor.FromRgb(0, 255, 255), CadLineWeight.Default);
        document.CreateLayer("Empty", CadColor.FromRgb(255, 0, 255), CadLineWeight.Default);

        var thick = document.CreateGraphicStyle("Thick", CadColor.FromRgb(255, 255, 0), new CadLineWeight(0.5), LineTypeId.Continuous);
        var hidden = document.CreateGraphicStyle("Hidden", CadColor.White, new CadLineWeight(0.18), dashed);
        var noteStyle = document.CreateTextStyle("Notes", "Arial", 2.5, 0.9);
        document.CreateTextStyle("Titles", "Segoe UI", 5, 1, 0.1, isBold: true);
        var pattern = document.CreateHatchPattern("Diagonal",
        [
            new CadHatchLineDefinition(Math.PI / 4, CadPointD.Origin, new CadVectorD(0, 3), []),
            new CadHatchLineDefinition(-Math.PI / 4, CadPointD.Origin, new CadVectorD(0, 3), [2, -1]),
        ], "Cross hatch");
        var hatch = document.CreateHatchFillStyle("Hatch", pattern, CadColor.Green, 1.5, 0.25);
        var gradient = document.CreateGradientFillStyle("Gradient", CadGradientKind.Linear,
            [new CadGradientStop(0, CadColor.Red), new CadGradientStop(1, CadColor.Blue)], 0.3);
        var solid = document.CreateSolidFillStyle("Solid", CadColor.FromArgb(128, 10, 200, 30));

        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(100, 0), walls, thick, "Base line");
        document.AddLine(new CadPointD(0, 10), new CadPointD(0.1, 70.3), notes, hidden);
        document.AddCircle(new CadPointD(30, 40), 12.5, walls, fillStyleId: hatch);
        document.AddCircle(new CadPointD(45, 40), 9, fillStyleId: solid);
        document.AddArc(new CadPointD(60, 20), 8, 0.3, 2.1);
        document.AddEllipse(new CadPointD(120, 30), 15, 6, graphicStyleId: thick).SetRotation(0.4);
        document.AddEllipseArc(new CadPointD(150, 30), 10, 4, 0.2, 3.5);
        document.AddPolyline([new(0, 100), new(20, 110), new(40, 100), new(60, 115)], false, walls);
        document.AddPolyline([new(80, 100), new(110, 100), new(110, 130), new(80, 130)], true, fillStyleId: gradient);
        document.AddSpline([new(0, 150), new(15, 165), new(30, 150), new(45, 170)]);
        document.AddRectangle(CadRectD.FromLTRB(130, 100, 170, 125), 2, 2, fillStyleId: solid);
        document.AddRectangle(CadRectD.FromLTRB(180, 100, 200, 140), layerId: walls, fillStyleId: hatch);
        document.AddCompositePath(new CadPointD(200, 0),
            [new CadCompositeLineSegment(new CadPointD(220, 0)), new CadCompositeLineSegment(new CadPointD(220, 20))],
            closed: true);
        document.AddText("Plan view", new CadPointD(0, -20), 5, 0, notes, textStyleId: noteStyle);
        document.AddText("Rotated", new CadPointD(50, -20), 3.5, 0.5, isInverted: true);
        document.AddShapeText("SHAPE", new CadPointD(100, -20), 4);
        document.AddImage(CadRectD.FromLTRB(220, 100, 240, 115), 2, 2, 8,
            [0, 0, 255, 255, 0, 255, 0, 255, 255, 0, 0, 255, 255, 255, 255, 255], sourceName: "pixels.png");
        document.AddDimension(new CadDimensionDefinition(CadDimensionKind.Aligned,
        [
            new CadDimensionAnchor(line.Start, new CadGeometryReference(line.Id.Value, line.OwnerBlockId.Value, CadReferenceFeature.LineStart)),
            new CadDimensionAnchor(line.End, new CadGeometryReference(line.Id.Value, line.OwnerBlockId.Value, CadReferenceFeature.LineEnd)),
        ], new CadPointD(50, -8), new CadDimensionStyle()));

        // Locked and frozen content: commands on it must fail without side effects.
        document.AddLine(new CadPointD(0, 200), new CadPointD(50, 200), locked);
        document.AddCircle(new CadPointD(80, 200), 5, frozen);
        var lockedEntity = document.AddRectangle(CadRectD.FromLTRB(100, 190, 120, 210));
        lockedEntity.SetLocked(true);
        document.GetLayer(locked).SetLocked(true);
        document.GetLayer(frozen).SetFrozen(true);

        // Block definitions, including a nested one.
        var bolt = document.CreateBlockDefinition("Bolt", new CadPointD(1, 1));
        MoveInto(document, bolt, document.AddCircle(new CadPointD(1, 1), 2));
        MoveInto(document, bolt, document.AddLine(new CadPointD(-1, 1), new CadPointD(3, 1)));
        MoveInto(document, bolt, document.AddText("M6", new CadPointD(0, 4), 1));
        var plate = document.CreateBlockDefinition("Plate", CadPointD.Origin);
        MoveInto(document, plate, document.AddRectangle(CadRectD.FromLTRB(0, 0, 30, 20), fillStyleId: hatch));
        document.AddBlockReference(bolt, new CadPointD(5, 5), ownerBlockId: plate);
        document.AddBlockReference(bolt, new CadPointD(25, 15), rotationRadians: 0.5, ownerBlockId: plate);
        document.AddBlockReference(bolt, new CadPointD(300, 0), walls, thick, 0.25, 2, 1.5, "Bolt A");
        // A ByBlock child with a gradient: exploding a mirrored or explicit reference makes styles and patterns.
        var label = document.AddPolyline([new(2, 2), new(12, 2), new(7, 9)], true, notes, hidden, gradient);
        label.SetColorSource(CadColorSource.ByBlock);
        MoveInto(document, plate, label);
        document.AddBlockReference(plate, new CadPointD(300, 50), name: "Plate A");
        document.AddBlockReference(plate, new CadPointD(350, 50), rotationRadians: Math.PI / 3, scaleX: -1, scaleY: 1);
        document.AddBlockReference(plate, new CadPointD(420, 50), notes, thick, 0.4, 2, -2, "Plate B");
        document.CreateBlockDefinition("Unused", new CadPointD(2, 3));

        // A second layout with two viewports and paper-space content.
        var sheet = document.CreateLayout("Sheet A", 297, 210);
        document.AddLayoutViewport(sheet, CadRectD.FromLTRB(20, 20, 140, 100), new CadPointD(50, 50), 0.5);
        document.AddLayoutViewport(sheet, CadRectD.FromLTRB(150, 20, 280, 100), new CadPointD(300, 50), 2, 0.2);
        var title = document.AddText("Title block", new CadPointD(20, 180), 6);
        MoveInto(document, title, document.GetLayout(sheet).PaperSpaceBlockId);

        document.RefreshBlockReferenceBounds();
        return document;
    }

    /// <summary>A second document whose entities are copied to the clipboard for cross-document paste.</summary>
    public static CadDocument CreateClipboardSource()
    {
        var document = CadDocument.Create("Clipboard source");
        var layer = document.CreateLayer("Imported", CadColor.FromRgb(255, 160, 0), new CadLineWeight(0.25));
        var dotted = document.CreateLineType("Dotted", [0.5, -1]);
        var style = document.CreateGraphicStyle("Imported style", CadColor.FromRgb(255, 160, 0), new CadLineWeight(0.25), dotted);
        var walls = document.CreateLayer("Walls", CadColor.Green, CadLineWeight.Default);
        var pattern = document.CreateHatchPattern("Imported hatch",
            [new CadHatchLineDefinition(0.1, CadPointD.Origin, new CadVectorD(0, 2), [])]);
        var fill = document.CreateHatchFillStyle("Imported fill", pattern, CadColor.FromRgb(255, 160, 0));
        var textStyle = document.CreateTextStyle("Imported text", "Consolas", 2);
        document.AddLine(new CadPointD(0, 0), new CadPointD(10, 10), layer, style);
        document.AddCircle(new CadPointD(5, 5), 3, walls, fillStyleId: fill);
        document.AddText("Imported", new CadPointD(0, 12), 2, textStyleId: textStyle);
        var inner = document.CreateBlockDefinition("Bolt", CadPointD.Origin);
        MoveInto(document, inner, document.AddCircle(CadPointD.Origin, 1, layer));
        var outer = document.CreateBlockDefinition("Imported assembly", CadPointD.Origin);
        document.AddBlockReference(inner, new CadPointD(2, 2), ownerBlockId: outer);
        MoveInto(document, outer, document.AddPolyline([new(0, 0), new(4, 0), new(4, 4)], true, walls, fillStyleId: fill));
        document.AddBlockReference(outer, new CadPointD(20, 0), layer);
        document.RefreshBlockReferenceBounds();
        return document;
    }

    /// <summary>
    /// Stands in for the renderer: measures text that needs it, deterministically, the way
    /// the app reports derived text bounds after each change.
    /// </summary>
    public static void MeasureText(CadEditor editor)
    {
        List<CadTextBoundsMeasurement>? measurements = null;
        foreach (var entity in editor.Document.Entities.Values)
        {
            if (entity is not CadText { IsErased: false, RequiresBoundsMeasurement: true } text)
                continue;
            var widthFactor = text.TextStyleId is { } styleId &&
                              editor.Document.TryGetStyle(styleId, out var style) &&
                              style is Db.Data.Styles.CadTextStyle textStyle
                ? textStyle.WidthFactor
                : 1.0;
            var width = Math.Max(1, text.Text.Length) * text.Height * 0.6 * widthFactor;
            (measurements ??= []).Add(new CadTextBoundsMeasurement(text.Id, text.Text, text.Height, text.TextStyleId,
                CadRectD.FromLTRB(0, -0.2 * text.Height, width, text.Height)));
        }
        if (measurements is not null)
            editor.ApplyDerivedTextBounds(measurements);
    }

    private static void MoveInto(CadDocument document, BlockId block, CadEntity entity) =>
        document.MoveEntityToBlock(entity.Id, block);

    private static void MoveInto(CadDocument document, CadEntity entity, BlockId block) =>
        document.MoveEntityToBlock(entity.Id, block);
}
