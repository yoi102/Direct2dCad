using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Tests;

/// <summary>
/// CadGradientFillLayout places a gradient's unit square on its entity with the style's scale and centre: the scale
/// multiplies the gradient about its centre, and an uncentred gradient's centre moves from the frame's centre by
/// GradientOrigin along the frame's own axes. Both were saved, copied and accepted by the tools but changed nothing.
/// </summary>
public sealed class GradientFillLayoutTests
{
    private static readonly CadRectD Frame = CadRectD.FromXYWH(0, 0, 40, 20);

    [Fact]
    public void AtScaleOneAndCentredTheGradientCoversTheFrameAsBefore()
    {
        var gradient = Gradient(CadGradientKind.Linear, scale: 1, centered: true, origin: new(5, -3));

        Assert.Equal(CadGradientFillLayout.GetUnitSquareTo(Frame), CadGradientFillLayout.GetGradientToFrame(Frame, gradient));
        // Not centred but with no offset: the same.
        Assert.Equal(CadGradientFillLayout.GetUnitSquareTo(Frame),
            CadGradientFillLayout.GetGradientToFrame(Frame, Gradient(CadGradientKind.Linear, 1, centered: false, origin: CadPointD.Origin)));
    }

    [Fact]
    public void TheScaleSpreadsALinearGradientsStopsAboutItsCentre()
    {
        var gradient = Gradient(CadGradientKind.Linear, scale: 2, centered: true, origin: CadPointD.Origin);
        var toFrame = CadGradientFillLayout.GetGradientToFrame(Frame, gradient);

        var (start, end) = CadGradientFillLayout.GetLinearAxis(gradient);

        AssertNear(new CadPointD(-20, 10), toFrame.TransformPoint(start), "first stop");
        AssertNear(new CadPointD(60, 10), toFrame.TransformPoint(end), "last stop");
    }

    [Fact]
    public void TheScalePutsARadialGradientsLastStopThatManyTimesAsFarOut()
    {
        var gradient = Gradient(CadGradientKind.Radial, scale: 0.5, centered: true, origin: CadPointD.Origin);
        var toFrame = CadGradientFillLayout.GetGradientToFrame(Frame, gradient);
        var center = CadGradientFillLayout.RadialCenter;

        AssertNear(new CadPointD(20, 10), toFrame.TransformPoint(center), "centre");
        AssertNear(new CadPointD(30, 10), toFrame.TransformPoint(new CadPointD(center.X + CadGradientFillLayout.RadialRadius, center.Y)), "along x");
        AssertNear(new CadPointD(20, 15), toFrame.TransformPoint(new CadPointD(center.X, center.Y + CadGradientFillLayout.RadialRadius)), "along y");
    }

    [Fact]
    public void AnUncentredGradientMovesItsCentreByTheOriginAndACentredOneIgnoresIt()
    {
        var moved = Gradient(CadGradientKind.Radial, scale: 1, centered: false, origin: new(5, -3));
        var centred = Gradient(CadGradientKind.Radial, scale: 1, centered: true, origin: new(5, -3));

        AssertNear(new CadPointD(25, 7),
            CadGradientFillLayout.GetGradientToFrame(Frame, moved).TransformPoint(CadGradientFillLayout.RadialCenter), "moved centre");
        AssertNear(new CadPointD(45, 7),
            CadGradientFillLayout.GetGradientToFrame(Frame, moved).TransformPoint(new CadPointD(1, 0.5)), "moved edge");
        AssertNear(new CadPointD(20, 10),
            CadGradientFillLayout.GetGradientToFrame(Frame, centred).TransformPoint(CadGradientFillLayout.RadialCenter), "centred");
        AssertNear(new CadPointD(25, 7), CadGradientFillLayout.GetCenter(Frame, false, new(5, -3)), "GetCenter");
    }

