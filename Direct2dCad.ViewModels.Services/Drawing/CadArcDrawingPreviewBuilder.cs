using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Transient;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Geometry;
using static Direct2dCad.ViewModels.Services.Geometry.CadDrawingGeometryFactory;

namespace Direct2dCad.ViewModels.Services.Drawing;

internal readonly struct CadArcDrawingPreviewBuilder(
    CadCanvasToolMode toolMode,
    CadTransientMeasurementBuilder measurementBuilder)
{
    public void AddPreview(
        List<CadTransientItem> items,
        CadPointD? pendingWorldPoint,
        CadPointD? pendingArcStartPoint,
        CadPointD? continueStart,
        CadVectorD? continueTangent,
        CadPointD mouseWorld,
        CadTransientStyle style,
        CadTransientStyle auxiliaryStyle)
    {
        if (toolMode == CadCanvasToolMode.ArcContinue)
        {
            AddContinuePreview(items, continueStart, continueTangent, mouseWorld, style, auxiliaryStyle);
            return;
        }

        if (pendingWorldPoint is not { } first)
            return;

        if (pendingArcStartPoint is not { } second)
        {
            AddArcFirstStagePreview(items, first, mouseWorld, auxiliaryStyle);
            return;
        }

        if (!TryCreateArcFromMode(toolMode, first, second, mouseWorld, out var arcGeometry))
        {
            items.Add(new CadTransientLine(first, second, auxiliaryStyle));
            items.Add(new CadTransientLine(second, mouseWorld, auxiliaryStyle));
            return;
        }

        AddArcGeometryPreview(items, arcGeometry, style, auxiliaryStyle);
        AddArcModeAuxiliaryPreview(items, first, second, mouseWorld, auxiliaryStyle);
        AddArcModeMeasurementPreview(items, first, mouseWorld, arcGeometry, auxiliaryStyle);
    }

    private void AddContinuePreview(
        List<CadTransientItem> items,
        CadPointD? continueStart,
        CadVectorD? continueTangent,
        CadPointD mouseWorld,
        CadTransientStyle style,
        CadTransientStyle auxiliaryStyle)
    {
        if (continueStart is not { } start ||
            continueTangent is not { } tangent ||
            !TryCreateArcFromStartEndTangent(start, mouseWorld, tangent, out var geometry))
        {
            return;
        }

        AddArcGeometryPreview(items, geometry, style, auxiliaryStyle);
        items.Add(new CadTransientLine(start, start + tangent.Normalize() * geometry.Radius * 0.35, auxiliaryStyle));
        AddArcMeasurementPreview(
            items,
            start,
            mouseWorld,
            $"R {measurementBuilder.FormatLengthLabel(geometry.Radius)}",
            auxiliaryStyle);
        AddArcMeasurementPreview(
            items,
            start,
            mouseWorld,
            $"A {measurementBuilder.FormatAngleLabel(Math.Abs(geometry.SweepAngleRadians))}",
            auxiliaryStyle,
            stackIndex: 1);
    }

    private void AddArcFirstStagePreview(
        List<CadTransientItem> items,
        CadPointD first,
        CadPointD mouseWorld,
        CadTransientStyle auxiliaryStyle)
    {
        items.Add(new CadTransientLine(first, mouseWorld, auxiliaryStyle));

        if (toolMode == CadCanvasToolMode.ArcCenterStartEnd)
        {
            var centerStartRadius = first.DistanceTo(mouseWorld);
            if (centerStartRadius > double.Epsilon)
            {
                items.Add(new CadTransientCircle(first, centerStartRadius, auxiliaryStyle));
                AddArcMeasurementPreview(
                    items,
                    first,
                    mouseWorld,
                    $"R {measurementBuilder.FormatLengthLabel(centerStartRadius)}",
                    auxiliaryStyle);
            }
        }
    }

    private static void AddArcGeometryPreview(
        List<CadTransientItem> items,
        ArcDrawingGeometry geometry,
        CadTransientStyle style,
        CadTransientStyle auxiliaryStyle)
    {
        items.Add(new CadTransientArc(
            geometry.Center,
            geometry.Radius,
            geometry.StartAngleRadians,
            geometry.SweepAngleRadians,
            style));

        items.Add(new CadTransientLine(
            geometry.Center,
            GetArcPoint(geometry.Center, geometry.Radius, geometry.StartAngleRadians),
            auxiliaryStyle));
        items.Add(new CadTransientLine(
            geometry.Center,
            GetArcPoint(geometry.Center, geometry.Radius, geometry.StartAngleRadians + geometry.SweepAngleRadians),
            auxiliaryStyle));
    }

    private void AddArcModeAuxiliaryPreview(
        List<CadTransientItem> items,
        CadPointD first,
        CadPointD second,
        CadPointD third,
        CadTransientStyle auxiliaryStyle)
    {
        switch (toolMode)
        {
            case CadCanvasToolMode.ArcThreePoint:
                items.Add(new CadTransientLine(first, second, auxiliaryStyle));
                items.Add(new CadTransientLine(second, third, auxiliaryStyle));
                break;

            case CadCanvasToolMode.ArcStartEndDirection:
                items.Add(new CadTransientLine(first, third, auxiliaryStyle));
                break;

            case CadCanvasToolMode.ArcStartEndRadius:
                items.Add(new CadTransientLine(first, second, auxiliaryStyle));
                items.Add(new CadTransientLine(Midpoint(first, second), third, auxiliaryStyle));
                break;
        }
    }

    private void AddArcModeMeasurementPreview(
        List<CadTransientItem> items,
        CadPointD first,
        CadPointD third,
        ArcDrawingGeometry geometry,
        CadTransientStyle auxiliaryStyle)
    {
        var startPoint = GetArcPoint(geometry.Center, geometry.Radius, geometry.StartAngleRadians);
        var endPoint = GetArcPoint(geometry.Center, geometry.Radius, geometry.StartAngleRadians + geometry.SweepAngleRadians);

        switch (toolMode)
        {
            case CadCanvasToolMode.ArcThreePoint:
                AddArcMeasurementPreview(
                    items,
                    geometry.Center,
                    startPoint,
                    $"R {measurementBuilder.FormatLengthLabel(geometry.Radius)}",
                    auxiliaryStyle);
                AddArcMeasurementPreview(
                    items,
                    geometry.Center,
                    endPoint,
                    $"A {measurementBuilder.FormatAngleLabel(Math.Abs(geometry.SweepAngleRadians))}",
                    auxiliaryStyle);
                break;

            case CadCanvasToolMode.ArcCenterStartEnd:
                AddArcMeasurementPreview(
                    items,
                    geometry.Center,
                    endPoint,
                    $"A {measurementBuilder.FormatAngleLabel(Math.Abs(geometry.SweepAngleRadians))}",
                    auxiliaryStyle);
                break;

            case CadCanvasToolMode.ArcStartEndRadius:
                AddArcMeasurementPreview(
                    items,
                    geometry.Center,
                    startPoint,
                    $"R {measurementBuilder.FormatLengthLabel(geometry.Radius)}",
                    auxiliaryStyle);
                break;

            case CadCanvasToolMode.ArcStartEndDirection:
                AddArcMeasurementPreview(
                    items,
                    first,
                    third,
                    $"D {measurementBuilder.FormatAngleLabel(NormalizePositive(AngleFrom(first, third)))}",
                    auxiliaryStyle);
                break;
        }
    }

    private void AddArcMeasurementPreview(
        List<CadTransientItem> items,
        CadPointD lineStart,
        CadPointD lineEnd,
        string text,
        CadTransientStyle style,
        int stackIndex = 0)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        measurementBuilder.AddText(items, lineStart, lineEnd, text, style, stackIndex);
    }
}
