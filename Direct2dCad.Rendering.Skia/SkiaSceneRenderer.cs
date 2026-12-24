using System.Runtime.InteropServices;
using Direct2dCad.ChangeTracking;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Data.Text;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;
using SkiaSharp;

namespace Direct2dCad.Rendering.Skia;

internal sealed class SkiaSceneRenderer : IDisposable
{
    private const double LocalOriginLimit = 8192.0;
    private const int MaxBlockDepth = 32;
    private const int MaxExpandedBlockInstances = 1_000_000;
    private const byte SelectionFillMaxAlpha = 64;

    private const int MaxCachedDashEffects = 512;
    private const int LineBatchCapacity = 1024; // 512 line segments per DrawPoints call
    private const double MinVisibleTextPixelHeight = 1.5;

    private readonly Dictionary<EntityId, CachedEntityGeometry> _geometryCache = [];
    private readonly Dictionary<EntityId, CachedImageBitmap> _imageCache = [];
    private readonly Dictionary<CadOleRenderKey, CachedOleBitmap> _oleCache = [];
    private readonly Dictionary<BlockId, CadEntity[]> _orderedEntitiesCache = [];
    private readonly Dictionary<DashCacheKey, SKPathEffect> _dashEffectCache = [];
    private readonly List<EntityId> _queryBuffer = new(256);
    private readonly HashSet<EntityId> _querySet = [];
    private readonly HashSet<BlockId> _visitedBlocks = [];
    private readonly SKPoint[] _lineBatch = new SKPoint[LineBatchCapacity];
    private int _lineBatchCount;
    private readonly SKPaint _bgPaint = new() { Style = SKPaintStyle.Fill };
    private readonly SKPaint _fillPaint = new() { Style = SKPaintStyle.Fill };
    private readonly SKPaint _strokePaint = new() { Style = SKPaintStyle.Stroke, StrokeMiter = 10f };
    private readonly SKPaint _textPaint = new() { Style = SKPaintStyle.Fill };
    private readonly SKFont _textFont = new() { Subpixel = true };
    private SKTypeface? _lastTextTypeface;
    private float _lastTextFontSize;
    private SKFontEdging _lastTextEdging;
    private SKFontMetrics _lastTextMetrics;
    private bool _strokePaintInitialized;
    private SKColor _lastStrokeColor;
    private float _lastStrokeWidth;
    private SKStrokeCap _lastStrokeCap;
    private SKStrokeJoin _lastStrokeJoin;
    private bool _lastStrokeAA;
    private SKPathEffect? _lastStrokePathEffect;
    private CadDocument? _cachedDocument;
    private CadOleRenderCallback? _oleDrawCallback;
    private CadOleReleaseCallback? _oleReleaseCallback;
    private int _remainingBlockExpansions;
    private bool _disposed;

    public long EstimatedCacheBytes { get; private set; }
    public int LastVisibleEntityCount { get; private set; }
    public int LastEntitySubmissionCount { get; private set; }
    public int LastBlockReferenceCount { get; private set; }

    public void SetOleCallbacks(CadOleRenderCallback? drawCallback, CadOleReleaseCallback? releaseCallback)
    {
        _oleDrawCallback = drawCallback;
        _oleReleaseCallback = releaseCallback;
    }

    public void InvalidateOleBitmap(EntityId entityId)
    {
        var key = CadOleRenderKey.ForEntity(entityId);
        if (_oleCache.Remove(key, out var cached))
        {
            cached.Bitmap.Dispose();
            RecalculateCacheBytes();
        }
    }

    public void RebuildAll(CadDocument document)
    {
        ClearCaches();
        _cachedDocument = document;
    }

    public void ApplyChanges(CadDocument document, CadDocumentChangeSet changes)
    {
        if (!ReferenceEquals(_cachedDocument, document))
        {
            RebuildAll(document);
            return;
        }

        if (changes.AffectsDocumentStructure || changes.AffectsLayerOrder)
            _orderedEntitiesCache.Clear();

        foreach (var change in changes.EntityChanges)
        {
            if ((change.Kind & (CadEntityChangeKind.Created | CadEntityChangeKind.Deleted |
                                CadEntityChangeKind.Layer | CadEntityChangeKind.DrawOrder)) != 0)
            {
                _orderedEntitiesCache.Clear();
            }

            if ((change.Kind & (CadEntityChangeKind.Deleted | CadEntityChangeKind.Geometry |
                                CadEntityChangeKind.Rotation | CadEntityChangeKind.EmbeddedData)) != 0)
            {
                RemoveEntityResources(change.EntityId);
            }
        }

        RecalculateCacheBytes();
    }

    public void RebuildEntity(CadDocument document, EntityId entityId)
    {
        if (!ReferenceEquals(_cachedDocument, document))
            _cachedDocument = document;
        RemoveEntityResources(entityId);
        _orderedEntitiesCache.Clear();
        RecalculateCacheBytes();
    }

    public void RemoveEntity(EntityId entityId)
    {
        RemoveEntityResources(entityId);
        _orderedEntitiesCache.Clear();
        RecalculateCacheBytes();
    }

    public void Render(
        SKCanvas canvas,
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? transientScene,
        CadHandleScene? handleScene,
        CadRenderOptions options,
        double coordinateScale,
        double? resolutionScale = null)
    {
        HashSet<EntityId>? excluded = null;
        if (handleScene is { SelectionReferenceCount: > 0 })
        {
            foreach (var sel in handleScene.SelectionReferences)
            {
                if (sel.Offset != CadVectorD.Zero)
                {
                    excluded ??= [];
                    excluded.Add(sel.EntityId);
                }
            }
        }

        RenderBaseScene(canvas, document, viewport, options, coordinateScale, resolutionScale, excluded);
        RenderOverlay(canvas, document, viewport, transientScene, handleScene, options, coordinateScale, resolutionScale, resetCounters: false);
    }

    /// <summary>
    /// Renders only the static base scene (background, grid, origin, and document entities) without transient previews
    /// or handle overlays. Suitable for caching into an offscreen GPU/raster surface.
    /// </summary>
    public void RenderBaseScene(
        SKCanvas canvas,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        double coordinateScale,
        double? resolutionScale = null,
        HashSet<EntityId>? excludedEntityIds = null)
    {
        if (!ReferenceEquals(_cachedDocument, document))
            RebuildAll(document);

        LastVisibleEntityCount = 0;
        LastEntitySubmissionCount = 0;
        LastBlockReferenceCount = 0;

        var coordScale = double.IsFinite(coordinateScale) && coordinateScale > 0 ? coordinateScale : 1.0;
        var resScale = resolutionScale is { } rs && double.IsFinite(rs) && rs > 0 ? rs : coordScale;
        var baseMatrix = canvas.TotalMatrix;

        var background = options.BackgroundColorOverride ?? document.ViewSettings.BackgroundColor;
        _bgPaint.Color = SkiaStyleResolver.ToSKColor(background);
        var bgWidth = (float)Math.Max(viewport.ViewWidth * coordScale, 1.0);
        var bgHeight = (float)Math.Max(viewport.ViewHeight * coordScale, 1.0);
        canvas.DrawRect(new SKRect(0, 0, bgWidth, bgHeight), _bgPaint);

        var activeLayout = options.ActiveLayoutId is { } layoutId &&
                           document.TryGetLayout(layoutId, out var resolvedLayout)
            ? resolvedLayout
            : null;

        canvas.Save();
        var worldMatrix = SkiaStyleResolver.ToSKMatrix(SkiaStyleResolver.ViewportTransform(viewport, coordScale));
        canvas.SetMatrix(baseMatrix.PreConcat(worldMatrix));
        try
        {
            if (activeLayout is not null)
            {
                RenderLayoutBaseScene(canvas, baseMatrix, document, viewport, activeLayout, options, coordScale, resScale, excludedEntityIds);
            }
            else
            {
                if (options.DrawGrid)
                    SkiaBackgroundRenderer.DrawGrid(canvas, baseMatrix, document, viewport, options, coordScale);
                if (options.DrawOrigin)
                    SkiaBackgroundRenderer.DrawOrigin(canvas, baseMatrix, document, viewport, options, coordScale);

                DrawOwnerEntities(canvas, document, viewport, options, blockStyle: null, blockStrokeScale: 1.0, resScale, excludedEntityIds);
            }
        }
        finally
        {
            canvas.Restore();
        }
    }

    /// <summary>
    /// Renders only the interactive overlay layer (selection highlights/drag ghosts, transient previews, and grip handles)
    /// on top of an already-drawn or cached base scene.
    /// </summary>
    public void RenderOverlay(
        SKCanvas canvas,
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? transientScene,
        CadHandleScene? handleScene,
        CadRenderOptions options,
        double coordinateScale,
        double? resolutionScale = null,
        bool resetCounters = true)
    {
        if (resetCounters)
        {
            LastVisibleEntityCount = 0;
            LastEntitySubmissionCount = 0;
            LastBlockReferenceCount = 0;
        }

        var hasSelections = handleScene is { SelectionReferenceCount: > 0 };
        var hasTransients = transientScene is { IsEmpty: false };
        var hasHandles = handleScene is { IsEmpty: false };
        if (!hasSelections && !hasTransients && !hasHandles)
            return;

        if (!ReferenceEquals(_cachedDocument, document))
            RebuildAll(document);

        var coordScale = double.IsFinite(coordinateScale) && coordinateScale > 0 ? coordinateScale : 1.0;
        var resScale = resolutionScale is { } rs && double.IsFinite(rs) && rs > 0 ? rs : coordScale;
        var baseMatrix = canvas.TotalMatrix;

        var activeLayout = options.ActiveLayoutId is { } layoutId &&
                           document.TryGetLayout(layoutId, out var resolvedLayout)
            ? resolvedLayout
            : null;

        canvas.Save();
        var worldMatrix = SkiaStyleResolver.ToSKMatrix(SkiaStyleResolver.ViewportTransform(viewport, coordScale));
        canvas.SetMatrix(baseMatrix.PreConcat(worldMatrix));
        try
        {
            if (activeLayout is not null)
            {
                RenderLayoutOverlay(canvas, baseMatrix, document, viewport, activeLayout, transientScene, handleScene, options, coordScale, resScale);
            }
            else
            {
                if (hasSelections)
                    DrawSelectionOverlayEntities(canvas, document, viewport, options, handleScene!, resScale);
                if (hasTransients)
                    DrawTransients(canvas, document, viewport, transientScene, options);
                if (hasHandles)
                    DrawHandleOverlay(canvas, viewport, handleScene, options);
            }
        }
        finally
        {
            canvas.Restore();
        }
    }

