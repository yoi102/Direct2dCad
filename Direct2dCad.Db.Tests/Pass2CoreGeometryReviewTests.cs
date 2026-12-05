using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Tests;

public sealed class Pass2CoreGeometryReviewTests
{
    [Fact]
    public void RegionBooleanUnion_VertexTouchingSquares_ProducesTwoSimpleContours()
    {
        var a = new[] { Square(-10, -10, 0, 0) };
        var b = new[] { Square(0, 0, 10, 10) };

        var result = CadRegionBoolean.Compute([a, b], CadBooleanOperation.Union);

        Assert.Equal(2, result.Count);
        Assert.All(result, contour => Assert.Equal(4, contour.Edges.Count));
        Assert.Equal(200.0, result.Sum(contour => contour.SignedArea), precision: 6);
    }

    [Fact]
    public void RegionBooleanUnion_LargeCoordinateSharedEdge_SucceedsWithinScaledTolerance()
    {
        const double origin = 1_000_000.0;
        var a = new[] { Square(origin, origin, origin + 10, origin + 10) };
        var b = new[] { Square(origin + 10, origin, origin + 20, origin + 10) };

        var result = CadRegionBoolean.Compute([a, b], CadBooleanOperation.Union);

        var contour = Assert.Single(result);
        Assert.Equal(200.0, contour.SignedArea, precision: 4);
    }

    [Fact]
    public void DimensionSetDefinition_PreservesByLayerAndCustomLineWeightWhenStyleWeightUnchanged()
    {
        var document = CadDocument.Create("Dim weight");
        var style = new CadDimensionStyle(LineWeight: 0.25);
        var def = new CadDimensionDefinition(
            CadDimensionKind.Aligned,
            [new CadDimensionAnchor(new CadPointD(0, 0)), new CadDimensionAnchor(new CadPointD(10, 0))],
            new CadPointD(5, 3),
            style);
        var dim = document.AddDimension(def);
        dim.SetLineWeight(new CadLineWeight(0.7));
        Assert.False(dim.UseLayerLineWeight);

        dim.SetDefinition(def with { Placement = new CadPointD(5, 6) });
        Assert.Equal(new CadLineWeight(0.7), dim.LineWeight);

        dim.SetLineWeight(null);
        Assert.True(dim.UseLayerLineWeight);
        dim.SetDefinition(def with { Placement = new CadPointD(5, 8) });
        Assert.True(dim.UseLayerLineWeight);

        // Changing the dimension style's own line weight updates the entity line weight.
        dim.SetDefinition(def with { Style = style with { LineWeight = 0.5 } });
        Assert.Equal(new CadLineWeight(0.5), dim.LineWeight);
        Assert.False(dim.UseLayerLineWeight);
    }

    [Fact]
    public void SplineGeometry_WithNearCoincidentEndpoints_KeepsClosedSeamSynchronized()
    {
        var start = new CadPointD(0, 0);
        var nearStart = new CadPointD(1e-11, -1e-11);
        var controls = new[]
        {
            start,
            new CadPointD(5, 10),
            new CadPointD(10, 0),
            nearStart
        };
        var curve = new CadNurbsCurve(2, controls, [0, 0, 0, 0.5, 1, 1, 1]);
        var geometry = new CadSplineGeometry(curve, closed: true);

        var updated = geometry.WithControlPoint(0, new CadPointD(1, 2), 1.0);
        Assert.Equal(new CadPointD(1, 2), updated.Curve.ControlPoints[0]);
        Assert.Equal(new CadPointD(1, 2), updated.Curve.ControlPoints[^1]);
    }

    [Fact]
    public void NurbsCurve_EvaluateAtParameterEnd_WithExtraRepeatedEndKnot_ReturnsFinitePoint()
    {
        var controls = new[]
        {
            new CadPointD(0, 0),
            new CadPointD(5, 10),
            new CadPointD(10, 5),
            new CadPointD(15, 0)
        };
        // Degree 2, 4 controls -> 7 knots; ParameterEnd = knots[4] = 1 while knots[3] = 1 (zero-length trailing span).
        var curve = new CadNurbsCurve(2, controls, [0, 0, 0, 1, 1, 1, 2]);

        var end = curve.Evaluate(curve.ParameterEnd);
        Assert.True(double.IsFinite(end.X) && double.IsFinite(end.Y));
    }

    [Fact]
    public void BlockDefinitionAndReference_RejectNonFiniteCoordinatesAndRotation()
    {
        var document = CadDocument.Create("Block finite");
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            document.CreateBlockDefinition("BadBase", new CadPointD(double.NaN, 0)));

        var blockId = document.CreateBlockDefinition("Good", CadPointD.Origin);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            document.AddBlockReference(blockId, new CadPointD(double.PositiveInfinity, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            document.AddBlockReference(blockId, CadPointD.Origin, rotationRadians: double.NaN));
    }

    [Fact]
    public void EnsureCanAddToLayer_OnReadOnlyDocument_ReportsReadOnlyError()
    {
        var document = CadDocument.Create("ReadOnly");
        document.SetCompatibilityReadOnly("Read-only mode active.");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            CadEntityAccessPolicy.EnsureCanAddToLayer(document, LayerId.Default));
        Assert.Contains("Read-only", ex.Message);
    }

    private static CadRegionContour Square(double minX, double minY, double maxX, double maxY) =>
        new([
            CadPlanarPrimitive.Line(new(minX, minY), new(maxX, minY)),
            CadPlanarPrimitive.Line(new(maxX, minY), new(maxX, maxY)),
            CadPlanarPrimitive.Line(new(maxX, maxY), new(minX, maxY)),
            CadPlanarPrimitive.Line(new(minX, maxY), new(minX, minY))
        ]);
}
