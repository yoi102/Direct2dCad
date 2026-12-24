using System.Diagnostics;
using System.Runtime.InteropServices;
using Direct2dCad.ChangeTracking;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;
using SkiaSharp;

namespace Direct2dCad.Rendering.Skia;

/// <summary>
/// Cross-platform SkiaSharp implementation of <see cref="ICadRenderSession"/> supporting both zero-readback GPU
/// presentation (Avalonia <c>ISkiaSharpApiLeaseFeature</c> / WebGL2 in Browser / OpenGL-Metal-Vulkan on Desktop)
/// and offscreen BGRA32 rendering.
/// </summary>
public sealed class SkiaCadRenderSession : ICadRenderSession, ICadGeometryResourceManager
{
    private static readonly SKSamplingOptions NearestSampling = new(SKFilterMode.Nearest, SKMipmapMode.None);
    private static readonly SKSamplingOptions LinearSampling = new(SKFilterMode.Linear, SKMipmapMode.None);

    private readonly CadRenderResourceBudget _resourceBudget;
    private readonly CadRenderResourceBudget.DocumentLease _resourceDocument;
    private readonly SkiaSceneRenderer _renderer = new();
    private readonly HashSet<EntityId> _pendingTextMeasurementIds = [];
    private readonly HashSet<EntityId> _draggedEntityIds = [];
    private readonly SKPaint _previewBgPaint = new() { Style = SKPaintStyle.Fill };
    private CadDocument? _document;
    private CadViewport? _viewport;
    private CadTransientScene? _transientScene;
    private CadHandleScene? _handleScene;
    private CadRenderOptions _renderOptions = new();
    private SKSurface? _baseSurface;
    private SKImage? _baseSnapshot;
    private GRRecordingContext? _baseSurfaceContext;
    private int _baseSurfaceWidth;
    private int _baseSurfaceHeight;
    private BaseCacheKey _cachedBaseKey;
    private bool _hasCachedBaseKey;
    private bool _baseDirty = true;
    private long _documentChangeGeneration;
    private double _logicalWidth = 1;
    private double _logicalHeight = 1;
    private double _pixelScale = 1.0;
    private int _targetWidth = 1;
    private int _targetHeight = 1;
    private bool _isViewportInteractionActive;
    private bool _hasPresentedScene;
    private long _lastFrameTimestamp;
    private double _averageFrameMs;
    private double _framesPerSecond;
    private bool _disposed;

    public SkiaCadRenderSession(CadRenderResourceBudget? resourceBudget = null)
    {
        _resourceBudget = resourceBudget ?? CadRenderResourceBudget.Shared;
        _resourceDocument = _resourceBudget.RegisterDocument();
        _resourceDocument.BudgetChanged += OnResourceBudgetChanged;
    }

    private void OnResourceBudgetChanged(object? sender, EventArgs e) =>
        RenderCacheBuildRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Raised whenever a new frame is ready to be drawn onto the host canvas.</summary>
    public event Action? FrameInvalidated;

    public event EventHandler? RenderCacheBuildRequested;

    public ICadGeometryResourceManager GeometryResourceManager => this;
    public int TargetWidth => _targetWidth;
    public int TargetHeight => _targetHeight;
    public double PixelScale => _pixelScale;
    public double FramesPerSecond => _framesPerSecond;
    public double AverageFrameRenderTimeMilliseconds => _averageFrameMs;
    public CadRenderStatistics RenderStatistics { get; private set; } = CadRenderStatistics.Empty;
    public CadRenderResourceStatistics ResourceStatistics => _resourceDocument.Statistics;
    public CadRenderResourceStatistics ProcessResourceStatistics => _resourceBudget.Statistics;
    public bool IsViewportInteractionActive => _isViewportInteractionActive;
    public bool IsInitialViewReady => _hasPresentedScene;
    public bool HasPresentedScene => _hasPresentedScene;
    public bool UsingWarp => false;

