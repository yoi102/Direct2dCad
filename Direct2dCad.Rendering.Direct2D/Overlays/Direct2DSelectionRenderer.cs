using System.Numerics;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Entities;
using Direct2dCad.Rendering.Direct2D.Ole;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Direct2D.Scene;
using Direct2dCad.Rendering.Direct2D.Transient;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;
using Vortice.Direct2D1;

namespace Direct2dCad.Rendering.Direct2D.Overlays;

internal sealed class Direct2DSelectionRenderer(
    Direct2DResourceCache resourceCache,
    Direct2DEntityRenderer entityRenderer,
    Direct2DOleRenderer oleRenderer,
    Direct2DTransientRenderer transientRenderer,
    Direct2DStyleResourceCache styleResources,
    Direct2DHandleRenderer handleRenderer,
    Direct2DEntityOrderCache entityOrderCache,
    Direct2DRenderStatisticsCollector statistics)
{
    private const byte SelectedSolidFillMaximumAlpha = 64;
    private const int MaximumExpandedBlockInstances = 1_000_000;
    private readonly HashSet<BlockId> _visitedBlocks = [];
    private int _remainingBlockExpansions = MaximumExpandedBlockInstances;

    public void Draw(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadHandleScene? scene,
        CadRenderOptions options)
    {
        if (scene is not null)
            DrawNonSelectionItems(context, viewport, scene.NonSelectionItems, options);
    }

    internal void DrawInlineSelectionReference(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadSelectionEntityReference reference,
        CadRenderOptions options,
        bool cullToViewport = true)
    {
        _visitedBlocks.Clear();
        _remainingBlockExpansions = MaximumExpandedBlockInstances;
        CadRectD? renderWorldBounds = !cullToViewport ? null : options.DirtyWorldBounds is { IsEmpty: false } dirty
            ? dirty : viewport.VisibleWorldBounds;
        DrawSelectionReference(
            context,
            document,
            viewport,
            reference,
            renderWorldBounds,
            options,
            _visitedBlocks);
    }

    private void DrawNonSelectionItems(
        ID2D1DeviceContext context,
        CadViewport viewport,
        IReadOnlyList<CadHandleItem> items,
        CadRenderOptions options)
    {
        foreach (var item in items)
        {
            switch (item)
            {
                case CadControlPolygonGuide guide when options.DrawGripHandles:
                    transientRenderer.DrawPolyline(
                        context, viewport, guide.Points, guide.Closed,
                        ToTransientStyle(guide.Style) with { LinePattern = CadTransientLinePattern.Dash },
                        options.IsLevelOfDetailEnabled);
                    break;
                case CadGripHandle grip when options.DrawGripHandles && IsGripVisible(context, viewport, grip):
                    handleRenderer.DrawGrip(context, resourceCache.Factory, viewport, grip);
                    break;
                case CadRotationHandleGuide guide when options.DrawGripHandles:
                    transientRenderer.DrawLine(
                        context,
                        viewport,
                        guide.Start,
                        guide.End,
                        ToTransientStyle(guide.Style));
                    break;
            }
        }
    }

    private void DrawSelectionReference(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadSelectionEntityReference reference,
        CadRectD? dirtyWorldBounds,
        CadRenderOptions options,
        HashSet<BlockId> visitedBlocks)
    {
        if (!document.TryGetEntity(reference.EntityId, out var entity) ||
            entity is null ||
            entity.IsErased ||
            !entity.IsVisible ||
            options.HiddenEntityIds.Contains(entity.Id) ||
            !document.TryGetLayer(entity.LayerId, out var layer) ||
            layer is not { IsVisible: true, IsFrozen: false })
            return;

        DrawSelectionEntity(
            context,
            document,
            viewport,
            entity,
            reference.Offset,
            reference.Style,
            dirtyWorldBounds,
            options,
            visitedBlocks,
            containingBlockStyle: null,
            modelStrokeWidthOverride: null,
            Direct2DBlockStrokeTransform.Identity);
    }


    private void DrawSelectionEntity(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadEntity entity,
        CadVectorD offset,
        CadHandleStyle selectionStyle,
        CadRectD? dirtyWorldBounds,
        CadRenderOptions options,
        HashSet<BlockId> visitedBlocks,
        Direct2DBlockRenderStyle? containingBlockStyle,
        float? modelStrokeWidthOverride,
        Direct2DBlockStrokeTransform blockStroke,
        Direct2DLineTypeOverride? lineTypeOverride = null)
    {
        resourceCache.TryGetEntityResources(entity.Id, out var resources);
        float? entityModelStrokeWidth = UsesStrokeWidth(entity) && resources is not null
            ? modelStrokeWidthOverride ?? resources.StrokeWidth
            : null;
        // Inline selection replaces the normal entity draw. Preserve the entity's
        // resolved line weight while keeping the configured highlight width as a minimum.
        var selectionStrokeWidth = ResolveSelectionStrokeWidth(
            selectionStyle,
            entityModelStrokeWidth,
            viewport,
            options);
        // A child of a selected block is drawn under the reference transform, which its highlight must not grow with.
        if (blockStroke != Direct2DBlockStrokeTransform.Identity)
            selectionStrokeWidth = (float)(selectionStrokeWidth / (entity is CadLine line
                ? blockStroke.LineScale(line.End.X - line.Start.X, line.End.Y - line.Start.Y)
                : blockStroke.UniformScale));
        if (entity is not CadBlockReference &&
            !IntersectsRenderBounds(
                entity.Bounds,
                offset,
                viewport,
                dirtyWorldBounds,
                selectionStrokeWidth))
        {
            return;
        }

        statistics.RecordSelectionEntity();

        var localEntity = resources?.LocalEntity ?? Direct2DLocalGeometry.Resolve(entity, out _);
        var origin = resources?.GeometryOrigin ?? (ReferenceEquals(entity, localEntity) ? default : entity.Bounds.Center);
        using var localCoordinates = Direct2DCoordinateSystem.PushOrigin(context, origin + offset);
        entity = localEntity;
        offset = CadVectorD.Zero;

        var detail = Direct2DEntityLevelOfDetail.ResolveSelection(
            entity,
            context.Transform,
            options,
            selectionStrokeWidth);
        if (detail == Direct2DEntityRenderDetail.Skip)
            return;
        if (detail == Direct2DEntityRenderDetail.Simplified &&
            entity is not (CadEllipse or CadEllipseArc or CadRectangle))
        {
            var brush = styleResources.GetBrush(context, selectionStyle.StrokeColor);
            var bounds = entity.Bounds.Translate(offset);
            Direct2DEntityRenderer.DrawRectangularProxy(
                context,
                bounds,
                brush,
                transformScaleMultiplier: options.TransformScaleMultiplier,
                strokeWidth: selectionStrokeWidth);
            return;
        }

        if (entity is CadBlockReference blockReference)
        {
            DrawBlockReferenceSelection(
                context,
                document,
                viewport,
                blockReference,
                offset,
                selectionStyle,
                options,
                visitedBlocks,
                containingBlockStyle,
                blockStroke);
            return;
        }

        if (!Direct2DEntityRenderer.TryGetGeometryRotation(entity, offset, out var rotation))
        {
            DrawSelectionGeometry(context, document, viewport, entity, resources, offset,
                selectionStyle, selectionStrokeWidth, options, lineTypeOverride);
            return;
        }

        var previousTransform = context.Transform;
        context.Transform = rotation * previousTransform;
        try
        {
            DrawSelectionGeometry(context, document, viewport, entity, resources, offset,
                selectionStyle, selectionStrokeWidth, options, lineTypeOverride);
        }
        finally
        {
            context.Transform = previousTransform;
        }
    }

    private void DrawSelectionGeometry(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadEntity entity,
        Direct2DResourceCache.EntityResourceBucket? resources,
        CadVectorD offset,
        CadHandleStyle selectionStyle,
        float selectionStrokeWidth,
        CadRenderOptions options,
        Direct2DLineTypeOverride? lineTypeOverride)
    {
        var style = WithResolvedStrokeWidth(
            ToTransientStyle(selectionStyle, resources, lineTypeOverride),
            selectionStrokeWidth,
            viewport);
        if (TryDrawCachedGeometry(
                context,
                entity,
                resources,
                viewport,
                offset,
                style,
                options,
                lineTypeOverride))
            return;

        switch (entity)
        {
            case CadLine line:
                transientRenderer.DrawLine(context, viewport, line.Start + offset, line.End + offset, style);
                break;
            case CadCircle circle:
                transientRenderer.DrawCircle(
                    context,
                    viewport,
                    circle.Center + offset,
                    circle.Radius,
                    style,
                    options.IsLevelOfDetailEnabled);
                break;
            case CadEllipse ellipse:
                transientRenderer.DrawEllipse(
                    context,
                    viewport,
                    ellipse.Center + offset,
                    ellipse.RadiusX,
                    ellipse.RadiusY,
                    style,
                    options.IsLevelOfDetailEnabled);
                break;
            case CadEllipseArc arc:
                transientRenderer.DrawEllipseArc(
                    context,
                    viewport,
                    arc.Center + offset,
                    arc.RadiusX,
                    arc.RadiusY,
                    arc.StartAngleRadians,
                    arc.SweepAngleRadians,
                    style);
                break;
            case CadRectangle rectangle:
                transientRenderer.DrawRectangle(
                    context,
                    viewport,
                    rectangle.FrameBounds.Translate(offset),
                    style,
                    rectangle.CornerRadiusX,
                    rectangle.CornerRadiusY,
                    options.IsLevelOfDetailEnabled);
                break;
            case CadArc arc:
                transientRenderer.DrawArc(
                    context,
                    viewport,
                    arc.Center + offset,
                    arc.Radius,
                    arc.StartAngleRadians,
                    arc.SweepAngleRadians,
                    style);
                break;
            case CadPolyline polyline:
                DrawTranslatedPolyline(
                    context,
                    viewport,
                    polyline,
                    offset,
                    style,
                    options.IsLevelOfDetailEnabled);
                break;
            case CadSpline spline:
                DrawTranslatedSpline(
                    context,
                    viewport,
                    spline,
                    offset,
                    style,
                    options.IsLevelOfDetailEnabled);
                break;
            case CadRegion region:
                transientRenderer.DrawRegion(context, viewport, region, offset, style, options.IsLevelOfDetailEnabled);
                break;
            case CadCompositePath path:
                DrawTranslatedCompositePath(
                    context,
                    viewport,
                    path,
                    offset,
                    style,
                    options.IsLevelOfDetailEnabled);
                break;
            case CadShapeText text:
                transientRenderer.DrawShapeText(
                    context,
                    viewport,
                    text.Text,
                    text.Position + offset,
                    text.Height,
                    text.RotationRadians,
                    text.WidthFactor,
                    text.CharacterSpacingFactor,
                    text.ObliqueAngleRadians,
                    style,
                    text.IsInverted,
                    options.BackgroundColorOverride ?? document.ViewSettings.BackgroundColor,
                    text.InvertedMarginFactor,
                    text.ShapeFontId);
                break;
            case CadText text:
                transientRenderer.DrawText(
                    context,
                    document,
                    viewport,
                    text.Text,
                    text.Position + offset,
                    text.Height,
                    text.TextBounds.Translate(offset),
                    style,
                    text.IsInverted,
                    options.BackgroundColorOverride ?? document.ViewSettings.BackgroundColor,
                    text.InvertedMarginFactor,
                    text.TextStyleId,
                    text.RotationRadians,
                    textFormat: null);
                break;
            case CadImage image:
                DrawSelectedImage(
                    context,
                    document,
                    viewport,
                    image,
                    resources,
                    offset,
                    style,
                    options);
                break;
            case CadOleObject ole:
                DrawSelectedOle(
                    context,
                    document,
                    viewport,
                    ole,
                    offset,
                    style,
                    options);
                break;
            default:
                transientRenderer.DrawRectangle(
                    context,
                    viewport,
                    entity.Bounds.Translate(offset),
                    style,
                    isLevelOfDetailEnabled: options.IsLevelOfDetailEnabled);
                break;
        }
    }

    private void DrawTranslatedPolyline(
        ID2D1DeviceContext context,
        CadViewport viewport,
        CadPolyline polyline,
        CadVectorD offset,
        CadTransientStyle style,
        bool isLevelOfDetailEnabled)
    {
        using var translation = Direct2DCoordinateSystem.Push(context, CadMatrixD.CreateTranslation(offset));
        transientRenderer.DrawPolyline(
            context,
            viewport,
            polyline.Points,
            polyline.Closed,
            style,
            isLevelOfDetailEnabled);
    }

    private void DrawTranslatedSpline(
        ID2D1DeviceContext context,
        CadViewport viewport,
        CadSpline spline,
        CadVectorD offset,
        CadTransientStyle style,
        bool isLevelOfDetailEnabled)
    {
        using var translation = Direct2DCoordinateSystem.Push(context, CadMatrixD.CreateTranslation(offset));
        transientRenderer.DrawSpline(
            context,
            viewport,
            spline.Geometry,
            style,
            isLevelOfDetailEnabled);
    }

    private void DrawTranslatedCompositePath(
        ID2D1DeviceContext context,
        CadViewport viewport,
        CadCompositePath path,
        CadVectorD offset,
        CadTransientStyle style,
        bool isLevelOfDetailEnabled)
    {
        using var translation = Direct2DCoordinateSystem.Push(context, CadMatrixD.CreateTranslation(offset));
        transientRenderer.DrawPolyline(
            context,
            viewport,
            path.EnumerateFlattenedPoints(96, 24).ToArray(),
            path.Closed,
            style,
            isLevelOfDetailEnabled);
    }

    private void DrawBlockReferenceSelection(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadBlockReference reference,
        CadVectorD offset,
        CadHandleStyle selectionStyle,
        CadRenderOptions options,
        HashSet<BlockId> visitedBlocks,
        Direct2DBlockRenderStyle? parentStyle,
        Direct2DBlockStrokeTransform blockStroke)
    {
        var referenceState = Direct2DBlockReferenceRenderState.From(reference) with
        {
            Position = reference.Position + offset
        };
        if (_remainingBlockExpansions <= 0 ||
            !document.TryGetBlock(reference.DefinitionBlockId, out var definition) ||
            definition is null ||
            !Direct2DBlockReferenceStyleResolver.TryResolve(
                document,
                referenceState,
                parentStyle,
                out var referenceStyle) ||
            !visitedBlocks.Add(reference.DefinitionBlockId))
        {
            return;
        }

        _remainingBlockExpansions--;

        using var coordinates = Direct2DCoordinateSystem.Push(context,
            Direct2DBlockReferenceRenderer.CreateWorldTransform(definition.BasePoint, referenceState.Position,
                reference.RotationRadians, reference.ScaleX, reference.ScaleY));
        blockStroke = blockStroke.Append(reference.ScaleX, reference.ScaleY, reference.RotationRadians);
        try
        {
            foreach (var child in entityOrderCache.GetOrderedEntities(
                         document,
                         reference.DefinitionBlockId))
            {
                if (!Direct2DBlockReferenceStyleResolver.IsVisible(
                        document,
                        child,
                        referenceStyle,
                        options))
                {
                    continue;
                }

                var childStroke = Direct2DBlockReferenceStyleResolver.ResolveChildStroke(
                    document,
                    child,
                    referenceStyle);

                DrawSelectionEntity(
                    context,
                    document,
                    viewport,
                    child,
                    CadVectorD.Zero,
                    selectionStyle,
                    dirtyWorldBounds: null,
                    options,
                    visitedBlocks,
                    containingBlockStyle: referenceStyle,
                    modelStrokeWidthOverride: childStroke.StrokeWidth,
                    blockStroke,
                    childStroke.LineType);
            }
        }
        finally
        {
            visitedBlocks.Remove(reference.DefinitionBlockId);
        }
    }

    private bool TryDrawCachedGeometry(
        ID2D1DeviceContext context,
        CadEntity entity,
        Direct2DResourceCache.EntityResourceBucket? resources,
        CadViewport viewport,
        CadVectorD offset,
        CadTransientStyle style,
        CadRenderOptions options,
        Direct2DLineTypeOverride? lineTypeOverride)
    {
        // CadText is rendered through DirectWrite, not through the optional entity geometry.
        // Keep it on the text path even if a resource bucket happens to contain geometry.
        if (entity is CadText or CadShapeText { IsInverted: true })
            return false;

        if (resources?.Geometry is null)
            return false;

        var geometry = Direct2DEntityLevelOfDetail.ResolveGeometry(
            entity,
            resources,
            context.Transform,
            options);
        if (geometry is null)
            return false;

        var brush = styleResources.GetBrush(context, style.StrokeColor);
        var geometrySimplified = !ReferenceEquals(geometry, resources.Geometry);
        var useLevelOfDetailStrokeStyle = geometrySimplified ||
                                          Direct2DEntityLevelOfDetail.ShouldSimplifyStrokeStyle(
                                              entity,
                                              context.Transform,
                                              options);
        // LOD may simplify explicit cap/join details, but it must not turn a
        // layer-defined/custom dash pattern into a solid line. A line type comes
        // before the entity's own dash style and keeps its caps and join. The
        // normal entity renderer follows the same rules.
        var strokeWidth = styleResources.ResolveStrokeWidth(style, viewport);
        var hasGraphicLineType = Direct2DLineTypeOverride.HasLineType(lineTypeOverride, resources);
        var strokeStyle = hasGraphicLineType &&
                          Direct2DLineTypeOverride.Resolve(lineTypeOverride, resources) is { } lineType
            ? styleResources.GetLineTypeStrokeStyle(resourceCache.Factory, lineType, strokeWidth, entity.StrokeStyle)
            : useLevelOfDetailStrokeStyle
                ? styleResources.GetLevelOfDetailStrokeStyle(
                    resourceCache.Factory,
                    entity.StrokeStyle)
                : resources.StrokeStyle ??
                  styleResources.GetStrokeStyle(resourceCache.Factory, style, viewport);
        var strokeStyleKey = useLevelOfDetailStrokeStyle
            ? Direct2DStrokeRealizationStyleKey.ForLevelOfDetail(entity.StrokeStyle)
            : Direct2DStrokeRealizationStyleKey.ForEntity(entity.StrokeStyle);
        var strokeWidthChangesWithScale = style.KeepStrokeWidthScreenConstant ||
                                          Math.Abs(strokeWidth - style.StrokeWidth) >
                                          Math.Max(1e-6, Math.Abs(style.StrokeWidth) * 1e-5);
        var canUseStrokeRealization = options.EnableGeometryRealizations &&
            !hasGraphicLineType &&
            !(entity is CadPolyline { Points.Count: >= Direct2DVisiblePolylineStroke.MinimumPointCount } && strokeWidthChangesWithScale);
        var fillBounds = entity switch
        {
            CadRectangle rectangle => rectangle.FrameBounds,
            CadEllipse ellipse => CadRectD.FromCenter(ellipse.Center, ellipse.RadiusX * 2, ellipse.RadiusY * 2),
            _ => entity.Bounds
        };
        if (offset == CadVectorD.Zero)
        {
            DrawCachedFill(context, entity, resources, geometry, fillBounds, style, viewport, options);
            if (!hasGraphicLineType &&
                Direct2DVisiblePolylineStroke.TryDraw(context, resourceCache.Factory, entity,
                    geometry, resources, viewport, brush, strokeWidth, strokeStyle, lineTypeOverride,
                    styleResources.IsRecordingCommandList))
                return true;
            if (!canUseStrokeRealization ||
                !resourceCache.TryDrawStrokedGeometry(
                    context,
                    entity,
                    resources,
                    geometry,
                    brush,
                    strokeWidth,
                    strokeStyle,
                    strokeStyleKey,
                    strokeWidthChangesWithScale))
            {
                context.DrawGeometry(geometry, brush, strokeWidth, strokeStyle);
            }
            return true;
        }

        using var translation = Direct2DCoordinateSystem.Push(context, CadMatrixD.CreateTranslation(offset));
        DrawCachedFill(context, entity, resources, geometry, fillBounds, style, viewport, options);
        if (!canUseStrokeRealization ||
            !resourceCache.TryDrawStrokedGeometry(
                context,
                entity,
                resources,
                geometry,
                brush,
                strokeWidth,
                strokeStyle,
                strokeStyleKey,
                strokeWidthChangesWithScale))
        {
            context.DrawGeometry(geometry, brush, strokeWidth, strokeStyle);
        }
        return true;
    }

    private void DrawCachedFill(
        ID2D1DeviceContext context,
        CadEntity entity,
        Direct2DResourceCache.EntityResourceBucket resources,
        ID2D1Geometry geometry,
        CadRectD bounds,
        CadTransientStyle style,
        CadViewport viewport,
        CadRenderOptions options)
    {
        if (style.FillColor is { IsTransparent: false } fillColor)
        {
            var fillBrush = styleResources.GetBrush(context, fillColor);
            if (!options.EnableGeometryRealizations ||
                !resourceCache.TryDrawFilledGeometry(
                    context,
                    entity,
                    resources,
                    geometry,
                    fillBrush))
            {
                context.FillGeometry(geometry, fillBrush);
            }
        }

        if (style.HatchFill is not { ForegroundColor.IsTransparent: false } hatchFill || bounds.IsEmpty)
            return;

        var hatchBrush = styleResources.GetBrush(context, hatchFill.ForegroundColor);
        Direct2DHatchRenderer.Draw(
            context,
            geometry,
            bounds,
            hatchFill,
            hatchBrush,
            viewport,
            options.IsLevelOfDetailEnabled,
            options.TransformScaleMultiplier,
            resourceCache.HatchTiles,
            statistics,
            allowDeviceSpaceLines: styleResources.CanStrokeInDeviceSpace,
            viewMarginPixels: styleResources.ViewMarginPixels);
    }

    private void DrawImageFrame(
        ID2D1DeviceContext context,
        CadViewport viewport,
        CadImage image,
        CadVectorD offset,
        CadTransientStyle style)
    {
        var bounds = image.FrameBounds.Translate(offset);
        var previousTransform = context.Transform;
        context.Transform = Matrix3x2.CreateRotation(
            (float)image.RotationRadians,
            new Vector2((float)bounds.Center.X, (float)bounds.Center.Y)) * previousTransform;
        try
        {
            transientRenderer.DrawRectangle(context, viewport, bounds, style);
        }
        finally
        {
            context.Transform = previousTransform;
        }
    }

    private void DrawSelectedImage(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadImage image,
        Direct2DResourceCache.EntityResourceBucket? resources,
        CadVectorD offset,
        CadTransientStyle style,
        CadRenderOptions options)
    {
        if (resources is not null)
        {
            using var translation = Direct2DCoordinateSystem.Push(context, CadMatrixD.CreateTranslation(offset));
            entityRenderer.Draw(
                context,
                document,
                image,
                resources,
                viewport,
                options);
        }

        DrawImageFrame(context, viewport, image, offset, style);
    }

    private void DrawSelectedOle(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadOleObject ole,
        CadVectorD offset,
        CadTransientStyle style,
        CadRenderOptions options)
    {
        using var translation = Direct2DCoordinateSystem.Push(context, CadMatrixD.CreateTranslation(offset));
        oleRenderer.DrawEntity(context, document, ole, viewport, options);
        transientRenderer.DrawRectangle(
            context,
            viewport,
            ole.Bounds.Translate(offset),
            style,
            isLevelOfDetailEnabled: options.IsLevelOfDetailEnabled);
    }

    private static bool IsGripVisible(ID2D1DeviceContext context, CadViewport viewport, CadGripHandle grip)
    {
        var margin = Math.Max(grip.Style.Size, grip.Style.StrokeWidth) + 8.0;
        bool OnScreen(CadPointD screen) =>
            screen.X >= -margin &&
            screen.Y >= -margin &&
            screen.X <= viewport.ViewWidth + margin &&
            screen.Y <= viewport.ViewHeight + margin;

        // Also through the transform the grip is drawn with: a rotated layout viewport turns model space, which
        // its (unrotated) model viewport does not, and grips near its edges were dropped.
        return OnScreen(viewport.WorldToScreen(grip.Position)) ||
               OnScreen(Direct2DCoordinateSystem.Current(context).TransformPoint(grip.Position));
    }

    private static bool IntersectsRenderBounds(
        CadRectD bounds,
        CadVectorD offset,
        CadViewport viewport,
        CadRectD? dirtyWorldBounds,
        double strokeWidth)
    {
        var entityBounds = bounds.Translate(offset);
        if (entityBounds.IsEmpty)
            return true;

        if (dirtyWorldBounds is not { IsEmpty: false } renderBounds)
            return true;

        var zoom = Math.Max(viewport.Zoom, double.Epsilon);
        var strokePadding = Math.Max(0.0, strokeWidth) * 5.0 + 8.0 / zoom;
        var padding = Math.Max(32.0 / zoom, strokePadding);
        return entityBounds.Intersects(renderBounds.Inflate(padding));
    }

    internal static float ResolveSelectionStrokeWidth(
        CadHandleStyle selectionStyle,
        float? entityModelStrokeWidth,
        CadViewport viewport,
        CadRenderOptions options)
    {
        var zoom = Math.Max((float)viewport.Zoom, float.Epsilon);
        var selectionWidth = double.IsFinite(selectionStyle.StrokeWidth)
            ? Math.Max((float)selectionStyle.StrokeWidth, 0.1f)
            : 0.1f;
        var resolvedSelectionWidth = selectionStyle.KeepSizeScreenConstant
            ? selectionWidth / zoom
            : selectionWidth;
        resolvedSelectionWidth = Math.Max(resolvedSelectionWidth, 0.5f / zoom);

        if (entityModelStrokeWidth is not { } modelWidth ||
            !float.IsFinite(modelWidth) ||
            modelWidth <= 0)
        {
            return resolvedSelectionWidth;
        }

        var resolvedEntityWidth = Direct2DEntityRenderer.ResolveStrokeWidth(
            modelWidth,
            viewport,
            options);
        return Math.Max(resolvedSelectionWidth, resolvedEntityWidth);
    }

    private static CadTransientStyle WithResolvedStrokeWidth(
        CadTransientStyle style,
        float resolvedWorldStrokeWidth,
        CadViewport viewport)
    {
        // CadTransientStyle normally stores either model or screen width. Normalize the
        // already-resolved world width back to a screen width so every transient branch
        // resolves to the same value and geometry realizations remain scale-aware.
        var zoom = Math.Max(viewport.Zoom, double.Epsilon);
        return style with
        {
            StrokeWidth = Math.Max(resolvedWorldStrokeWidth * zoom, 0.1),
            KeepStrokeWidthScreenConstant = true,
            MinimumScreenStrokeWidth = 0.0
        };
    }

    private static bool UsesStrokeWidth(CadEntity entity)
    {
        return entity is CadLine or
            CadCircle or
            CadEllipse or
            CadEllipseArc or
            CadRectangle or
            CadArc or
            CadPolyline or
            CadSpline or
            CadCompositePath or CadRegion or
            CadShapeText;
    }

    internal static double ResolveSelectionRenderPadding(
        CadHandleScene scene,
        double zoom,
        double minimumPaddingPixels = 64.0)
    {
        ArgumentNullException.ThrowIfNull(scene);

        zoom = Math.Max(zoom, double.Epsilon);
        var screenConstantPadding =
            (scene.MaximumScreenConstantSelectionStrokeWidth * 5.0 + 8.0) / zoom;
        var worldPadding =
            scene.MaximumWorldSelectionStrokeWidth * 5.0 + 8.0 / zoom;
        return Math.Max(
            Math.Max(0.0, minimumPaddingPixels) / zoom,
            Math.Max(screenConstantPadding, worldPadding));
    }

    private static CadTransientStyle ToTransientStyle(
        CadHandleStyle style)
    {
        return new CadTransientStyle(
            style.StrokeColor,
            style.StrokeWidth,
            CadTransientLinePattern.Solid,
            KeepStrokeWidthScreenConstant: style.KeepSizeScreenConstant,
            MinimumScreenStrokeWidth: 0.5);
    }

    private static CadTransientStyle ToTransientStyle(
        CadHandleStyle style,
        Direct2DResourceCache.EntityResourceBucket? resources,
        Direct2DLineTypeOverride? lineTypeOverride)
    {
        CadColor? fillColor = resources?.FillBrush is not null
            ? WithMaximumAlpha(style.StrokeColor, SelectedSolidFillMaximumAlpha)
            : null;
        var hatchFill = resources is
        {
            HatchRenderData: { } hatch,
            HatchBrush: not null
        }
            ? hatch with { ForegroundColor = style.StrokeColor }
            : null;

        CadStrokeStyle? strokeStyle = resources is { StrokeStyleDefinition: var definition } &&
                                       definition != CadStrokeStyle.Default
            ? definition
            : null;
        // Both, as the entity is drawn: the line type gives the dashes, the stroke style its caps and join
        // (Direct2DStyleResourceCache.GetStrokeStyle).
        var lineType = resources is not null
            ? Direct2DLineTypeOverride.Resolve(lineTypeOverride, resources)
            : lineTypeOverride?.LineType;

        return new CadTransientStyle(
            style.StrokeColor,
            style.StrokeWidth,
            CadTransientLinePattern.Solid,
            fillColor,
            style.KeepSizeScreenConstant,
            HatchFill: hatchFill,
            StrokeStyle: strokeStyle,
            LineType: lineType);
    }

    private static CadColor WithMaximumAlpha(CadColor color, byte maximumAlpha)
    {
        return CadColor.FromArgb(
            Math.Min(color.A, maximumAlpha),
            color.R,
            color.G,
            color.B);
    }

}
