using System.Diagnostics;
using System.Numerics;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Direct2D.Scene;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace Direct2dCad.Rendering.Direct2D.Hosting;

public sealed class Direct2DImageRenderHost : ICadGeometryResourceManager, ICadRenderSession
{
    private const double DirtyRegionPassPenalty = 96.0;
    private const double InteractionPreviewMaxExposedAreaRatio = 0.55;
    private const int InteractionPreviewSeamOverlapPixels = 2;
    private readonly ImageSourceDirect2DResource _target;
    private readonly CadRenderResourceBudget _resourceBudget;
    private readonly CadRenderResourceBudget.DocumentLease _resourceDocument;
    private readonly Direct2DSceneRender _renderer;
    private readonly Direct2DMultiDeviceSceneRenderer _multiDeviceRenderer;
    // Diagnostics for the Windows integration tests.
    internal ImageSourceDirect2DResource Target => _target;
    internal Direct2DSceneRender Renderer => _renderer;
    internal Direct2DFrameFailureBackoff FrameFailureBackoff => _frameFailureBackoff;
    internal Direct2DFrameFailureBackoff PreviewFailureBackoff => _previewFailureBackoff;
    private static readonly TimeSpan DeviceRecoveryRetryInterval = TimeSpan.FromMilliseconds(250);
    private long _lastDeviceRecoveryAttempt;
    private readonly Direct2DFrameFailureBackoff _frameFailureBackoff = new();
    // Previews' own wait (see RecordPreviewFailure), which a frame that draws does not end.
    private readonly Direct2DFrameFailureBackoff _previewFailureBackoff = new();
    private readonly Direct2DDirtyRegionPlanner _dirtyRegionPlanner = new();
    private readonly Direct2DFrameRateTracker _frameRateTracker = new();
    private readonly HashSet<EntityId> _pendingTextMeasurementIds = [];
    private readonly List<CadScreenRect> _snapshotExposedRects = new(4);
    private readonly List<EntityId> _dirtyCostCandidateIds = new(256);
    private readonly Dictionary<CadScreenRect, double> _dirtyCostEstimates = [];
    private readonly CadViewport _interactionPreviewViewport = new();
    private ID3D11ImageSource? _imageSource;
    private CadDocument? _document;
    private CadViewport? _viewport;
    private CadTransientScene? _transientScene;
    private CadHandleScene? _handleScene;
    private CadRenderOptions _renderOptions = new();
    private ID2D1DeviceContext? _clearBrushContext;
    private ID2D1SolidColorBrush? _clearBrush;
    private Color4 _clearBrushColor;
    private ViewportInteractionSnapshot? _viewportInteractionSnapshot;
    private BaseSceneState _baseSceneState;
    private CadDocument? _baseSceneDocument;
    private bool _baseSceneValid;
    private bool _baseSceneDirty = true;
    private bool _hasRenderedFrame;
    private bool _prepareResourcesInBackground = true;
    private double _pixelScale = 1.0;
    private bool _disposed;

    public Direct2DImageRenderHost()
        : this(endDrawOverride: null)
    {
    }

    internal Direct2DImageRenderHost(
        Func<ID2D1DeviceContext, Result>? endDrawOverride,
        CadRenderResourceBudget? resourceBudget = null)
    {
        _resourceBudget = resourceBudget ?? CadRenderResourceBudget.Shared;
        _resourceDocument = _resourceBudget.RegisterDocument();
        try
        {
            _renderer = new Direct2DSceneRender(_resourceDocument);
            _multiDeviceRenderer = new Direct2DMultiDeviceSceneRenderer(_resourceDocument);
            _resourceDocument.BudgetChanged += OnResourceBudgetChanged;
            _target = new ImageSourceDirect2DResource(
                endDrawOverride,
                BeforeDeviceResourcesReleased);
        }
        catch
        {
            _resourceDocument.BudgetChanged -= OnResourceBudgetChanged;
            try { _multiDeviceRenderer?.Dispose(); _renderer?.Dispose(); }
            finally { _resourceDocument.Dispose(); }
            throw;
        }
    }

    public CadRenderResourceStatistics ResourceStatistics => _resourceDocument.Statistics;
    public CadRenderResourceStatistics ProcessResourceStatistics => _resourceBudget.Statistics;
    private void OnResourceBudgetChanged(object? sender, EventArgs e) => RenderCacheBuildRequested?.Invoke(this, EventArgs.Empty);

    public ICadGeometryResourceManager GeometryResourceManager => this;

    public int TargetWidth => _target.Width;

    public int TargetHeight => _target.Height;

    public double FramesPerSecond => _frameRateTracker.FramesPerSecond;

    public double LastFrameRenderTimeMilliseconds =>
        _frameRateTracker.LastFrameRenderTimeMilliseconds;

    public double AverageFrameRenderTimeMilliseconds =>
        _frameRateTracker.AverageFrameRenderTimeMilliseconds;

    public double LastFullFrameRenderTimeMilliseconds =>
        _frameRateTracker.LastFullFrameRenderTimeMilliseconds;

    public CadRenderStatistics RenderStatistics { get; private set; } = CadRenderStatistics.Empty;

    public event EventHandler? RenderCacheBuildRequested;

    public bool IsViewportInteractionActive => _viewportInteractionSnapshot is not null;

    public CadGraphicsDeviceMode GraphicsDeviceMode => _target.GraphicsDeviceMode;

    public bool UsingWarp => _target.UsingWarp;

    /// <summary>Lets tests compare device-space line strokes with the world-space reference.</summary>
    internal bool DeviceSpaceLineStrokesEnabled
    {
        get => _renderer.DeviceSpaceLineStrokesEnabled;
        set => _renderer.DeviceSpaceLineStrokesEnabled = value;
    }

    public Color4 FallbackBackgroundColor { get; set; } = new(0.08f, 0.09f, 0.10f, 1.0f);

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

            if (Direct2DTextServices.TryMeasureTextBounds(
                    _target.DwriteFactory,
                    document,
                    text,
                    out var localBounds))
            {
                measurements.Add(new(text.Id, text.Text, text.Height, text.TextStyleId, localBounds));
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

        if (Direct2DTextServices.TryMeasureTextBounds(
                _target.DwriteFactory,
                document,
                text,
                height,
                textStyleId,
                out var localBounds))
        {
            bounds = localBounds.Translate(position - CadPointD.Origin);
            return true;
        }

        bounds = CadRectD.Empty;
        return false;
    }

    public void AttachImageSource(ID3D11ImageSource imageSource)
    {
        ThrowIfDisposed();

        ArgumentNullException.ThrowIfNull(imageSource);
        var attached = false;
        try
        {
            _target.SetTarget(imageSource, _pixelScale);
            attached = true;
        }
        finally
        {
            // Detach failure leaves the old source untouched; attach failure after
            // detachment adopts the new owner so subsequent size/retry calls agree.
            if (attached || !ReferenceEquals(_imageSource, _target.ImageSource))
            {
                _imageSource = _target.ImageSource;
                _hasRenderedFrame = false;
                _frameFailureBackoff.Reset();
                _previewFailureBackoff.Reset();
                InvalidateBaseScene(releaseSnapshot: true);
                EndViewportInteraction();
                ResetRendererDeviceResources();
            }
        }
    }

    public void SetScene(CadDocument document, CadViewport viewport) =>
        SetScene(document, viewport, prepareResourcesInBackground: true);

    public void DetachImageSource()
    {
        if (_disposed) return;
        _target.DetachTarget();
        _imageSource = null;
        _hasRenderedFrame = false;
        EndViewportInteraction();
        InvalidateBaseScene(releaseSnapshot: true);
    }