    public void SetScene(CadDocument document, CadViewport viewport)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(viewport);
        if (!ReferenceEquals(_document, document))
        {
            _document = document;
            _pendingTextMeasurementIds.Clear();
            TrackPendingTexts(document);
            _renderer.RebuildAll(document);
            InvalidateBaseScene(bumpGeneration: true);
        }
        _viewport = viewport;
    }

    public void SetTransientScene(CadTransientScene? scene)
    {
        ThrowIfDisposed();
        _transientScene = scene;
    }

    public void SetHandleScene(CadHandleScene? scene)
    {
        ThrowIfDisposed();
        _handleScene = scene;
    }

    public void SetRenderOptions(CadRenderOptions? options)
    {
        ThrowIfDisposed();
        _renderOptions = options ?? new CadRenderOptions();
    }

    public void SetGraphicsDeviceMode(CadGraphicsDeviceMode mode)
    {
        ThrowIfDisposed();
        // Skia GPU/software device selection is owned by the Avalonia platform compositor (WebGL2 / GL / Metal / Vulkan).
    }

    public void SetSize(int width, int height)
    {
        ThrowIfDisposed();
        _logicalWidth = Math.Max(1, width);
        _logicalHeight = Math.Max(1, height);
        _pixelScale = 1.0;
        var nextW = Math.Max(1, width);
        var nextH = Math.Max(1, height);
        if (nextW != _targetWidth || nextH != _targetHeight)
        {
            _targetWidth = nextW;
            _targetHeight = nextH;
            InvalidateBaseScene(bumpGeneration: false);
        }
    }

    public void SetSize(double width, double height, double pixelScale)
    {
        ThrowIfDisposed();
        _logicalWidth = Math.Max(1.0, double.IsFinite(width) ? width : 1.0);
        _logicalHeight = Math.Max(1.0, double.IsFinite(height) ? height : 1.0);
        _pixelScale = double.IsFinite(pixelScale) && pixelScale > 0 ? pixelScale : 1.0;
        var nextW = Math.Max(1, (int)Math.Round(_logicalWidth * _pixelScale));
        var nextH = Math.Max(1, (int)Math.Round(_logicalHeight * _pixelScale));
        if (nextW != _targetWidth || nextH != _targetHeight)
        {
            _targetWidth = nextW;
            _targetHeight = nextH;
            InvalidateBaseScene(bumpGeneration: false);
        }
    }

    public bool BeginViewportInteraction()
    {
        ThrowIfDisposed();
        _isViewportInteractionActive = true;
        return true;
    }

    public bool RenderViewportInteractionPreview()
    {
        ThrowIfDisposed();
        if (!_isViewportInteractionActive)
            return false;
        FrameInvalidated?.Invoke();
        return true;
    }

    public void EndViewportInteraction()
    {
        ThrowIfDisposed();
        _isViewportInteractionActive = false;
        _baseDirty = true;
        FrameInvalidated?.Invoke();
    }

    public void Render(CadRenderInvalidation? invalidation = null, bool baseSceneChanged = true)
    {
        ThrowIfDisposed();
        if (baseSceneChanged)
            _baseDirty = true;
        _hasPresentedScene = true;
        FrameInvalidated?.Invoke();
    }

    public bool PrepareRenderCacheStep()
    {
        ThrowIfDisposed();
        return false;
    }

    public void SetOleDrawCallback(CadOleRenderCallback? callback)
    {
        ThrowIfDisposed();
        _oleDrawCallback = callback;
        _renderer.SetOleCallbacks(_oleDrawCallback, _oleReleaseCallback);
    }

    public void SetOleReleaseCallback(CadOleReleaseCallback? callback)
    {
        ThrowIfDisposed();
        _oleReleaseCallback = callback;
        _renderer.SetOleCallbacks(_oleDrawCallback, _oleReleaseCallback);
    }

    private CadOleRenderCallback? _oleDrawCallback;
    private CadOleReleaseCallback? _oleReleaseCallback;

    public void InvalidateOleBitmap(EntityId entityId)
    {
        ThrowIfDisposed();
        _renderer.InvalidateOleBitmap(entityId);
        InvalidateBaseScene(bumpGeneration: true);
    }

    /// <summary>
    /// Renders the current CAD scene directly onto an Avalonia-leased <see cref="SKCanvas"/> (GPU-accelerated WebGL2
    /// in browser, GL/Metal/Vulkan on desktop) with zero CPU readback. Preserves the host canvas's base transform
    /// (control origin translation and DPI scaling), reuses a GPU/raster offscreen base-scene snapshot for O(1)
    /// hover/transient frames, and transforms that snapshot for O(1) interactive pan/zoom previews.
    /// </summary>
    public void RenderToCanvas(
        SKCanvas canvas,
        int pixelWidth,
        int pixelHeight,
        double coordinateScale,
        double? resolutionScale = null,
        GRRecordingContext? grContext = null)
    {
        if (_disposed || _document is null || _viewport is null || pixelWidth <= 0 || pixelHeight <= 0)
            return;

        var started = Stopwatch.GetTimestamp();
        var coordScale = double.IsFinite(coordinateScale) && coordinateScale > 0 ? coordinateScale : 1.0;
        var resScale = resolutionScale is { } rs && double.IsFinite(rs) && rs > 0 ? rs : coordScale;
        var localScale = resScale / coordScale;
        var localWidth = (float)(pixelWidth / localScale);
        var localHeight = (float)(pixelHeight / localScale);
        var destRect = SKRect.Create(0f, 0f, localWidth, localHeight);

        CollectDraggedSelectionIds();
        var currentKey = BuildBaseCacheKey(pixelWidth, pixelHeight, coordScale, resScale);

        var isFullFrame = false;
        var usedBaseSnapshot = false;

        // 1. O(1) Interactive Pan/Zoom Preview: transform the cached static scene image in screen space.
        if (_isViewportInteractionActive &&
            _baseSnapshot is not null &&
            _hasCachedBaseKey &&
            ReferenceEquals(_baseSurfaceContext, grContext) &&
            CanReuseForViewportPreview(_cachedBaseKey, currentKey))
        {
            var zoomRatio = _viewport.Zoom / _cachedBaseKey.Zoom;
            if (double.IsFinite(zoomRatio) && zoomRatio is >= 0.125 and <= 8.0)
            {
                var scale = (float)zoomRatio;
                var dx = (float)((_viewport.Offset.X - _cachedBaseKey.Offset.X * zoomRatio) * coordScale);
                var dy = (float)((_viewport.Offset.Y - _cachedBaseKey.Offset.Y * zoomRatio) * coordScale);
                var background = _renderOptions.BackgroundColorOverride ?? _document.ViewSettings.BackgroundColor;

                canvas.Save();
                try
                {
                    canvas.ClipRect(destRect);
                    _previewBgPaint.Color = SkiaStyleResolver.ToSKColor(background);
                    canvas.DrawRect(destRect, _previewBgPaint);
                    canvas.Translate(dx, dy);
                    canvas.Scale(scale, scale);
                    canvas.DrawImage(_baseSnapshot, destRect, LinearSampling);
                }
                finally
                {
                    canvas.Restore();
                }

                _renderer.RenderOverlay(canvas, _document, _viewport, _transientScene, _handleScene, _renderOptions, coordScale, resScale, resetCounters: true);
                usedBaseSnapshot = true;
            }
        }

        // 2. O(1) Static Base-Scene Cache Hit: blit snapshot 1:1 + draw only interactive overlay/transients.
        if (!usedBaseSnapshot &&
            !_baseDirty &&
            _baseSnapshot is not null &&
            _hasCachedBaseKey &&
            ReferenceEquals(_baseSurfaceContext, grContext) &&
            _cachedBaseKey.Equals(currentKey))
        {
            BlitBaseSnapshotAligned(canvas, _baseSnapshot, destRect, localScale);
            _renderer.RenderOverlay(canvas, _document, _viewport, _transientScene, _handleScene, _renderOptions, coordScale, resScale, resetCounters: true);
            usedBaseSnapshot = true;
        }

        // 3. Full Base-Scene Rebuild: render static scene into reusable offscreen surface, snapshot, blit, and overlay.
        if (!usedBaseSnapshot)
        {
            isFullFrame = true;
            var surface = EnsureBaseSurface(pixelWidth, pixelHeight, grContext);
            if (surface is not null)
            {
                // Release old snapshot BEFORE redrawing so Skia does not trigger copy-on-write texture duplication.
                _baseSnapshot?.Dispose();
                _baseSnapshot = null;

                var offscreenCanvas = surface.Canvas;
                offscreenCanvas.ResetMatrix();
                offscreenCanvas.SetMatrix(SKMatrix.CreateScale((float)localScale, (float)localScale));
                _renderer.RenderBaseScene(
                    offscreenCanvas,
                    _document,
                    _viewport,
                    _renderOptions,
                    coordScale,
                    resScale,
                    _draggedEntityIds.Count > 0 ? _draggedEntityIds : null);

                _baseSnapshot = surface.Snapshot();
                _cachedBaseKey = currentKey;
                _hasCachedBaseKey = true;
                _baseDirty = false;

                BlitBaseSnapshotAligned(canvas, _baseSnapshot, destRect, localScale);
                _renderer.RenderOverlay(canvas, _document, _viewport, _transientScene, _handleScene, _renderOptions, coordScale, resScale, resetCounters: false);
            }
            else
            {
                // Fallback direct render if offscreen surface allocation failed.
                _renderer.Render(canvas, _document, _viewport, _transientScene, _handleScene, _renderOptions, coordScale, resScale);
            }
        }

        var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        RecordFrameTiming(started, elapsedMs, isFullFrame);
        _hasPresentedScene = true;
    }

    /// <summary>Renders the current scene to an offscreen BGRA32 pixel buffer (CPU fallback / headless testing).</summary>
    public SkiaOffscreenFrame? RenderOffscreenPixels()
    {
        if (_disposed || _document is null || _viewport is null || _targetWidth <= 0 || _targetHeight <= 0)
            return null;

        var info = new SKImageInfo(_targetWidth, _targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        if (surface is null)
            return null;

        RenderToCanvas(surface.Canvas, _targetWidth, _targetHeight, _pixelScale);
        surface.Canvas.Flush();

        var stride = checked(_targetWidth * 4);
        var pixels = new byte[checked(stride * _targetHeight)];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            surface.ReadPixels(info, handle.AddrOfPinnedObject(), stride, 0, 0);
        }
        finally
        {
            handle.Free();
        }
        return new SkiaOffscreenFrame(_targetWidth, _targetHeight, stride, pixels);
    }

    public IReadOnlyList<CadTextBoundsMeasurement> MeasurePendingTextBounds(CadDocument document)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(document);
        if (_pendingTextMeasurementIds.Count == 0)
            return [];

        var measurements = new List<CadTextBoundsMeasurement>(_pendingTextMeasurementIds.Count);
        foreach (var entityId in _pendingTextMeasurementIds.ToArray())
        {
            if (!document.TryGetEntity(entityId, out var entity) ||
                entity is not CadText text ||
                text.IsErased ||
                !text.RequiresBoundsMeasurement)
            {
                _pendingTextMeasurementIds.Remove(entityId);
                continue;
            }

            if (SkiaFontResolver.TryMeasureTextBounds(document, text.Text, text.Height, text.TextStyleId, out var localBounds))
            {
                measurements.Add(new CadTextBoundsMeasurement(text.Id, text.Text, text.Height, text.TextStyleId, localBounds));
                _pendingTextMeasurementIds.Remove(entityId);
            }
        }
        return measurements;
    }

    public bool TryMeasureTextBounds(
        CadDocument document,
        string text,
        CadPointD position,
        double height,
        StyleId? textStyleId,
        out CadRectD bounds)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(document);
        if (!SkiaFontResolver.TryMeasureTextBounds(document, text, height, textStyleId, out var localBounds))
        {
            bounds = CadRectD.Empty;
            return false;
        }
        bounds = localBounds.Translate(position - CadPointD.Origin);
        return true;
    }

    public void RebuildAll(CadDocument document)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(document);
        _document = document;
        _pendingTextMeasurementIds.Clear();
        TrackPendingTexts(document);
        _renderer.RebuildAll(document);
        InvalidateBaseScene(bumpGeneration: true);
    }

    public void ApplyChanges(CadDocument document, CadDocumentChangeSet changes)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(changes);
        _document = document;
        foreach (var change in changes.EntityChanges)
        {
            if (document.TryGetEntity(change.EntityId, out var entity) &&
                entity is CadText { IsErased: false, RequiresBoundsMeasurement: true })
            {
                _pendingTextMeasurementIds.Add(entity.Id);
            }
            else
            {
                _pendingTextMeasurementIds.Remove(change.EntityId);
            }
        }
        _renderer.ApplyChanges(document, changes);
        InvalidateBaseScene(bumpGeneration: true);
    }

    public void RebuildEntity(CadDocument document, EntityId entityId)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(document);
        if (document.TryGetEntity(entityId, out var entity) &&
            entity is CadText { IsErased: false, RequiresBoundsMeasurement: true })
        {
            _pendingTextMeasurementIds.Add(entity.Id);
        }
        _renderer.RebuildEntity(document, entityId);
        InvalidateBaseScene(bumpGeneration: true);
    }

    public void RemoveEntity(EntityId entityId)
    {
        ThrowIfDisposed();
        _pendingTextMeasurementIds.Remove(entityId);
        _renderer.RemoveEntity(entityId);
        InvalidateBaseScene(bumpGeneration: true);
    }

    private void TrackPendingTexts(CadDocument document)
    {
        foreach (var entity in document.Entities.Values)
        {
            if (entity is CadText { IsErased: false, RequiresBoundsMeasurement: true })
                _pendingTextMeasurementIds.Add(entity.Id);
        }
    }

    private static void BlitBaseSnapshotAligned(SKCanvas canvas, SKImage snapshot, SKRect destRect, double localScale)
    {
        var m = canvas.TotalMatrix;
        var expected = (float)localScale;
        if (MathF.Abs(m.SkewX) < 1e-4f &&
            MathF.Abs(m.SkewY) < 1e-4f &&
            MathF.Abs(m.Persp0) < 1e-4f &&
            MathF.Abs(m.Persp1) < 1e-4f &&
            MathF.Abs(m.ScaleX - expected) < 1e-3f &&
            MathF.Abs(m.ScaleY - expected) < 1e-3f)
        {
            // Fast 1:1 physical-pixel copy avoiding resampler shader overhead at fractional DPI (e.g., 1.5x).
            canvas.Save();
            canvas.SetMatrix(SKMatrix.CreateTranslation(MathF.Round(m.TransX), MathF.Round(m.TransY)));
            canvas.DrawImage(snapshot, 0f, 0f);
            canvas.Restore();
            return;
        }

        canvas.DrawImage(snapshot, destRect, NearestSampling);
    }

    private void InvalidateBaseScene(bool bumpGeneration)
    {
        _baseDirty = true;
        if (bumpGeneration)
            unchecked { _documentChangeGeneration++; }
    }

    private void CollectDraggedSelectionIds()
    {
        _draggedEntityIds.Clear();
        if (_handleScene is not { SelectionReferenceCount: > 0 })
            return;
        foreach (var sel in _handleScene.SelectionReferences)
        {
            if (sel.Offset != CadVectorD.Zero)
                _draggedEntityIds.Add(sel.EntityId);
        }
    }

    private SKSurface? EnsureBaseSurface(int pixelWidth, int pixelHeight, GRRecordingContext? grContext)
    {
        if (_baseSurface is not null &&
            _baseSurfaceWidth == pixelWidth &&
            _baseSurfaceHeight == pixelHeight &&
            ReferenceEquals(_baseSurfaceContext, grContext))
        {
            return _baseSurface;
        }

        DisposeBaseSurface();

        SKSurface? created = null;
        if (grContext is not null)
        {
            var platformInfo = new SKImageInfo(pixelWidth, pixelHeight, SKImageInfo.PlatformColorType, SKAlphaType.Premul);
            created = SKSurface.Create(grContext, budgeted: true, platformInfo);
            if (created is null && SKImageInfo.PlatformColorType != SKColorType.Rgba8888)
            {
                var rgbaInfo = new SKImageInfo(pixelWidth, pixelHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
                created = SKSurface.Create(grContext, budgeted: true, rgbaInfo);
            }
        }

        if (created is null)
        {
            var rasterInfo = new SKImageInfo(pixelWidth, pixelHeight, SKImageInfo.PlatformColorType, SKAlphaType.Premul);
            created = SKSurface.Create(rasterInfo);
        }

        if (created is not null)
        {
            _baseSurface = created;
            _baseSurfaceWidth = pixelWidth;
            _baseSurfaceHeight = pixelHeight;
            _baseSurfaceContext = grContext;
        }
        return created;
    }

    private void DisposeBaseSurface()
    {
        _baseSnapshot?.Dispose();
        _baseSnapshot = null;
        _baseSurface?.Dispose();
        _baseSurface = null;
        _baseSurfaceContext = null;
        _baseSurfaceWidth = 0;
        _baseSurfaceHeight = 0;
        _hasCachedBaseKey = false;
    }

    private BaseCacheKey BuildBaseCacheKey(int pixelWidth, int pixelHeight, double coordScale, double resScale)
    {
        var doc = _document!;
        var vp = _viewport!;
        var opts = _renderOptions;
        var vs = doc.ViewSettings;

        var viewSig = HashCode.Combine(
            vs.BackgroundColor,
            vs.Grid.Type,
            vs.Grid.SpacingX,
            vs.Grid.SpacingY,
            vs.Grid.MinorLineColor,
            vs.Grid.MajorLineColor,
            vs.Origin.DisplayType,
            vs.Origin.Color);
        viewSig = HashCode.Combine(viewSig, vs.Origin.Position, vs.Origin.MarkerType, vs.Origin.StrokeWidth, doc.Entities.Count, doc.Layers.Count);

        var hiddenHash = 0;
        foreach (var id in opts.HiddenEntityIds)
            hiddenHash ^= id.GetHashCode();
        foreach (var id in _draggedEntityIds)
            hiddenHash ^= HashCode.Combine(id, 0x51A7);

        return new BaseCacheKey(
            doc,
            _documentChangeGeneration,
            pixelWidth,
            pixelHeight,
            coordScale,
            resScale,
            vp.Zoom,
            vp.Offset,
            opts.ActiveOwnerBlockId,
            opts.ActiveLayoutId,
            opts.ActiveLayoutViewportId,
            opts.DrawGrid,
            opts.DrawOrigin,
            opts.DrawLayoutGuides,
            opts.IsAntialiasingEnabled,
            opts.IsTextAntialiasingEnabled,
            opts.IsLevelOfDetailEnabled,
            opts.KeepStrokeWidthScreenConstant,
            opts.MinimumScreenStrokeWidth,
            opts.EntityLineWeightWorldScale,
            opts.BackgroundColorOverride,
            opts.DirtyWorldBounds,
            viewSig,
            opts.HiddenEntityIds.Count + _draggedEntityIds.Count,
            hiddenHash);
    }

    private static bool CanReuseForViewportPreview(in BaseCacheKey cached, in BaseCacheKey current) =>
        ReferenceEquals(cached.Document, current.Document) &&
        cached.DocumentChangeGeneration == current.DocumentChangeGeneration &&
        cached.PixelWidth == current.PixelWidth &&
        cached.PixelHeight == current.PixelHeight &&
        cached.CoordinateScale.Equals(current.CoordinateScale) &&
        cached.ResolutionScale.Equals(current.ResolutionScale) &&
        cached.ActiveOwnerBlockId == current.ActiveOwnerBlockId &&
        cached.ActiveLayoutId == current.ActiveLayoutId &&
        cached.ActiveLayoutViewportId == current.ActiveLayoutViewportId &&
        cached.DrawGrid == current.DrawGrid &&
        cached.DrawOrigin == current.DrawOrigin &&
        cached.DrawLayoutGuides == current.DrawLayoutGuides &&
        cached.BackgroundOverride == current.BackgroundOverride &&
        cached.ViewSettingsSignature == current.ViewSettingsSignature &&
        cached.HiddenCount == current.HiddenCount &&
        cached.HiddenHash == current.HiddenHash &&
        cached.Zoom > double.Epsilon;

    private void RecordFrameTiming(long now, double renderMs, bool isFullFrame)
    {
        _averageFrameMs = _averageFrameMs <= 0 ? renderMs : (_averageFrameMs * 0.8 + renderMs * 0.2);
        if (_lastFrameTimestamp > 0)
        {
            var dtSeconds = Stopwatch.GetElapsedTime(_lastFrameTimestamp, now).TotalSeconds;
            if (dtSeconds > 1e-4 && dtSeconds < 5.0)
            {
                var instantFps = 1.0 / dtSeconds;
                _framesPerSecond = _framesPerSecond <= 0 ? instantFps : (_framesPerSecond * 0.85 + instantFps * 0.15);
            }
        }
        _lastFrameTimestamp = now;

        var surfaceBytes = _baseSurface is not null ? (long)_baseSurfaceWidth * _baseSurfaceHeight * 4L : 0L;
        RenderStatistics = CadRenderStatistics.Empty with
        {
            IsFullFrame = isFullFrame,
            ScenePassCount = isFullFrame ? 1 : 0,
            VisibleEntityCount = _renderer.LastVisibleEntityCount,
            EntitySubmissionCount = _renderer.LastEntitySubmissionCount,
            BlockReferenceCount = _renderer.LastBlockReferenceCount,
            GpuCacheBytes = _renderer.EstimatedCacheBytes + surfaceBytes,
            RenderDurationMilliseconds = renderMs
        };
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _resourceDocument.BudgetChanged -= OnResourceBudgetChanged;
        DisposeBaseSurface();
        _previewBgPaint.Dispose();
        _renderer.Dispose();
        _resourceDocument.Dispose();
        RenderCacheBuildRequested = null;
        FrameInvalidated = null;
    }

    private readonly record struct BaseCacheKey(
        CadDocument Document,
        long DocumentChangeGeneration,
        int PixelWidth,
        int PixelHeight,
        double CoordinateScale,
        double ResolutionScale,
        double Zoom,
        CadPointD Offset,
        BlockId ActiveOwnerBlockId,
        LayoutId? ActiveLayoutId,
        LayoutViewportId? ActiveLayoutViewportId,
        bool DrawGrid,
        bool DrawOrigin,
        bool DrawLayoutGuides,
        bool Antialias,
        bool TextAntialias,
        bool LevelOfDetail,
        bool KeepStrokeWidthScreenConstant,
        double MinimumScreenStrokeWidth,
        double EntityLineWeightWorldScale,
        CadColor? BackgroundOverride,
        CadRectD? DirtyWorldBounds,
        int ViewSettingsSignature,
        int HiddenCount,
        int HiddenHash);
}

