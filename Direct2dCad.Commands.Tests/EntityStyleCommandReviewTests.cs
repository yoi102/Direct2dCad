using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>
/// The style commands over every concrete entity type found by reflection: a styled type is
/// restyled and undone, an unstyled one is rejected before any entity in the selection changes.
/// </summary>
public sealed class EntityStyleCommandReviewTests
{
    public static TheoryData<Type> ConcreteEntityTypes()
    {
        var data = new TheoryData<Type>();
        foreach (var type in typeof(CadEntity).Assembly.GetTypes()
                     .Where(type => type.IsClass && !type.IsAbstract && typeof(CadEntity).IsAssignableFrom(type))
                     .OrderBy(type => type.Name, StringComparer.Ordinal))
        {
            data.Add(type);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(ConcreteEntityTypes))]
    public void SetEntityGraphicStyle_ExecuteUndoRedoOrRejectsAtomically(Type type)
    {
        var document = CadDocument.Create("Graphic");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(1, 1));
        var entity = CreateEntity(document, type);
        var style = document.CreateGraphicStyle("Pen", CadColor.Blue, new CadLineWeight(0.5), LineTypeId.Continuous);
        var command = new SetEntityGraphicStyleCommand([line.Id, entity.Id], style);

        if (entity is not ICadGraphicStyledEntity)
        {
            Assert.Throws<NotSupportedException>(() => command.Execute(document));
            Assert.Null(line.GetGraphicStyleId());
            return;
        }