    private void RenderLayoutBaseScene(
        SKCanvas canvas,
        SKMatrix baseMatrix,
        CadDocument document,
        CadViewport paperViewport,
        CadLayout layout,
        CadRenderOptions options,
        double coordinateScale,
        double resolutionScale,
        HashSet<EntityId>? excludedEntityIds)
    {
        // Draw paper background and optional page/margin guides.
        var paperRect = ToSKRect(layout.PaperBounds);
        _bgPaint.Color = SkiaStyleResolver.ToSKColor(layout.PaperColor);
        canvas.DrawRect(paperRect, _bgPaint);

        if (options.DrawLayoutGuides)
        {
            var invZoom = 1f / Math.Max((float)paperViewport.Zoom, 1e-6f);
            ConfigureStrokePaintRaw(new SKColor(64, 64, 64, 255), invZoom, SKStrokeCap.Butt, SKStrokeJoin.Miter, options.IsAntialiasingEnabled, null);
            canvas.DrawRect(paperRect, _strokePaint);

            ConfigureStrokePaintRaw(new SKColor(115, 115, 115, 217), 0.75f * invZoom, SKStrokeCap.Butt, SKStrokeJoin.Miter, options.IsAntialiasingEnabled, null);
            canvas.DrawRect(ToSKRect(layout.PrintableBounds), _strokePaint);
        }

        // Draw model viewports inside paper space.
        foreach (var lv in layout.Viewports)
        {
            if (!lv.IsVisible)
                continue;

            var vpRect = ToSKRect(lv.Bounds);
            var isActiveViewport = options.ActiveLayoutViewportId == lv.Id;
            var modelToPaper = CreateModelToPaperTransform(lv);
            var modelViewport = CreateModelViewport(paperViewport, lv);
            var modelOptions = CreateModelViewportOptions(options, lv);

            canvas.Save();
            canvas.ClipRect(vpRect, SKClipOperation.Intersect, options.IsAntialiasingEnabled);
            try
            {
                var concat = SkiaStyleResolver.ViewportTransform(paperViewport, coordinateScale);
                canvas.SetMatrix(baseMatrix.PreConcat(SkiaStyleResolver.ToSKMatrix(modelToPaper * concat)));
                DrawOwnerEntities(
                    canvas,
                    document,
                    modelViewport,
                    modelOptions,
                    blockStyle: null,
                    blockStrokeScale: 1.0,
                    resolutionScale,
                    isActiveViewport ? excludedEntityIds : null);
            }
            finally
            {
                canvas.Restore();
            }

            if (options.DrawLayoutGuides)
            {
                ConfigureStrokePaintRaw(
                    new SKColor(51, 115, 204, 230),
                    (isActiveViewport ? 2f : 1f) / Math.Max((float)paperViewport.Zoom, 1e-6f),
                    SKStrokeCap.Butt,
                    SKStrokeJoin.Miter,
                    options.IsAntialiasingEnabled,
                    null);
                canvas.DrawRect(vpRect, _strokePaint);
            }
        }

        // Draw paper-space entities.
        var paperOptions = CreatePaperSpaceOptions(layout, options);
        DrawOwnerEntities(
            canvas,
            document,
            paperViewport,
            paperOptions,
            blockStyle: null,
            blockStrokeScale: 1.0,
            resolutionScale,
            options.ActiveLayoutViewportId is null ? excludedEntityIds : null);
    }

    private void RenderLayoutOverlay(
        SKCanvas canvas,
        SKMatrix baseMatrix,
        CadDocument document,
        CadViewport paperViewport,
        CadLayout layout,
        CadTransientScene? transientScene,
        CadHandleScene? handleScene,
        CadRenderOptions options,
        double coordinateScale,
        double resolutionScale)
    {
        if (options.ActiveLayoutViewportId is { } activeVpId)
        {
            foreach (var lv in layout.Viewports)
            {
                if (!lv.IsVisible || lv.Id != activeVpId)
                    continue;

                var vpRect = ToSKRect(lv.Bounds);
                var modelToPaper = CreateModelToPaperTransform(lv);
                var modelViewport = CreateModelViewport(paperViewport, lv);
                var modelOptions = CreateModelViewportOptions(options, lv);

                canvas.Save();
                canvas.ClipRect(vpRect, SKClipOperation.Intersect, options.IsAntialiasingEnabled);
                try
                {
                    var concat = SkiaStyleResolver.ViewportTransform(paperViewport, coordinateScale);
                    canvas.SetMatrix(baseMatrix.PreConcat(SkiaStyleResolver.ToSKMatrix(modelToPaper * concat)));
                    if (handleScene is { SelectionReferenceCount: > 0 })
                        DrawSelectionOverlayEntities(canvas, document, modelViewport, modelOptions, handleScene, resolutionScale);
                    DrawTransients(canvas, document, modelViewport, transientScene, modelOptions);
                    DrawHandleOverlay(canvas, modelViewport, handleScene, modelOptions);
                }
                finally
                {
                    canvas.Restore();
                }
                break;
            }
            return;
        }

        var paperOptions = CreatePaperSpaceOptions(layout, options);
        if (handleScene is { SelectionReferenceCount: > 0 })
            DrawSelectionOverlayEntities(canvas, document, paperViewport, paperOptions, handleScene, resolutionScale);
        DrawTransients(canvas, document, paperViewport, transientScene, paperOptions);
        DrawHandleOverlay(canvas, paperViewport, handleScene, paperOptions);
    }

    private void DrawSelectionOverlayEntities(
        SKCanvas canvas,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        CadHandleScene handleScene,
        double pixelScale)
    {
        var hasHidden = options.HiddenEntityIds.Count > 0;
        var cullBounds = options.DirtyWorldBounds is { IsEmpty: false } dirty
            ? dirty
            : viewport.VisibleWorldBounds;
        var pad = 16.0 / Math.Max(viewport.Zoom, double.Epsilon);
        var paddedCull = cullBounds.IsEmpty ? CadRectD.Empty : cullBounds.Inflate(pad);

        _visitedBlocks.Clear();
        _remainingBlockExpansions = MaxExpandedBlockInstances;

        foreach (var selection in handleScene.SelectionReferences)
        {
            if (!document.TryGetEntity(selection.EntityId, out var entity) || entity is null)
                continue;
            if (entity.IsErased || !entity.IsVisible || (hasHidden && options.HiddenEntityIds.Contains(entity.Id)))
                continue;

            var entityBounds = selection.Offset != CadVectorD.Zero
                ? entity.Bounds.Translate(selection.Offset)
                : entity.Bounds;
            if (!paddedCull.IsEmpty && !entityBounds.IsEmpty && !entityBounds.Intersects(paddedCull))
                continue;

            LastVisibleEntityCount++;
            DrawEntityWithSelection(canvas, document, entity, viewport, options, selection, blockStyle: null, blockStrokeScale: 1.0, pixelScale);
        }
    }

    private void DrawOwnerEntities(
        SKCanvas canvas,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        SkiaBlockStyle? blockStyle,
        double blockStrokeScale,
        double pixelScale,
        HashSet<EntityId>? excludedEntityIds)
    {
        var ordered = GetOrderedEntities(document, options.ActiveOwnerBlockId);
        if (ordered.Length == 0)
            return;

        var cullBounds = options.DirtyWorldBounds is { IsEmpty: false } dirty
            ? dirty
            : viewport.VisibleWorldBounds;
        var pad = 16.0 / Math.Max(viewport.Zoom, double.Epsilon);
        var paddedCull = cullBounds.IsEmpty ? CadRectD.Empty : cullBounds.Inflate(pad);

        HashSet<EntityId>? spatialCandidates = null;
        if (!paddedCull.IsEmpty && (options.EntityBoundsQueryInto is not null || options.EntityBoundsQuery is not null))
        {
            if (options.EntityBoundsQueryInto is { } queryInto)
            {
                _queryBuffer.Clear();
                queryInto(options.ActiveOwnerBlockId, paddedCull, _queryBuffer);
                if (_queryBuffer.Count < ordered.Length / 2)
                {
                    _querySet.Clear();
                    foreach (var id in _queryBuffer)
                        _querySet.Add(id);
                    spatialCandidates = _querySet;
                }
            }
            else if (options.EntityBoundsQuery is { } query)
            {
                var ids = query(options.ActiveOwnerBlockId, paddedCull);
                if (ids.Count < ordered.Length / 2)
                {
                    _querySet.Clear();
                    foreach (var id in ids)
                        _querySet.Add(id);
                    spatialCandidates = _querySet;
                }
            }
        }

        _visitedBlocks.Clear();
        _remainingBlockExpansions = MaxExpandedBlockInstances;
        _lineBatchCount = 0;

        var hasHidden = options.HiddenEntityIds.Count > 0;
        var hasExcluded = excludedEntityIds is { Count: > 0 };
        var hasCull = !paddedCull.IsEmpty;

        for (var i = 0; i < ordered.Length; i++)
        {
            var entity = ordered[i];
            if (entity.IsErased || !entity.IsVisible)
                continue;
            if (hasHidden && options.HiddenEntityIds.Contains(entity.Id))
                continue;
            if (hasExcluded && excludedEntityIds!.Contains(entity.Id))
                continue;
            if (spatialCandidates is not null && !spatialCandidates.Contains(entity.Id))
                continue;

            var entityBounds = entity.Bounds;
            if (hasCull && !entityBounds.IsEmpty && !entityBounds.Intersects(paddedCull))
                continue;

            LastVisibleEntityCount++;
            DrawEntity(canvas, document, entity, viewport, options, blockStyle, blockStrokeScale, strokeColorOverride: null, strokeWidthOverride: null, selectionFillColor: null, pixelScale);
        }

        FlushLineBatch(canvas);
    }

