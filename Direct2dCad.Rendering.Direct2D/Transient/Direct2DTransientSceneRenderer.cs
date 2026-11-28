using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Transient;
using Vortice;
using Vortice.Direct2D1;

namespace Direct2dCad.Rendering.Direct2D.Transient;

internal sealed class Direct2DTransientSceneRenderer(
    Direct2DTransientRenderer primitives,
    Direct2DTransientImageCache imageCache,
    Direct2DTransientPathCache pathCache,
    Direct2DTransientGroupCommandListCache groupCommandListCache) : IDisposable
{
    public long EstimatedImageBytes => imageCache.EstimatedBytes;
    public long EstimatedCommandListBytes => groupCommandListCache.EstimatedBytes;

    public bool PrepareCache(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? scene,
        CadRenderOptions options,
        Action<CadTransientEntityReference, CadRenderOptions> drawEntityReference,
        Action<CadTransientBlockReference, CadRenderOptions> drawBlockReference,
        bool buildStep)
    {
        pathCache.Prepare(scene);
        return groupCommandListCache.Prepare(
            context,
            document,
            viewport,
            scene,
            options,
            drawEntityReference,
            drawBlockReference,
            buildStep);
    }

    public void ApplyChanges(CadDocumentChangeSet changes) =>
        groupCommandListCache.ApplyChanges(changes);

    public void Draw(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? scene,
        CadRenderOptions options,
        Action<CadTransientOleObject> drawOle,
        Action<CadTransientEntityReference> drawEntityReference,
        Action<CadTransientBlockReference> drawBlockReference,
        Func<CadTransientGroup, bool>? skipGroup = null)
    {
        if (scene is null || scene.IsEmpty)
        {
            if (scene is not null)
                imageCache.Reconcile(scene);
            else
                imageCache.Clear();
            return;
        }

        imageCache.Reconcile(scene);
        // Composite paths are drawn from geometry made for the scene. Preparation makes it too, but returns before
        // reaching the preview while geometry or detail levels are pending, over budget, or in a layout without
        // an active viewport, so the preview's composite paths were missing then. Cheap once made.
        pathCache.Prepare(scene);
        DrawItems(
            context,
            document,
            viewport,
            scene.Items,
            options,
            drawOle,
            drawEntityReference,
            drawBlockReference,
            skipGroup);
    }

    private void DrawItems(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        IReadOnlyList<CadTransientItem> items,
        CadRenderOptions options,
        Action<CadTransientOleObject> drawOle,
        Action<CadTransientEntityReference> drawEntityReference,
        Action<CadTransientBlockReference> drawBlockReference,
        Func<CadTransientGroup, bool>? skipGroup)
    {
        foreach (var item in items)
        {
            switch (item)
            {
                case CadTransientGroup group when skipGroup?.Invoke(group) == true:
                    break;
                case CadTransientGroup group:
                    DrawGroup(
                        context,
                        document,
                        viewport,
                        group,
                        options,
                        drawOle,
                        drawEntityReference,
                        drawBlockReference,
                        skipGroup);
                    break;
                case CadTransientLine line:
                    primitives.DrawLine(context, viewport, line.Start, line.End, line.Style);
                    break;
                case CadTransientInfiniteCross infiniteCross:
                    DrawInfiniteCross(context, viewport, infiniteCross);
                    break;
                case CadTransientCircle circle when circle.Radius > 0:
                    primitives.DrawCircle(
                        context,
                        viewport,
                        circle.Center,
                        circle.Radius,
                        circle.Style,
                        options.IsLevelOfDetailEnabled);
                    break;
                case CadTransientEllipse ellipse when ellipse.RadiusX > 0 && ellipse.RadiusY > 0:
                    primitives.DrawEllipse(
                        context,
                        viewport,
                        ellipse.Center,
                        ellipse.RadiusX,
                        ellipse.RadiusY,
                        ellipse.Style,
                        options.IsLevelOfDetailEnabled,
                        ellipse.RotationRadians);
                    break;
                case CadTransientEllipseArc arc when arc.RadiusX > 0 && arc.RadiusY > 0 &&
                                                     Math.Abs(arc.SweepAngleRadians) > double.Epsilon:
                    primitives.DrawEllipseArc(
                        context,
                        viewport,
                        arc.Center,
                        arc.RadiusX,
                        arc.RadiusY,
                        arc.StartAngleRadians,
                        arc.SweepAngleRadians,
                        arc.Style,
                        arc.RotationRadians);
                    break;
                case CadTransientArc arc when arc.Radius > 0 && Math.Abs(arc.SweepAngleRadians) > double.Epsilon:
                    primitives.DrawArc(context, viewport, arc.Center, arc.Radius, arc.StartAngleRadians, arc.SweepAngleRadians, arc.Style);
                    break;
                case CadTransientPolyline polyline when polyline.Points.Count >= 2:
                    primitives.DrawPolyline(
                        context,
                        viewport,
                        polyline.Points,
                        polyline.Closed,
                        polyline.Style,
                        options.IsLevelOfDetailEnabled);
                    break;
                case CadTransientSpline spline when spline.NurbsGeometry is not null || spline.FitPoints.Count >= 2:
                    primitives.DrawSpline(
                        context,
                        viewport,
                        spline.Geometry,
                        spline.Style,
                        options.IsLevelOfDetailEnabled);
                    break;
                case CadTransientCompositePath path when pathCache.Get(path) is { } geometry:
                    primitives.DrawCompositePath(context, viewport, path, geometry, options.IsLevelOfDetailEnabled);
                    break;
                case CadTransientRectangle rectangle when !rectangle.Bounds.IsEmpty:
                    primitives.DrawRectangle(
                        context,
                        viewport,
                        rectangle.Bounds,
                        rectangle.Style,
                        rectangle.CornerRadiusX,
                        rectangle.CornerRadiusY,
                        options.IsLevelOfDetailEnabled);
                    break;
                case CadTransientImage image when !image.Bounds.IsEmpty:
                    DrawImage(context, image);
                    break;
                case CadTransientOleObject ole when !ole.Bounds.IsEmpty:
                    drawOle(ole);
                    break;
                case CadTransientText text when !string.IsNullOrEmpty(text.Text) && text.Height > 0 && !text.Bounds.IsEmpty:
                    primitives.DrawText(
                        context,
                        document,
                        viewport,
                        text.Text,
                        text.Position,
                        text.Height,
                        text.Bounds,
                        text.Style,
                        text.IsInverted,
                        options.BackgroundColorOverride ?? document.ViewSettings.BackgroundColor,
                        text.InvertedMarginFactor,
                        text.TextStyleId,
                        text.RotationRadians,
                        text.TextFormat);
                    break;
                case CadTransientShapeText text when text.Height > 0:
                    primitives.DrawShapeText(
                        context,
                        viewport,
                        text.Text,
                        text.Position,
                        text.Height,
                        text.RotationRadians,
                        text.WidthFactor,
                        text.CharacterSpacingFactor,
                        text.ObliqueAngleRadians,
                        text.Style,
                        text.IsInverted,
                        options.BackgroundColorOverride ?? document.ViewSettings.BackgroundColor,
                        text.InvertedMarginFactor,
                        text.ShapeFontId);
                    break;
                case CadTransientEntityReference reference:
                    drawEntityReference(reference);
                    break;
                case CadTransientBlockReference reference:
                    drawBlockReference(reference);
                    break;
            }
        }
    }

    private void DrawInfiniteCross(
        ID2D1DeviceContext context,
        CadViewport viewport,
        CadTransientInfiniteCross infiniteCross)
    {
        var bounds = viewport.VisibleWorldBounds;
        if (bounds.IsEmpty)
            return;

        // Also what the screen shows through the transform the cross is drawn with: a rotated layout viewport
        // turns model space, which its (unrotated) model viewport's bounds do not cover, and cut the cross short.
        if (Direct2DCoordinateSystem.Current(context).TryInvert(out var screenToWorld))
        {
            var minX = bounds.MinX;
            var minY = bounds.MinY;
            var maxX = bounds.MaxX;
            var maxY = bounds.MaxY;
            foreach (var corner in (ReadOnlySpan<CadPointD>)
                     [
                         new(0, 0), new(viewport.ViewWidth, 0),
                         new(0, viewport.ViewHeight), new(viewport.ViewWidth, viewport.ViewHeight)
                     ])
            {
                var world = screenToWorld.TransformPoint(corner);
                minX = Math.Min(minX, world.X);
                minY = Math.Min(minY, world.Y);
                maxX = Math.Max(maxX, world.X);
                maxY = Math.Max(maxY, world.Y);
            }
            bounds = CadRectD.FromLTRB(minX, minY, maxX, maxY);
        }

        primitives.DrawLine(
            context,
            viewport,
            new CadPointD(bounds.MinX, infiniteCross.Center.Y),
            new CadPointD(bounds.MaxX, infiniteCross.Center.Y),
            infiniteCross.Style);
        primitives.DrawLine(
            context,
            viewport,
            new CadPointD(infiniteCross.Center.X, bounds.MinY),
            new CadPointD(infiniteCross.Center.X, bounds.MaxY),
            infiniteCross.Style);
    }

    private void DrawGroup(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadTransientGroup group,
        CadRenderOptions options,
        Action<CadTransientOleObject> drawOle,
        Action<CadTransientEntityReference> drawEntityReference,
        Action<CadTransientBlockReference> drawBlockReference,
        Func<CadTransientGroup, bool>? skipGroup)
    {
        if (groupCommandListCache.TryDraw(context, document, viewport, group, options))
            return;

        using var coordinates = Direct2DCoordinateSystem.Push(context, group.Transform);
        DrawItems(
            context,
            document,
            viewport,
            group.Items,
            options,
            drawOle,
            drawEntityReference,
            drawBlockReference,
            skipGroup);
    }

    public void Clear()
    {
        pathCache.Clear();
        imageCache.Clear();
        groupCommandListCache.Clear();
    }

    /// <summary>
    /// Releases the preview's group recordings, which it can be drawn without, and keeps its images and paths:
    /// those hold only the current preview and would be made again for the next frame.
    /// </summary>
    public void ReleaseRecordings() => groupCommandListCache.Clear();

    public void Dispose()
    {
        pathCache.Dispose();
        imageCache.Dispose();
        groupCommandListCache.Dispose();
    }

    private void DrawImage(ID2D1DeviceContext context, CadTransientImage image)
    {
        var bitmap = imageCache.GetOrCreate(context, image);
        if (bitmap is null)
            return;

        var origin = Direct2DTransientRenderer.LocalOrigin(image.Bounds.Center);
        using var coordinates = Direct2DCoordinateSystem.PushOrigin(context, origin);
        var bounds = image.Bounds.Translate(new(-origin.X, -origin.Y));
        using var rotation = Direct2DCoordinateSystem.Push(context, CadMatrixD.CreateRotation(image.RotationRadians, bounds.Center));
        context.DrawBitmap(
            bitmap,
            new RawRectF(
                (float)bounds.MinX,
                (float)bounds.MinY,
                (float)bounds.MaxX,
                (float)bounds.MaxY),
            ToOpacity(image.Opacity),
            InterpolationMode.Linear,
            null,
            null);
    }

    private static float ToOpacity(double opacity)
    {
        return double.IsFinite(opacity) ? (float)Math.Clamp(opacity, 0.0, 1.0) : 1.0f;
    }
}
