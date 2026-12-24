using System.Runtime.InteropServices;
using Avalonia;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using global::Avalonia.Media;
using global::Avalonia.Media.Imaging;
using global::Avalonia.Platform;
using global::Avalonia.Rendering.Composition;

namespace Direct2dCad.Avalonia.Controls;

/// <summary>
/// Windows Direct2D presenter for <see cref="CadCanvas"/>: imports keyed-mutex D3D11 shared textures into
/// Avalonia's compositor for zero CPU readback, with automatic CPU <see cref="WriteableBitmap"/> fallback
/// for headless smoke tests and environments without D3D11 interop.
/// </summary>
internal sealed class Direct2DCanvasPresenter(Direct2DImageRenderHost host) : ICadCanvasPresenter, ID3D11ImageSource
{
    private CadCanvas? _canvas;
    private WriteableBitmap? _bitmap;
    private GpuCanvasPresenter? _gpu;
    private int _gpuGeneration;
    private bool _attached;
    private bool _disposed;

    public int SurfaceWidth { get; private set; } = 1;
    public int SurfaceHeight { get; private set; } = 1;
    public string? GpuFailure { get; private set; }
    public long CpuReadbackFrames { get; private set; }
    public long GpuPresentedFrames => _gpu?.PresentedFrames ?? 0;

    public bool UsesD3D9Surface => false;

    public static void Register() =>
        CadCanvasPresenterRegistry.Register((_, session) =>
            session is Direct2DImageRenderHost d2d ? new Direct2DCanvasPresenter(d2d) : null);

    public void Attach(CadCanvas canvas)
    {
        if (_disposed || _attached)
            return;
        _canvas = canvas;
        _attached = true;
        host.AttachImageSource(this);
        _ = InitializeGpuAsync(++_gpuGeneration);
    }

    public void Detach()
    {
        if (!_attached)
            return;
        _attached = false;
        ++_gpuGeneration;
        ReleaseGpu();
        host.DetachImageSource();
        _bitmap?.Dispose();
        _bitmap = null;
        _canvas = null;
    }

    public void SetSize(int width, int height)
    {
        SurfaceWidth = width;
        SurfaceHeight = height;
    }

    public void SetSurface(nint surface9Ptr) { }

    public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null)
    {
        presentAction();
        if (_gpu is not null && _canvas is { } canvas)
        {
            try
            {
                _gpu.Present(canvas.Bounds.Size);
                return;
            }
            catch (Exception ex)
            {
                GpuFailure = ex.ToString();
                ReleaseGpu();
            }
        }
        CopyFrame();
    }

    public void Invalidate() => _canvas?.InvalidateVisual();
    public void Invalidate(IntRect dirtyRect) => _canvas?.InvalidateVisual();
    public void Invalidate(IReadOnlyList<IntRect> dirtyRects) => _canvas?.InvalidateVisual();

    public void Render(DrawingContext context, Rect bounds)
    {
        if (_bitmap is not null)
            context.DrawImage(_bitmap, bounds);
    }

    private async Task InitializeGpuAsync(int generation)
    {
        try
        {
            var canvas = _canvas;
            if (canvas is null)
                return;
            var compositor = ElementComposition.GetElementVisual(canvas)?.Compositor;
            if (compositor is null)
                return;
            var interop = await compositor.TryGetCompositionGpuInterop();
            if (!_attached || _disposed || generation != _gpuGeneration || interop is null || !GpuCanvasPresenter.Supports(interop))
                return;
            _gpu = new GpuCanvasPresenter(host, compositor, interop, () =>
            {
                if (_gpu is not null && _attached && !_disposed && _canvas is { } c)
                {
                    try
                    {
                        _gpu.Present(c.Bounds.Size);
                    }
                    catch (Exception ex)
                    {
                        GpuFailure = ex.ToString();
                        ReleaseGpu();
                        CopyFrame();
                    }
                }
            });
            ElementComposition.SetElementChildVisual(canvas, _gpu.Visual);
            _bitmap?.Dispose();
            _bitmap = null;
            canvas.InvalidateVisual();
        }
        catch (Exception ex)
        {
            if (generation == _gpuGeneration)
            {
                GpuFailure = ex.ToString();
                ReleaseGpu();
            }
        }
    }

    private void ReleaseGpu()
    {
        if (_gpu is null)
            return;
        var presenter = _gpu;
        _gpu = null;
        if (_canvas is { } canvas)
            ElementComposition.SetElementChildVisual(canvas, null);
        _ = DisposeGpuAsync(presenter);
    }

    private async Task DisposeGpuAsync(GpuCanvasPresenter presenter)
    {
        try
        {
            await presenter.DisposeAsync();
        }
        catch (Exception ex) { GpuFailure ??= ex.ToString(); }
    }

    private void CopyFrame()
    {
        if (!_attached || _disposed || _canvas is not { } canvas)
            return;
        var pixels = host.CaptureBackBufferPixels();
        if (pixels.Length != checked(SurfaceWidth * SurfaceHeight * 4))
            return;
        CpuReadbackFrames++;
        if (_bitmap is null || _bitmap.PixelSize.Width != SurfaceWidth || _bitmap.PixelSize.Height != SurfaceHeight)
        {
            _bitmap?.Dispose();
            var dpi = 96 * (global::Avalonia.Controls.TopLevel.GetTopLevel(canvas)?.RenderScaling ?? 1.0);
            _bitmap = new WriteableBitmap(new PixelSize(SurfaceWidth, SurfaceHeight), new Vector(dpi, dpi), PixelFormat.Bgra8888, AlphaFormat.Premul);
        }
        using (var frame = _bitmap.Lock())
        {
            for (var y = 0; y < SurfaceHeight; y++)
                Marshal.Copy(pixels, y * SurfaceWidth * 4, frame.Address + y * frame.RowBytes, SurfaceWidth * 4);
        }
        canvas.InvalidateVisual();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Detach();
    }
}
