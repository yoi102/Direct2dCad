using System.Diagnostics;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Rendering.Direct2D.Scene;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using D2DFactoryType = Vortice.Direct2D1.FactoryType;

namespace Direct2dCad.Rendering.Direct2D.Hosting;

/// <summary>
/// Draws ordered entity chunks on independent D3D/D2D devices and composites their shared
/// textures on the main device. Each slot retains resources for the entities it has drawn.
/// </summary>
internal sealed class Direct2DMultiDeviceSceneRenderer(CadRenderResourceBudget.DocumentLease resourceDocument) : IDisposable
{
    private WorkerSlot[]? _slots;
    public void EnforceResourceBudget()
    {
        if (_slots is not null)
            foreach (var slot in _slots) slot.EnforceResourceBudget();
    }
    private CadDocument? _document;
    private nint _mainDevicePointer;
    private int _width;
    private int _height;
    private double _pixelScale = 1.0;
    private int _deviceCount;
    private bool _poolCreationFailed;
    private bool _disposed;

    public bool TryDraw(
        ID3D11Device mainD3DDevice,
        ID2D1DeviceContext mainD2DContext,
        IDWriteFactory dwriteFactory,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        IReadOnlyList<CadEntity> entities,
        int width,
        int height,
        Action beforeComposite,
        out Direct2DMultiDeviceFrameLease? frameLease,
        out Direct2DParallelFrameMetrics metrics)
    {
        ThrowIfDisposed();
        frameLease = null;
        metrics = default;

        if (!Direct2DParallelRenderPlanner.TryCreatePlan(
                document,
                options,
                entities,
                width,
                height,
                out var plan))
        {
            if (!options.IsParallelRenderingEnabled)
                Reset();
            return false;
        }

        var activeDeviceCount = plan.WorkerCount;
        var batches = plan.Batches;
        var started = Stopwatch.GetTimestamp();
        CadRenderStatistics[] workerStatistics;
        try
        {
            if (!EnsurePool(
                    mainD3DDevice,
                    mainD2DContext,
                    dwriteFactory,
                    document,
                    width,
                    height,
                    activeDeviceCount))
            {
                return false;
            }

            workerStatistics = DrawOnWorkers(document, viewport, options, batches);
        }
        catch (Exception exception)
        {
            // A worker-only failure must not take down the foreground renderer.
            // No worker texture has been submitted to the main context at this point.
            Direct2DFailureFilter.Log(exception, "worker drawing");
            Reset();
            return false;
        }

        var anyDrawImageSubmitted = false;
        try
        {
            beforeComposite();
            Composite(mainD2DContext, batches, out frameLease, out anyDrawImageSubmitted);
            metrics = new Direct2DParallelFrameMetrics(
                activeDeviceCount,
                entities.Count,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                workerStatistics);
            return true;
        }
        catch
        {
            if (anyDrawImageSubmitted && frameLease is not null)
            {
                // At least one worker bitmap is already queued on mainD2DContext. Keep the keyed mutexes
                // and worker pool alive until DrawFrame/AbortDraw finishes EndDraw(), then release & reset.
                frameLease.DeferCleanup(Reset);
            }
            else
            {
                frameLease?.Dispose();
                frameLease = null;
                Reset();
            }

            throw;
        }
    }

    private bool EnsurePool(
        ID3D11Device mainD3DDevice,
        ID2D1DeviceContext mainD2DContext,
        IDWriteFactory dwriteFactory,
        CadDocument document,
        int width,
        int height,
        int deviceCount)
    {
        if (_poolCreationFailed)
            return false;
        if (_slots is not null &&
            ReferenceEquals(_document, document) &&
            _mainDevicePointer == mainD3DDevice.NativePointer &&
            _deviceCount == deviceCount)
        {
            // A new monitor scale changes the workers' pixel size even when the DIP size stays.
            var pixelScale = ImageSourceDirect2DResource.GetPixelScale(mainD2DContext);
            if (_width != width || _height != height || _pixelScale != pixelScale)
            {
                foreach (var slot in _slots)
                    slot.Resize(mainD3DDevice, mainD2DContext, width, height);
                _width = width;
                _height = height;
                _pixelScale = pixelScale;
            }
            return true;
        }

        Reset();
        var newSlots = new WorkerSlot[deviceCount];
        using var mainDxgiDevice = mainD3DDevice.QueryInterface<IDXGIDevice>();
        using var adapter = mainDxgiDevice.GetAdapter();
        try
        {
            for (var index = 0; index < newSlots.Length; index++)
            {
                newSlots[index] = WorkerSlot.Create(
                    adapter,
                    mainD3DDevice,
                    mainD2DContext,
                    dwriteFactory,
                    resourceDocument,
                    width,
                    height);
            }

            _slots = newSlots;
            _document = document;
            _mainDevicePointer = mainD3DDevice.NativePointer;
            _width = width;
            _height = height;
            _pixelScale = ImageSourceDirect2DResource.GetPixelScale(mainD2DContext);
            _deviceCount = deviceCount;
            return true;
        }
        catch (Exception exception)
        {
            Direct2DFailureFilter.Log(exception, "worker pool creation");
            // Optimization cleanup must not hide the original initialization failure.
            foreach (var slot in newSlots)
                Direct2DFailureFilter.Release(slot, static value => value?.Dispose(), "worker slot release");

            _poolCreationFailed = true;
            return false;
        }
    }

