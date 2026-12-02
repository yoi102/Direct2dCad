using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Dxf;

namespace Direct2dCad.IO.Tests;

/// <summary>
/// Every concrete entity type is found by reflection, so a new styled type is saved, loaded and
/// exported through the shared style interfaces or this test fails.
/// </summary>
public sealed class EntityStyleStorageReviewTests
{
    private static readonly CadColor Pen = CadColor.FromRgb(10, 200, 30);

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
    public async Task SaveAndLoad_RoundTripsTheEntityStyles(Type type)
    {
        var path = Path.Combine(Path.GetTempPath(), $"Direct2dCad-{Guid.NewGuid():N}.d2cad");
        try
        {
            var document = CadDocument.Create("Styles");
            var entity = CreateEntity(document, type);
            var graphicId = document.CreateGraphicStyle("Pen", Pen, new CadLineWeight(0.35), LineTypeId.Continuous);
            var fillId = document.CreateSolidFillStyle("Fill", CadColor.Red);
            if (entity is ICadGraphicStyledEntity)
                entity.SetGraphicStyleId(graphicId);
            if (entity is ICadFillStyledEntity)
                entity.SetFillStyleId(fillId);

            var storage = new CadDocumentStorage();
            await storage.SaveAsync(document, path);
            var loaded = (await storage.LoadAsync(path)).GetEntity(entity.Id);

            Assert.IsType(type, loaded);
            Assert.Equal(entity is ICadGraphicStyledEntity ? graphicId : null, loaded.GetGraphicStyleId());
            Assert.Equal(entity is ICadFillStyledEntity ? fillId : null, loaded.GetFillStyleId());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [MemberData(nameof(ConcreteEntityTypes))]
    public async Task DxfExportAndImport_KeepsAnExplicitStyleColour(Type type)
    {
        // Shape text is not written to DXF; a region is written as a hatch that carries its fill colour.
        if (type == typeof(CadShapeText) || type == typeof(CadRegion) || !typeof(ICadGraphicStyledEntity).IsAssignableFrom(type))
            return;

        var path = Path.Combine(Path.GetTempPath(), $"Direct2dCad-{Guid.NewGuid():N}.dxf");
        try
        {
            var document = CadDocument.Create("Dxf styles");
            var entity = CreateEntity(document, type);
            entity.SetGraphicStyleId(document.CreateGraphicStyle("Pen", Pen, CadLineWeight.Default, LineTypeId.Continuous));
            entity.SetColorSource(CadColorSource.Explicit);

            var io = new CadDxfStorage();
            await io.ExportAsync(document, path, allowLoss: true);
            var imported = (await io.ImportAsync(path)).Document;

            var modelSpace = imported.Entities.Values.Where(e => e.OwnerBlockId == BlockId.ModelSpace).ToArray();
            Assert.NotEmpty(modelSpace);
            Assert.All(modelSpace, e =>
            {
                Assert.Equal(CadColorSource.Explicit, e.ColorSource);
                Assert.Equal(Pen, imported.GetStyle<CadGraphicStyle>(Assert.NotNull(e.GetGraphicStyleId())).StrokeColor);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [MemberData(nameof(ConcreteEntityTypes))]
    public void DxfExportReport_CountsAnOmittedFillForEveryFilledNonRegionEntity(Type type)
    {
        var document = CadDocument.Create("Dxf fills");
        var entity = CreateEntity(document, type);
        if (entity is ICadFillStyledEntity)
            entity.SetFillStyleId(document.CreateHatchFillStyle("Hatch", document.CreateHatchPattern("Lines", [new CadHatchLineDefinition(0, CadPointD.Origin, new CadVectorD(0, 2))]), CadColor.Red));

        var report = new CadDxfStorage().AnalyzeExport(document);

        // A region writes its pattern as a HATCH; the other entities have no DXF fill.
        Assert.Equal(entity is ICadFillStyledEntity and not CadRegion, report.ContainsKey("Fill omitted"));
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