    internal void SetScene(
        CadDocument document,
        CadViewport viewport,
        bool prepareResourcesInBackground)
    {
        ThrowIfDisposed();

        _document = document ?? throw new ArgumentNullException(nameof(document));
        _viewport = viewport ?? throw new ArgumentNullException(nameof(viewport));
        _prepareResourcesInBackground = prepareResourcesInBackground;
        _hasRenderedFrame = false;
        InvalidateBaseScene(releaseSnapshot: true);
        EndViewportInteraction();
        RefreshPendingTextMeasurements(document);
        ResetRendererDeviceResources(prepareResourcesInBackground);
    }

    public void RebuildAll(CadDocument document)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(document);

        RefreshPendingTextMeasurements(document);
        _baseSceneDirty = true;
        ResetParallelRenderers();
        _renderer.RebuildAll(document);
    }

    public void ApplyChanges(CadDocument document, CadDocumentChangeSet changes)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(changes);

        TrackPendingTextMeasurements(document, changes);
        _baseSceneDirty |= changes.DocumentChanged;
        if (changes.DocumentChanged)
        {
            _multiDeviceRenderer.ApplyChanges(document, changes);
        }
        _renderer.ApplyChanges(document, changes);
    }

    public void RebuildEntity(CadDocument document, EntityId entityId)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(document);

        TrackPendingTextMeasurement(document, entityId);
        _baseSceneDirty = true;
        ResetParallelRenderers();
        _renderer.RebuildEntity(document, entityId);
    }

    public void RemoveEntity(EntityId entityId)
    {
        ThrowIfDisposed();

        _pendingTextMeasurementIds.Remove(entityId);
        _baseSceneDirty = true;
        ResetParallelRenderers();
        _renderer.RemoveEntity(entityId);
    }

    public void SetTransientScene(CadTransientScene? transientScene)
    {
        ThrowIfDisposed();
        if (ReferenceEquals(_transientScene, transientScene)) return;
        _transientScene = transientScene;
        InvalidateBaseScene(releaseSnapshot: false);
        EndViewportInteraction();
    }

    public void SetHandleScene(CadHandleScene? handleScene)
    {
        ThrowIfDisposed();
        if (ReferenceEquals(_handleScene, handleScene)) return;
        _handleScene = handleScene;
        InvalidateBaseScene(releaseSnapshot: false);
        EndViewportInteraction();
    }

    public void SetRenderOptions(CadRenderOptions? renderOptions)
    {
        ThrowIfDisposed();

        var nextOptions = renderOptions ?? new CadRenderOptions();
        if (_renderOptions.IsParallelRenderingEnabled !=
                nextOptions.IsParallelRenderingEnabled ||
            _renderOptions.ParallelRenderingWorkerCount !=
                nextOptions.ParallelRenderingWorkerCount)
        {
            ResetParallelRenderers();
        }
        _renderOptions = nextOptions;
    }

    public void SetGraphicsDeviceMode(CadGraphicsDeviceMode mode)
    {
        ThrowIfDisposed();
        var previousMode = _target.GraphicsDeviceMode;
        try
        {
            _target.SetGraphicsDeviceMode(mode);
        }
        finally
        {
            // Another mode (hardware or WARP) is another device, which the old one's failures say nothing about. Also
            // when creating it failed: the host then retries the device as after any failed recreation.
            if (_target.GraphicsDeviceMode != previousMode)
            {
                _frameFailureBackoff.Reset();
                _previewFailureBackoff.Reset();
            }
            ResetRendererDeviceResources();
        }
    }

    public void SetOleDrawCallback(CadOleRenderCallback? callback)
    {
        ThrowIfDisposed();
        _renderer.OleDrawCallback = callback;
    }

    public void SetOleReleaseCallback(CadOleReleaseCallback? callback)
    {
        ThrowIfDisposed();
        _renderer.OleReleaseCallback = callback;
    }

    public void InvalidateOleBitmap(EntityId entityId)
    {
        ThrowIfDisposed();
        _renderer.InvalidateOleBitmap(entityId);
    }

    public void SetSize(int width, int height) => SetSize(width, height, _pixelScale);

    /// <summary>
    /// Sizes the view to a control <paramref name="width"/> x <paramref name="height"/> DIPs large (fractional,
    /// as layout reports it), rendered at <paramref name="pixelScale"/> physical pixels per DIP (the monitor's
    /// scale factor) so lines and text stay sharp instead of being stretched by the compositor. The surface
    /// gets exactly the pixels the control covers; the view itself spans whole DIPs.
    /// </summary>
    public void SetSize(double width, double height, double pixelScale)
    {
        ThrowIfDisposed();

        if (!(width > 0) || !(height > 0) || !double.IsFinite(width) || !double.IsFinite(height))
            return;

        pixelScale = ImageSourceDirect2DResource.NormalizePixelScale(pixelScale);
        var dipWidth = Math.Max(1, (int)Math.Ceiling(width));
        var dipHeight = Math.Max(1, (int)Math.Ceiling(height));
        var pixelWidth = ImageSourceDirect2DResource.ToPixels(width, pixelScale);
        var pixelHeight = ImageSourceDirect2DResource.ToPixels(height, pixelScale);
        var scaleChanged = pixelScale != _pixelScale;
        var sizeChanged = scaleChanged || dipWidth != _target.Width || dipHeight != _target.Height ||
                          pixelWidth != _target.PixelWidth || pixelHeight != _target.PixelHeight;
        _pixelScale = pixelScale;
        // A resized view draws at once, even while failed frames back off.
        if (sizeChanged)
            _frameFailureBackoff.EndWait();
        // The image source tracks its surface in physical pixels.
        _imageSource?.SetSize(pixelWidth, pixelHeight);

        var deviceGenerationBefore = _target.DeviceGeneration;
        if (_imageSource is not null)
            _target.SetSize(dipWidth, dipHeight, pixelScale, pixelWidth, pixelHeight);
        if (_target.DeviceGeneration != deviceGenerationBefore)
        {
            ResetRendererDeviceResources();
            if (_target.NeedsDeviceRecovery || _renderer.HasVisiblePreparationPending)
                RenderCacheBuildRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (scaleChanged)
        {
            // Tiles hold pixels for the old density; drawing them now would blur or waste memory.
            EndViewportInteraction();
            _renderer.ClearPixelDensityCaches();
            InvalidateBaseScene(releaseSnapshot: true);
        }
        else if (sizeChanged)
            InvalidateBaseScene(releaseSnapshot: false);
    }

    /// <summary>Physical pixels per DIP the view is rendered at.</summary>
    public double PixelScale => _pixelScale;

    /// <summary>The rendered surface in physical pixels.</summary>
    public int TargetPixelWidth => _target.PixelWidth;
    public int TargetPixelHeight => _target.PixelHeight;

    public bool BeginViewportInteraction()
    {
        ThrowIfDisposed();
        if (_viewportInteractionSnapshot is not null)
            return true;
        if (!_hasRenderedFrame || _viewport is null || !_target.IsTargetReady)
            return false;
        if (!_target.CaptureFrameSnapshot())
            return false;

        _viewportInteractionSnapshot = new ViewportInteractionSnapshot(
            _viewport.Zoom,
            _viewport.Offset);
        return true;
    }

    public bool RenderViewportInteractionPreview()
    {
        ThrowIfDisposed();
        if (_viewportInteractionSnapshot is not { } snapshot ||
            _viewport is null ||
            snapshot.Zoom <= double.Epsilon ||
            !double.IsFinite(snapshot.Zoom) ||
            !double.IsFinite(_viewport.Zoom))
        {
            return false;
        }

        // While failed frames or previews back off, no preview is tried: one that keeps failing would recreate the
        // device at every input. False makes the caller draw a normal frame instead, which waits out a frame backoff.
        var now = Now();
        if (_frameFailureBackoff.IsWaiting(now) || _previewFailureBackoff.IsWaiting(now))
            return false;

        var scale = _viewport.Zoom / snapshot.Zoom;
        if (!double.IsFinite(scale) || scale <= double.Epsilon)
            return false;

        var translationX = _viewport.Offset.X - snapshot.Offset.X * scale;
        var translationY = _viewport.Offset.Y - snapshot.Offset.Y * scale;
        if (!double.IsFinite(translationX) || !double.IsFinite(translationY))
            return false;

        var isPanPreview = Math.Abs(scale - 1.0) <= 1e-6;
        var previewViewport = _viewport;
        if (isPanPreview)
        {
            translationX = QuantizePanPreviewTranslation(translationX, _pixelScale);
            translationY = QuantizePanPreviewTranslation(translationY, _pixelScale);
            _interactionPreviewViewport.SetSize(
                _viewport.ViewWidth,
                _viewport.ViewHeight);
            _interactionPreviewViewport.SetView(
                _viewport.Zoom,
                new CadPointD(
                    snapshot.Offset.X * scale + translationX,
                    snapshot.Offset.Y * scale + translationY));
            previewViewport = _interactionPreviewViewport;
        }

        var background = _document is null
            ? FallbackBackgroundColor
            : ToColor4(_renderOptions.BackgroundColorOverride ?? _document.ViewSettings.BackgroundColor);
        var transform =
            System.Numerics.Matrix3x2.CreateScale((float)scale) *
            System.Numerics.Matrix3x2.CreateTranslation(
                (float)translationX,
                (float)translationY);
        var exposedRects = ResolveSnapshotExposedRects(
            _target.Width,
            _target.Height,
            scale,
            translationX,
            translationY,
            _snapshotExposedRects);
        if (exposedRects is null)
            return false;

        if (exposedRects.Count > 0 && !IsInitialViewReady)
        {
            RenderCacheBuildRequested?.Invoke(this, EventArgs.Empty);
            return false;
        }

        var frameStartTimestamp = Stopwatch.GetTimestamp();
        try
        {
            var frameStarted = false;
            if (exposedRects.Count > 0)
            {
                _renderer.BeginFrame(viewportZoom: previewViewport.Zoom);
                frameStarted = true;
            }

            try
            {
                // After the frame starts, as in full frames: the OLE bitmaps prepared here count as this frame's,
                // which a view over budget keeps instead of rendering them again on every preview frame.
                if (frameStarted && _document is not null)
                {
                    _renderer.PrepareOleTiles(
                        _document,
                        previewViewport,
                        _transientScene,
                        _renderOptions);
                }
                if (!_target.DrawFrameSnapshot(
                        transform,
                        background,
                        isPanPreview
                            ? InterpolationMode.NearestNeighbor
                            : InterpolationMode.Linear,
                        exposedRects.Count > 0
                            ? context => DrawSnapshotExposedRegions(
                                context,
                                exposedRects,
                                previewViewport)
                            : null))
                {
                    return false;
                }
            }
            finally
            {
                if (frameStarted)
                    _renderer.CompleteFrame();
            }

            if (isPanPreview || scale < 1.0)
            {
                if (!_target.CaptureFrameSnapshot())
                    return false;
                _viewportInteractionSnapshot = new ViewportInteractionSnapshot(
                    previewViewport.Zoom,
                    previewViewport.Offset);
            }

            _frameRateTracker.Record(frameStartTimestamp, isFullFrame: false);
            _previewFailureBackoff.RecordSuccess();
            return true;
        }
        catch (Direct2DDeviceResourcesRecreatedException)
        {
            EndViewportInteraction();
            _hasRenderedFrame = false;
            ResetRendererDeviceResources();
            RecordPreviewFailure();
            return false;
        }
        catch (Exception ex) when (Direct2DDeviceFailureClassifier.IsRecoverable(ex))
        {
            if (!TryRecoverFromDeviceFailure())
                RenderCacheBuildRequested?.Invoke(this, EventArgs.Empty);
            RecordPreviewFailure();
            return false;
        }
    }

    /// <summary>
    /// Records a preview that failed on a lost device, once the device is back (as for cache preparation): as a failed
    /// frame, and in the previews' own backoff. A frame that draws ends the frames' wait but not the previews': on a
    /// device whose previews fail while its frames draw, each preview would otherwise recreate the device again. The
    /// previews' wait ends when one draws, on a new image surface or in another graphics mode.
    /// </summary>
    private void RecordPreviewFailure()
    {
        RecordFrameFailure();
        if (_previewFailureBackoff.RecordFailure(Now()) == Direct2DFrameFailureChange.BackoffStarted)
            System.Diagnostics.Trace.TraceWarning(
                "Rendering: view previews keep failing on the graphics device; drawing full frames instead, retrying " +
                $"previews after {Direct2DFrameFailureBackoff.InitialDelay.TotalMilliseconds:0} ms, backing off up to {Direct2DFrameFailureBackoff.MaximumDelay.TotalSeconds:0} s.");
    }

    internal static IReadOnlyList<CadScreenRect>? ResolveSnapshotExposedRects(
        int targetWidth,
        int targetHeight,
        double scale,
        double translationX,
        double translationY,
        List<CadScreenRect>? result = null)
    {
        if (targetWidth <= 0 || targetHeight <= 0)
            return [];

        var snapshotLeft = translationX;
        var snapshotTop = translationY;
        var snapshotRight = translationX + targetWidth * scale;
        var snapshotBottom = translationY + targetHeight * scale;
        if (!double.IsFinite(snapshotLeft) ||
            !double.IsFinite(snapshotTop) ||
            !double.IsFinite(snapshotRight) ||
            !double.IsFinite(snapshotBottom))
        {
            return null;
        }

        var coveredLeft = (int)Math.Ceiling(
            Math.Clamp(snapshotLeft, 0.0, targetWidth));
        var coveredTop = (int)Math.Ceiling(
            Math.Clamp(snapshotTop, 0.0, targetHeight));
        var coveredRight = (int)Math.Floor(
            Math.Clamp(snapshotRight, 0.0, targetWidth));
        var coveredBottom = (int)Math.Floor(
            Math.Clamp(snapshotBottom, 0.0, targetHeight));
        if (coveredRight <= coveredLeft || coveredBottom <= coveredTop)
            return null;

        result ??= [];
        result.Clear();
        if (coveredTop > 0)
        {
            result.Add(new CadScreenRect(
                0,
                0,
                targetWidth,
                Math.Min(
                    targetHeight,
                    coveredTop + InteractionPreviewSeamOverlapPixels)));
        }

        var bottomStart = targetHeight;
        if (coveredBottom < targetHeight)
        {
            bottomStart = Math.Max(
                0,
                coveredBottom - InteractionPreviewSeamOverlapPixels);
            result.Add(new CadScreenRect(
                0,
                bottomStart,
                targetWidth,
                targetHeight - bottomStart));
        }

        var middleTop = coveredTop > 0
            ? Math.Min(
                targetHeight,
                coveredTop + InteractionPreviewSeamOverlapPixels)
            : 0;
        var middleBottom = coveredBottom < targetHeight
            ? bottomStart
            : targetHeight;
        var middleHeight = Math.Max(0, middleBottom - middleTop);
        if (coveredLeft > 0 && middleHeight > 0)
        {
            result.Add(new CadScreenRect(
                0,
                middleTop,
                Math.Min(
                    targetWidth,
                    coveredLeft + InteractionPreviewSeamOverlapPixels),
                middleHeight));
        }
        if (coveredRight < targetWidth && middleHeight > 0)
        {
            var rightStart = Math.Max(
                0,
                coveredRight - InteractionPreviewSeamOverlapPixels);
            result.Add(new CadScreenRect(
                rightStart,
                middleTop,
                targetWidth - rightStart,
                middleHeight));
        }

        long exposedArea = 0;
        foreach (var rect in result)
            exposedArea += rect.Area;
        var targetArea = (double)targetWidth * targetHeight;
        if (targetArea > 0 &&
            exposedArea / targetArea > InteractionPreviewMaxExposedAreaRatio)
        {
            return null;
        }

        return result;
    }

    private void DrawSnapshotExposedRegions(
        ID2D1DeviceContext context,
        IReadOnlyList<CadScreenRect> exposedRects,
        CadViewport previewViewport)
    {
        if (_document is null)
            return;

        foreach (var exposed in exposedRects)
        {
            var clip = ToRawRectF(exposed);
            var previousTransform = context.Transform;
            context.Transform = System.Numerics.Matrix3x2.Identity;
            context.PushAxisAlignedClip(clip, AntialiasMode.Aliased);
            try
            {
                var background = ToColor4(_renderOptions.BackgroundColorOverride ?? _document.ViewSettings.BackgroundColor);
                FillScreenRect(context, clip, background);
                var dirtyWorldBounds = ScreenRectToWorldBounds(
                    clip,
                    previewViewport);
                _renderer.Render(
                    _document,
                    previewViewport,
                    _transientScene,
                    _handleScene,
                    CreateRenderOptions(dirtyWorldBounds));
            }
            finally
            {
                context.PopAxisAlignedClip();
                context.Transform = previousTransform;
            }
        }
    }

    /// <summary>
    /// Rounds a pan to whole physical pixels. The snapshot is drawn with nearest-neighbour sampling, so it
    /// can only move by whole pixels; a whole-DIP step at 125% or 150% would move it by a rounded amount
    /// while the next snapshot is recorded at the exact offset, and the preview would drift from the cursor.
    /// </summary>
    internal static double QuantizePanPreviewTranslation(double translation, double pixelScale = 1.0)
    {
        return Math.Round(translation * pixelScale, MidpointRounding.AwayFromZero) / pixelScale;
    }

    /// <summary>Reads the presented BGRA frame for clients without a shared GPU surface.</summary>
    public long CpuReadbackCount { get; private set; }
    public byte[] CaptureBackBufferPixels() { CpuReadbackCount++; return _target.CaptureBackBufferPixels(); }
    public Direct2DSharedGpuFrame CreateSharedGpuFrame() => _target.CreateSharedGpuFrame();
    public bool TryPublishSharedGpuFrame(Direct2DSharedGpuFrame frame) => _target.TryPublishSharedGpuFrame(frame);
    public bool IsSharedGpuFrameCurrent(Direct2DSharedGpuFrame frame) => _target.IsSharedGpuFrameCurrent(frame);

    internal byte[] CapturePresentedPixels() => _target.CapturePresentedPixels();

    public void EndViewportInteraction()
    {
        _viewportInteractionSnapshot = null;
        _target.ReleaseFrameSnapshot();
    }

    public void Render(
        CadRenderInvalidation? invalidation = null,
        bool baseSceneChanged = true)
    {
        RenderCore(
            invalidation,
            baseSceneChanged,
            retryAfterDeviceResourceRecreation: true);
    }

    public bool PrepareRenderCacheStep()
    {
        ThrowIfDisposed();
        // While the device is being recreated or frames back off, keep the host polling (IsRenderCachePreparationWaiting).
        if (_frameFailureBackoff.IsWaiting(Now()) || (_target.NeedsDeviceRecovery && !EnsureDeviceAvailable()))
            return true;
        try
        {
            BeforePrepareRenderCachesForTesting?.Invoke();
            return _document is not null && _viewport is not null && _target.IsTargetReady &&
                _renderer.PrepareRenderCaches(_document, _viewport, _renderOptions,
                    buildStep: true, handleScene: _handleScene, transientScene: _transientScene);
        }
        catch (Exception ex) when (Direct2DDeviceFailureClassifier.IsRecoverable(ex))
        {
            // Counted as a failed frame: preparation that keeps failing on a recreated device waits with the frames
            // (the host polls while IsRenderCachePreparationWaiting) instead of recreating it at every step. Counted
            // once the device is back, as for frames, so the wait is not spent recreating it.
            TryRecoverFromDeviceFailure();
            RecordFrameFailure();
            return true;
        }
        finally
        {
            _renderer.EnforceResourceBudget();
            _multiDeviceRenderer.EnforceResourceBudget();
        }
    }

    /// <summary>Test hook: runs at the start of each preparation step that reaches the device, and may throw.</summary>
    internal Action? BeforePrepareRenderCachesForTesting { get; set; }

    /// <summary>Whether the last frame drew OLE objects (inside blocks) without the bitmaps it could not build.</summary>
    internal bool HasDeferredOleTiles => _renderer.HasDeferredOleTiles;

    /// <summary>Builds the OLE bitmaps the last frame deferred; a frame rendered afterwards draws them.</summary>
    internal bool PrepareDeferredOleTiles() => _renderer.PrepareDeferredOleTiles();

    public bool IsRenderCachePreparationWaiting =>
        _target.NeedsDeviceRecovery || _frameFailureBackoff.IsWaiting(Now()) || _renderer.IsRenderCachePreparationWaiting;
    public bool IsInitialViewReady
    {
        get
        {
            ThrowIfDisposed();
            if (_document is not null && _viewport is not null)
                _renderer.UpdateVisiblePreparationPriority(_document, _viewport, _renderOptions);
            return !_renderer.HasVisiblePreparationPending;
        }
    }
    public bool HasPresentedScene => _hasRenderedFrame;

    private void RenderCore(
        CadRenderInvalidation? invalidation,
        bool baseSceneChanged,
        bool retryAfterDeviceResourceRecreation)
    {
        ThrowIfDisposed();
        EndViewportInteraction();

        // While frames back off after failing on a recreated device, or the device is still lost, ask the host to
        // keep polling preparation, which waits out the backoff and retries the device until it returns.
        if (_frameFailureBackoff.IsWaiting(Now()) || (_target.NeedsDeviceRecovery && !EnsureDeviceAvailable()))
        {
            RenderCacheBuildRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (!_target.IsTargetReady)
            return;

        var requestedInvalidation = invalidation;
        var baseSceneState = CreateBaseSceneState();
        var baseStateChanged =
            !_baseSceneValid ||
            !_target.HasBaseSceneSnapshot ||
            !ReferenceEquals(_baseSceneDocument, _document) ||
            !_baseSceneState.Equals(baseSceneState);
        var previousStaticBaseState = _baseSceneState with
        {
            SelectionVersion = 0,
            InlineMovePreviewVersion = 0
        };
        var currentStaticBaseState = baseSceneState with
        {
            SelectionVersion = 0,
            InlineMovePreviewVersion = 0
        };
        var staticBaseStateChanged =
            !previousStaticBaseState.Equals(currentStaticBaseState);
        baseSceneChanged |= _baseSceneDirty || baseStateChanged;
        if (staticBaseStateChanged)
            requestedInvalidation = CadRenderInvalidation.Full;

        var dirtyPlanningStarted = Stopwatch.GetTimestamp();
        _dirtyCostEstimates.Clear();
        var effectiveInvalidation = _dirtyRegionPlanner.Normalize(
            requestedInvalidation,
            _target.Width,
            _target.Height,
            EstimateDirtyRegionCost);
        if (effectiveInvalidation.IsEmpty)
            return;

        if (!baseSceneChanged &&
            !_target.RestoreBaseScene(
                effectiveInvalidation.IsFull
                    ? null
                    : effectiveInvalidation.DirtyScreenRects))
        {
            baseSceneChanged = true;
            effectiveInvalidation = CadRenderInvalidation.Full;
        }

        var background = _document is null
            ? FallbackBackgroundColor
            : ToColor4(_renderOptions.BackgroundColorOverride ?? _document.ViewSettings.BackgroundColor);
        var frameStartTimestamp = Stopwatch.GetTimestamp();
        var renderCacheBuildPending = false;
        var combineDirtyRegionPasses = _dirtyRegionPlanner.TryGetCombinedBounds(
            effectiveInvalidation,
            _target.Width,
            _target.Height,
            EstimateDirtyRegionCost,
            out var combinedDirtyRegionBounds);
        using var combinedDirtyRegionMask = combineDirtyRegionPasses
            ? CreateDirtyRegionMask(effectiveInvalidation.DirtyScreenRects)
            : null;
        var dirtyPlanningMilliseconds = Stopwatch
            .GetElapsedTime(dirtyPlanningStarted)
            .TotalMilliseconds;

        try
        {
            _renderer.BeginFrame(
                effectiveInvalidation.IsFull,
                effectiveInvalidation.IsFull || combinedDirtyRegionMask is not null
                    ? 1
                    : effectiveInvalidation.DirtyScreenRects.Count,
                dirtyPlanningMilliseconds,
                viewportZoom: _viewport?.Zoom);
            try
            {
                if (_document is not null && _viewport is not null)
                {
                    var oleStarted = Stopwatch.GetTimestamp();
                    try
                    {
                        _renderer.PrepareOleTiles(
                            _document,
                            _viewport,
                            _transientScene,
                            _renderOptions);
                    }
                    finally
                    {
                        _renderer.RecordOlePreparation(
                            Stopwatch.GetElapsedTime(oleStarted).TotalMilliseconds);
                    }

                    var cacheStarted = Stopwatch.GetTimestamp();
                    try
                    {
                        renderCacheBuildPending = _renderer.PrepareRenderCaches(
                            _document,
                            _viewport,
                            _renderOptions,
                            buildStep: false,
                            handleScene: _handleScene,
                            transientScene: _transientScene);
                    }
                    finally
                    {
                        _renderer.RecordCachePreparation(
                            Stopwatch.GetElapsedTime(cacheStarted).TotalMilliseconds);
                    }
                }

                if (_renderer.HasVisiblePreparationPending &&
                    RenderCacheBuildRequested is not null)
                {
                    // Present as soon as the visible geometry is attached. Offscreen
                    // preparation continues in bounded idle slices and never changes the view.
                    RenderCacheBuildRequested.Invoke(this, EventArgs.Empty);
                    return;
                }

                var surfaceStarted = Stopwatch.GetTimestamp();
                try
                {
                    if (baseSceneChanged)
                    {
                        IDisposable? parallelFrameLease = null;
                        try
                        {
                            _target.DrawFrame(context =>
                            {
                                if (!effectiveInvalidation.IsFull)
                                {
                                    if (combinedDirtyRegionMask is not null)
                                    {
                                        DrawCombinedDirtyRegions(
                                            context,
                                            combinedDirtyRegionMask,
                                            combinedDirtyRegionBounds,
                                            background,
                                            drawBase: true,
                                            effectiveInvalidation.DirtyScreenRects);
                                    }
                                    else
                                    {
                                        foreach (var dirty in effectiveInvalidation.DirtyScreenRects)
                                        {
                                            DrawDirtyRegion(
                                                context,
                                                dirty,
                                                background,
                                                drawBase: true);
                                        }
                                    }

                                    return;
                                }

                                context.Clear(background);

                                if (_document is not null && _viewport is not null &&
                                    TryRenderParallelBase(
                                        context,
                                        _document,
                                        _viewport,
                                        out parallelFrameLease))
                                {
                                    // Drawn without sub-pixel aggregation, which regions redrawn later must follow.
                                    if (effectiveInvalidation.IsFull)
                                        _renderer.MarkBaseDrawnInParallel();
                                }
                                else if (_document is not null && _viewport is not null)
                                {
                                    _renderer.RenderBase(
                                        _document,
                                        _viewport,
                                        _transientScene,
                                        _handleScene,
                                        _renderOptions);
                                }
                            },
                            effectiveInvalidation.IsFull
                                ? null
                                : effectiveInvalidation.DirtyScreenRects,
                            present: false);
                        }
                        finally
                        {
                            // Multi-device keyed-mutex ownership is released only after the main
                            // context has submitted every DrawImage that reads worker textures.
                            parallelFrameLease?.Dispose();
                        }

                        _baseSceneValid = _target.CaptureBaseScene(
                            effectiveInvalidation.IsFull
                                ? null
                                : effectiveInvalidation.DirtyScreenRects);
                        if (_baseSceneValid)
                        {
                            _baseSceneDocument = _document;
                            _baseSceneState = baseSceneState;
                            _baseSceneDirty = false;
                        }
                    }

                    _target.DrawFrame(context =>
                    {
                        if (!effectiveInvalidation.IsFull)
                        {
                            if (combinedDirtyRegionMask is not null)
                            {
                                DrawCombinedDirtyRegions(
                                    context,
                                    combinedDirtyRegionMask,
                                    combinedDirtyRegionBounds,
                                    background,
                                    drawBase: false,
                                    effectiveInvalidation.DirtyScreenRects);
                            }
                            else
                            {
                                foreach (var dirty in effectiveInvalidation.DirtyScreenRects)
                                {
                                    DrawDirtyRegion(
                                        context,
                                        dirty,
                                        background,
                                        drawBase: false);
                                }
                            }

                            return;
                        }

                        if (_document is not null && _viewport is not null)
                        {
                            _renderer.RenderOverlays(
                                _document,
                                _viewport,
                                _transientScene,
                                _handleScene,
                                _renderOptions);
                        }
                    }, effectiveInvalidation.IsFull ? null : effectiveInvalidation.DirtyScreenRects);
                }
                finally
                {
                    _renderer.RecordSurfaceDraw(
                        Stopwatch.GetElapsedTime(surfaceStarted).TotalMilliseconds);
                }
            }
            finally
            {
                _renderer.CompleteFrame();
            }

            _hasRenderedFrame = true;
            if (_frameFailureBackoff.RecordSuccess() is > 0 and var failedFrames)
                System.Diagnostics.Trace.TraceWarning($"Rendering: the graphics device recovered; drawing resumed after {failedFrames} failed frame(s).");
            RenderStatistics = _renderer.RenderStatistics with
            {
                RenderDurationMilliseconds = Stopwatch
                    .GetElapsedTime(frameStartTimestamp)
                    .TotalMilliseconds
            };
            _frameRateTracker.Record(frameStartTimestamp, effectiveInvalidation.IsFull);
            // OLE bitmaps the frame could not build are built by the next preparation step.
            if (renderCacheBuildPending || _renderer.HasDeferredOleTiles)
                RenderCacheBuildRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Direct2DDeviceResourcesRecreatedException) when (retryAfterDeviceResourceRecreation)
        {
            // The first failure retries at once; while frames back off, the retry waits as well.
            RecordFrameFailure();
            ResetRendererDeviceResources();
            RenderCore(
                CadRenderInvalidation.Full,
                baseSceneChanged: true,
                retryAfterDeviceResourceRecreation: false);
        }
        catch (Direct2DDeviceResourcesRecreatedException)
        {
            // A second consecutive recoverable device loss on the retry frame must not leak an internal exception
            // out of public Render(); reset device resources and schedule a follow-up frame instead.
            RecordFrameFailure();
            ResetRendererDeviceResources();
            RenderCacheBuildRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (Direct2DDeviceFailureClassifier.IsRecoverable(ex))
        {
            RecordFrameFailure();
            if (TryRecoverFromDeviceFailure() && retryAfterDeviceResourceRecreation)
            {
                RenderCore(
                    CadRenderInvalidation.Full,
                    baseSceneChanged: true,
                    retryAfterDeviceResourceRecreation: false);
            }
            else
            {
                RenderCacheBuildRequested?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void DrawDirtyRegion(
        ID2D1DeviceContext context,
        CadScreenRect dirty,
        Color4 background,
        bool drawBase)
    {
        var clip = ToRawRectF(dirty);
        var previousTransform = context.Transform;
        context.Transform = Matrix3x2.Identity;
        context.PushAxisAlignedClip(clip, AntialiasMode.Aliased);
        try
        {
            if (drawBase)
                FillScreenRect(context, clip, background);
            if (_document is null || _viewport is null)
                return;

            var options = CreateRenderOptions(
                ScreenRectToWorldBounds(clip, _viewport));
            if (drawBase)
            {
                _renderer.RenderBase(
                    _document,
                    _viewport,
                    _transientScene,
                    _handleScene,
                    options);
            }
            else
            {
                _renderer.RenderOverlays(
                    _document,
                    _viewport,
                    _transientScene,
                    _handleScene,
                    options);
            }
        }
        finally
        {
            context.PopAxisAlignedClip();
            context.Transform = previousTransform;
        }
    }

    private void DrawCombinedDirtyRegions(
        ID2D1DeviceContext context,
        ID2D1Geometry dirtyRegionMask,
        CadScreenRect combinedBounds,
        Color4 background,
        bool drawBase,
        IReadOnlyList<CadScreenRect> dirtyRects)
    {
        var previousTransform = context.Transform;
        context.Transform = Matrix3x2.Identity;
        if (drawBase)
        {
            foreach (var dirtyRect in dirtyRects)
                FillScreenRect(context, ToRawRectF(dirtyRect), background);
        }

        var layerParameters = new LayerParameters1
        {
            ContentBounds = ToRawRectF(combinedBounds),
            GeometricMask = dirtyRegionMask,
            MaskAntialiasMode = AntialiasMode.Aliased,
            MaskTransform = Matrix3x2.Identity,
            Opacity = 1.0f,
            OpacityBrush = null,
            LayerOptions = LayerOptions1.None
        };
        var layerPushed = false;
        try
        {
            context.PushLayer(ref layerParameters, null!);
            layerPushed = true;
            if (_document is null || _viewport is null)
                return;

            var options = CreateRenderOptions(
                ScreenRectToWorldBounds(ToRawRectF(combinedBounds), _viewport));
            if (drawBase)
            {
                _renderer.RenderBase(
                    _document,
                    _viewport,
                    _transientScene,
                    _handleScene,
                    options);
            }
            else
            {
                _renderer.RenderOverlays(
                    _document,
                    _viewport,
                    _transientScene,
                    _handleScene,
                    options);
            }
        }
        finally
        {
            if (layerPushed)
                context.PopLayer();
            context.Transform = previousTransform;
        }
    }

    private ID2D1PathGeometry CreateDirtyRegionMask(IReadOnlyList<CadScreenRect> dirtyRects)
    {
        var factory = _target.Factory ??
                      throw new InvalidOperationException("Direct2D factory is not created.");
        var geometry = factory.CreatePathGeometry();
        try
        {
            using var sink = geometry.Open();
            foreach (var dirtyRect in dirtyRects)
            {
                // Whole physical pixels, like the clips and the presented region.
                var rect = ToRawRectF(dirtyRect);
                var left = rect.Left;
                var top = rect.Top;
                var right = rect.Right;
                var bottom = rect.Bottom;
                sink.BeginFigure(new Vector2(left, top), FigureBegin.Filled);
                sink.AddLine(new Vector2(right, top));
                sink.AddLine(new Vector2(right, bottom));
                sink.AddLine(new Vector2(left, bottom));
                sink.EndFigure(FigureEnd.Closed);
            }

            sink.Close();
            return geometry;
        }
        catch
        {
            geometry.Dispose();
            throw;
        }
    }

    private double EstimateDirtyRegionCost(CadScreenRect rect)
    {
        if (_dirtyCostEstimates.TryGetValue(rect, out var cost))
            return cost;
        cost = EstimateDirtyRegionCostCore(rect);
        _dirtyCostEstimates.Add(rect, cost);
        return cost;
    }

    private double EstimateDirtyRegionCostCore(CadScreenRect rect)
    {
        if (rect.IsEmpty)
            return 0;

        if (_viewport is not null)
        {
            var padding = 64.0 / Math.Max(_viewport.Zoom, double.Epsilon);
            var worldBounds = ScreenRectToWorldBounds(rect, _viewport).Inflate(padding);
            if (_renderOptions.EntityBoundsCount is { } countQuery)
                return countQuery(_renderOptions.ActiveOwnerBlockId, worldBounds) + DirtyRegionPassPenalty;
            if (_renderOptions.EntityBoundsQueryInto is { } bufferedQuery)
            {
                _dirtyCostCandidateIds.Clear();
                bufferedQuery(
                    _renderOptions.ActiveOwnerBlockId,
                    worldBounds,
                    _dirtyCostCandidateIds);
                return _dirtyCostCandidateIds.Count + DirtyRegionPassPenalty;
            }

            if (_renderOptions.EntityBoundsQuery is { } query)
            {
                return query(_renderOptions.ActiveOwnerBlockId, worldBounds).Count +
                       DirtyRegionPassPenalty;
            }
        }

        var targetArea = Math.Max(1.0, (double)_target.Width * _target.Height);
        var entityCount = Math.Max(1, _document?.Entities.Count ?? 1);
        return rect.Area / targetArea * entityCount + DirtyRegionPassPenalty;
    }

    private CadRenderOptions CreateRenderOptions(CadRectD? dirtyWorldBounds)
    {
        return new CadRenderOptions
        {
            ActiveOwnerBlockId = _renderOptions.ActiveOwnerBlockId,
            ActiveLayoutId = _renderOptions.ActiveLayoutId,
            ActiveLayoutViewportId = _renderOptions.ActiveLayoutViewportId,
            DrawGrid = _renderOptions.DrawGrid,
            DrawOrigin = _renderOptions.DrawOrigin,
            DrawGripHandles = _renderOptions.DrawGripHandles,
            DrawLayoutGuides = _renderOptions.DrawLayoutGuides,
            IsAntialiasingEnabled = _renderOptions.IsAntialiasingEnabled,
            IsTextAntialiasingEnabled = _renderOptions.IsTextAntialiasingEnabled,
            IsLevelOfDetailEnabled = _renderOptions.IsLevelOfDetailEnabled,
            AllowApproximateTileScaleFallback = _renderOptions.AllowApproximateTileScaleFallback,
            IsParallelRenderingEnabled =
                _renderOptions.IsParallelRenderingEnabled,
            ParallelRenderingWorkerCount =
                _renderOptions.ParallelRenderingWorkerCount,
            ParallelRenderingEntityThreshold =
                _renderOptions.ParallelRenderingEntityThreshold,
            EnableGeometryRealizations = _renderOptions.EnableGeometryRealizations,
            TransformScaleMultiplier = _renderOptions.TransformScaleMultiplier,
            KeepStrokeWidthScreenConstant = _renderOptions.KeepStrokeWidthScreenConstant,
            MinimumScreenStrokeWidth = _renderOptions.MinimumScreenStrokeWidth,
            EntityLineWeightWorldScale = _renderOptions.EntityLineWeightWorldScale,
            HiddenEntityIds = _renderOptions.HiddenEntityIds,
            BackgroundColorOverride = _renderOptions.BackgroundColorOverride,
            DirtyWorldBounds = dirtyWorldBounds,
            EntityBoundsQuery = _renderOptions.EntityBoundsQuery,
            EntityBoundsQueryInto = _renderOptions.EntityBoundsQueryInto,
            EntityBoundsCount = _renderOptions.EntityBoundsCount
        };
    }

    private bool TryRenderParallelBase(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        out IDisposable? frameLease)
    {
        frameLease = null;
        if (!_renderOptions.IsParallelRenderingEnabled ||
            _target.UsingWarp ||
            _handleScene is { SelectionReferenceCount: > 0 } ||
            _target.D3DDevice is not { } d3dDevice ||
            _target.Factory is not { } d2dFactory ||
            _target.Device is not { } d2dDevice ||
            _target.DwriteFactory is not { } dwriteFactory)
        {
            return false;
        }

        // Replaying prepared tiles/command lists is cheaper than submitting the
        // entire scene again on workers, even when parallel rendering is enabled.
        if (_renderer.HasCompleteBaseCache(document, viewport, _renderOptions))
            return false;

        var visibleEntities = _renderer.GetVisibleEntitiesForParallelRendering(
            document,
            viewport,
            _renderOptions);
        Direct2DParallelFrameMetrics metrics;
        bool rendered;
        Direct2DMultiDeviceFrameLease? multiDeviceFrameLease = null;
        try
        {
            rendered = _multiDeviceRenderer.TryDraw(
                d3dDevice,
                context,
                dwriteFactory,
                document,
                viewport,
                _renderOptions,
                visibleEntities,
                _target.Width,
                _target.Height,
                () => _renderer.RenderBackground(document, viewport, _renderOptions),
                out multiDeviceFrameLease,
                out metrics);
        }
        finally
        {
            frameLease = multiDeviceFrameLease;
        }
        if (rendered)
        {
            _renderer.RecordParallelFrame(
                metrics.WorkerCount,
                metrics.EntityCount,
                metrics.ElapsedMilliseconds,
                metrics.WorkerStatistics);
        }
        return rendered;
    }

    private static CadRectD ScreenRectToWorldBounds(CadScreenRect rect, CadViewport viewport)
    {
        return CadRectD.Empty
            .ExpandToInclude(viewport.ScreenToWorld(new CadPointD(rect.X, rect.Y)))
            .ExpandToInclude(viewport.ScreenToWorld(new CadPointD(rect.X + rect.Width, rect.Y + rect.Height)));
    }

    /// <summary>
    /// The world area of a clip. A dirty rectangle's clip is widened to whole physical pixels; the region the
    /// renderer redraws must be the same, or a pixel the clip cleared is left at the background colour.
    /// </summary>
    private static CadRectD ScreenRectToWorldBounds(RawRectF rect, CadViewport viewport)
    {
        return CadRectD.Empty
            .ExpandToInclude(viewport.ScreenToWorld(new CadPointD(rect.Left, rect.Top)))
            .ExpandToInclude(viewport.ScreenToWorld(new CadPointD(rect.Right, rect.Bottom)));
    }

    /// <summary>
    /// A DIP rectangle widened to whole physical pixels: the same pixels the target restores and presents for
    /// it, so a clip never leaves a half-covered pixel column showing stale content at 125% or 150%.
    /// </summary>
    private RawRectF ToRawRectF(CadScreenRect rect)
    {
        var scale = _pixelScale;
        if (scale == 1.0)
        {
            return new RawRectF(
                rect.X,
                rect.Y,
                rect.X + rect.Width,
                rect.Y + rect.Height);
        }

        return new RawRectF(
            (float)(Math.Floor(rect.X * scale) / scale),
            (float)(Math.Floor(rect.Y * scale) / scale),
            (float)(Math.Ceiling(((long)rect.X + rect.Width) * scale) / scale),
            (float)(Math.Ceiling(((long)rect.Y + rect.Height) * scale) / scale));
    }

    private void FillScreenRect(ID2D1DeviceContext context, RawRectF rect, Color4 color)
    {
        var previousTransform = context.Transform;
        var previousPrimitiveBlend = context.PrimitiveBlend;
        context.Transform = System.Numerics.Matrix3x2.Identity;
        context.PrimitiveBlend = PrimitiveBlend.Copy;

        try
        {
            context.FillRectangle(rect, GetClearBrush(context, color));
        }
        finally
        {
            context.PrimitiveBlend = previousPrimitiveBlend;
            context.Transform = previousTransform;
        }
    }

    private ID2D1SolidColorBrush GetClearBrush(ID2D1DeviceContext context, Color4 color)
    {
        if (_clearBrush is not null &&
            ReferenceEquals(_clearBrushContext, context) &&
            _clearBrushColor.Equals(color))
        {
            return _clearBrush;
        }

        ReleaseClearBrush();
        _clearBrushContext = context;
        _clearBrushColor = color;
        _clearBrush = context.CreateSolidColorBrush(color);
        return _clearBrush;
    }

    private void ReleaseClearBrush()
    {
        _clearBrush?.Dispose();
        _clearBrush = null;
        _clearBrushContext = null;
    }

    private static Color4 ToColor4(CadColor color)
    {
        return new Color4(
            color.R / 255.0f,
            color.G / 255.0f,
            color.B / 255.0f,
            color.A / 255.0f);
    }

    private void TrackPendingTextMeasurements(
        CadDocument document,
        CadDocumentChangeSet changes)
    {
        foreach (var change in changes.EntityChanges)
            TrackPendingTextMeasurement(document, change.EntityId);
    }

    private void TrackPendingTextMeasurement(
        CadDocument document,
        EntityId entityId)
    {
        if (document.TryGetEntity(entityId, out var entity) &&
            entity is CadText { IsErased: false, RequiresBoundsMeasurement: true })
        {
            _pendingTextMeasurementIds.Add(entityId);
        }
        else
        {
            _pendingTextMeasurementIds.Remove(entityId);
        }
    }

    private void RefreshPendingTextMeasurements(CadDocument document)
    {
        _pendingTextMeasurementIds.Clear();
        foreach (var text in document.Entities.Values.OfType<CadText>())
        {
            if (!text.IsErased && text.RequiresBoundsMeasurement)
                _pendingTextMeasurementIds.Add(text.Id);
        }
    }

    private void ResetRendererDeviceResources(bool? prepareResourcesInBackground = null)
    {
        var prepareInBackground = prepareResourcesInBackground ?? _prepareResourcesInBackground;
        EndViewportInteraction();
        _hasRenderedFrame = false;
        InvalidateBaseScene(releaseSnapshot: true);
        ResetParallelRenderers();
        if (!_target.IsTargetReady)
        {
            // A device whose recreation failed is gone: drop everything created on it now instead of
            // keeping disposed objects around until a new device exists. An unbound surface alone keeps
            // the device, and its resources stay valid for when the surface is bound again.
            if (_target.NeedsDeviceRecovery)
            {
                ReleaseClearBrush();
                _renderer.ResetDeviceResources(null, null, null, null);
            }
            return;
        }

        ReleaseClearBrush();
        _renderer.ResetDeviceResources(
            _target.Factory,
            _target.DwriteFactory,
            _target.Device,
            _target.Context,
            _document,
            prepareInBackground);
    }

    /// <summary>
    /// Retries a device recreation that failed earlier (for example during a driver reset), at most
    /// every <see cref="DeviceRecoveryRetryInterval"/>. Returns true when drawing is possible again.
    /// </summary>
    private bool EnsureDeviceAvailable()
    {
        if (!_target.NeedsDeviceRecovery)
            return _target.IsTargetReady;
        if (_lastDeviceRecoveryAttempt != 0 &&
            Stopwatch.GetElapsedTime(_lastDeviceRecoveryAttempt) < DeviceRecoveryRetryInterval)
            return false;
        _lastDeviceRecoveryAttempt = Stopwatch.GetTimestamp();
        if (!_target.TryRecoverDevice())
            return false;
        _lastDeviceRecoveryAttempt = 0;
        // A device that could not be created for a while exists again; the old one's failures say nothing about it.
        _frameFailureBackoff.Reset();
        ResetRendererDeviceResources();
        return _target.IsTargetReady;
    }

    // A monotonic clock for the frame-failure backoff.
    private static TimeSpan Now() => Stopwatch.GetElapsedTime(0);

    /// <summary>
    /// Records a frame or preparation step that failed on a lost device; logs one line when frames start failing and
    /// when they back off.
    /// </summary>
    private void RecordFrameFailure()
    {
        switch (_frameFailureBackoff.RecordFailure(Now()))
        {
            case Direct2DFrameFailureChange.DeviceLost:
                System.Diagnostics.Trace.TraceWarning("Rendering: the graphics device was lost; recreating it.");
                break;
            case Direct2DFrameFailureChange.BackoffStarted:
                System.Diagnostics.Trace.TraceWarning(
                    "Rendering: frames keep failing after the graphics device was recreated; retrying after " +
                    $"{Direct2DFrameFailureBackoff.InitialDelay.TotalMilliseconds:0} ms, backing off up to {Direct2DFrameFailureBackoff.MaximumDelay.TotalSeconds:0} s.");
                break;
        }
    }

    private bool TryRecoverFromDeviceFailure()
    {
        var recovered = _target.HandleRecoverableDeviceLoss();
        _lastDeviceRecoveryAttempt = recovered ? 0 : Stopwatch.GetTimestamp();
        ResetRendererDeviceResources();
        return recovered && _target.IsTargetReady;
    }

    private void BeforeDeviceResourcesReleased()
    {
        ResetParallelRenderers();
        ReleaseClearBrush();
        _renderer.ResetDeviceResources(null, null, null, null);
    }

    private void ResetParallelRenderers()
    {
        _multiDeviceRenderer.Reset();
    }

    internal object? ParallelPoolIdentity => _multiDeviceRenderer.PoolIdentity;

    internal int ParallelPreparedResourceCount => _multiDeviceRenderer.PreparedEntityResourceCount;

    public void Dispose()
    {
        if (_disposed)
            return;

        _resourceDocument.BudgetChanged -= OnResourceBudgetChanged;
        try
        {
            Direct2DResourceCleanup.Run(ReleaseClearBrush, EndViewportInteraction,
                _multiDeviceRenderer.Dispose, _renderer.Dispose,
                _target.Dispose, _resourceDocument.Dispose);
        }
        finally
        {
            _imageSource = null;
            _document = null;
            _viewport = null;
            _transientScene = null;
            _handleScene = null;
            _pendingTextMeasurementIds.Clear();
            _frameRateTracker.Reset();
            _disposed = true;
        }
    }

    private readonly record struct ViewportInteractionSnapshot(
        double Zoom,
        CadPointD Offset);

    private BaseSceneState CreateBaseSceneState()
    {
        var hiddenHash = new HashCode();
        var hiddenCount = 0;
        foreach (var entityId in _renderOptions.HiddenEntityIds)
        {
            hiddenHash.Add(entityId);
            hiddenCount++;
        }

        return new BaseSceneState(
            _viewport?.Zoom ?? 0,
            _viewport?.Offset ?? CadPointD.Origin,
            _viewport?.ViewWidth ?? 0,
            _viewport?.ViewHeight ?? 0,
            _target.Width,
            _target.Height,
            _renderOptions.ActiveOwnerBlockId,
            _renderOptions.ActiveLayoutId,
            _renderOptions.ActiveLayoutViewportId,
            _renderOptions.DrawGrid,
            _renderOptions.DrawOrigin,
            _renderOptions.DrawLayoutGuides,
            _renderOptions.IsAntialiasingEnabled,
            _renderOptions.IsTextAntialiasingEnabled,
            _renderOptions.EnableGeometryRealizations,
            _renderOptions.IsLevelOfDetailEnabled,
            _renderOptions.AllowApproximateTileScaleFallback,
            _renderOptions.TransformScaleMultiplier,
            _renderOptions.KeepStrokeWidthScreenConstant,
            _renderOptions.MinimumScreenStrokeWidth,
            _renderOptions.EntityLineWeightWorldScale,
            hiddenCount,
            hiddenHash.ToHashCode(),
            _handleScene?.SelectionVersion ?? 0,
            _renderOptions.HiddenEntityIds.Count > 0
                ? _transientScene?.Version ?? 0
                : 0,
            _document is null
                ? FallbackBackgroundColor.GetHashCode()
                : (_renderOptions.BackgroundColorOverride ?? _document.ViewSettings.BackgroundColor).GetHashCode());
    }

    private void InvalidateBaseScene(bool releaseSnapshot)
    {
        _baseSceneValid = false;
        _baseSceneDirty = true;
        _baseSceneDocument = null;
        _baseSceneState = default;
        if (releaseSnapshot)
            _target.ReleaseBaseScene();
    }

    private readonly record struct BaseSceneState(
        double Zoom,
        CadPointD Offset,
        double ViewWidth,
        double ViewHeight,
        int TargetWidth,
        int TargetHeight,
        BlockId ActiveOwnerBlockId,
        LayoutId? ActiveLayoutId,
        LayoutViewportId? ActiveLayoutViewportId,
        bool DrawGrid,
        bool DrawOrigin,
        bool DrawLayoutGuides,
        bool IsAntialiasingEnabled,
        bool IsTextAntialiasingEnabled,
        bool EnableGeometryRealizations,
        bool IsLevelOfDetailEnabled,
        bool AllowApproximateTileScaleFallback,
        double TransformScaleMultiplier,
        bool KeepStrokeWidthScreenConstant,
        double MinimumScreenStrokeWidth,
        double EntityLineWeightWorldScale,
        int HiddenEntityCount,
        int HiddenEntityHash,
        long SelectionVersion,
        long InlineMovePreviewVersion,
        int BackgroundColorHash);

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(Direct2DImageRenderHost));
    }
}