    private CadRenderStatistics[] DrawOnWorkers(
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        IReadOnlyList<Direct2DParallelRenderBatch> batches)
    {
        var completed = new int[batches.Count];
        var workerStatistics = new CadRenderStatistics[batches.Count];
        try
        {
            Parallel.For(
                0,
                batches.Count,
                new ParallelOptions { MaxDegreeOfParallelism = batches.Count },
                index =>
                {
                    workerStatistics[index] = _slots![index].Draw(
                        document,
                        viewport,
                        options,
                        batches[index]);
                    Volatile.Write(ref completed[index], 1);
                });
            return workerStatistics;
        }
        catch
        {
            for (var index = 0; index < batches.Count; index++)
            {
                if (Volatile.Read(ref completed[index]) == 0)
                    continue;
                // Device-loss handling will rebuild the pool.
                Direct2DFailureFilter.Release(_slots![index], static slot => slot.ReleaseUnreadFrame(), "worker frame release");
            }

            throw;
        }
    }

    private void Composite(
        ID2D1DeviceContext mainContext,
        IReadOnlyList<Direct2DParallelRenderBatch> batches,
        out Direct2DMultiDeviceFrameLease? lease,
        out bool anyDrawImageSubmitted)
    {
        var activeLease = new Direct2DMultiDeviceFrameLease(batches.Count);
        lease = null;
        anyDrawImageSubmitted = false;
        var acquired = new bool[batches.Count];
        try
        {
            // Acquire every worker mutex before submitting any DrawImage so an acquisition failure
            // cannot release or dispose a bitmap that mainContext has already queued for drawing.
            for (var index = 0; index < batches.Count; index++)
            {
                var slot = _slots![index];
                slot.AcquireForMainRead();
                acquired[index] = true;
                activeLease.Add(slot);
            }

            lease = activeLease;
            for (var index = 0; index < batches.Count; index++)
            {
                var slot = _slots![index];
                mainContext.DrawImage(
                    slot.MainReadableBitmap,
                    null,
                    null,
                    Vortice.Direct2D1.InterpolationMode.NearestNeighbor,
                    CompositeMode.SourceOver);
                anyDrawImageSubmitted = true;
            }
        }
        catch
        {
            if (anyDrawImageSubmitted)
                throw;

            lease = null;
            activeLease.Dispose();
            for (var index = 0; index < batches.Count; index++)
            {
                if (acquired[index])
                    continue;
                // Device-loss handling will rebuild the pool.
                Direct2DFailureFilter.Release(_slots![index], static slot => slot.ReleaseUnreadFrame(), "worker frame release");
            }

            throw;
        }
    }

    public void ApplyChanges(CadDocument document, CadDocumentChangeSet changes)
    {
        try
        {
            if (_slots is not null && ReferenceEquals(_document, document))
                foreach (var slot in _slots)
                    slot.ApplyChanges(document, changes);
        }
        catch (Exception exception)
        {
            Direct2DFailureFilter.Log(exception, "worker change update");
            Reset();
        }
    }

    internal int PreparedEntityResourceCount => _slots?.Sum(slot => slot.PreparedEntityResourceCount) ?? 0;
    internal object? PoolIdentity => _slots;

