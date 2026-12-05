using System.Numerics;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Text;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Entities;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Direct2D.Scene;
using Direct2dCad.Rendering.Transient;
using Vortice;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace Direct2dCad.Rendering.Direct2D.Transient;

internal sealed class Direct2DTransientRenderer(
    Direct2DResourceCache resourceCache,
    Direct2DGeometryFactory geometryFactory,
    Direct2DStyleResourceCache styleResources,
    Direct2DTextFormatResourceCache textFormatResources,
    Direct2DRenderStatisticsCollector statistics)
{
    public void DrawLine(
        ID2D1DeviceContext context,
        CadViewport viewport,
        CadPointD start,
        CadPointD end,
        CadTransientStyle style)
    {
        var origin = Direct2DCoordinateSystem.NeedsOrigin(start) ? start : default;
        using var coordinates = Direct2DCoordinateSystem.PushOrigin(context, origin);
        start -= origin - CadPointD.Origin;
        end -= origin - CadPointD.Origin;
        var brush = styleResources.GetBrush(context, style.StrokeColor);
        var strokeStyle = styleResources.GetStrokeStyle(resourceCache.Factory, style, viewport);
        context.DrawLine(
            ToVector2(start),
            ToVector2(end),
            brush,
            styleResources.ResolveStrokeWidth(style, viewport),
            strokeStyle);
    }

    public void DrawPolyline(
        ID2D1DeviceContext context,
        CadViewport viewport,
        IReadOnlyList<CadPointD> points,
        bool closed,
        CadTransientStyle style,
        bool isLevelOfDetailEnabled)
    {
        if (points.Count < 2)
            return;

        var origin = LocalOrigin(BoundsFromPoints(points).Center);
        using var coordinates = Direct2DCoordinateSystem.PushOrigin(context, origin);
        if (origin != default) points = points.Select(p => p - (origin - CadPointD.Origin)).ToArray();

        var brush = styleResources.GetBrush(context, style.StrokeColor);
        var strokeStyle = styleResources.GetStrokeStyle(resourceCache.Factory, style, viewport);
        var strokeWidth = styleResources.ResolveStrokeWidth(style, viewport);
        if (resourceCache.Factory is not { } factory)
        {
            for (var index = 1; index < points.Count; index++)
                context.DrawLine(ToVector2(points[index - 1]), ToVector2(points[index]), brush, strokeWidth, strokeStyle);
            if (closed && points.Count > 2)
                context.DrawLine(ToVector2(points[^1]), ToVector2(points[0]), brush, strokeWidth, strokeStyle);
            return;
        }

        using var geometry = geometryFactory.CreatePolyline(factory, points, closed);
        if (closed && HasFill(style)) DrawFill(
            context,
            geometry,
            BoundsFromPoints(points),
            style,
            viewport,
            isLevelOfDetailEnabled);
        context.DrawGeometry(geometry, brush, strokeWidth, strokeStyle);
    }

    public void DrawSpline(
        ID2D1DeviceContext context,
        CadViewport viewport,
        IReadOnlyList<CadPointD> fitPoints,
        bool closed,
        CadTransientStyle style,
        bool isLevelOfDetailEnabled) => DrawSpline(context, viewport, CadSplineGeometry.FromFitPoints(fitPoints, closed), style, isLevelOfDetailEnabled);

    public void DrawSpline(ID2D1DeviceContext context, CadViewport viewport, CadSplineGeometry spline,
        CadTransientStyle style, bool isLevelOfDetailEnabled)
    {
        if (resourceCache.Factory is not { } factory)
            return;

        var origin = LocalOrigin(spline.Curve.Bounds.Center);
        using var coordinates = Direct2DCoordinateSystem.PushOrigin(context, origin);
        if (origin != default) spline = spline.IsFitDefined
            ? CadSplineGeometry.FromFitPoints(spline.FitPoints.Select(p => p - (origin - CadPointD.Origin)), spline.Closed)
            : spline.Transform(p => p - (origin - CadPointD.Origin));

        var (geometry, _) = geometryFactory.CreateSpline(factory, spline.Curve, spline.Closed);
        using var ownedGeometry = geometry;
        var brush = styleResources.GetBrush(context, style.StrokeColor);
        var strokeStyle = styleResources.GetStrokeStyle(factory, style, viewport);
        if (spline.Closed && HasFill(style))
            DrawFill(
                context,
                geometry,
                spline.Curve.Bounds,
                style,
                viewport,
                isLevelOfDetailEnabled);
        context.DrawGeometry(geometry, brush, styleResources.ResolveStrokeWidth(style, viewport), strokeStyle);
    }

    public void DrawCompositePath(ID2D1DeviceContext context, CadViewport viewport,
        CadTransientCompositePath path, ID2D1PathGeometry geometry, bool isLevelOfDetailEnabled)
    {
        var origin = LocalOrigin(path.Bounds.Center);
        using var coordinates = Direct2DCoordinateSystem.PushOrigin(context, origin);
        if (path.Closed && HasFill(path.Style))
            DrawFill(context, geometry, path.Bounds.Translate(new(-origin.X, -origin.Y)), path.Style, viewport, isLevelOfDetailEnabled);
        DrawGeometry(context, viewport, geometry, path.Style);
    }

    public void DrawRegion(
        ID2D1DeviceContext context,
        CadViewport viewport,
        CadRegion region,
        CadVectorD offset,
        CadTransientStyle style,
        bool isLevelOfDetailEnabled)
    {
        if (resourceCache.Factory is not { } factory)
            return;

        region = (CadRegion)Direct2DLocalGeometry.Resolve(region, out var origin);
        using var coordinates = Direct2DCoordinateSystem.PushOrigin(context, origin + offset);
        using var geometry = geometryFactory.CreateRegion(factory, region.Contours);
        if (HasFill(style))
            DrawFill(context, geometry, region.Bounds, style, viewport, isLevelOfDetailEnabled);
        DrawGeometry(context, viewport, geometry, style);
    }

    public void DrawArc(
        ID2D1DeviceContext context,
        CadViewport viewport,
        CadPointD center,
        double radius,
        double startAngleRadians,
        double sweepAngleRadians,
        CadTransientStyle style)
    {
        if (resourceCache.Factory is not { } factory || radius <= 0 || Math.Abs(sweepAngleRadians) <= double.Epsilon)
            return;

        var origin = LocalOrigin(center);
        using var coordinates = Direct2DCoordinateSystem.PushOrigin(context, origin);
        center -= origin - CadPointD.Origin;
        using var geometry = geometryFactory.CreateArc(factory, center, radius, startAngleRadians, sweepAngleRadians);
        DrawGeometry(context, viewport, geometry, style);
    }

    public void DrawEllipseArc(
        ID2D1DeviceContext context,
        CadViewport viewport,
        CadPointD center,
        double radiusX,
        double radiusY,
        double startAngleRadians,
        double sweepAngleRadians,
        CadTransientStyle style,
        double rotationRadians = 0)
    {
        if (resourceCache.Factory is not { } factory ||
            radiusX <= 0 || radiusY <= 0 || Math.Abs(sweepAngleRadians) <= double.Epsilon)
        {
            return;
        }

        var origin = LocalOrigin(center);
        using var coordinates = Direct2DCoordinateSystem.PushOrigin(context, origin);
        center -= origin - CadPointD.Origin;
        using var rotation = Direct2DCoordinateSystem.Push(context, CadMatrixD.CreateRotation(rotationRadians, center));
        using var geometry = geometryFactory.CreateEllipseArc(
            factory,
            center,
            radiusX,
            radiusY,
            startAngleRadians,
            sweepAngleRadians);
        DrawGeometry(context, viewport, geometry, style);
    }

    public void DrawCircle(
        ID2D1DeviceContext context,
        CadViewport viewport,
        CadPointD center,
        double radius,
        CadTransientStyle style,
        bool isLevelOfDetailEnabled)
    {
        DrawEllipse(
            context,
            viewport,
            center,
            radius,
            radius,
            style,
            isLevelOfDetailEnabled);
    }

    public void DrawEllipse(
        ID2D1DeviceContext context,
        CadViewport viewport,
        CadPointD center,
        double radiusX,
        double radiusY,
        CadTransientStyle style,
        bool isLevelOfDetailEnabled,
        double rotationRadians = 0)
    {
        var origin = LocalOrigin(center);
        using var coordinates = Direct2DCoordinateSystem.PushOrigin(context, origin);
        center -= origin - CadPointD.Origin;
        using var rotation = Direct2DCoordinateSystem.Push(context, CadMatrixD.CreateRotation(rotationRadians, center));
        DrawEllipseCore(context, viewport, center, radiusX, radiusY, style, isLevelOfDetailEnabled);
    }

    private void DrawEllipseCore(ID2D1DeviceContext context, CadViewport viewport, CadPointD center,
        double radiusX, double radiusY, CadTransientStyle style, bool isLevelOfDetailEnabled)
    {
        var ellipse = new Ellipse(ToVector2(center), (float)radiusX, (float)radiusY);
        var frame = CadRectD.FromCenter(center, radiusX * 2.0, radiusY * 2.0);
        if (HasHatchFill(style) && resourceCache.Factory is { } factory)
        {
            using var geometry = factory.CreateEllipseGeometry(ellipse);
            DrawFill(
                context,
                geometry,
                frame,
                style,
                viewport,
                isLevelOfDetailEnabled);
        }
        else
        {
            using var fill = ResolveFillBrush(context, style, frame);
            if (fill.Brush is { } fillBrush)
                context.FillEllipse(ellipse, fillBrush);
        }

        var brush = styleResources.GetBrush(context, style.StrokeColor);
        var strokeStyle = styleResources.GetStrokeStyle(resourceCache.Factory, style, viewport);
        context.DrawEllipse(ellipse, brush, styleResources.ResolveStrokeWidth(style, viewport), strokeStyle);
    }

    public void DrawRectangle(
        ID2D1DeviceContext context,
        CadViewport viewport,
        CadRectD bounds,
        CadTransientStyle style,
        double cornerRadiusX = 0,
        double cornerRadiusY = 0,
        bool isLevelOfDetailEnabled = false)
    {
        var origin = LocalOrigin(bounds.Center);
        using var coordinates = Direct2DCoordinateSystem.PushOrigin(context, origin);
        bounds = bounds.Translate(new(-origin.X, -origin.Y));
        var radiusX = geometryFactory.ClampCornerRadius(cornerRadiusX, bounds.Width);
        var radiusY = geometryFactory.ClampCornerRadius(cornerRadiusY, bounds.Height);
        if (radiusX > 0 && radiusY > 0)
        {
            var rounded = geometryFactory.CreateRoundedRectangle(bounds, radiusX, radiusY);
            if (HasHatchFill(style) && resourceCache.Factory is { } factory)
            {
                using var geometry = factory.CreateRoundedRectangleGeometry(rounded);
                DrawFill(context, geometry, bounds, style, viewport, isLevelOfDetailEnabled);
            }
            else
            {
                using var fill = ResolveFillBrush(context, style, bounds);
                if (fill.Brush is { } fillBrush)
                    context.FillRoundedRectangle(rounded, fillBrush);
            }

            var brush = styleResources.GetBrush(context, style.StrokeColor);
            var strokeStyle = styleResources.GetStrokeStyle(resourceCache.Factory, style, viewport);
            var strokeWidth = styleResources.ResolveStrokeWidth(style, viewport);
            if (strokeStyle is null)
                context.DrawRoundedRectangle(rounded, brush, strokeWidth);
            else
                context.DrawRoundedRectangle(rounded, brush, strokeWidth, strokeStyle);
            return;
        }

        var rectangle = ToRawRect(bounds);
        if (HasHatchFill(style) && resourceCache.Factory is { } rectangleFactory)
        {
            using var geometry = rectangleFactory.CreateRectangleGeometry(rectangle);
            DrawFill(context, geometry, bounds, style, viewport, isLevelOfDetailEnabled);
        }
        else
        {
            using var fill = ResolveFillBrush(context, style, bounds);
            if (fill.Brush is { } fillBrush)
                context.FillRectangle(rectangle, fillBrush);
        }

        var rectangleBrush = styleResources.GetBrush(context, style.StrokeColor);
        var rectangleStrokeStyle = styleResources.GetStrokeStyle(resourceCache.Factory, style, viewport);
        context.DrawRectangle(
            rectangle,
            rectangleBrush,
            styleResources.ResolveStrokeWidth(style, viewport),
            rectangleStrokeStyle);
    }

    public void DrawText(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        string text,
        CadPointD position,
        double height,
        CadRectD bounds,
        CadTransientStyle style,
        bool isInverted,
        CadColor? invertedTextColor,
        double invertedMarginFactor,
        StyleId? textStyleId,
        double rotationRadians,
        CadTransientTextFormat? textFormat)
    {
        if (resourceCache.WriteFactory is null || bounds.IsEmpty)
            return;

        var origin = LocalOrigin(position);
        using var coordinates = Direct2DCoordinateSystem.PushOrigin(context, origin);
        position -= origin - CadPointD.Origin;
        bounds = bounds.Translate(new(-origin.X, -origin.Y));
        var previousTransform = context.Transform;
        context.Transform = CreateWorldRotationTransform(rotationRadians, position, previousTransform);
        try
        {
            if (isInverted)
            {
                var fillBrush = styleResources.GetBrush(context, style.StrokeColor);
                FillBounds(context, CreateInvertedBounds(bounds, height, invertedMarginFactor), fillBrush);
            }

            var brush = styleResources.GetBrush(
                context,
                isInverted ? invertedTextColor ?? CadColor.Black : style.StrokeColor);
            var format = textFormatResources.GetForFrame(document, textStyleId, height, textFormat);
            if (format is not null)
            {
                DrawTextClipped(context, text, format, position, bounds, brush,
                    Direct2DTextServices.ResolveWidthAndShear(document, textStyleId, textFormat));
            }
        }
        finally
        {
            context.Transform = previousTransform;
        }
    }

    public void DrawShapeText(
        ID2D1DeviceContext context,
        CadViewport viewport,
        string text,
        CadPointD position,
        double height,
        double rotationRadians,
        double widthFactor,
        double characterSpacingFactor,
        double obliqueAngleRadians,
        CadTransientStyle style,
        bool isInverted = false,
        CadColor? invertedTextColor = null,
        double invertedMarginFactor = CadShapeText.DefaultInvertedMarginFactor,
        CadShapeFontId shapeFontId = default)
    {
        var origin = LocalOrigin(position);
        using var coordinates = Direct2DCoordinateSystem.PushOrigin(context, origin);
        position -= origin - CadPointD.Origin;
        var shapeFont = CadShapeFontRegistry.GetOrDefault(shapeFontId);
        if (isInverted)
        {
            var bounds = CadStrokeFont.MeasureBounds(
                text,
                position,
                height,
                widthFactor,
                characterSpacingFactor,
                obliqueAngleRadians,
                rotationRadians,
                shapeFont.Id);
            if (!bounds.IsEmpty)
            {
                var fillBrush = styleResources.GetBrush(context, style.StrokeColor);
                FillBounds(context, CreateInvertedBounds(bounds, height, invertedMarginFactor), fillBrush);
            }
        }

        var brush = styleResources.GetBrush(
            context,
            isInverted ? invertedTextColor ?? CadColor.Black : style.StrokeColor);
        var strokeStyle = styleResources.GetStrokeStyle(resourceCache.Factory, style, viewport);
        var strokeWidth = styleResources.ResolveStrokeWidth(style, viewport);
        foreach (var segment in CadStrokeFont.CreateSegments(
                     text,
                     position,
                     height,
                     widthFactor,
                     characterSpacingFactor,
                     obliqueAngleRadians,
                     rotationRadians,
                     shapeFont.Id))
        {
            context.DrawLine(ToVector2(segment.Start), ToVector2(segment.End), brush, strokeWidth, strokeStyle);
        }
    }

    private void DrawGeometry(
        ID2D1DeviceContext context,
        CadViewport viewport,
        ID2D1Geometry geometry,
        CadTransientStyle style)
    {
        var brush = styleResources.GetBrush(context, style.StrokeColor);
        var strokeStyle = styleResources.GetStrokeStyle(resourceCache.Factory, style, viewport);
        context.DrawGeometry(geometry, brush, styleResources.ResolveStrokeWidth(style, viewport), strokeStyle);
    }

    private void DrawFill(
        ID2D1DeviceContext context,
        ID2D1Geometry geometry,
        CadRectD bounds,
        CadTransientStyle style,
        CadViewport viewport,
        bool isLevelOfDetailEnabled)
    {
        using (var fill = ResolveFillBrush(context, style, bounds))
        {
            if (fill.Brush is { } fillBrush)
                context.FillGeometry(geometry, fillBrush);
        }

        if (style.HatchFill is not { ForegroundColor.IsTransparent: false } hatchFill ||
            resourceCache.Factory is null ||
            bounds.IsEmpty)
        {
            return;
        }

        var hatchBrush = styleResources.GetBrush(context, hatchFill.ForegroundColor);
        Direct2DHatchRenderer.Draw(
            context,
            geometry,
            bounds,
            hatchFill,
            hatchBrush,
            viewport,
            isLevelOfDetailEnabled,
            transformScaleMultiplier: 1.0,
            tileCache: resourceCache.HatchTiles,
            statistics: statistics,
            allowDeviceSpaceLines: styleResources.CanStrokeInDeviceSpace,
            viewMarginPixels: styleResources.ViewMarginPixels);
    }

    private static bool HasFill(CadTransientStyle style)
    {
        return style.FillColor is { IsTransparent: false } ||
               style.GradientFill is { Stops.Count: > 0 } ||
               style.HatchFill is { ForegroundColor.IsTransparent: false, Lines.Count: > 0 };
    }

    /// <summary>
    /// The brush that fills a preview shape whose frame (its bounds before any rotation, in the coordinates it is
    /// drawn in) is <paramref name="frame"/>: a gradient laid out over the frame as committed entities lay theirs out
    /// (Direct2DGradientFillBrush), else the solid fill colour. A gradient brush is made for this draw and released
    /// after it; a command list being recorded keeps its own reference.
    /// </summary>
    private PreviewFillBrush ResolveFillBrush(ID2D1DeviceContext context, CadTransientStyle style, CadRectD frame)
    {
        if (style.GradientFill is { Stops.Count: > 0 } gradient &&
            Direct2DGradientFillBrush.Create(context, gradient, frame) is { } gradientBrush)
        {
            return new PreviewFillBrush(gradientBrush, Owned: true);
        }

        return style.FillColor is { IsTransparent: false } fillColor
            ? new PreviewFillBrush(styleResources.GetBrush(context, fillColor), Owned: false)
            : default;
    }

    private readonly record struct PreviewFillBrush(ID2D1Brush? Brush, bool Owned) : IDisposable
    {
        public void Dispose()
        {
            if (Owned)
                Brush?.Dispose();
        }
    }

    private static bool HasHatchFill(CadTransientStyle style)
    {
        return style.HatchFill is { ForegroundColor.IsTransparent: false, Lines.Count: > 0 };
    }

    private static CadRectD BoundsFromPoints(IReadOnlyList<CadPointD> points)
    {
        var bounds = CadRectD.Empty;
        foreach (var point in points)
            bounds = bounds.ExpandToInclude(point);
        return bounds;
    }

    internal static CadPointD LocalOrigin(CadPointD point) => Direct2DCoordinateSystem.NeedsOrigin(point) ? point : default;

    private static CadRectD CreateInvertedBounds(CadRectD bounds, double height, double marginFactor)
    {
        var margin = height > 0 && marginFactor > 0 && double.IsFinite(height) && double.IsFinite(marginFactor)
            ? height * marginFactor
            : 0;
        return margin > 0 ? bounds.Inflate(margin) : bounds;
    }

    private static void FillBounds(ID2D1DeviceContext context, CadRectD bounds, ID2D1Brush brush)
    {
        if (!bounds.IsEmpty)
            context.FillRectangle(ToRawRect(bounds), brush);
    }

    private static void DrawTextClipped(
        ID2D1DeviceContext context,
        string text,
        IDWriteTextFormat format,
        CadPointD origin,
        CadRectD bounds,
        ID2D1Brush brush,
        (double WidthFactor, double Shear) widthAndShear)
    {
        // As for text entities: clipped to the measured bounds, scaled and slanted by the style inside them.
        var previousTransform = context.Transform;
        context.PushAxisAlignedClip(ToRawRect(bounds), AntialiasMode.PerPrimitive);
        context.Transform = Direct2DTextServices.IsIdentity(widthAndShear)
            ? CreateTextLayoutTransform(bounds) * previousTransform
            : CreateTextLayoutTransform(bounds) *
              Direct2DTextServices.CreateWidthAndShearTransform(origin, widthAndShear) *
              previousTransform;
        try
        {
            // Outer PushAxisAlignedClip already clips in post-transform space; pre-transform bounds clipping would
            // truncate compressed or slanted text before WidthFactor and Shear are applied.
            context.DrawText(
                text,
                format,
                Rect.FromLTRB(
                    (float)origin.X,
                    (float)origin.Y,
                    (float)(origin.X + Direct2DTextServices.LayoutExtent),
                    (float)(origin.Y + Direct2DTextServices.LayoutExtent)),
                brush,
                DrawTextOptions.None);
        }
        finally
        {
            context.PopAxisAlignedClip();
            context.Transform = previousTransform;
        }
    }

    private static Matrix3x2 CreateWorldRotationTransform(double rotation, CadPointD center, Matrix3x2 transform)
    {
        return Math.Abs(rotation) <= 1e-12
            ? transform
            : Matrix3x2.CreateRotation((float)rotation, ToVector2(center)) * transform;
    }

    private static Matrix3x2 CreateTextLayoutTransform(CadRectD bounds)
    {
        return Matrix3x2.CreateScale(1.0f, -1.0f) *
               Matrix3x2.CreateTranslation(0.0f, (float)(bounds.MinY + bounds.MaxY));
    }

    private static RawRectF ToRawRect(CadRectD bounds)
    {
        return new RawRectF((float)bounds.MinX, (float)bounds.MinY, (float)bounds.MaxX, (float)bounds.MaxY);
    }

    private static Vector2 ToVector2(CadPointD point) => new((float)point.X, (float)point.Y);
}
