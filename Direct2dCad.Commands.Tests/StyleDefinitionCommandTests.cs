using Direct2dCad.ChangeTracking;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class StyleDefinitionCommandTests
{
    private static readonly CadGradientStop[] TwoStops = [new(0, CadColor.Red), new(1, CadColor.Blue)];

    [Fact]
    public void CreateFillStyleValidatesNamesScalesAnglesPatternsAndStops()
    {
        var pattern = new HatchPatternId(1);
        Assert.Throws<ArgumentException>(() => CreateFillStyleCommand.Solid(" ", CadColor.Red));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateFillStyleCommand.Hatch("H", pattern, CadColor.Red, scale: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateFillStyleCommand.Hatch("H", pattern, CadColor.Red, scale: double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateFillStyleCommand.Hatch("H", pattern, CadColor.Red, angle: double.NaN));
        Assert.Throws<ArgumentException>(() => CreateFillStyleCommand.Hatch("H", new HatchPatternId(0), CadColor.Red));
        Assert.Throws<ArgumentException>(() => CreateFillStyleCommand.Gradient("G", CadGradientKind.Linear, [TwoStops[0]]));
        _ = CreateFillStyleCommand.Gradient("G", CadGradientKind.Linear, TwoStops);
        _ = CreateFillStyleCommand.Hatch("H", pattern, CadColor.Red, scale: 0.001);
    }

    [Fact]
    public void CreateFillStyleBuildsEachKindAndUndoRemovesOnlyUnusedStyles()
    {
        var document = CadDocument.Create("Fill styles");
        var pattern = document.CreateHatchPattern("Lines", [new CadHatchLineDefinition(0, CadPointD.Origin, new CadVectorD(0, 5))]);
        var solid = CreateFillStyleCommand.Solid("  Solid  ", CadColor.Red);
        var hatch = CreateFillStyleCommand.Hatch("Hatch", pattern, CadColor.Blue, scale: 2, angle: 0.5, origin: new CadPointD(3, 4), annotative: true);
        var gradient = CreateFillStyleCommand.Gradient("Gradient", CadGradientKind.Radial, TwoStops, angle: 0.25, scale: 1.5);

        Assert.False(solid.Undo(document).DocumentChanged);
        solid.Execute(document);
        hatch.Execute(document);
        gradient.Execute(document);

        Assert.Equal("Solid", document.Styles[solid.CreatedStyleId!.Value].Name);
        var hatchStyle = Assert.IsType<CadHatchFillStyle>(document.Styles[hatch.CreatedStyleId!.Value]);
        Assert.Equal(pattern, hatchStyle.PatternId);
        Assert.Equal(CadColor.Blue, hatchStyle.ForegroundColor);
        Assert.Equal(2, hatchStyle.HatchScale);
        Assert.Equal(0.5, hatchStyle.HatchAngle);
        Assert.Equal(new CadPointD(3, 4), hatchStyle.HatchOrigin);
        Assert.True(hatchStyle.IsAnnotative);
        var gradientStyle = Assert.IsType<CadGradientFillStyle>(document.Styles[gradient.CreatedStyleId!.Value]);
        Assert.Equal(CadGradientKind.Radial, gradientStyle.GradientKind);
        Assert.Equal(2, gradientStyle.Stops.Count);

        var circle = document.AddCircle(CadPointD.Origin, 1, fillStyleId: solid.CreatedStyleId);
        solid.Undo(document);
        Assert.True(document.Styles.ContainsKey(solid.CreatedStyleId!.Value));
        circle.Erase();
        solid.Undo(document);
        Assert.False(document.Styles.ContainsKey(solid.CreatedStyleId!.Value));
        hatch.Undo(document);
        Assert.False(document.Styles.ContainsKey(hatch.CreatedStyleId!.Value));

        hatch.Execute(document);
        Assert.Same(hatchStyle, document.Styles[hatch.CreatedStyleId!.Value]);
    }

    [Fact]
    public void CreateTextStyleValidatesItsArguments()
    {
        Assert.Throws<ArgumentException>(() => new CreateTextStyleCommand(" ", "Arial"));
        Assert.Throws<ArgumentException>(() => new CreateTextStyleCommand("Notes", " "));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CreateTextStyleCommand("Notes", "Arial", textHeight: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CreateTextStyleCommand("Notes", "Arial", widthFactor: double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CreateTextStyleCommand("Notes", "Arial", obliqueAngle: double.PositiveInfinity));
    }

    [Fact]
    public void CreateTextStyleCreatesTheStyleAndUndoKeepsItWhileInUse()
    {
        var document = CadDocument.Create("Text styles");
        var command = new CreateTextStyleCommand("  Notes ", " Arial ", 2.5, 0.8, 0.1, isBold: true, isItalic: true);

        command.Execute(document);

        var style = Assert.IsType<CadTextStyle>(document.Styles[command.CreatedStyleId!.Value]);
        Assert.Equal("Notes", style.Name);
        Assert.Equal(2.5, style.TextHeight);
        Assert.Equal(0.8, style.WidthFactor);
        Assert.Equal(0.1, style.ObliqueAngle);
        Assert.True(style.IsBold);
        Assert.True(style.IsItalic);
        var text = document.AddText("A", CadPointD.Origin, 2, textStyleId: style.Id);
        command.Undo(document);
        Assert.True(document.Styles.ContainsKey(style.Id));
        text.Erase();
        command.Undo(document);
        Assert.False(document.Styles.ContainsKey(style.Id));
    }

    [Theory]
    [InlineData(-1, 2)]
    [InlineData(13, 2)]
    [InlineData(2, -1)]
    [InlineData(2, 13)]
    public void DocumentSettingsRejectPrecisionOutsideZeroToTwelve(int length, int angle)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetDocumentSettingsCommand(CadUnit.Millimeter, length, angle));
    }

    [Theory]
    [InlineData(0, 12)]
    [InlineData(12, 0)]
    public void DocumentSettingsAcceptPrecisionBoundaries(int length, int angle)
    {
        var document = CadDocument.Create("Precision");

        new SetDocumentSettingsCommand(CadUnit.Millimeter, length, angle).Execute(document);

        Assert.Equal(length, document.DocumentSettings.LengthPrecision);
        Assert.Equal(angle, document.DocumentSettings.AnglePrecision);
    }

    [Fact]
    public void SetGraphicStylePropertiesValidatesArgumentsAndReportsAffectedEntities()
    {
        var document = CadDocument.Create("Graphic properties");
        var style = document.CreateGraphicStyle("Pen", CadColor.Blue, new CadLineWeight(0.5), LineTypeId.Continuous);
        var layer = document.CreateLayer("Styled", CadColor.Green, CadLineWeight.Default, style);
        var direct = document.AddLine(CadPointD.Origin, new CadPointD(1, 0), graphicStyleId: style);
        var viaLayer = document.AddLine(CadPointD.Origin, new CadPointD(0, 1), layer);
        var erased = document.AddLine(CadPointD.Origin, new CadPointD(1, 1), graphicStyleId: style);
        erased.Erase();
        var unrelated = document.AddLine(CadPointD.Origin, new CadPointD(2, 2));

        Assert.Throws<ArgumentException>(() => new SetGraphicStylePropertiesCommand(style));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetGraphicStylePropertiesCommand(style, lineTypeId: new LineTypeId(0)));
        _ = new SetGraphicStylePropertiesCommand(style, lineWeight: new CadLineWeight(1));
        _ = new SetGraphicStylePropertiesCommand(style, lineTypeId: LineTypeId.Continuous);
        var command = new SetGraphicStylePropertiesCommand(style, strokeColor: CadColor.Red);

        var executed = command.Execute(document);

        var graphic = (CadGraphicStyle)document.Styles[style];
        Assert.Equal(CadColor.Red, graphic.StrokeColor);
        Assert.Equal(CadDocumentTableChangeKind.Styles, executed.TableChanges);
        Assert.Equal(new[] { direct.Id, viaLayer.Id }.Order(), executed.EntityChanges.Select(change => change.EntityId).Order());
        Assert.DoesNotContain(executed.EntityChanges, change => change.EntityId == unrelated.Id || change.EntityId == erased.Id);

        command.Undo(document);
        command.Execute(document);
        command.Undo(document);
        Assert.Equal(CadColor.Blue, graphic.StrokeColor);
    }

    [Fact]
    public void SetTextStylePropertiesValidatesAndRestoresEveryProperty()
    {
        var document = CadDocument.Create("Text properties");
        var styleId = document.CreateTextStyle("Notes", "Arial", 1.0);
        var style = (CadTextStyle)document.Styles[styleId];
        var text = document.AddText("A", CadPointD.Origin, 1, textStyleId: styleId);

        Assert.Throws<ArgumentException>(() => new SetTextStylePropertiesCommand(styleId));
        Assert.Throws<ArgumentException>(() => new SetTextStylePropertiesCommand(styleId, fontFamily: " "));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetTextStylePropertiesCommand(styleId, textHeight: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetTextStylePropertiesCommand(styleId, widthFactor: double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetTextStylePropertiesCommand(styleId, obliqueAngle: double.NaN));
        foreach (var single in new[]
        {
            new SetTextStylePropertiesCommand(styleId, textHeight: 2),
            new SetTextStylePropertiesCommand(styleId, widthFactor: 2),
            new SetTextStylePropertiesCommand(styleId, obliqueAngle: 0.2),
            new SetTextStylePropertiesCommand(styleId, isBold: true),
            new SetTextStylePropertiesCommand(styleId, isItalic: true)
        })
        {
            single.Execute(document);
            single.Undo(document);
        }

        var command = new SetTextStylePropertiesCommand(styleId, "Consolas", 3, 0.7, 0.3, true, true);
        var executed = command.Execute(document);
        Assert.Equal(("Consolas", 3.0, 0.7, 0.3, true, true),
            (style.FontFamily, style.TextHeight, style.WidthFactor, style.ObliqueAngle, style.IsBold, style.IsItalic));
        Assert.Equal(CadEntityChangeKind.Geometry | CadEntityChangeKind.Appearance, Assert.Single(executed.EntityChanges, change => change.EntityId == text.Id).Kind);

        command.Undo(document);
        command.Execute(document);
        command.Undo(document);
        Assert.Equal(("Arial", 1.0, 1.0, 0.0, false, false),
            (style.FontFamily, style.TextHeight, style.WidthFactor, style.ObliqueAngle, style.IsBold, style.IsItalic));
    }

    [Fact]
    public void TextAndPolylineGeometryCommandsRejectLockedEntitiesAndInvalidInput()
    {
        var document = CadDocument.Create("Geometry locks");
        var text = document.AddText("A", CadPointD.Origin, 2);
        var shape = document.AddShapeText("B", CadPointD.Origin, 2);
        var polyline = document.AddPolyline([new(0, 0), new(5, 0), new(5, 5)]);
        text.SetLocked(true);
        shape.SetLocked(true);
        polyline.SetLocked(true);

        Assert.Throws<InvalidOperationException>(() => new SetTextGeometryCommand(text.Id, new CadPointD(9, 9), 3, 0.5).Execute(document));
        Assert.Throws<InvalidOperationException>(() => new SetShapeTextGeometryCommand(shape.Id, new CadPointD(9, 9), 3, 0.5, 1, 0, 0).Execute(document));
        Assert.Throws<InvalidOperationException>(() => new SetPolylineGeometryCommand(polyline.Id, [new(1, 1), new(2, 2)], false).Execute(document));
        Assert.Equal(CadPointD.Origin, text.Position);
        Assert.Equal(CadPointD.Origin, shape.Position);
        Assert.Equal(new CadPointD(0, 0), polyline.Points[0]);

        Assert.Throws<ArgumentException>(() => new SetPolylineGeometryCommand(polyline.Id, [new(1, 1)], false));
        Assert.Throws<ArgumentException>(() => new SetPolylineGeometryCommand(polyline.Id, [new(1, 1), new(2, 2)], true));
        _ = new SetPolylineGeometryCommand(polyline.Id, [new(1, 1), new(2, 2)], false);
        _ = new SetPolylineGeometryCommand(polyline.Id, [new(1, 1), new(2, 2), new(3, 1)], true);
        text.SetLocked(false);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetTextGeometryCommand(text.Id, new CadPointD(double.NaN, 0), 3, 0).Execute(document));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetTextGeometryCommand(text.Id, new CadPointD(0, double.PositiveInfinity), 3, 0).Execute(document));
        Assert.Equal(CadPointD.Origin, text.Position);
    }

    [Fact]
    public void SetTextGeometryAppliesAllValuesReportsRotationAndUndoes()
    {
        var document = CadDocument.Create("Text geometry");
        var text = document.AddText("A", new CadPointD(1, 1), 2, rotationRadians: 0.1);
        var command = new SetTextGeometryCommand(text.Id, new CadPointD(9, 8), 3, 0.5);

        Assert.False(command.Undo(document).DocumentChanged);
        var executed = command.Execute(document);

        Assert.Equal((new CadPointD(9, 8), 3.0, 0.5), (text.Position, text.Height, text.RotationRadians));
        Assert.Equal(CadEntityChangeKind.Geometry | CadEntityChangeKind.Rotation, Assert.Single(executed.EntityChanges).Kind);
        var undone = command.Undo(document);
        Assert.Equal((new CadPointD(1, 1), 2.0, 0.1), (text.Position, text.Height, text.RotationRadians));
        Assert.Equal(CadEntityChangeKind.Geometry | CadEntityChangeKind.Rotation, Assert.Single(undone.EntityChanges).Kind);
    }

    [Fact]
    public void SetShapeTextGeometryUndoBeforeExecuteIsANoOp()
    {
        var document = CadDocument.Create("Shape undo");
        var shape = document.AddShapeText("B", new CadPointD(1, 1), 2);

        Assert.False(new SetShapeTextGeometryCommand(shape.Id, new CadPointD(9, 9), 3, 0.5, 1, 0, 0).Undo(document).DocumentChanged);
        Assert.False(new SetPolylineGeometryCommand(new EntityId(1), [new(1, 1), new(2, 2)], false).Undo(document).DocumentChanged);
        Assert.Equal(new CadPointD(1, 1), shape.Position);
    }
}
