using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>Execute, undo and redo for commands that had no tests.</summary>
public sealed class CommandRoundTripCoverageTests
{
    [Fact]
    public void SetEntityGraphicStyle_UndoRestoresEachEntitysOwnStyle()
    {
        var document = CadDocument.Create("Graphic style");
        var red = document.CreateGraphicStyle("Red", CadColor.Red, CadLineWeight.Default, LineTypeId.Continuous);
        var blue = document.CreateGraphicStyle("Blue", CadColor.Blue, CadLineWeight.Default, LineTypeId.Continuous);
        var styled = document.AddLine(CadPointD.Origin, new CadPointD(1, 0), graphicStyleId: red);
        var plain = document.AddCircle(CadPointD.Origin, 2);
        var command = new SetEntityGraphicStyleCommand([styled.Id, plain.Id], blue);

        command.Execute(document);
        Assert.Equal(blue, styled.GraphicStyleId);
        Assert.Equal(blue, plain.GraphicStyleId);

        command.Undo(document);
        Assert.Equal(red, styled.GraphicStyleId);
        Assert.Null(plain.GraphicStyleId);

        command.Execute(document);
        Assert.Equal(blue, plain.GraphicStyleId);
    }

    [Fact]
    public void SetEntityGraphicStyle_RejectsANonGraphicStyleWithoutChanges()
    {
        var document = CadDocument.Create("Graphic style");
        var textStyle = document.CreateTextStyle("Notes", "Arial", 2);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(1, 0));