    public void Reset()
    {
        if (_slots is not null)
        {
            // Reset is also used during device loss.
            foreach (var slot in _slots)
                Direct2DFailureFilter.Release(slot, static value => value.Dispose(), "worker slot release");
        }

        _slots = null;
        _document = null;
        _mainDevicePointer = 0;
        _width = 0;
        _height = 0;
        _deviceCount = 0;
        _poolCreationFailed = false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        Reset();
        _disposed = true;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(Direct2DMultiDeviceSceneRenderer));
    }

    internal sealed class WorkerSlot : IDisposable
    {
        private readonly object _useGate = new();
        private readonly ID3D11Device _d3dDevice;
        private readonly ID3D11DeviceContext _d3dContext;
        private readonly IDXGIDevice _dxgiDevice;
        private readonly ID2D1Factory1 _d2dFactory;
        private readonly ID2D1Device _d2dDevice;
        private readonly ID2D1DeviceContext _d2dContext;
        private readonly Direct2DSceneRender _renderer;
        private Direct2DWorkerRenderTarget _target;

        private WorkerSlot(
            ID3D11Device d3dDevice,
            ID3D11DeviceContext d3dContext,
            IDXGIDevice dxgiDevice,
            ID2D1Factory1 d2dFactory,
            ID2D1Device d2dDevice,
            ID2D1DeviceContext d2dContext,
            Direct2DSceneRender renderer,
            Direct2DWorkerRenderTarget target)
        {
            _d3dDevice = d3dDevice;
            _d3dContext = d3dContext;
            _dxgiDevice = dxgiDevice;
            _d2dFactory = d2dFactory;
            _d2dDevice = d2dDevice;
            _d2dContext = d2dContext;
            _renderer = renderer;
            _target = target;
        }

        public ID2D1Bitmap1 MainReadableBitmap => _target.MainReadableBitmap;
        public int PreparedEntityResourceCount => _renderer.PreparedEntityResourceCount;
        public void EnforceResourceBudget()
        {
            lock (_useGate) _renderer.EnforceResourceBudget();
        }

        public void ApplyChanges(CadDocument document, CadDocumentChangeSet changes)
        {
            lock (_useGate) _renderer.ApplyParallelChanges(document, changes);
        }

        public void Resize(ID3D11Device mainDevice, ID2D1DeviceContext mainContext, int width, int height)
        {
            lock (_useGate)
            {
                _d2dContext.Target = null;
                var next = Direct2DWorkerRenderTarget.Create(_d3dDevice, _d2dContext,
                    mainDevice, mainContext, width, height, crossDevice: true);
                var previous = _target;
                _target = next;
                previous.Dispose();
            }
        }

        public static WorkerSlot Create(
            IDXGIAdapter adapter,
            ID3D11Device mainD3DDevice,
            ID2D1DeviceContext mainD2DContext,
            IDWriteFactory dwriteFactory,
            CadRenderResourceBudget.DocumentLease resourceDocument,
            int width,
            int height)
        {
            ID3D11Device? d3dDevice = null;
            ID3D11DeviceContext? d3dContext = null;
            IDXGIDevice? dxgiDevice = null;
            ID2D1Factory1? d2dFactory = null;
            ID2D1Device? d2dDevice = null;
            ID2D1DeviceContext? d2dContext = null;
            Direct2DSceneRender? renderer = null;
            Direct2DWorkerRenderTarget? target = null;
            try
            {
                D3D11.D3D11CreateDevice(
                    adapter,
                    DriverType.Unknown,
                    DeviceCreationFlags.BgraSupport,
                    [
                        Vortice.Direct3D.FeatureLevel.Level_11_1,
                        Vortice.Direct3D.FeatureLevel.Level_11_0,
                        Vortice.Direct3D.FeatureLevel.Level_10_1,
                        Vortice.Direct3D.FeatureLevel.Level_10_0
                    ],
                    out var createdDevice,
                    out _,
                    out var createdContext).CheckError();
                d3dDevice = createdDevice;
                d3dContext = createdContext;

                dxgiDevice = d3dDevice.QueryInterface<IDXGIDevice>();
                d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(
                    D2DFactoryType.SingleThreaded);
                d2dDevice = d2dFactory.CreateDevice(dxgiDevice);
                d2dContext = d2dDevice.CreateDeviceContext(
                    DeviceContextOptions.EnableMultithreadedOptimizations);
                target = Direct2DWorkerRenderTarget.Create(d3dDevice, d2dContext,
                    mainD3DDevice, mainD2DContext, width, height, crossDevice: true);

                renderer = new Direct2DSceneRender(resourceDocument);
                renderer.ResetDeviceResources(
                    d2dFactory,
                    dwriteFactory,
                    d2dDevice,
                    d2dContext,
                    document: null,
                    prepareBackgroundResources: false);

                return new WorkerSlot(
                    d3dDevice,
                    d3dContext,
                    dxgiDevice,
                    d2dFactory,
                    d2dDevice,
                    d2dContext,
                    renderer,
                    target);
            }
            catch
            {
                Direct2DFailureFilter.Release(renderer, static value => value?.Dispose(), "worker renderer release");
                Direct2DFailureFilter.Release(d2dContext, static value => { if (value is not null) value.Target = null; }, "worker target unbind");
                Direct2DFailureFilter.Release(target, static value => value?.Dispose(), "worker target release");
                Direct2DFailureFilter.Release(d2dContext, static value => value?.Dispose(), "worker context release");
                Direct2DFailureFilter.Release(d2dDevice, static value => value?.Dispose(), "worker device release");
                Direct2DFailureFilter.Release(d2dFactory, static value => value?.Dispose(), "worker factory release");
                Direct2DFailureFilter.Release(dxgiDevice, static value => value?.Dispose(), "worker DXGI device release");
                Direct2DFailureFilter.Release(d3dContext, static value => value?.ClearState(), "worker D3D state clear");
                Direct2DFailureFilter.Release(d3dContext, static value => value?.Dispose(), "worker D3D context release");
                Direct2DFailureFilter.Release(d3dDevice, static value => value?.Dispose(), "worker D3D device release");
                throw;
            }
        }

        public CadRenderStatistics Draw(
            CadDocument document,
            CadViewport viewport,
            CadRenderOptions options,
            IReadOnlyList<CadEntity> entities)
        {
            lock (_useGate)
            {
                var mutexAcquired = false;
                var drawBegun = false;
                var frameBegun = false;
                var readyForMain = false;
                try
                {
                    _target.AcquireForDraw();
                    mutexAcquired = true;
                    _d2dContext.Target = _target.Target;
                    _renderer.BeginFrame(viewportZoom: viewport.Zoom);
                    frameBegun = true;
                    _renderer.PrepareParallelEntityResources(document, entities);
                    _d2dContext.BeginDraw();
                    drawBegun = true;
                    _d2dContext.Transform = System.Numerics.Matrix3x2.Identity;
                    _d2dContext.Clear(new Color4(0, 0, 0, 0));
                    _renderer.RenderEntityBatch(
                        document,
                        viewport,
                        options,
                        entities);
                    _d2dContext.EndDraw().CheckError();
                    drawBegun = false;
                    _renderer.CompleteFrame();
                    frameBegun = false;
                    readyForMain = true;
                    return _renderer.RenderStatistics;
                }
                finally
                {
                    if (drawBegun)
                    {
                        Direct2DFailureFilter.Release(_d2dContext, static value => value.EndDraw(), "worker EndDraw");
                    }
                    if (frameBegun)
                    {
                        Direct2DFailureFilter.Release(_renderer, static value => value.CompleteFrame(), "worker frame completion");
                    }
                    Direct2DFailureFilter.Release(_d2dContext, static value => value.Target = null, "worker target unbind");
                    if (mutexAcquired)
                    {
                        if (readyForMain)
                            _target.FinishDraw(true);
                        else
                            Direct2DFailureFilter.Release(_target, static value => value.FinishDraw(false), "worker mutex release");
                    }
                }
            }
        }

        public void AcquireForMainRead() =>
            _target.AcquireForRead();

        public void ReleaseToWorker() => _target.ReleaseRead();

        public void ReleaseUnreadFrame()
        {
            _target.ReleaseUnreadFrame();
        }

        public void Dispose()
        {
            lock (_useGate)
            {
                Direct2DFailureFilter.Release(_renderer, static value => value.Dispose(), "worker renderer release");
                Direct2DFailureFilter.Release(_d2dContext, static value => value.Target = null, "worker target unbind");
                _target.Dispose();
                _d2dContext.Dispose();
                _d2dDevice.Dispose();
                _d2dFactory.Dispose();
                _dxgiDevice.Dispose();
                Direct2DFailureFilter.Release(_d3dContext, static value => value.ClearState(), "worker D3D state clear");
                _d3dContext.Dispose();
                _d3dDevice.Dispose();
            }
        }

    }
}

internal sealed class Direct2DMultiDeviceFrameLease : IDisposable
{
    private readonly Direct2DMultiDeviceSceneRenderer.WorkerSlot[] _slots;
    private Action? _deferredCleanup;
    private int _count;
    private bool _disposed;

    public Direct2DMultiDeviceFrameLease(int capacity)
    {
        _slots =
            new Direct2DMultiDeviceSceneRenderer.WorkerSlot[Math.Max(0, capacity)];
    }

    public void Add(Direct2DMultiDeviceSceneRenderer.WorkerSlot slot)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(Direct2DMultiDeviceFrameLease));
        _slots[_count++] = slot;
    }

    public void DeferCleanup(Action cleanup)
    {
        if (_disposed)
            return;
        _deferredCleanup += cleanup;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        // Device recovery owns the worker pool after a release failure.
        for (var index = 0; index < _count; index++)
            Direct2DFailureFilter.Release(_slots[index], static slot => slot.ReleaseToWorker(), "worker read release");
        _disposed = true;
        var cleanup = _deferredCleanup;
        _deferredCleanup = null;
        if (cleanup is not null)
            Direct2DFailureFilter.Release(cleanup, static action => action(), "worker pool reset");
    }
}
