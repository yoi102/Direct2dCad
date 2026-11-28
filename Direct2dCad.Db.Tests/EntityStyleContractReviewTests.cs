using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Tests;

/// <summary>
/// Every concrete entity type is found by reflection, so a new type fails here until it either
/// implements the style interfaces or is listed as deliberately unstyled.
/// </summary>
public sealed class EntityStyleContractReviewTests
{
    // Entity types that genuinely have no graphic style. Adding a type here is a decision.
    private static readonly Type[] Unstyled = [typeof(CadImage), typeof(CadOleObject), typeof(CadDimension)];

    public static TheoryData<Type> ConcreteEntityTypes()
    {
        var data = new TheoryData<Type>();
        foreach (var type in AllConcreteEntityTypes())
            data.Add(type);
        return data;
    }

    internal static IEnumerable<Type> AllConcreteEntityTypes() =>
        typeof(CadEntity).Assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && typeof(CadEntity).IsAssignableFrom(type))
            .OrderBy(type => type.Name, StringComparer.Ordinal);

    [Fact]
    public void EveryConcreteEntityType_IsStyledOrListedAsUnstyled()
    {
        var types = AllConcreteEntityTypes().ToArray();
        Assert.Equal(16, types.Length);
        Assert.All(Unstyled, type => Assert.Contains(type, types));
        foreach (var type in types)
        {
            var styled = typeof(ICadGraphicStyledEntity).IsAssignableFrom(type);
            Assert.True(styled != Unstyled.Contains(type), $"{type.Name} must implement ICadGraphicStyledEntity or be listed as unstyled.");
        }
    }

    [Fact]
    public void FillStyledEntityTypes_AreGraphicStyledCurves()
    {
        var fillTypes = AllConcreteEntityTypes().Where(typeof(ICadFillStyledEntity).IsAssignableFrom).ToArray();
        Assert.Equal(
            [typeof(CadCircle), typeof(CadCompositePath), typeof(CadEllipse), typeof(CadPolyline), typeof(CadRectangle), typeof(CadRegion), typeof(CadSpline)],
            fillTypes);
        // GetEffectiveFillStyleId and the Fill capability rely on Curve.IsClosed.
        Assert.All(fillTypes, type => Assert.True(typeof(Curve).IsAssignableFrom(type), type.Name));
        Assert.All(fillTypes, type => Assert.True(typeof(ICadGraphicStyledEntity).IsAssignableFrom(type), type.Name));
    }

    [Theory]
    [MemberData(nameof(ConcreteEntityTypes))]
    public void GraphicStyle_CapabilityAccessAndReferenceCountAgree(Type type)
    {
        var document = CadDocument.Create("Styles");
        var entity = CreateEntity(document, type, closed: true);
        var styleId = document.CreateGraphicStyle("Pen", CadColor.Blue, new CadLineWeight(0.35), LineTypeId.Continuous);
        var styled = entity is ICadGraphicStyledEntity;

        Assert.Equal(styled, CadEntityCapabilities.SupportsGraphicStyle(entity));
        Assert.Null(entity.GetGraphicStyleId());
        Assert.Equal(0, document.GetStyleReferenceCount(styleId));
        if (!styled)
        {
            var error = Assert.Throws<NotSupportedException>(() => entity.SetGraphicStyleId(styleId));
            Assert.Contains(type.Name, error.Message);
            Assert.Null(entity.GetGraphicStyleId());
            return;
        }

        entity.SetGraphicStyleId(styleId);
        Assert.Equal(styleId, entity.GetGraphicStyleId());
        Assert.Equal(styleId, ((ICadGraphicStyledEntity)entity).GraphicStyleId);
        Assert.Equal(1, document.GetStyleReferenceCount(styleId));
        Assert.Equal(1, document.GetLiveStyleReferenceCount(styleId));
        entity.Erase();
        Assert.Equal(1, document.GetStyleReferenceCount(styleId));
        Assert.Equal(0, document.GetLiveStyleReferenceCount(styleId));
        entity.Restore();

        entity.SetGraphicStyleId(null);
        Assert.Null(entity.GetGraphicStyleId());
        Assert.Equal(0, document.GetStyleReferenceCount(styleId));
    }

    [Theory]
    [MemberData(nameof(ConcreteEntityTypes))]
    public void FillStyle_CapabilityAccessAndReferenceCountAgree(Type type)
    {
        var document = CadDocument.Create("Fills");
        var entity = CreateEntity(document, type, closed: true);
        var fillId = document.CreateSolidFillStyle("Fill", CadColor.Red);
        var fillable = entity is ICadFillStyledEntity;

        Assert.Equal(fillable, CadEntityCapabilities.SupportsFill(entity));
        if (!fillable)
        {
            Assert.Throws<NotSupportedException>(() => entity.SetFillStyleId(fillId));
            Assert.Null(entity.GetFillStyleId());
            Assert.Null(entity.GetEffectiveFillStyleId());
            Assert.Equal(0, document.GetStyleReferenceCount(fillId));
            return;
        }

        entity.SetFillStyleId(fillId);
        Assert.Equal(fillId, entity.GetFillStyleId());
        Assert.Equal(fillId, entity.GetEffectiveFillStyleId());
        Assert.Equal(1, document.GetStyleReferenceCount(fillId));
        entity.SetFillStyleId(null);
        Assert.Null(entity.GetFillStyleId());
        Assert.Equal(0, document.GetStyleReferenceCount(fillId));
    }

    [Theory]
    [InlineData(typeof(CadPolyline))]
    [InlineData(typeof(CadSpline))]
    [InlineData(typeof(CadCompositePath))]
    public void OpenCurve_KeepsItsFillStyleButHasNoEffectiveFill(Type type)
    {
        var document = CadDocument.Create("Open");
        var entity = CreateEntity(document, type, closed: false);
        var fillId = document.CreateSolidFillStyle("Fill", CadColor.Red);

        entity.SetFillStyleId(fillId);

        Assert.False(CadEntityCapabilities.SupportsFill(entity));
        Assert.Equal(fillId, entity.GetFillStyleId());
        Assert.Null(entity.GetEffectiveFillStyleId());
        // An open curve still holds the style, so the style stays referenced.
        Assert.Equal(1, document.GetStyleReferenceCount(fillId));
    }

    [Fact]
    public void TextStyle_StillCountsAsAReference()
    {
        var document = CadDocument.Create("Text");
        var textStyleId = document.CreateTextStyle("Notes", "Arial", 3.5);
        var text = document.AddText("Note", CadPointD.Origin, 3.5, textStyleId: textStyleId);

        Assert.Equal(1, document.GetStyleReferenceCount(textStyleId));
        text.Erase();
        Assert.Equal(0, document.GetLiveStyleReferenceCount(textStyleId));
    }

    internal static CadEntity CreateEntity(CadDocument document, Type type, bool closed)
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
            return document.AddCompositePath(CadPointD.Origin, [new CadCompositeLineSegment(new CadPointD(8, 0)), new CadCompositeArcSegment(new CadPointD(4, 0), Math.PI)], closed);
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
        if (type == typeof(CadPolyline)) return document.AddPolyline(points, closed);
        if (type == typeof(CadRectangle)) return document.AddRectangle(CadRectD.FromXYWH(0, 0, 8, 6));
        if (type == typeof(CadRegion))
            return document.AddRegion([new CadRegionContour([CadPlanarPrimitive.Arc(CadPointD.Origin, 5, 0, Math.PI * 2)])]);
        if (type == typeof(CadShapeText)) return document.AddShapeText("CAD", CadPointD.Origin, 4);
        if (type == typeof(CadSpline)) return document.AddSpline(points, closed);
        if (type == typeof(CadText)) return document.AddText("Text", CadPointD.Origin, 4);
        throw new InvalidOperationException($"Add a factory case for new entity type {type.Name} and decide its style contract.");
    }
}
