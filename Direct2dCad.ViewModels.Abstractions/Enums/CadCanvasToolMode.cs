using System.ComponentModel;
using Direct2dCad.Client.Common.Attributes;
using Direct2dCad.Client.Common.Converters;
using Direct2dCad.Lang.Strings;

namespace Direct2dCad.ViewModels.Enums;


[TypeConverter(typeof(EnumDescriptionTypeConverter))]
public enum CadCanvasToolMode
{
    [LocalizedDescription("Select", typeof(Strings))]
    Select,
    [LocalizedDescription("Line", typeof(Strings))]
    Line,
    [LocalizedDescription("CircleCenterRadius", typeof(Strings))]
    CircleCenterRadius,
    [LocalizedDescription("CircleCenterDiameter", typeof(Strings))]
    CircleCenterDiameter,
    [LocalizedDescription("CircleTwoPoint", typeof(Strings))]
    CircleTwoPoint,
    [LocalizedDescription("CircleThreePoint", typeof(Strings))]
    CircleThreePoint,
    [LocalizedDescription("EllipseCenter", typeof(Strings))]
    EllipseCenter,
    [LocalizedDescription("EllipseAxisEnd", typeof(Strings))]
    EllipseAxisEnd,
    [LocalizedDescription("EllipseArc", typeof(Strings))]
    EllipseArc,
    [LocalizedDescription("ArcThreePoint", typeof(Strings))]
    ArcThreePoint,
    [LocalizedDescription("ArcStartEndDirection", typeof(Strings))]
    ArcStartEndDirection,
    [LocalizedDescription("ArcStartEndRadius", typeof(Strings))]
    ArcStartEndRadius,
    [LocalizedDescription("ArcCenterStartEnd", typeof(Strings))]
    ArcCenterStartEnd,
    [LocalizedDescription("ArcContinue", typeof(Strings))]
    ArcContinue,
    [LocalizedDescription("Rectangle", typeof(Strings))]
    Rectangle,
    [LocalizedDescription("Polyline", typeof(Strings))]
    Polyline,
    [LocalizedDescription("Polygon", typeof(Strings))]
    Polygon,
    [LocalizedDescription("SplineFit", typeof(Strings))]
    Spline,
    [LocalizedDescription("Text", typeof(Strings))]
    Text,
    [LocalizedDescription("SetOrigin", typeof(Strings))]
    SetOrigin,
    [LocalizedDescription("InsertBlock", typeof(Strings))]
    InsertBlock,
    [LocalizedDescription("LayoutViewportMode", typeof(Strings))]
    LayoutViewport,
    [LocalizedDescription("Offset", typeof(Strings))] Offset,
    [LocalizedDescription("Trim", typeof(Strings))] Trim,
    [LocalizedDescription("Extend", typeof(Strings))] Extend,
    [LocalizedDescription("Fillet", typeof(Strings))] Fillet,
    [LocalizedDescription("Chamfer", typeof(Strings))] Chamfer,
    [LocalizedDescription("Join", typeof(Strings))] Join,
    [LocalizedDescription("Break", typeof(Strings))] Break,
    [LocalizedDescription("RectArray", typeof(Strings))] RectArray,
    [LocalizedDescription("PolarArray", typeof(Strings))] PolarArray,
    [LocalizedDescription("DimLinearX", typeof(Strings))] DimLinearX,
    [LocalizedDescription("DimLinearY", typeof(Strings))] DimLinearY,
    [LocalizedDescription("DimAligned", typeof(Strings))] DimAligned,
    [LocalizedDescription("DimRadius", typeof(Strings))] DimRadius,
    [LocalizedDescription("DimDiameter", typeof(Strings))] DimDiameter,
    [LocalizedDescription("DimAngular", typeof(Strings))] DimAngular,
    [LocalizedDescription("Leader", typeof(Strings))] Leader,
    [LocalizedDescription("BooleanUnion", typeof(Strings))] BooleanUnion,
    [LocalizedDescription("BooleanIntersection", typeof(Strings))] BooleanIntersection,
    [LocalizedDescription("BooleanDifference", typeof(Strings))] BooleanDifference,
    [LocalizedDescription("SplineCv", typeof(Strings))]
    SplineCv,
    [LocalizedDescription("Move", typeof(Strings))]
    Move,
    [LocalizedDescription("Copy", typeof(Strings))]
    Copy,
    [LocalizedDescription("Rotate", typeof(Strings))]
    Rotate,
    [LocalizedDescription("Scale", typeof(Strings))]
    Scale,
    [LocalizedDescription("Mirror", typeof(Strings))]
    Mirror,
    [LocalizedDescription("Measure", typeof(Strings))]
    Measure,
    [LocalizedDescription("MatchProperties", typeof(Strings))]
    MatchProperties
}