        Assert.Throws<InvalidOperationException>(() =>
            new SetEntityGraphicStyleCommand([line.Id], textStyle).Execute(document));
        Assert.Null(line.GraphicStyleId);
    }

    [Fact]
    public void SetOriginSettings_UndoRestoresEveryField()
    {
        var document = CadDocument.Create("Origin");
        var original = CadOriginSettingsSnapshot.From(document.ViewSettings.Origin);
        var target = new CadOriginSettingsSnapshot(
            new CadPointD(12, -3),
            CadOriginDisplayType.Marker,
            CadOriginMarkerType.Circle,
            CadOriginLinePattern.DashDot,
            CadColor.Red,
            Size: 42,
            StrokeWidth: 3);
        var command = new SetOriginSettingsCommand(target);

        command.Execute(document);
        Assert.Equal(target, CadOriginSettingsSnapshot.From(document.ViewSettings.Origin));

        command.Undo(document);
        Assert.Equal(original, CadOriginSettingsSnapshot.From(document.ViewSettings.Origin));

        command.Execute(document);
        Assert.Equal(target, CadOriginSettingsSnapshot.From(document.ViewSettings.Origin));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetOriginSettingsCommand(target with { Size = 0 }));
    }

    [Fact]
    public void SetGridTypeAndSnapMarkerType_UndoRestoresPreviousValues()
    {
        var document = CadDocument.Create("Grid");
        var grid = document.ViewSettings.Grid;
        var (gridType, markerType) = (grid.Type, grid.SnapMarkerType);
        var newGridType = gridType == CadGridType.Cross ? CadGridType.Dots : CadGridType.Cross;
        var newMarkerType = markerType == CadSnapMarkerType.Square ? CadSnapMarkerType.X : CadSnapMarkerType.Square;
        var setGrid = new SetGridTypeCommand(newGridType);
        var setMarker = new SetSnapMarkerTypeCommand(newMarkerType);

        Assert.True(setGrid.Execute(document).AffectsViewSettings);
        setMarker.Execute(document);
        Assert.Equal(newGridType, grid.Type);
        Assert.Equal(newMarkerType, grid.SnapMarkerType);

        setMarker.Undo(document);
        setGrid.Undo(document);
        Assert.Equal(gridType, grid.Type);
        Assert.Equal(markerType, grid.SnapMarkerType);
    }

    [Fact]
    public void ChangeLayer_UndoRestoresEachEntitysLayer()
    {
        var document = CadDocument.Create("Layers");
        var first = document.CreateLayer("First", CadColor.Green, CadLineWeight.Default);
        var second = document.CreateLayer("Second", CadColor.Green, CadLineWeight.Default);
        var a = document.AddLine(CadPointD.Origin, new CadPointD(1, 0), first);
        var b = document.AddLine(CadPointD.Origin, new CadPointD(2, 0));
        var command = new ChangeLayerCommand([a.Id, b.Id], second);

        command.Execute(document);
        Assert.Equal([second, second], new[] { a.LayerId, b.LayerId });
        Assert.Equal(2, document.GetEntityCountOnLayer(second));

        command.Undo(document);
        Assert.Equal(first, a.LayerId);
        Assert.Equal(LayerId.Default, b.LayerId);
        Assert.Equal(0, document.GetEntityCountOnLayer(second));

        command.Execute(document);
        Assert.Equal(second, a.LayerId);
    }

    [Fact]
    public void InsertBlockReference_UndoErasesAndRedoRestoresTheSameReference()
    {
        var document = CadDocument.Create("Insert");
        var blockId = document.CreateBlockDefinition("Part", CadPointD.Origin);
        var command = new InsertBlockReferenceCommand(blockId, BlockId.ModelSpace, new CadPointD(5, 5), LayerId.Default, 0.5, 2, 3);

        command.Execute(document);
        var reference = Assert.IsType<CadBlockReference>(document.GetEntity(command.CreatedEntityId!.Value));
        Assert.Equal((0.5, 2.0, 3.0), (reference.RotationRadians, reference.ScaleX, reference.ScaleY));

        command.Undo(document);
        Assert.True(reference.IsErased);
        Assert.False(document.IsBlockReferenced(blockId));

        command.Execute(document);
        Assert.Same(reference, document.GetEntity(command.CreatedEntityId!.Value));
        Assert.False(reference.IsErased);
    }

    [Fact]
    public void SetBlockReferenceDefinition_UndoRestoresTheOldDefinition()
    {
        var document = CadDocument.Create("Definition");
        var first = document.CreateBlockDefinition("First", CadPointD.Origin);
        var second = document.CreateBlockDefinition("Second", CadPointD.Origin);
        var reference = document.AddBlockReference(first, CadPointD.Origin);
        var command = new SetBlockReferenceDefinitionCommand(reference.Id, second);

        command.Execute(document);
        Assert.Equal(second, reference.DefinitionBlockId);
        Assert.False(document.IsBlockReferenced(first));

        command.Undo(document);
        Assert.Equal(first, reference.DefinitionBlockId);
        Assert.False(document.IsBlockReferenced(second));

        command.Execute(document);
        Assert.Equal(second, reference.DefinitionBlockId);
    }

    [Fact]
    public void SetBlockBasePoint_UndoRestoresBasePointAndReferenceBounds()
    {
        var document = CadDocument.Create("Base point");
        var blockId = document.CreateBlockDefinition("Part", CadPointD.Origin);
        var inner = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        document.MoveEntityToBlock(inner.Id, blockId);
        var reference = document.AddBlockReference(blockId, new CadPointD(100, 100));
        var bounds = reference.Bounds;
        var command = new SetBlockDefinitionBasePointCommand(blockId, new CadPointD(5, 0));

        command.Execute(document);
        Assert.Equal(new CadPointD(5, 0), document.GetBlock(blockId).BasePoint);
        Assert.NotEqual(bounds, reference.Bounds);

        command.Undo(document);
        Assert.Equal(CadPointD.Origin, document.GetBlock(blockId).BasePoint);
        Assert.Equal(bounds, reference.Bounds);
    }

    [Fact]
    public void CreateGraphicStyle_UndoRemovesAndRedoRestoresTheSameStyle()
    {
        var document = CadDocument.Create("Graphic");
        var dashed = document.CreateLineType("Dashed", [3, -1]);
        var command = new CreateGraphicStyleCommand("Dash", CadColor.Red, new CadLineWeight(0.5), dashed);

        command.Execute(document);
        var styleId = command.CreatedStyleId!.Value;
        var style = document.GetStyle<CadGraphicStyle>(styleId);
        Assert.Equal((CadColor.Red, new CadLineWeight(0.5), dashed), (style.StrokeColor, style.LineWeight, style.LineTypeId));

        command.Undo(document);
        Assert.False(document.Styles.ContainsKey(styleId));

        command.Execute(document);
        Assert.Same(style, document.Styles[styleId]);
    }

    [Fact]
    public void CreateHatchPattern_UndoRemovesAndRedoRestoresTheSamePattern()
    {
        var document = CadDocument.Create("Hatch");
        var command = new CreateHatchPatternCommand(
            "Brick",
            [new CadHatchLineDefinition(0, CadPointD.Origin, new CadVectorD(0, 5))],
            "Brick courses");

        command.Execute(document);
        var patternId = command.CreatedPatternId!.Value;
        var pattern = document.GetHatchPattern(patternId);
        Assert.Equal("Brick courses", pattern.Description);

        command.Undo(document);
        Assert.False(document.HatchPatterns.ContainsKey(patternId));

        command.Execute(document);
        Assert.Same(pattern, document.HatchPatterns[patternId]);
    }

    [Fact]
    public void RenameStyleLineTypeAndLayout_UndoRestoresOldNames()
    {
        var document = CadDocument.Create("Rename");
        var styleId = document.CreateGraphicStyle("Old style", CadColor.Red, CadLineWeight.Default, LineTypeId.Continuous);
        var lineTypeId = document.CreateLineType("Old type", [2, -2]);
        var renameStyle = new RenameStyleCommand(styleId, "New style");
        var renameLineType = new RenameLineTypeCommand(lineTypeId, "New type");
        var renameLayout = new RenameLayoutCommand(LayoutId.Default, "Sheet 1");
        var oldLayoutName = document.GetLayout(LayoutId.Default).Name;

        renameStyle.Execute(document);
        renameLineType.Execute(document);
        renameLayout.Execute(document);
        Assert.Equal("New style", document.Styles[styleId].Name);
        Assert.Equal("New type", document.GetLineType(lineTypeId).Name);
        Assert.Equal("Sheet 1", document.GetLayout(LayoutId.Default).Name);

        renameLayout.Undo(document);
        renameLineType.Undo(document);
        renameStyle.Undo(document);
        Assert.Equal("Old style", document.Styles[styleId].Name);
        Assert.Equal("Old type", document.GetLineType(lineTypeId).Name);
        Assert.Equal(oldLayoutName, document.GetLayout(LayoutId.Default).Name);

        renameStyle.Execute(document);
        Assert.Equal("New style", document.Styles[styleId].Name);
    }

    [Fact]
    public void AddLayoutViewport_UndoRemovesAndRedoRestoresItLast()
    {
        var document = CadDocument.Create("Viewport");
        var layout = document.GetLayout(LayoutId.Default);
        var existing = layout.Viewports.Select(viewport => viewport.Id).ToArray();
        var command = new AddLayoutViewportCommand(LayoutId.Default, CadRectD.FromXYWH(30, 30, 60, 40), new CadPointD(5, 5), 2, 0.25);

        command.Execute(document);
        var id = command.CreatedViewportId!.Value;
        Assert.Equal([.. existing, id], layout.Viewports.Select(viewport => viewport.Id));

        command.Undo(document);
        Assert.Equal(existing, layout.Viewports.Select(viewport => viewport.Id));

        command.Execute(document);
        Assert.Equal([.. existing, id], layout.Viewports.Select(viewport => viewport.Id));
        Assert.Equal(0.25, layout.GetViewport(id).RotationRadians);
    }

    [Fact]
    public void DeleteLayout_UndoRestoresTheLayoutAndOnlyItsLiveEntities()
    {
        var document = CadDocument.Create("Delete layout");
        var layoutId = document.CreateLayout("Sheet B");
        var paperSpace = document.GetLayout(layoutId).PaperSpaceBlockId;
        var live = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        var alreadyErased = document.AddLine(CadPointD.Origin, new CadPointD(0, 10));
        document.MoveEntityToBlock(live.Id, paperSpace);
        document.MoveEntityToBlock(alreadyErased.Id, paperSpace);
        alreadyErased.Erase();
        var command = new DeleteLayoutCommand(layoutId);

        command.Execute(document);
        Assert.False(document.Layouts.ContainsKey(layoutId));
        Assert.True(live.IsErased);

        command.Undo(document);
        Assert.True(document.Layouts.ContainsKey(layoutId));
        Assert.False(live.IsErased);
        Assert.True(alreadyErased.IsErased);
    }

    [Fact]
    public void SetLayoutPaperAndPaperColor_UndoRestoresPreviousValues()
    {
        var document = CadDocument.Create("Paper");
        var layout = document.GetLayout(LayoutId.Default);
        var paper = CadLayoutPaperSnapshot.From(layout);
        var color = layout.PaperColor;
        var setPaper = new SetLayoutPaperCommand(LayoutId.Default, new CadLayoutPaperSnapshot(297, 210, 5, 6, 7, 8));
        var setColor = new SetLayoutPaperColorCommand(LayoutId.Default, CadColor.Blue);

        setPaper.Execute(document);
        setColor.Execute(document);
        Assert.Equal(new CadLayoutPaperSnapshot(297, 210, 5, 6, 7, 8), CadLayoutPaperSnapshot.From(layout));
        Assert.Equal(CadColor.Blue, layout.PaperColor);

        setColor.Undo(document);
        setPaper.Undo(document);
        Assert.Equal(paper, CadLayoutPaperSnapshot.From(layout));
        Assert.Equal(color, layout.PaperColor);
    }

    [Fact]
    public void SetDimension_UndoRestoresTheOldDefinition()
    {
        var document = CadDocument.Create("Dimension");
        var dimension = document.AddDimension(new CadDimensionDefinition(
            CadDimensionKind.Aligned,
            [new CadDimensionAnchor(CadPointD.Origin), new CadDimensionAnchor(new CadPointD(100, 0))],
            new CadPointD(50, 10),
            new CadDimensionStyle()));
        var before = dimension.Definition;
        var changed = before with { Placement = new CadPointD(50, 30), TextOverride = "Gap" };
        var command = new SetDimensionCommand(dimension.Id, changed);

        command.Execute(document);
        Assert.Equal(new CadPointD(50, 30), dimension.Definition.Placement);
        Assert.Equal("Gap", dimension.Definition.TextOverride);

        command.Undo(document);
        Assert.Equal(before.Placement, dimension.Definition.Placement);
        Assert.Equal(before.TextOverride, dimension.Definition.TextOverride);

        command.Execute(document);
        Assert.Equal("Gap", dimension.Definition.TextOverride);
    }

    [Fact]
    public void SetCompositePathGeometry_UndoRestoresTheOldGeometry()
    {
        var document = CadDocument.Create("Path");
        var path = document.AddCompositePath(
            CadPointD.Origin,
            [new CadCompositeLineSegment(new CadPointD(10, 0)), new CadCompositeArcSegment(new CadPointD(10, 5), Math.PI)],
            closed: false);
        var (start, segments, closed) = (path.StartPoint, path.Segments.ToArray(), path.Closed);
        var command = new SetCompositePathGeometryCommand(
            path.Id,
            new CadPointD(1, 1),
            [new CadCompositeLineSegment(new CadPointD(20, 1)), new CadCompositeLineSegment(new CadPointD(20, 20))],
            closed: true);

        command.Execute(document);
        Assert.Equal(new CadPointD(1, 1), path.StartPoint);
        Assert.True(path.Closed);

        command.Undo(document);
        Assert.Equal(start, path.StartPoint);
        Assert.Equal(segments, path.Segments);
        Assert.Equal(closed, path.Closed);
    }

    [Fact]
    public void DuplicateEntities_UndoErasesCopiesAndRedoRestoresTheSameIds()
    {
        var document = CadDocument.Create("Duplicate");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        var circle = document.AddCircle(new CadPointD(5, 5), 2);
        var command = new DuplicateEntitiesCommand([line.Id, circle.Id], new CadVectorD(0, 20));

        command.Execute(document);
        var copies = command.CreatedEntityIds.ToArray();
        Assert.Equal(2, copies.Length);
        var lineCopy = Assert.IsType<CadLine>(document.GetEntity(copies[0]));
        Assert.Equal(new CadPointD(0, 20), lineCopy.Start);

        command.Undo(document);
        Assert.All(copies, id => Assert.True(document.GetEntity(id).IsErased));
        Assert.False(line.IsErased);

        command.Execute(document);
        Assert.Equal(copies, command.CreatedEntityIds);
        Assert.All(copies, id => Assert.False(document.GetEntity(id).IsErased));
    }
}