    [Fact]
    public void TheOffsetRunsAlongTheFramesOwnAxesOfARotatedRectangle()
    {
        // A quarter turn about the frame's centre (20, 10): the frame's x axis points up in the drawing.
        var document = CadDocument.Create("gradient");
        var fill = document.CreateGradientFillStyle("off centre", CadGradientKind.Linear,
            [new(0, CadColor.Red), new(1, CadColor.Blue)], gradientScale: 0.5, gradientOrigin: new CadPointD(5, 0), isCentered: false);
        var rectangle = document.AddRectangle(Frame, fillStyleId: fill);
        rectangle.SetRotation(Math.PI / 2);
        var gradient = (CadGradientFillStyle)document.Styles[fill];

        var toOwner = CadGradientFillLayout.GetGradientToOwner(rectangle, gradient);
        var (start, end) = CadGradientFillLayout.GetLinearAxis(gradient);

        AssertNear(new CadPointD(20, 15), toOwner.TransformPoint(CadGradientFillLayout.RadialCenter), "centre");
        // Half of the 40-long frame side, along the turned x axis.
        AssertNear(new CadPointD(20, 5), toOwner.TransformPoint(start), "first stop");
        AssertNear(new CadPointD(20, 25), toOwner.TransformPoint(end), "last stop");
    }

    [Fact]
    public void ScaleAndOffsetAreReadFromAPreviewsValuesTheSameWay()
    {
        var style = Gradient(CadGradientKind.Linear, scale: 3, centered: false, origin: new(-4, 2));

        Assert.Equal(
            CadGradientFillLayout.GetGradientToFrame(Frame, style),
            CadGradientFillLayout.GetGradientToFrame(Frame, 3, false, new CadPointD(-4, 2)));
        // A scale that is not a positive number counts as 1; an origin that is not finite as none.
        Assert.Equal(CadGradientFillLayout.GetUnitSquareTo(Frame),
            CadGradientFillLayout.GetGradientToFrame(Frame, double.NaN, false, new CadPointD(double.PositiveInfinity, 0)));
    }

    [Theory]
    [InlineData(1e300, 1e6)]
    [InlineData(2e6, 1e6)]
    [InlineData(1e-300, 1e-6)]
    [InlineData(1e-8, 1e-6)]
    [InlineData(1e-6, 1e-6)]
    [InlineData(1e6, 1e6)]
    public void AScaleOutsideTheBoundsIsDrawnAtTheBound(double stored, double drawn)
    {
        // Stored in a file or by an import: the screen's brush, PDF and SVG all place the gradient by this matrix, and
        // 1e300 overflowed single precision (the screen drew the middle colour, PDF no fill, SVG a singular transform).
        var style = Gradient(CadGradientKind.Linear, stored, centered: true, origin: CadPointD.Origin);

        var toFrame = CadGradientFillLayout.GetGradientToFrame(Frame, style);

        Assert.Equal(40 * drawn, toFrame.M11, 40 * drawn * 1e-12);
        Assert.Equal(20 * drawn, toFrame.M22, 20 * drawn * 1e-12);
        Assert.Equal(new CadPointD(20, 10), toFrame.TransformPoint(CadGradientFillLayout.RadialCenter));
    }

    [Fact]
    public void ACentreOffsetOutsideTheBoundIsDrawnAtTheBound()
    {
        var style = Gradient(CadGradientKind.Radial, 1, centered: false, origin: new(1e300, -5e9));

        var center = CadGradientFillLayout.GetGradientToFrame(Frame, style).TransformPoint(CadGradientFillLayout.RadialCenter);

        Assert.Equal(new CadPointD(20 + CadGradientFillLayout.MaximumOriginOffset, 10 - CadGradientFillLayout.MaximumOriginOffset), center);
        Assert.Equal(new CadPointD(5, -3), CadGradientFillLayout.ClampOrigin(new(5, -3)));
        Assert.Equal(CadPointD.Origin, CadGradientFillLayout.ClampOrigin(new(double.NaN, 3)));
    }

    private static CadGradientFillStyle Gradient(CadGradientKind kind, double scale, bool centered, CadPointD origin)
    {
        var document = CadDocument.Create("gradient");
        var id = document.CreateGradientFillStyle("gradient", kind, [new(0, CadColor.Red), new(1, CadColor.Blue)],
            gradientScale: scale, gradientOrigin: origin, isCentered: centered);
        return (CadGradientFillStyle)document.Styles[id];
    }

    private static void AssertNear(CadPointD expected, CadPointD actual, string what) =>
        Assert.True(expected.DistanceTo(actual) < 1e-9, $"{what}: expected {expected}, got {actual}.");
}