    private void DrawEntityWithSelection(
        SKCanvas canvas,
        CadDocument document,
        CadEntity entity,
        CadViewport viewport,
        CadRenderOptions options,
        CadSelectionEntityReference selection,
        SkiaBlockStyle? blockStyle,
        double blockStrokeScale,
        double pixelScale)
    {
        var style = selection.Style;
        var selWidth = style.KeepSizeScreenConstant
            ? (float)(Math.Max(style.StrokeWidth, 1.0) / Math.Max(viewport.Zoom, double.Epsilon))
            : (float)Math.Max(style.StrokeWidth, 0.5);
        if (blockStrokeScale > 1e-9)
            selWidth = (float)(selWidth / blockStrokeScale);

        CadColor? selFill = null;
        if (!style.FillColor.IsTransparent)
        {
            var alpha = Math.Min(style.FillColor.A, SelectionFillMaxAlpha);
            selFill = CadColor.FromArgb(alpha, style.FillColor.R, style.FillColor.G, style.FillColor.B);
        }

        var hasOffset = selection.Offset != CadVectorD.Zero;
        if (hasOffset)
        {
            canvas.Save();
            canvas.Translate((float)selection.Offset.X, (float)selection.Offset.Y);
        }
        try
        {
            DrawEntity(
                canvas,
                document,
                entity,
                viewport,
                options,
                blockStyle,
                blockStrokeScale,
                strokeColorOverride: style.StrokeColor,
                strokeWidthOverride: selWidth,
                selectionFillColor: selFill,
                pixelScale);
        }
        finally
        {
            if (hasOffset)
                canvas.Restore();
        }
    }

    private void DrawEntity(
        SKCanvas canvas,
        CadDocument document,
        CadEntity entity,
        CadViewport viewport,
        CadRenderOptions options,
        SkiaBlockStyle? blockStyle,
        double blockStrokeScale,
        CadColor? strokeColorOverride,
        float? strokeWidthOverride,
        CadColor? selectionFillColor,
        double pixelScale)
    {
        if (!SkiaStyleResolver.TryResolveEntityAppearance(document, entity, blockStyle, out var appearance))
            return;

        if (entity is CadBlockReference blockRef)
        {
            FlushLineBatch(canvas);
            DrawBlockReference(
                canvas,
                document,
                blockRef,
                appearance,
                viewport,
                options,
                blockStrokeScale,
                strokeColorOverride,
                strokeWidthOverride,
                selectionFillColor,
                pixelScale,
                depth: 0);
            return;
        }

        LastEntitySubmissionCount++;

        var strokeColor = strokeColorOverride ?? appearance.StrokeColor;
        var resolvedStrokeWidth = SkiaStyleResolver.ResolveStrokeWidth(appearance.ModelStrokeWidth, viewport, options, blockStrokeScale);
        if (strokeWidthOverride is { } overrideWidth)
            resolvedStrokeWidth = Math.Max(resolvedStrokeWidth, overrideWidth);

        // Fast path 1: CadLine — batch consecutive matching-style lines into SKPointMode.Lines for minimal P/Invoke overhead.
        if (entity is CadLine line)
        {
            if (Math.Abs(line.Start.X) > LocalOriginLimit || Math.Abs(line.Start.Y) > LocalOriginLimit)
            {
                FlushLineBatch(canvas);
                var paint = ConfigureStrokePaint(strokeColor, resolvedStrokeWidth, entity.StrokeStyle, appearance.LineType, options.IsAntialiasingEnabled);
                var ox = line.Start.X;
                var oy = line.Start.Y;
                canvas.Save();
                canvas.Translate((float)ox, (float)oy);
                canvas.DrawLine(0f, 0f, (float)(line.End.X - ox), (float)(line.End.Y - oy), paint);
                canvas.Restore();
            }
            else
            {
                var skColor = SkiaStyleResolver.ToSKColor(strokeColor);
                var cap = SkiaStyleResolver.ToStrokeCap(entity.StrokeStyle.StartCap);
                var join = SkiaStyleResolver.ToStrokeJoin(entity.StrokeStyle.LineJoin);
                var dash = GetOrCreateDashEffect(entity.StrokeStyle, appearance.LineType, resolvedStrokeWidth);
                if (_lineBatchCount > 0 && !MatchesCurrentStrokePaint(skColor, resolvedStrokeWidth, cap, join, options.IsAntialiasingEnabled, dash))
                    FlushLineBatch(canvas);
                if (_lineBatchCount == 0)
                    ConfigureStrokePaintRaw(skColor, resolvedStrokeWidth, cap, join, options.IsAntialiasingEnabled, dash);

                _lineBatch[_lineBatchCount++] = new SKPoint((float)line.Start.X, (float)line.Start.Y);
                _lineBatch[_lineBatchCount++] = new SKPoint((float)line.End.X, (float)line.End.Y);
                if (_lineBatchCount >= LineBatchCapacity)
                    FlushLineBatch(canvas);
            }
            return;
        }

        FlushLineBatch(canvas);

        if (entity is CadImage image)
        {
            DrawImage(canvas, image, strokeColorOverride, resolvedStrokeWidth, options.IsAntialiasingEnabled);
            return;
        }

        if (entity is CadOleObject ole)
        {
            DrawOleObject(canvas, ole, viewport, pixelScale, strokeColorOverride, resolvedStrokeWidth, options.IsAntialiasingEnabled);
            return;
        }

        if (entity is CadText text)
        {
            if (options.IsLevelOfDetailEnabled &&
                !text.IsInverted &&
                text.Height * viewport.Zoom * pixelScale < MinVisibleTextPixelHeight)
            {
                return;
            }
            DrawText(canvas, document, text, strokeColor, options);
            return;
        }

        if (entity is CadShapeText shapeText)
        {
            DrawShapeText(canvas, document, shapeText, strokeColor, resolvedStrokeWidth, options);
            return;
        }

        if (entity is CadDimension dimension)
        {
            DrawStrokeSegmentsEntity(canvas, dimension, dimension.Strokes, strokeColor, resolvedStrokeWidth, options);
            return;
        }

        // Fast path 2: Unrotated sharp-corner CadRectangle without gradient/hatch fill — uses direct DrawRect.
        if (entity is CadRectangle rect &&
            Math.Abs(rect.RotationRadians) <= 1e-12 &&
            rect.CornerRadiusX <= 0 &&
            rect.CornerRadiusY <= 0 &&
            appearance.GradientFill is null &&
            appearance.HatchFill is null)
        {
            var fb = rect.FrameBounds;
            if (!fb.IsEmpty)
            {
                var c = fb.Center;
                var needsOrigin = Math.Abs(c.X) > LocalOriginLimit || Math.Abs(c.Y) > LocalOriginLimit;
                SKRect skRect;
                if (needsOrigin)
                {
                    canvas.Save();
                    canvas.Translate((float)c.X, (float)c.Y);
                    skRect = new SKRect((float)(fb.MinX - c.X), (float)(fb.MinY - c.Y), (float)(fb.MaxX - c.X), (float)(fb.MaxY - c.Y));
                }
                else
                {
                    skRect = new SKRect((float)fb.MinX, (float)fb.MinY, (float)fb.MaxX, (float)fb.MaxY);
                }

                if (appearance.SolidFillColor is { } solid)
                {
                    _fillPaint.Color = SkiaStyleResolver.ToSKColor(solid);
                    _fillPaint.IsAntialias = options.IsAntialiasingEnabled;
                    canvas.DrawRect(skRect, _fillPaint);
                }
                if (selectionFillColor is { } selFill)
                {
                    _fillPaint.Color = SkiaStyleResolver.ToSKColor(selFill);
                    _fillPaint.IsAntialias = options.IsAntialiasingEnabled;
                    canvas.DrawRect(skRect, _fillPaint);
                }

                var strokePaint = ConfigureStrokePaint(strokeColor, resolvedStrokeWidth, entity.StrokeStyle, appearance.LineType, options.IsAntialiasingEnabled);
                canvas.DrawRect(skRect, strokePaint);

                if (needsOrigin)
                    canvas.Restore();
            }
            return;
        }

        // General cached-path entities (Arc, Ellipse, Polyline, Spline, CompositePath, Region, rotated/rounded Rect, hatched/gradient Circle).
        var cached = GetOrBuildEntityGeometry(entity);
        var hasRotation = TryGetEntityRotation(entity, out var rotRad, out var rotCenter);
        var hasLocalOrigin = cached.LocalOrigin != default;
        var needsSave = hasRotation || hasLocalOrigin;

        if (needsSave)
        {
            canvas.Save();
            if (hasRotation)
                canvas.RotateRadians((float)rotRad, (float)rotCenter.X, (float)rotCenter.Y);
            if (hasLocalOrigin)
                canvas.Translate((float)cached.LocalOrigin.X, (float)cached.LocalOrigin.Y);
        }
        try
        {
            // 1. Fill
            if (cached.Path is not null && (appearance.SolidFillColor.HasValue || appearance.GradientFill is not null || appearance.HatchFill is not null || selectionFillColor.HasValue))
            {
                var frameBounds = CadGradientFillLayout.GetFrameBounds(entity);
                DrawEntityFill(canvas, cached.Path, frameBounds, appearance, selectionFillColor, viewport, options, cached.LocalOrigin);
            }

            // 2. Stroke
            if (cached.Path is not null)
            {
                var paint = ConfigureStrokePaint(strokeColor, resolvedStrokeWidth, entity.StrokeStyle, appearance.LineType, options.IsAntialiasingEnabled);
                canvas.DrawPath(cached.Path, paint);
            }
        }
        finally
        {
            if (needsSave)
                canvas.Restore();
        }
    }

