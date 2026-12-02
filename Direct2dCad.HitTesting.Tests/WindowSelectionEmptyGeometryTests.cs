using System.Reflection;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Text;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.HitTesting.Tests;

/// <summary>
/// An entity whose drawn geometry is gone but whose bounds remain is not selected by a window, just as crossing
/// selection and picking do not select it (<see cref="PickingReviewTests"/> builds the same damaged entities).
/// </summary>
public sealed class WindowSelectionEmptyGeometryTests
{
    private static readonly CadHitTestOptions NoStroke = new()
    {
        KeepStrokeWidthScreenConstant = false,
        MinimumScreenStrokeWidth = 0,
        EntityLineWeightWorldScale = 1e-12
    };

    private static CadPointD[] Box(double minX, double minY, double maxX, double maxY) =>
        [new(minX, minY), new(maxX, minY), new(maxX, maxY), new(minX, maxY)];

    // A window that is not an axis-aligned box, so the general polygon path decides.
    private static CadPointD[] Diamond(CadPointD center, double radius) =>
        [new(center.X - radius, center.Y), new(center.X, center.Y - radius), new(center.X + radius, center.Y), new(center.X, center.Y + radius)];

    private static CadRegion EmptyRegion(CadDocument document, CadPointD offset)
    {
        var region = document.AddRegion([new CadRegionContour([
            CadPlanarPrimitive.Line(offset, offset + new CadVectorD(10, 0)),
            CadPlanarPrimitive.Line(offset + new CadVectorD(10, 0), offset + new CadVectorD(10, 10)),
            CadPlanarPrimitive.Line(offset + new CadVectorD(10, 10), offset)])]);
        typeof(CadRegion).GetProperty(nameof(CadRegion.Contours))!.SetValue(region, Array.Empty<CadRegionContour>());
        Assert.False(region.Bounds.IsEmpty);
        return region;
    }

    private static CadDimension EmptyDimension(CadDocument document)
    {
        var dimension = document.AddDimension(new CadDimensionDefinition(CadDimensionKind.Aligned,
            [new(new(0, 0)), new(new(10, 0))], new CadPointD(5, 5), new CadDimensionStyle()));
        typeof(CadDimension)
            .GetField("_strokes", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(dimension, Array.Empty<CadStrokeTextSegment>());
        Assert.False(dimension.Bounds.IsEmpty);
        return dimension;
    }

    public static TheoryData<string> Kinds => ["region", "dimension"];

    [Theory]
    [MemberData(nameof(Kinds))]
    public void WindowAroundLeftoverBoundsDoesNotSelectAnEntityWithoutGeometry(string kind)
    {
        var document = CadDocument.Create("Empty geometry");
        CadEntity entity = kind == "region" ? EmptyRegion(document, new(0, 0)) : EmptyDimension(document);
        var bounds = entity.Bounds.Inflate(50);
        var center = new CadPointD((bounds.MinX + bounds.MaxX) / 2, (bounds.MinY + bounds.MaxY) / 2);

        foreach (var window in new[] { Box(bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY), Diamond(center, 500) })
        {
            Assert.False(CadSelectionGeometry.IsContained(document, entity, window, NoStroke));
            Assert.False(CadSelectionGeometry.Touches(document, entity, window, NoStroke));
        }
        Assert.False(CadEntityHitTester.HitTestEdge(document, entity, center, 100, out _));
    }

    [Fact]
    public void LeftoverBoundsOfAnEmptyBlockChildDoNotKeepTheReferenceOutOfAWindow()
    {
        // The block's line, rotated 45 degrees, fits a thin window that its rotated box does not, so the
        // window visits the children; the emptied region's bounds lie far outside it.
        var document = CadDocument.Create("Block");
        var definition = document.CreateBlockDefinition("Part", new CadPointD(0, 0));
        var line = document.AddLine(new(0, 0), new(10, 10));
        document.MoveEntityToBlock(line.Id, definition);
        document.MoveEntityToBlock(EmptyRegion(document, new(100, 100)).Id, definition);
        var reference = document.AddBlockReference(definition, new CadPointD(0, 0), rotationRadians: Math.PI / 4);
        var block = document.GetBlock(reference.DefinitionBlockId);
        var start = CadBlockTransform.TransformPoint(block, reference, new(0, 0));
        var end = CadBlockTransform.TransformPoint(block, reference, new(10, 10));
        var window = Box(Math.Min(start.X, end.X) - 1, Math.Min(start.Y, end.Y) - 1,
            Math.Max(start.X, end.X) + 1, Math.Max(start.Y, end.Y) + 1);

        Assert.True(CadSelectionGeometry.IsContained(document, reference, window, NoStroke));
        Assert.True(CadSelectionGeometry.Touches(document, reference, window, NoStroke));
    }

    [Fact]
    public void WindowStillSelectsEntitiesWithGeometryByTheirBounds()
    {
        var document = CadDocument.Create("Fast path");
        var line = document.AddLine(new(0, 0), new(10, 10));
        var polyline = document.AddPolyline([new(0, 0), new(5, 8), new(10, 0)]);
        var circle = document.AddCircle(new(5, 5), 3);
        var window = Box(-1, -1, 11, 11);

        foreach (CadEntity entity in new CadEntity[] { line, polyline, circle })
        {
            Assert.True(CadSelectionGeometry.IsContained(document, entity, window, NoStroke));
            Assert.False(CadSelectionGeometry.IsContained(document, entity, Box(20, 20, 30, 30), NoStroke));
        }
    }
}
