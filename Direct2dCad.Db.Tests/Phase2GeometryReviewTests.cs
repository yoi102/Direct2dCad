using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Tests;

public sealed class Phase2GeometryReviewTests
{
    [Fact]
    public void RegionContainsHandlesRayAtSharedVertexBetweenLineAndEllipticalArc()
    {
        // Closed D-shape: vertical line from (0, 5) to (0, -5) plus right half of ellipse (rx=10, ry=5) centered at (0, 0).
        var ellipseArc = CadPlanarPrimitive.EllipseArc(new CadPointD(0, 0), 10, 5, 0, -Math.PI * 0.5, Math.PI);
        var verticalLine = CadPlanarPrimitive.Line(new CadPointD(0, 5), new CadPointD(0, -5));
        var contour = new CadRegionContour([ellipseArc, verticalLine]);

        // Points at y = 5 or y = -5 outside to the left must be strictly outside (no mismatched vertex parity).
        Assert.False(CadRegionGeometry.Contains([contour], new CadPointD(-5, 5)));
        Assert.False(CadRegionGeometry.Contains([contour], new CadPointD(-5, -5)));
        Assert.True(CadRegionGeometry.Contains([contour], new CadPointD(4, 0)));
    }

    [Fact]
    public void ClosedSplineGeometryToleratesLargeCoordinateTranslationRounding()
    {
        CadPointD[] points = [new(0, 0), new(10, 0), new(10, 10), new(0, 10)];
        var periodic = CadNurbsCurve.CreateUniform(points, degree: 3, closed: true);
        var geometry = new CadSplineGeometry(periodic, closed: true);

        var translated = geometry.Transform(p => new CadPointD(p.X + 1e7, p.Y - 2e7));
        Assert.True(translated.Closed);
    }
}