        command.Execute(document);
        Assert.Equal(style, entity.GetGraphicStyleId());
        Assert.Equal(style, line.GetGraphicStyleId());
        command.Undo(document);
        Assert.Null(entity.GetGraphicStyleId());
        Assert.Null(line.GetGraphicStyleId());
        command.Execute(document);
        Assert.Equal(style, entity.GetGraphicStyleId());
    }

    [Theory]
    [MemberData(nameof(ConcreteEntityTypes))]
    public void SetEntityFillStyle_ExecuteUndoRedoOrRejectsAtomically(Type type)
    {
        var document = CadDocument.Create("Fill");
        var circle = document.AddCircle(CadPointD.Origin, 1);
        var entity = CreateEntity(document, type);
        var fill = document.CreateSolidFillStyle("Fill", CadColor.Red);
        var command = new SetEntityFillStyleCommand([circle.Id, entity.Id], fill);

        if (entity is not ICadFillStyledEntity)
        {
            Assert.Throws<NotSupportedException>(() => command.Execute(document));
            Assert.Null(circle.GetFillStyleId());
            return;
        }

        command.Execute(document);
        Assert.Equal(fill, entity.GetFillStyleId());
        Assert.Equal(fill, entity.GetEffectiveFillStyleId());
        command.Undo(document);
        Assert.Null(entity.GetFillStyleId());
        Assert.Null(circle.GetFillStyleId());
        command.Execute(document);
        Assert.Equal(fill, entity.GetFillStyleId());
    }

    [Theory]
    [MemberData(nameof(ConcreteEntityTypes))]
    public void SetEntityColor_CreatesAnExplicitStyleAndUndoRemovesItOrRejectsAtomically(Type type)
    {
        var document = CadDocument.Create("Colour");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(1, 1));
        var entity = CreateEntity(document, type);
        var styleCount = document.Styles.Count;
        var colorSource = entity.ColorSource;
        var command = new SetEntityColorCommand([line.Id, entity.Id], CadColor.Blue);

        if (entity is not ICadGraphicStyledEntity)
        {
            Assert.Throws<NotSupportedException>(() => command.Execute(document));
            Assert.Equal(styleCount, document.Styles.Count);
            Assert.Equal(colorSource, entity.ColorSource);
            Assert.Null(line.GetGraphicStyleId());
            Assert.Equal(CadColorSource.ByLayer, line.ColorSource);
            return;
        }

        command.Execute(document);
        var styleId = Assert.NotNull(entity.GetGraphicStyleId());
        Assert.Equal(CadColor.Blue, document.GetStyle<CadGraphicStyle>(styleId).StrokeColor);
        Assert.Equal(CadColorSource.Explicit, entity.ColorSource);
        Assert.NotNull(line.GetGraphicStyleId());
        Assert.Equal(CadColorSource.Explicit, line.ColorSource);
        command.Undo(document);
        Assert.Null(entity.GetGraphicStyleId());
        Assert.Equal(colorSource, entity.ColorSource);
        Assert.Null(line.GetGraphicStyleId());
        Assert.Equal(CadColorSource.ByLayer, line.ColorSource);
        Assert.Equal(styleCount, document.Styles.Count);
    }

    [Theory]
    [MemberData(nameof(ConcreteEntityTypes))]
    public void SetEntityColorSource_ExplicitCreatesAStyleAndUndoRemovesItOrRejectsAtomically(Type type)
    {
        var document = CadDocument.Create("Colour source");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(1, 1));
        var entity = CreateEntity(document, type);
        var styleCount = document.Styles.Count;
        var command = new SetEntityColorSourceCommand([line.Id, entity.Id], CadColorSource.Explicit);

        if (entity is not ICadGraphicStyledEntity)
        {
            Assert.Throws<NotSupportedException>(() => command.Execute(document));
            Assert.Equal(styleCount, document.Styles.Count);
            Assert.Null(line.GetGraphicStyleId());
            Assert.Equal(CadColorSource.ByLayer, line.ColorSource);
            return;
        }

        command.Execute(document);
        Assert.NotNull(entity.GetGraphicStyleId());
        Assert.Equal(CadColorSource.Explicit, entity.ColorSource);
        Assert.NotNull(line.GetGraphicStyleId());
        Assert.Equal(CadColorSource.Explicit, line.ColorSource);
        Assert.Equal(line.GetGraphicStyleId(), entity.GetGraphicStyleId());
        Assert.Equal(2, document.GetLiveStyleReferenceCount(entity.GetGraphicStyleId()!.Value));
        command.Undo(document);
        Assert.Null(entity.GetGraphicStyleId());
        Assert.Null(line.GetGraphicStyleId());
        Assert.Equal(CadColorSource.ByLayer, line.ColorSource);
        Assert.Equal(styleCount, document.Styles.Count);
    }

    private static CadEntity CreateEntity(CadDocument document, Type type)
    {
        CadPointD[] points = [CadPointD.Origin, new(8, 0), new(4, 6)];
        if (type == typeof(CadArc)) return document.AddArcDegrees(CadPointD.Origin, 5, 0, 180);
        if (type == typeof(CadBlockReference))
        {
            var blockId = document.CreateBlockDefinition("Block", CadPointD.Origin);
            var child = document.AddLine(CadPointD.Origin, new CadPointD(4, 3));
            document.MoveEntityToBlock(child.Id, blockId);
            return document.AddBlockReference(blockId, new CadPointD(10, 10));
        }
        if (type == typeof(CadCircle)) return document.AddCircle(CadPointD.Origin, 5);
        if (type == typeof(CadCompositePath))
            return document.AddCompositePath(CadPointD.Origin, [new CadCompositeLineSegment(new CadPointD(8, 0)), new CadCompositeArcSegment(new CadPointD(4, 0), Math.PI)], closed: true);
        if (type == typeof(CadDimension))
            return document.AddDimension(new CadDimensionDefinition(
                CadDimensionKind.Aligned,
                [new CadDimensionAnchor(CadPointD.Origin), new CadDimensionAnchor(new CadPointD(100, 0))],
                new CadPointD(50, 10),
                new CadDimensionStyle()));
        if (type == typeof(CadEllipse)) return document.AddEllipse(CadPointD.Origin, 8, 4);
        if (type == typeof(CadEllipseArc)) return document.AddEllipseArc(CadPointD.Origin, 8, 4, 0, Math.PI);
        if (type == typeof(CadImage)) return document.AddImage(CadRectD.FromXYWH(0, 0, 8, 6), 1, 1, 4, [0, 0, 0, 255]);
        if (type == typeof(CadLine)) return document.AddLine(CadPointD.Origin, new CadPointD(8, 4));
        if (type == typeof(CadOleObject)) return document.AddOleObject(CadRectD.FromXYWH(0, 0, 8, 6), [1]);
        if (type == typeof(CadPolyline)) return document.AddPolyline(points, isClosed: true);
        if (type == typeof(CadRectangle)) return document.AddRectangle(CadRectD.FromXYWH(0, 0, 8, 6));
        if (type == typeof(CadRegion))
            return document.AddRegion([new CadRegionContour([CadPlanarPrimitive.Arc(CadPointD.Origin, 5, 0, Math.PI * 2)])]);
        if (type == typeof(CadShapeText)) return document.AddShapeText("CAD", CadPointD.Origin, 4);
        if (type == typeof(CadSpline)) return document.AddSpline(points, closed: true);
        if (type == typeof(CadText)) return document.AddText("Text", CadPointD.Origin, 4);
        throw new InvalidOperationException($"Add a factory case for new entity type {type.Name} and decide its style contract.");
    }
}