public sealed class SkiaCadRenderSessionFactory(CadRenderResourceBudget? resourceBudget = null) : ICadRenderSessionFactory
{
    private readonly CadRenderResourceBudget _budget = resourceBudget ?? CadRenderResourceBudget.Shared;

    public ICadRenderSession Create() => new SkiaCadRenderSession(_budget);
}

public sealed record SkiaOffscreenFrame(int PixelWidth, int PixelHeight, int Stride, byte[] Pixels);

public static class SkiaOffscreenRenderer
{
    public static SkiaOffscreenFrame Render(
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions? options,
        int width,
        int height,
        CadOleRenderCallback? oleDrawCallback = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(viewport);
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

        using var renderer = new SkiaSceneRenderer();
        renderer.SetOleCallbacks(oleDrawCallback, null);
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info)
            ?? throw new InvalidOperationException("Failed to create Skia offscreen surface.");

        var renderViewport = new CadViewport();
        renderViewport.SetSize(width, height);
        renderViewport.SetView(viewport.Zoom, viewport.Offset);

        renderer.Render(surface.Canvas, document, renderViewport, null, null, options ?? new CadRenderOptions(), 1.0);
        surface.Canvas.Flush();

        var stride = checked(width * 4);
        var pixels = new byte[checked(stride * height)];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            surface.ReadPixels(info, handle.AddrOfPinnedObject(), stride, 0, 0);
        }
        finally
        {
            handle.Free();
        }
        return new SkiaOffscreenFrame(width, height, stride, pixels);
    }
}