    private void DrawBlockReference(
        SKCanvas canvas,
        CadDocument document,
        CadBlockReference blockRef,
        SkiaEntityAppearance appearance,
        CadViewport viewport,
        CadRenderOptions options,
        double parentStrokeScale,
        CadColor? strokeColorOverride,
        float? strokeWidthOverride,
        CadColor? selectionFillColor,
        double pixelScale,
        int depth)
    {
        if (depth >= MaxBlockDepth || _remainingBlockExpansions <= 0)
            return;
        if (!document.TryGetBlock(blockRef.DefinitionBlockId, out var blockDef) || blockDef is null)
            return;
        if (!_visitedBlocks.Add(blockRef.DefinitionBlockId))
            return;

        LastBlockReferenceCount++;
        _remainingBlockExpansions--;

        var refTransform =
            CadMatrixD.CreateTranslation(-blockDef.BasePoint.X, -blockDef.BasePoint.Y) *
            CadMatrixD.CreateScale(blockRef.ScaleX, blockRef.ScaleY) *
            CadMatrixD.CreateRotation(blockRef.RotationRadians) *
            CadMatrixD.CreateTranslation(blockRef.Position.X, blockRef.Position.Y);

        var scaleFactor = Math.Sqrt(Math.Max(Math.Abs(blockRef.ScaleX * blockRef.ScaleY), 1e-12));
        var combinedStrokeScale = parentStrokeScale * scaleFactor;
        var childBlockStyle = new SkiaBlockStyle(
            appearance.EffectiveLayer,
            strokeColorOverride ?? appearance.StrokeColor,
            appearance.ModelStrokeWidth,
            appearance.LineType);

        var currentMatrix = canvas.TotalMatrix;
        canvas.Save();
        try
        {
            var localSk = SkiaStyleResolver.ToSKMatrix(refTransform);
            canvas.SetMatrix(currentMatrix.PreConcat(localSk));

            var members = GetOrderedEntities(document, blockRef.DefinitionBlockId);
            foreach (var member in members)
            {
                if (member.IsErased || !member.IsVisible || options.HiddenEntityIds.Contains(member.Id))
                    continue;

                if (member is CadBlockReference nested)
                {
                    if (SkiaStyleResolver.TryResolveEntityAppearance(document, nested, childBlockStyle, out var nestedAppearance))
                    {
                        DrawBlockReference(
                            canvas,
                            document,
                            nested,
                            nestedAppearance,
                            viewport,
                            options,
                            combinedStrokeScale,
                            strokeColorOverride,
                            strokeWidthOverride,
                            selectionFillColor,
                            pixelScale,
                            depth + 1);
                    }
                }
                else
                {
                    DrawEntity(
                        canvas,
                        document,
                        member,
                        viewport,
                        options,
                        childBlockStyle,
                        combinedStrokeScale,
                        strokeColorOverride,
                        strokeWidthOverride,
                        selectionFillColor,
                        pixelScale);
                }
            }
            FlushLineBatch(canvas);
        }
        finally
        {
            canvas.Restore();
            _visitedBlocks.Remove(blockRef.DefinitionBlockId);
        }
    }

    private void DrawEntityFill(
        SKCanvas canvas,
        SKPath path,
        CadRectD frameBounds,
        SkiaEntityAppearance appearance,
        CadColor? selectionFillColor,
        CadViewport viewport,
        CadRenderOptions options,
        CadPointD localOrigin)
    {
        if (appearance.SolidFillColor is { } solid)
        {
            _fillPaint.Color = SkiaStyleResolver.ToSKColor(solid);
            _fillPaint.IsAntialias = options.IsAntialiasingEnabled;
            canvas.DrawPath(path, _fillPaint);
        }
        else if (appearance.GradientFill is { } gradient)
        {
            using var shader = SkiaStyleResolver.CreateGradientShader(
                frameBounds,
                gradient.GradientKind,
                gradient.Stops,
                gradient.GradientAngle,
                gradient.GradientScale,
                gradient.IsCentered,
                gradient.GradientOrigin,
                localOrigin);
            if (shader is not null)
            {
                using var paint = new SKPaint
                {
                    Shader = shader,
                    Style = SKPaintStyle.Fill,
                    IsAntialias = options.IsAntialiasingEnabled
                };
                canvas.DrawPath(path, paint);
            }
        }
        else if (appearance.HatchFill is { } hatch)
        {
            var localFrame = localOrigin == default
                ? frameBounds
                : frameBounds.Translate(new CadVectorD(-localOrigin.X, -localOrigin.Y));
            SkiaHatchRenderer.Draw(
                canvas,
                path,
                localFrame,
                hatch,
                viewport,
                options.IsLevelOfDetailEnabled,
                options.IsAntialiasingEnabled,
                localOrigin);
        }

        if (selectionFillColor is { } selFill)
        {
            _fillPaint.Color = SkiaStyleResolver.ToSKColor(selFill);
            _fillPaint.IsAntialias = options.IsAntialiasingEnabled;
            canvas.DrawPath(path, _fillPaint);
        }
    }

    private void DrawText(
        SKCanvas canvas,
        CadDocument document,
        CadText text,
        CadColor color,
        CadRenderOptions options)
    {
        var (fontFamily, isBold, isItalic, widthFactor, shear) = SkiaFontResolver.ResolveTextAppearance(document, text.TextStyleId);
        DrawTextCore(
            canvas,
            document,
            text.Text,
            text.Position,
            text.Height,
            text.TextBounds,
            text.RotationRadians,
            text.IsInverted,
            text.InvertedBackgroundBounds,
            fontFamily,
            isBold,
            isItalic,
            widthFactor,
            shear,
            color,
            options);
    }

    private void DrawTextCore(
        SKCanvas canvas,
        CadDocument document,
        string content,
        CadPointD position,
        double height,
        CadRectD textBounds,
        double rotationRadians,
        bool isInverted,
        CadRectD invertedBounds,
        string fontFamily,
        bool isBold,
        bool isItalic,
        double widthFactor,
        double shear,
        CadColor color,
        CadRenderOptions options)
    {
        if (string.IsNullOrEmpty(content) || !(height > 0) || !double.IsFinite(height))
            return;

        var typeface = SkiaFontResolver.ResolveTypeface(fontFamily, isBold, isItalic);
        var fontSize = (float)(height * CadText.FontSizeScale);
        if (!(fontSize > 0) || !float.IsFinite(fontSize))
            return;

        canvas.Save();
        try
        {
            if (Math.Abs(rotationRadians) > 1e-12)
                canvas.RotateRadians((float)rotationRadians, (float)position.X, (float)position.Y);

            var drawColor = color;
            if (isInverted && !invertedBounds.IsEmpty)
            {
                _fillPaint.Color = SkiaStyleResolver.ToSKColor(color);
                _fillPaint.IsAntialias = options.IsAntialiasingEnabled;
                canvas.DrawRect(ToSKRect(invertedBounds), _fillPaint);
                drawColor = options.BackgroundColorOverride ?? document.ViewSettings.BackgroundColor;
            }

            // CAD world space is Y-up, while Skia text renders Y-down. Flip vertically inside textBounds just like Direct2D.
            var flipAxis = textBounds.IsEmpty ? position.Y * 2.0 : textBounds.MinY + textBounds.MaxY;
            canvas.Translate(0f, (float)flipAxis);
            canvas.Scale(1f, -1f);

            if (widthFactor != 1.0 || shear != 0.0)
            {
                var px = (float)position.X;
                var py = (float)position.Y;
                canvas.Translate(px, py);
                var skew = new SKMatrix((float)widthFactor, (float)shear, 0f, 0f, 1f, 0f, 0f, 0f, 1f);
                canvas.SetMatrix(canvas.TotalMatrix.PreConcat(skew));
                canvas.Translate(-px, -py);
            }

            if (!ReferenceEquals(_lastTextTypeface, typeface) ||
                _lastTextFontSize != fontSize ||
                _lastTextEdging != (options.IsTextAntialiasingEnabled ? SKFontEdging.Antialias : SKFontEdging.Alias))
            {
                _lastTextTypeface = typeface;
                _lastTextFontSize = fontSize;
                _lastTextEdging = options.IsTextAntialiasingEnabled ? SKFontEdging.Antialias : SKFontEdging.Alias;
                _textFont.Typeface = typeface;
                _textFont.Size = fontSize;
                _textFont.Edging = _lastTextEdging;
                _lastTextMetrics = _textFont.Metrics;
            }
            _textPaint.Color = SkiaStyleResolver.ToSKColor(drawColor);
            _textPaint.IsAntialias = options.IsTextAntialiasingEnabled;

            var metrics = _lastTextMetrics;
            var baselineOffset = -metrics.Ascent;
            if (content.IndexOfAny(['\n', '\r']) < 0)
            {
                DrawTextLineWithFallback(canvas, content, (float)position.X, (float)position.Y + baselineOffset, _textFont, typeface, _textPaint);
            }
            else
            {
                var lineHeight = (float)Math.Max(metrics.Descent - metrics.Ascent + metrics.Leading, height);
                var lines = SkiaFontResolver.SplitLines(content);
                for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
                {
                    var line = lines[lineIndex];
                    if (string.IsNullOrEmpty(line))
                        continue;
                    var y = (float)position.Y + baselineOffset + lineIndex * lineHeight;
                    DrawTextLineWithFallback(canvas, line, (float)position.X, y, _textFont, typeface, _textPaint);
                }
            }
        }
        finally
        {
            canvas.Restore();
        }
    }

