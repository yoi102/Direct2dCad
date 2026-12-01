namespace Direct2dCad.CommandLine;

public enum CadCommandLineDrawingMode
{
    Select,
    Line,
    CircleCenterRadius,
    CircleCenterDiameter,
    CircleTwoPoint,
    CircleThreePoint,
    EllipseCenter,
    EllipseAxisEnd,
    EllipseArc,
    ArcThreePoint,
    ArcStartEndDirection,
    ArcStartEndRadius,
    ArcCenterStartEnd,
    ArcContinue,
    Rectangle,
    Polyline,
    Polygon,
    Spline,
    Text,
    SetOrigin,
    InsertBlock,
    LayoutViewport, Offset, Trim, Extend, Fillet, Chamfer, Join, Break, RectArray, PolarArray,
    DimLinearX, DimLinearY, DimAligned, DimRadius, DimDiameter, DimAngular, Leader,
    BooleanUnion, BooleanIntersection, BooleanDifference,
    SplineCv,
    Move, Copy, Rotate, Scale, Mirror, Measure, MatchProperties
}
