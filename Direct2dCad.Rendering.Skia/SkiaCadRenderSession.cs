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
    private readonly CadRenderResourceBudget _resourceBudget;
    private readonly CadRenderResourceBudget.DocumentLease _resourceDocument;
    private readonly SkiaSceneRenderer _renderer = new();
    private readonly HashSet<EntityId> _pendingTextMeasurementIds = [];
    private CadDocument? _document;
    private CadViewport? _viewport;
    private CadTransientScene? _transientScene;
    private CadHandleScene? _handleScene;
    private CadRenderOptions _renderOptions = new();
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
        _targetWidth = Math.Max(1, width);
        _targetHeight = Math.Max(1, height);
    }

    public void SetSize(double width, double height, double pixelScale)
    {
        ThrowIfDisposed();
        _logicalWidth = Math.Max(1.0, double.IsFinite(width) ? width : 1.0);
        _logicalHeight = Math.Max(1.0, double.IsFinite(height) ? height : 1.0);
        _pixelScale = double.IsFinite(pixelScale) && pixelScale > 0 ? pixelScale : 1.0;
        _targetWidth = Math.Max(1, (int)Math.Round(_logicalWidth * _pixelScale));
        _targetHeight = Math.Max(1, (int)Math.Round(_logicalHeight * _pixelScale));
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
        FrameInvalidated?.Invoke();
    }

    public void Render(CadRenderInvalidation? invalidation = null, bool baseSceneChanged = true)
    {
        ThrowIfDisposed();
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
    }

    /// <summary>
    /// Renders the current CAD scene directly onto an Avalonia-leased <see cref="SKCanvas"/> (GPU-accelerated WebGL2
    /// in browser, GL/Metal/Vulkan on desktop) with zero CPU readback. Preserves the host canvas's base transform
    /// (control origin translation and DPI scaling).
    /// </summary>
    public void RenderToCanvas(
        SKCanvas canvas,
        int pixelWidth,
        int pixelHeight,
        double coordinateScale,
        double? resolutionScale = null)
    {
        if (_disposed || _document is null || _viewport is null || pixelWidth <= 0 || pixelHeight <= 0)
            return;

        var started = Stopwatch.GetTimestamp();
        _renderer.Render(canvas, _document, _viewport, _transientScene, _handleScene, _renderOptions, coordinateScale, resolutionScale);
        var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        RecordFrameTiming(started, elapsedMs);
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
    }

    public void RemoveEntity(EntityId entityId)
    {
        ThrowIfDisposed();
        _pendingTextMeasurementIds.Remove(entityId);
        _renderer.RemoveEntity(entityId);
    }

    private void TrackPendingTexts(CadDocument document)
    {
        foreach (var entity in document.Entities.Values)
        {
            if (entity is CadText { IsErased: false, RequiresBoundsMeasurement: true })
                _pendingTextMeasurementIds.Add(entity.Id);
        }
    }

    private void RecordFrameTiming(long now, double renderMs)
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

        RenderStatistics = CadRenderStatistics.Empty with
        {
            IsFullFrame = true,
            ScenePassCount = 1,
            VisibleEntityCount = _renderer.LastVisibleEntityCount,
            EntitySubmissionCount = _renderer.LastEntitySubmissionCount,
            BlockReferenceCount = _renderer.LastBlockReferenceCount,
            GpuCacheBytes = _renderer.EstimatedCacheBytes,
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
        _renderer.Dispose();
        _resourceDocument.Dispose();
        RenderCacheBuildRequested = null;
        FrameInvalidated = null;
    }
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