    private static bool IsPrintableAscii(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] is < ' ' or > '~')
                return false;
        }
        return true;
    }

    private static void DrawTextLineWithFallback(
        SKCanvas canvas,
        string line,
        float x,
        float y,
        SKFont primaryFont,
        SKTypeface primaryTypeface,
        SKPaint paint)
    {
        if (IsPrintableAscii(line) || SkiaFontResolver.HasAllGlyphs(primaryTypeface, line))
        {
            canvas.DrawText(line, x, y, primaryFont, paint);
            return;
        }

        var cursorX = x;
        var i = 0;
        while (i < line.Length)
        {
            var cp = char.ConvertToUtf32(line, i);
            var charLen = char.IsSurrogatePair(line, i) ? 2 : 1;
            var face = SkiaFontResolver.ResolveTypefaceForGlyph(primaryTypeface, cp);
            var start = i;
            i += charLen;
            while (i < line.Length)
            {
                var nextCp = char.ConvertToUtf32(line, i);
                if (!ReferenceEquals(SkiaFontResolver.ResolveTypefaceForGlyph(primaryTypeface, nextCp), face))
                    break;
                i += char.IsSurrogatePair(line, i) ? 2 : 1;
            }

            var run = line.Substring(start, i - start);
            if (ReferenceEquals(face, primaryTypeface))
            {
                canvas.DrawText(run, cursorX, y, primaryFont, paint);
                cursorX += primaryFont.MeasureText(run);
            }
            else
            {
                using var runFont = new SKFont(face, primaryFont.Size)
                {
                    Subpixel = primaryFont.Subpixel,
                    Edging = primaryFont.Edging
                };
                canvas.DrawText(run, cursorX, y, runFont, paint);
                cursorX += runFont.MeasureText(run);
            }
        }
    }

    private void DrawShapeText(
        SKCanvas canvas,
        CadDocument document,
        CadShapeText shapeText,
        CadColor strokeColor,
        float strokeWidth,
        CadRenderOptions options)
    {
        var cached = GetOrBuildEntityGeometry(shapeText);
        if (cached.Path is null)
            return;

        canvas.Save();
        try
        {
            if (cached.LocalOrigin != default)
                canvas.Translate((float)cached.LocalOrigin.X, (float)cached.LocalOrigin.Y);

            var drawColor = strokeColor;
            if (shapeText.IsInverted && !shapeText.InvertedBackgroundBounds.IsEmpty)
            {
                var bgRect = shapeText.InvertedBackgroundBounds.Translate(
                    new CadVectorD(-cached.LocalOrigin.X, -cached.LocalOrigin.Y));
                using var bgPaint = new SKPaint
                {
                    Color = SkiaStyleResolver.ToSKColor(strokeColor),
                    Style = SKPaintStyle.Fill,
                    IsAntialias = options.IsAntialiasingEnabled
                };
                canvas.DrawRect(ToSKRect(bgRect), bgPaint);
                drawColor = options.BackgroundColorOverride ?? document.ViewSettings.BackgroundColor;
            }

            using var paint = new SKPaint
            {
                Color = SkiaStyleResolver.ToSKColor(drawColor),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = strokeWidth,
                StrokeCap = SKStrokeCap.Round,
                StrokeJoin = SKStrokeJoin.Round,
                IsAntialias = options.IsAntialiasingEnabled
            };
            canvas.DrawPath(cached.Path, paint);
        }
        finally
        {
            canvas.Restore();
        }
    }

    private void DrawStrokeSegmentsEntity(
        SKCanvas canvas,
        CadEntity entity,
        IReadOnlyList<CadStrokeTextSegment> segments,
        CadColor strokeColor,
        float strokeWidth,
        CadRenderOptions options)
    {
        if (segments.Count == 0)
            return;

        var cached = GetOrBuildEntityGeometry(entity);
        if (cached.Path is null)
            return;

        canvas.Save();
        try
        {
            if (cached.LocalOrigin != default)
                canvas.Translate((float)cached.LocalOrigin.X, (float)cached.LocalOrigin.Y);

            using var paint = new SKPaint
            {
                Color = SkiaStyleResolver.ToSKColor(strokeColor),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = strokeWidth,
                StrokeCap = SKStrokeCap.Round,
                StrokeJoin = SKStrokeJoin.Round,
                IsAntialias = options.IsAntialiasingEnabled
            };
            canvas.DrawPath(cached.Path, paint);
        }
        finally
        {
            canvas.Restore();
        }
    }

    private void DrawImage(
        SKCanvas canvas,
        CadImage image,
        CadColor? selectionStrokeColor,
        float selectionStrokeWidth,
        bool antialias)
    {
        var bounds = image.FrameBounds;
        if (bounds.IsEmpty)
            return;

        var bitmap = GetOrCreateImageBitmap(image);
        canvas.Save();
        try
        {
            if (Math.Abs(image.RotationRadians) > 1e-12)
                canvas.RotateRadians((float)image.RotationRadians, (float)bounds.Center.X, (float)bounds.Center.Y);

            // CadImage pixels are stored bottom-up in world Y-up space (Direct2D draws them flipped in Y-up).
            var dest = ToSKRect(bounds);
            using var paint = new SKPaint
            {
                Color = new SKColor(255, 255, 255, (byte)Math.Clamp((int)Math.Round(image.Opacity * 255), 0, 255)),
                IsAntialias = antialias
            };
            canvas.DrawBitmap(bitmap, dest, paint);

            if (selectionStrokeColor is { } sel)
            {
                using var border = new SKPaint
                {
                    Color = SkiaStyleResolver.ToSKColor(sel),
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = selectionStrokeWidth,
                    IsAntialias = antialias
                };
                canvas.DrawRect(dest, border);
            }
        }
        finally
        {
            canvas.Restore();
        }
    }

    private void DrawOleObject(
        SKCanvas canvas,
        CadOleObject ole,
        CadViewport viewport,
        double pixelScale,
        CadColor? selectionStrokeColor,
        float selectionStrokeWidth,
        bool antialias)
    {
        var bounds = ole.Bounds;
        if (bounds.IsEmpty)
            return;

        var dest = ToSKRect(bounds);
        var key = CadOleRenderKey.ForEntity(ole.Id);
        var bitmap = TryGetOrCreateOleBitmap(key, ole.OleMemory, bounds, viewport, pixelScale);
        if (bitmap is not null)
        {
            canvas.Save();
            try
            {
                var flipY = (float)(bounds.MinY + bounds.MaxY);
                canvas.Translate(0f, flipY);
                canvas.Scale(1f, -1f);
                using var paint = new SKPaint
                {
                    Color = new SKColor(255, 255, 255, (byte)Math.Clamp((int)Math.Round(ole.Opacity * 255), 0, 255)),
                    IsAntialias = antialias
                };
                canvas.DrawBitmap(bitmap, dest, paint);
            }
            finally
            {
                canvas.Restore();
            }
        }
        else
        {
            // Browser / non-Windows fallback placeholder: crisp frame + label preserving the OLE entity visibly.
            using var fill = new SKPaint { Color = new SKColor(45, 52, 64, 180), Style = SKPaintStyle.Fill };
            using var stroke = new SKPaint
            {
                Color = selectionStrokeColor is { } sel ? SkiaStyleResolver.ToSKColor(sel) : new SKColor(140, 165, 200, 230),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = Math.Max(selectionStrokeWidth, 1f / Math.Max((float)viewport.Zoom, 1e-6f)),
                IsAntialias = antialias
            };
            canvas.DrawRect(dest, fill);
            canvas.DrawRect(dest, stroke);
            canvas.DrawLine(dest.Left, dest.Top, dest.Right, dest.Bottom, stroke);
            canvas.DrawLine(dest.Left, dest.Bottom, dest.Right, dest.Top, stroke);
        }

        if (bitmap is not null && selectionStrokeColor is { } selColor)
        {
            using var border = new SKPaint
            {
                Color = SkiaStyleResolver.ToSKColor(selColor),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = selectionStrokeWidth,
                IsAntialias = antialias
            };
            canvas.DrawRect(dest, border);
        }
    }

    private void DrawTransients(
        SKCanvas canvas,
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? scene,
        CadRenderOptions options)
    {
        if (scene is null || scene.IsEmpty)
            return;

        foreach (var item in scene.Items)
            DrawTransientItem(canvas, document, viewport, item, options);
    }

    private void DrawTransientItem(
        SKCanvas canvas,
        CadDocument document,
        CadViewport viewport,
        CadTransientItem item,
        CadRenderOptions options)
    {
        switch (item)
        {
            case CadTransientGroup group:
                canvas.Save();
                try
                {
                    canvas.SetMatrix(canvas.TotalMatrix.PreConcat(SkiaStyleResolver.ToSKMatrix(group.Transform)));
                    foreach (var child in group.Items)
                        DrawTransientItem(canvas, document, viewport, child, options);
                }
                finally
                {
                    canvas.Restore();
                }
                break;

            case CadTransientLine line:
                {
                    var sw = SkiaStyleResolver.ResolveTransientStrokeWidth(line.Style, viewport);
                    using var paint = CreateTransientStrokePaint(line.Style, sw, options.IsAntialiasingEnabled);
                    canvas.DrawLine((float)line.Start.X, (float)line.Start.Y, (float)line.End.X, (float)line.End.Y, paint);
                    break;
                }

            case CadTransientInfiniteCross cross:
                {
                    var vb = viewport.VisibleWorldBounds;
                    var sw = SkiaStyleResolver.ResolveTransientStrokeWidth(cross.Style, viewport);
                    using var paint = CreateTransientStrokePaint(cross.Style, sw, options.IsAntialiasingEnabled);
                    canvas.DrawLine((float)vb.MinX, (float)cross.Center.Y, (float)vb.MaxX, (float)cross.Center.Y, paint);
                    canvas.DrawLine((float)cross.Center.X, (float)vb.MinY, (float)cross.Center.X, (float)vb.MaxY, paint);
                    break;
                }

            case CadTransientCircle circle:
                {
                    using var path = SkiaGeometryBuilder.CreateCircle(circle.Center, circle.Radius);
                    var frame = CadRectD.FromCenter(circle.Center, circle.Radius * 2, circle.Radius * 2);
                    DrawTransientPath(canvas, path, frame, circle.Style, closed: true, viewport, options);
                    break;
                }

            case CadTransientEllipse ellipse:
                {
                    canvas.Save();
                    try
                    {
                        if (Math.Abs(ellipse.RotationRadians) > 1e-12)
                            canvas.RotateRadians((float)ellipse.RotationRadians, (float)ellipse.Center.X, (float)ellipse.Center.Y);
                        using var path = SkiaGeometryBuilder.CreateEllipse(ellipse.Center, ellipse.RadiusX, ellipse.RadiusY);
                        var frame = CadRectD.FromCenter(ellipse.Center, ellipse.RadiusX * 2, ellipse.RadiusY * 2);
                        DrawTransientPath(canvas, path, frame, ellipse.Style, closed: true, viewport, options);
                    }
                    finally
                    {
                        canvas.Restore();
                    }
                    break;
                }

            case CadTransientEllipseArc ellipseArc:
                {
                    canvas.Save();
                    try
                    {
                        if (Math.Abs(ellipseArc.RotationRadians) > 1e-12)
                            canvas.RotateRadians((float)ellipseArc.RotationRadians, (float)ellipseArc.Center.X, (float)ellipseArc.Center.Y);
                        using var path = SkiaGeometryBuilder.CreateEllipseArc(
                            ellipseArc.Center, ellipseArc.RadiusX, ellipseArc.RadiusY,
                            ellipseArc.StartAngleRadians, ellipseArc.SweepAngleRadians);
                        DrawTransientPath(canvas, path, CadRectD.Empty, ellipseArc.Style, closed: false, viewport, options);
                    }
                    finally
                    {
                        canvas.Restore();
                    }
                    break;
                }

            case CadTransientArc arc:
                {
                    using var path = SkiaGeometryBuilder.CreateArc(arc.Center, arc.Radius, arc.StartAngleRadians, arc.SweepAngleRadians);
                    DrawTransientPath(canvas, path, CadRectD.Empty, arc.Style, closed: false, viewport, options);
                    break;
                }

            case CadTransientPolyline polyline when polyline.Points.Count >= 2:
                {
                    using var path = SkiaGeometryBuilder.CreatePolyline(polyline.Points, polyline.Closed);
                    var frame = BoundsFromPoints(polyline.Points);
                    DrawTransientPath(canvas, path, frame, polyline.Style, polyline.Closed, viewport, options);
                    break;
                }

            case CadTransientSpline spline:
                {
                    var geom = spline.Geometry;
                    using var path = SkiaGeometryBuilder.CreateSpline(geom.Curve, geom.Closed);
                    DrawTransientPath(canvas, path, geom.Curve.Bounds, spline.Style, geom.Closed, viewport, options);
                    break;
                }

            case CadTransientRectangle rect when !rect.Bounds.IsEmpty:
                {
                    using var path = SkiaGeometryBuilder.CreateRectangle(rect.Bounds, rect.CornerRadiusX, rect.CornerRadiusY);
                    DrawTransientPath(canvas, path, rect.Bounds, rect.Style, closed: true, viewport, options);
                    break;
                }

            case CadTransientCompositePath composite:
                {
                    using var path = SkiaGeometryBuilder.CreateCompositePath(composite.StartPoint, composite.Segments, composite.Closed);
                    DrawTransientPath(canvas, path, composite.Bounds, composite.Style, composite.Closed, viewport, options);
                    break;
                }

            case CadTransientText text:
                {
                    var (family, bold, italic, wf, shear) = SkiaFontResolver.ResolveTextAppearance(document, text.TextStyleId, text.TextFormat);
                    var invBounds = text.Bounds.Inflate(text.Height * text.InvertedMarginFactor);
                    DrawTextCore(
                        canvas, document, text.Text, text.Position, text.Height, text.Bounds,
                        text.RotationRadians, text.IsInverted, invBounds,
                        family, bold, italic, wf, shear, text.Style.StrokeColor, options);
                    break;
                }

            case CadTransientShapeText shapeText:
                {
                    var segs = CadStrokeFont.CreateSegments(
                        shapeText.Text, shapeText.Position, shapeText.Height,
                        shapeText.WidthFactor, shapeText.CharacterSpacingFactor,
                        shapeText.ObliqueAngleRadians, shapeText.RotationRadians, shapeText.ShapeFontId);
                    using var path = SkiaGeometryBuilder.CreateStrokeSegments(segs);
                    var sw = SkiaStyleResolver.ResolveTransientStrokeWidth(shapeText.Style, viewport);
                    using var paint = CreateTransientStrokePaint(shapeText.Style, sw, options.IsAntialiasingEnabled);
                    canvas.DrawPath(path, paint);
                    break;
                }

            case CadTransientImage image when !image.Bounds.IsEmpty && image.PixelWidth > 0 && image.PixelHeight > 0:
                {
                    using var bitmap = CreateBitmapFromPixels(image.PixelWidth, image.PixelHeight, image.Stride, image.Pixels.Span);
                    canvas.Save();
                    try
                    {
                        if (Math.Abs(image.RotationRadians) > 1e-12)
                            canvas.RotateRadians((float)image.RotationRadians, (float)image.Bounds.Center.X, (float)image.Bounds.Center.Y);
                        using var paint = new SKPaint
                        {
                            Color = new SKColor(255, 255, 255, (byte)Math.Clamp((int)Math.Round(image.Opacity * 255), 0, 255)),
                            IsAntialias = options.IsAntialiasingEnabled
                        };
                        canvas.DrawBitmap(bitmap, ToSKRect(image.Bounds), paint);
                    }
                    finally
                    {
                        canvas.Restore();
                    }
                    break;
                }

            case CadTransientOleObject ole when !ole.Bounds.IsEmpty:
                {
                    var sw = SkiaStyleResolver.ResolveTransientStrokeWidth(ole.Style, viewport);
                    using var paint = CreateTransientStrokePaint(ole.Style, sw, options.IsAntialiasingEnabled);
                    canvas.DrawRect(ToSKRect(ole.Bounds), paint);
                    break;
                }

            case CadTransientEntityReference entityRef:
                if (document.TryGetEntity(entityRef.EntityId, out var src) && src is not null && !src.IsErased)
                {
                    canvas.Save();
                    if (entityRef.Offset != CadVectorD.Zero)
                        canvas.Translate((float)entityRef.Offset.X, (float)entityRef.Offset.Y);
                    try
                    {
                        DrawEntity(
                            canvas, document, src, viewport, options,
                            blockStyle: null, blockStrokeScale: 1.0,
                            strokeColorOverride: entityRef.UseSourceAppearance ? null : entityRef.Style.StrokeColor,
                            strokeWidthOverride: null, selectionFillColor: null, pixelScale: 1.0);
                    }
                    finally
                    {
                        canvas.Restore();
                    }
                }
                break;

            case CadTransientBlockReference blockRef:
                if (document.TryGetBlock(blockRef.DefinitionBlockId, out var def) && def is not null &&
                    document.TryGetLayer(blockRef.LayerId, out var layer) && layer is not null)
                {
                    var refTransform =
                        CadMatrixD.CreateTranslation(-def.BasePoint.X, -def.BasePoint.Y) *
                        CadMatrixD.CreateScale(blockRef.ScaleX, blockRef.ScaleY) *
                        CadMatrixD.CreateRotation(blockRef.RotationRadians) *
                        CadMatrixD.CreateTranslation(blockRef.Position.X, blockRef.Position.Y);
                    var scaleFactor = Math.Sqrt(Math.Max(Math.Abs(blockRef.ScaleX * blockRef.ScaleY), 1e-12));
                    var blockStyle = new SkiaBlockStyle(layer, blockRef.Style.StrokeColor, (float)SkiaStyleResolver.ResolveLayerLineWeight(layer), null);
                    canvas.Save();
                    try
                    {
                        canvas.SetMatrix(canvas.TotalMatrix.PreConcat(SkiaStyleResolver.ToSKMatrix(refTransform)));
                        foreach (var member in GetOrderedEntities(document, blockRef.DefinitionBlockId))
                        {
                            if (!member.IsErased && member.IsVisible)
                                DrawEntity(canvas, document, member, viewport, options, blockStyle, scaleFactor, null, null, null, 1.0);
                        }
                    }
                    finally
                    {
                        canvas.Restore();
                    }
                }
                break;
        }
    }

    private static void DrawTransientPath(
        SKCanvas canvas,
        SKPath path,
        CadRectD frameBounds,
        CadTransientStyle style,
        bool closed,
        CadViewport viewport,
        CadRenderOptions options)
    {
        if (closed)
        {
            if (style.GradientFill is { } gradient)
            {
                using var shader = SkiaStyleResolver.CreateGradientShader(
                    frameBounds, gradient.Kind, gradient.Stops, gradient.GradientAngle,
                    gradient.GradientScale, gradient.IsCentered, gradient.GradientOrigin);
                if (shader is not null)
                {
                    using var fillPaint = new SKPaint { Shader = shader, Style = SKPaintStyle.Fill, IsAntialias = options.IsAntialiasingEnabled };
                    canvas.DrawPath(path, fillPaint);
                }
            }
            else if (style.FillColor is { IsTransparent: false } fillColor)
            {
                using var fillPaint = new SKPaint
                {
                    Color = SkiaStyleResolver.ToSKColor(fillColor),
                    Style = SKPaintStyle.Fill,
                    IsAntialias = options.IsAntialiasingEnabled
                };
                canvas.DrawPath(path, fillPaint);
            }

            if (style.HatchFill is { } hatch && !frameBounds.IsEmpty)
            {
                SkiaHatchRenderer.Draw(canvas, path, frameBounds, hatch, viewport, options.IsLevelOfDetailEnabled, options.IsAntialiasingEnabled);
            }
        }

        var sw = SkiaStyleResolver.ResolveTransientStrokeWidth(style, viewport);
        using var paint = CreateTransientStrokePaint(style, sw, options.IsAntialiasingEnabled);
        canvas.DrawPath(path, paint);
    }

    private static void DrawHandleOverlay(
        SKCanvas canvas,
        CadViewport viewport,
        CadHandleScene? handleScene,
        CadRenderOptions options)
    {
        if (handleScene is null || !options.DrawGripHandles)
            return;

        foreach (var item in handleScene.NonSelectionItems)
        {
            switch (item)
            {
                case CadControlPolygonGuide guide when guide.Points.Count >= 2:
                    {
                        var style = ToTransientStyle(guide.Style) with { LinePattern = CadTransientLinePattern.Dash };
                        using var path = SkiaGeometryBuilder.CreatePolyline(guide.Points, guide.Closed);
                        var sw = SkiaStyleResolver.ResolveTransientStrokeWidth(style, viewport);
                        using var paint = CreateTransientStrokePaint(style, sw, options.IsAntialiasingEnabled);
                        canvas.DrawPath(path, paint);
                        break;
                    }
                case CadRotationHandleGuide rot:
                    {
                        var style = ToTransientStyle(rot.Style);
                        var sw = SkiaStyleResolver.ResolveTransientStrokeWidth(style, viewport);
                        using var paint = CreateTransientStrokePaint(style, sw, options.IsAntialiasingEnabled);
                        canvas.DrawLine((float)rot.Start.X, (float)rot.Start.Y, (float)rot.End.X, (float)rot.End.Y, paint);
                        break;
                    }
                case CadGripHandle grip:
                    DrawGrip(canvas, viewport, grip, options.IsAntialiasingEnabled);
                    break;
            }
        }
    }

    private static void DrawGrip(SKCanvas canvas, CadViewport viewport, CadGripHandle grip, bool antialias)
    {
        var half = grip.Style.KeepSizeScreenConstant
            ? grip.Style.Size * 0.5 / Math.Max(viewport.Zoom, double.Epsilon)
            : grip.Style.Size * 0.5;
        if (half <= 0)
            return;

        var minStroke = grip.Style.Shape == CadHandleShape.Diamond ? 0.1 : 0.5;
        var strokeW = grip.Style.KeepSizeScreenConstant
            ? (float)(Math.Max(grip.Style.StrokeWidth, minStroke) / Math.Max(viewport.Zoom, double.Epsilon))
            : (float)Math.Max(grip.Style.StrokeWidth, minStroke);

        var cx = (float)grip.Position.X;
        var cy = (float)grip.Position.Y;
        var h = (float)half;
        var rect = new SKRect(cx - h, cy - h, cx + h, cy + h);

        using var strokePaint = new SKPaint
        {
            Color = SkiaStyleResolver.ToSKColor(grip.Style.StrokeColor),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = strokeW,
            IsAntialias = antialias
        };
        using var fillPaint = grip.Style.FillColor.IsTransparent
            ? null
            : new SKPaint
            {
                Color = SkiaStyleResolver.ToSKColor(grip.Style.FillColor),
                Style = SKPaintStyle.Fill,
                IsAntialias = antialias
            };

        switch (grip.Style.Shape)
        {
            case CadHandleShape.Circle:
                if (fillPaint is not null) canvas.DrawCircle(cx, cy, h, fillPaint);
                canvas.DrawCircle(cx, cy, h, strokePaint);
                break;
            case CadHandleShape.Diamond:
                using (var diamond = new SKPath())
                {
                    diamond.MoveTo(cx, cy - h);
                    diamond.LineTo(cx + h, cy);
                    diamond.LineTo(cx, cy + h);
                    diamond.LineTo(cx - h, cy);
                    diamond.Close();
                    if (fillPaint is not null) canvas.DrawPath(diamond, fillPaint);
                    canvas.DrawPath(diamond, strokePaint);
                }
                break;
            default:
                if (fillPaint is not null) canvas.DrawRect(rect, fillPaint);
                canvas.DrawRect(rect, strokePaint);
                break;
        }
    }

    private CachedEntityGeometry GetOrBuildEntityGeometry(CadEntity entity)
    {
        if (_geometryCache.TryGetValue(entity.Id, out var existing))
            return existing;

        var center = entity.Bounds.IsEmpty ? CadPointD.Origin : entity.Bounds.Center;
        var localOrigin = Math.Abs(center.X) > LocalOriginLimit || Math.Abs(center.Y) > LocalOriginLimit
            ? center
            : default;

        var path = entity switch
        {
            CadCircle circle => SkiaGeometryBuilder.CreateCircle(circle.Center, circle.Radius, localOrigin),
            CadArc arc => SkiaGeometryBuilder.CreateArc(arc.Center, arc.Radius, arc.StartAngleRadians, arc.SweepAngleRadians, localOrigin),
            CadEllipse ellipse => SkiaGeometryBuilder.CreateEllipse(ellipse.Center, ellipse.RadiusX, ellipse.RadiusY, localOrigin),
            CadEllipseArc ellipseArc => SkiaGeometryBuilder.CreateEllipseArc(ellipseArc.Center, ellipseArc.RadiusX, ellipseArc.RadiusY, ellipseArc.StartAngleRadians, ellipseArc.SweepAngleRadians, localOrigin),
            CadRectangle rect => SkiaGeometryBuilder.CreateRectangle(rect.FrameBounds, rect.CornerRadiusX, rect.CornerRadiusY, localOrigin),
            CadPolyline poly => SkiaGeometryBuilder.CreatePolyline(poly.Points, poly.IsClosed, localOrigin),
            CadSpline spline => SkiaGeometryBuilder.CreateSpline(spline.Nurbs, spline.IsClosed, localOrigin),
            CadCompositePath composite => SkiaGeometryBuilder.CreateCompositePath(composite.StartPoint, composite.Segments, composite.Closed, localOrigin),
            CadRegion region => SkiaGeometryBuilder.CreateRegion(region.Contours, localOrigin),
            CadShapeText shapeText => SkiaGeometryBuilder.CreateStrokeSegments(shapeText.CreateStrokeSegments(), localOrigin),
            CadDimension dim => SkiaGeometryBuilder.CreateStrokeSegments(dim.Strokes, localOrigin),
            _ => (SKPath?)null
        };

        var cached = new CachedEntityGeometry(path, localOrigin);
        _geometryCache[entity.Id] = cached;
        return cached;
    }

    private SKBitmap GetOrCreateImageBitmap(CadImage image)
    {
        if (_imageCache.TryGetValue(image.Id, out var cached) &&
            cached.Width == image.PixelWidth &&
            cached.Height == image.PixelHeight)
        {
            return cached.Bitmap;
        }

        if (cached is not null)
            cached.Bitmap.Dispose();

        var bitmap = CreateBitmapFromPixels(image.PixelWidth, image.PixelHeight, image.Stride, image.PixelMemory.Span);
        _imageCache[image.Id] = new CachedImageBitmap(bitmap, image.PixelWidth, image.PixelHeight);
        RecalculateCacheBytes();
        return bitmap;
    }

    private SKBitmap? TryGetOrCreateOleBitmap(
        CadOleRenderKey key,
        ReadOnlyMemory<byte> oleBytes,
        CadRectD bounds,
        CadViewport viewport,
        double pixelScale)
    {
        if (_oleDrawCallback is null)
            return null;

        var widthPx = Math.Clamp((int)Math.Ceiling(bounds.Width * viewport.Zoom * pixelScale), 16, 2048);
        var heightPx = Math.Clamp((int)Math.Ceiling(bounds.Height * viewport.Zoom * pixelScale), 16, 2048);
        if (_oleCache.TryGetValue(key, out var cached) &&
            Math.Abs(cached.Bitmap.Width - widthPx) <= widthPx / 4 &&
            Math.Abs(cached.Bitmap.Height - heightPx) <= heightPx / 4)
        {
            return cached.Bitmap;
        }

        var data = _oleDrawCallback(new CadOleRenderRequest(key, oleBytes, widthPx, heightPx, 0, 0, widthPx, heightPx));
        if (data is null || data.PixelWidth <= 0 || data.PixelHeight <= 0)
            return cached?.Bitmap;

        cached?.Bitmap.Dispose();
        var bitmap = CreateBitmapFromPixels(data.PixelWidth, data.PixelHeight, data.Stride, data.Pixels);
        _oleCache[key] = new CachedOleBitmap(bitmap);
        RecalculateCacheBytes();
        return bitmap;
    }

    private static SKBitmap CreateBitmapFromPixels(int width, int height, int stride, ReadOnlySpan<byte> pixels)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        var dstBase = bitmap.GetPixels();
        var dstStride = bitmap.RowBytes;
        var rowBytes = Math.Min(width * 4, Math.Min(stride, dstStride));
        var rowBuffer = new byte[rowBytes];
        for (var y = 0; y < height; y++)
        {
            var srcOffset = y * stride;
            if (srcOffset + rowBytes > pixels.Length)
                break;
            pixels.Slice(srcOffset, rowBytes).CopyTo(rowBuffer);
            Marshal.Copy(rowBuffer, 0, dstBase + y * dstStride, rowBytes);
        }
        return bitmap;
    }

    private CadEntity[] GetOrderedEntities(CadDocument document, BlockId ownerBlockId)
    {
        if (_orderedEntitiesCache.TryGetValue(ownerBlockId, out var cached))
            return cached;

        if (!document.TryGetBlock(ownerBlockId, out var block) || block is null)
            return [];

        var priority = document.DocumentSettings.LayerDrawingPriority;
        var list = new List<(int Priority, int ZIndex, int Index, CadEntity Entity)>(block.EntityIds.Count);
        var idx = 0;
        foreach (var entity in document.GetEntitiesInBlock(ownerBlockId))
        {
            if (entity.IsErased)
                continue;
            var layerPriority = priority.GetPriority(entity.LayerId);
            list.Add((layerPriority, entity.ZIndex, idx++, entity));
        }

        list.Sort(static (a, b) =>
        {
            var cmp = a.Priority.CompareTo(b.Priority);
            if (cmp != 0) return cmp;
            cmp = a.ZIndex.CompareTo(b.ZIndex);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });

        var result = new CadEntity[list.Count];
        for (var i = 0; i < list.Count; i++)
            result[i] = list[i].Entity;

        _orderedEntitiesCache[ownerBlockId] = result;
        return result;
    }

    private void FlushLineBatch(SKCanvas canvas)
    {
        var count = _lineBatchCount;
        if (count <= 0)
            return;
        _lineBatchCount = 0;

        if (count == LineBatchCapacity)
        {
            canvas.DrawPoints(SKPointMode.Lines, _lineBatch, _strokePaint);
            return;
        }

        for (var i = 0; i < count; i += 2)
            canvas.DrawLine(_lineBatch[i], _lineBatch[i + 1], _strokePaint);
    }

    private bool MatchesCurrentStrokePaint(
        SKColor color,
        float strokeWidth,
        SKStrokeCap cap,
        SKStrokeJoin join,
        bool antialias,
        SKPathEffect? pathEffect) =>
        _strokePaintInitialized &&
        _lastStrokeColor == color &&
        _lastStrokeWidth == strokeWidth &&
        _lastStrokeCap == cap &&
        _lastStrokeJoin == join &&
        _lastStrokeAA == antialias &&
        ReferenceEquals(_lastStrokePathEffect, pathEffect);

    private SKPaint ConfigureStrokePaint(
        CadColor color,
        float strokeWidth,
        CadStrokeStyle strokeStyle,
        CadLineTypeDefinition? lineType,
        bool antialias) =>
        ConfigureStrokePaintRaw(
            SkiaStyleResolver.ToSKColor(color),
            strokeWidth,
            SkiaStyleResolver.ToStrokeCap(strokeStyle.StartCap),
            SkiaStyleResolver.ToStrokeJoin(strokeStyle.LineJoin),
            antialias,
            GetOrCreateDashEffect(strokeStyle, lineType, strokeWidth));

    private SKPaint ConfigureStrokePaintRaw(
        SKColor color,
        float strokeWidth,
        SKStrokeCap cap,
        SKStrokeJoin join,
        bool antialias,
        SKPathEffect? pathEffect)
    {
        if (!_strokePaintInitialized)
        {
            _strokePaint.Color = _lastStrokeColor = color;
            _strokePaint.StrokeWidth = _lastStrokeWidth = strokeWidth;
            _strokePaint.StrokeCap = _lastStrokeCap = cap;
            _strokePaint.StrokeJoin = _lastStrokeJoin = join;
            _strokePaint.IsAntialias = _lastStrokeAA = antialias;
            _strokePaint.PathEffect = _lastStrokePathEffect = pathEffect;
            _strokePaintInitialized = true;
            return _strokePaint;
        }

        if (_lastStrokeColor != color) _strokePaint.Color = _lastStrokeColor = color;
        if (_lastStrokeWidth != strokeWidth) _strokePaint.StrokeWidth = _lastStrokeWidth = strokeWidth;
        if (_lastStrokeCap != cap) _strokePaint.StrokeCap = _lastStrokeCap = cap;
        if (_lastStrokeJoin != join) _strokePaint.StrokeJoin = _lastStrokeJoin = join;
        if (_lastStrokeAA != antialias) _strokePaint.IsAntialias = _lastStrokeAA = antialias;
        if (!ReferenceEquals(_lastStrokePathEffect, pathEffect)) _strokePaint.PathEffect = _lastStrokePathEffect = pathEffect;
        return _strokePaint;
    }

    private SKPathEffect? GetOrCreateDashEffect(CadStrokeStyle strokeStyle, CadLineTypeDefinition? lineType, float strokeWidth)
    {
        var hasCustom = lineType is { IsContinuous: false, DashPattern.Count: > 0 };
        if (!hasCustom && strokeStyle.DashStyle == CadStrokeDashStyle.Solid)
            return null;

        var quantizedWidth = (int)MathF.Round(Math.Clamp(strokeWidth, 1e-4f, 1e5f) * 256f);
        var key = new DashCacheKey(
            hasCustom ? lineType!.Id : default,
            hasCustom ? CadStrokeDashStyle.Solid : strokeStyle.DashStyle,
            quantizedWidth);

        if (_dashEffectCache.TryGetValue(key, out var cached))
            return cached;

        var created = SkiaStyleResolver.CreateDashEffect(strokeStyle, lineType, strokeWidth);
        if (created is null)
            return null;

        if (_dashEffectCache.Count >= MaxCachedDashEffects)
        {
            _strokePaint.PathEffect = null;
            _lastStrokePathEffect = null;
            foreach (var fx in _dashEffectCache.Values)
                fx.Dispose();
            _dashEffectCache.Clear();
        }
        _dashEffectCache[key] = created;
        return created;
    }

    private static SKPaint CreateTransientStrokePaint(CadTransientStyle style, float strokeWidth, bool antialias)
    {
        var ss = style.StrokeStyle ?? CadStrokeStyle.Default;
        return new SKPaint
        {
            Color = SkiaStyleResolver.ToSKColor(style.StrokeColor),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = strokeWidth,
            StrokeCap = SkiaStyleResolver.ToStrokeCap(ss.StartCap),
            StrokeJoin = SkiaStyleResolver.ToStrokeJoin(ss.LineJoin),
            StrokeMiter = 10f,
            PathEffect = SkiaStyleResolver.CreateTransientDashEffect(style, strokeWidth),
            IsAntialias = antialias
        };
    }

    private static CadTransientStyle ToTransientStyle(CadHandleStyle style) => new(
        style.StrokeColor,
        Math.Max(style.StrokeWidth, 0.5),
        CadTransientLinePattern.Solid,
        style.FillColor.IsTransparent ? null : style.FillColor,
        style.KeepSizeScreenConstant,
        0.5);

    private static bool TryGetEntityRotation(CadEntity entity, out double angleRadians, out CadPointD center)
    {
        (angleRadians, center) = entity switch
        {
            CadEllipse ellipse => (ellipse.RotationRadians, ellipse.Center),
            CadEllipseArc arc => (arc.RotationRadians, arc.Center),
            CadRectangle rect => (rect.RotationRadians, rect.FrameBounds.Center),
            _ => (0.0, default(CadPointD))
        };
        return Math.Abs(angleRadians) > 1e-12;
    }

    private static CadMatrixD CreateModelToPaperTransform(CadLayoutViewport viewport)
    {
        var center = viewport.Bounds.Center;
        return CadMatrixD.CreateTranslation(-viewport.ModelCenter.X, -viewport.ModelCenter.Y) *
               CadMatrixD.CreateRotation(viewport.RotationRadians) *
               CadMatrixD.CreateScale(viewport.Scale, viewport.Scale) *
               CadMatrixD.CreateTranslation(center.X, center.Y);
    }

    private static CadViewport CreateModelViewport(CadViewport paperViewport, CadLayoutViewport lv)
    {
        var modelViewport = new CadViewport();
        modelViewport.SetSize(paperViewport.ViewWidth, paperViewport.ViewHeight);
        var modelZoom = paperViewport.Zoom * lv.Scale;
        var centerScreen = paperViewport.WorldToScreen(lv.Bounds.Center);
        var offset = new CadPointD(
            centerScreen.X - lv.ModelCenter.X * modelZoom,
            centerScreen.Y + lv.ModelCenter.Y * modelZoom);
        modelViewport.SetView(modelZoom, offset);
        return modelViewport;
    }

    private static CadRenderOptions CreateModelViewportOptions(CadRenderOptions options, CadLayoutViewport lv) => new()
    {
        ActiveOwnerBlockId = BlockId.ModelSpace,
        DrawGrid = false,
        DrawOrigin = false,
        DrawGripHandles = options.DrawGripHandles,
        DrawLayoutGuides = false,
        IsAntialiasingEnabled = options.IsAntialiasingEnabled,
        IsTextAntialiasingEnabled = options.IsTextAntialiasingEnabled,
        IsLevelOfDetailEnabled = options.IsLevelOfDetailEnabled,
        KeepStrokeWidthScreenConstant = false,
        MinimumScreenStrokeWidth = options.MinimumScreenStrokeWidth,
        EntityLineWeightWorldScale = 1.0 / Math.Max(lv.Scale, 1e-9),
        HiddenEntityIds = options.HiddenEntityIds,
        BackgroundColorOverride = options.BackgroundColorOverride,
        EntityBoundsQuery = options.EntityBoundsQuery,
        EntityBoundsQueryInto = options.EntityBoundsQueryInto
    };

    private static CadRenderOptions CreatePaperSpaceOptions(CadLayout layout, CadRenderOptions options) => new()
    {
        ActiveOwnerBlockId = layout.PaperSpaceBlockId,
        DrawGrid = false,
        DrawOrigin = false,
        DrawGripHandles = options.DrawGripHandles,
        DrawLayoutGuides = false,
        IsAntialiasingEnabled = options.IsAntialiasingEnabled,
        IsTextAntialiasingEnabled = options.IsTextAntialiasingEnabled,
        IsLevelOfDetailEnabled = options.IsLevelOfDetailEnabled,
        KeepStrokeWidthScreenConstant = false,
        MinimumScreenStrokeWidth = options.MinimumScreenStrokeWidth,
        EntityLineWeightWorldScale = 1.0,
        HiddenEntityIds = options.HiddenEntityIds,
        BackgroundColorOverride = options.BackgroundColorOverride ?? layout.PaperColor,
        EntityBoundsQuery = options.EntityBoundsQuery,
        EntityBoundsQueryInto = options.EntityBoundsQueryInto
    };

    private static CadRectD BoundsFromPoints(IReadOnlyList<CadPointD> points)
    {
        var bounds = CadRectD.Empty;
        foreach (var p in points)
            bounds = bounds.ExpandToInclude(p);
        return bounds;
    }

    private static SKRect ToSKRect(CadRectD rect) =>
        new((float)rect.MinX, (float)rect.MinY, (float)rect.MaxX, (float)rect.MaxY);

    private void RemoveEntityResources(EntityId entityId)
    {
        if (_geometryCache.Remove(entityId, out var geom))
            geom.Path?.Dispose();
        if (_imageCache.Remove(entityId, out var img))
            img.Bitmap.Dispose();
        var oleKey = CadOleRenderKey.ForEntity(entityId);
        if (_oleCache.Remove(oleKey, out var ole))
        {
            ole.Bitmap.Dispose();
            _oleReleaseCallback?.Invoke(oleKey);
        }
    }

    private void RecalculateCacheBytes()
    {
        long bytes = 0;
        foreach (var img in _imageCache.Values)
            bytes += img.Bitmap.ByteCount;
        foreach (var ole in _oleCache.Values)
            bytes += ole.Bitmap.ByteCount;
        bytes += _geometryCache.Count * 512L;
        EstimatedCacheBytes = bytes;
    }

    private void ClearCaches()
    {
        foreach (var g in _geometryCache.Values)
            g.Path?.Dispose();
        _geometryCache.Clear();
        foreach (var img in _imageCache.Values)
            img.Bitmap.Dispose();
        _imageCache.Clear();
        foreach (var (key, ole) in _oleCache)
        {
            ole.Bitmap.Dispose();
            _oleReleaseCallback?.Invoke(key);
        }
        _oleCache.Clear();
        _orderedEntitiesCache.Clear();
        _strokePaint.PathEffect = null;
        _lastStrokePathEffect = null;
        _strokePaintInitialized = false;
        foreach (var fx in _dashEffectCache.Values)
            fx.Dispose();
        _dashEffectCache.Clear();
        EstimatedCacheBytes = 0;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        ClearCaches();
        _bgPaint.Dispose();
        _fillPaint.Dispose();
        _strokePaint.Dispose();
        _textPaint.Dispose();
        _textFont.Dispose();
        _cachedDocument = null;
    }

    private readonly record struct DashCacheKey(LineTypeId LineTypeId, CadStrokeDashStyle DashStyle, int QuantizedWidth);
    private sealed record CachedEntityGeometry(SKPath? Path, CadPointD LocalOrigin);
    private sealed record CachedImageBitmap(SKBitmap Bitmap, int Width, int Height);
    private sealed record CachedOleBitmap(SKBitmap Bitmap);
}
