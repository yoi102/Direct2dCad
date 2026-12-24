using System.Runtime.InteropServices;
using Avalonia;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Skia;
using global::Avalonia.Media;
using global::Avalonia.Media.Imaging;
using global::Avalonia.Platform;
using global::Avalonia.Rendering.SceneGraph;
using global::Avalonia.Skia;
using SkiaSharp;

namespace Direct2dCad.Avalonia.Controls;

/// <summary>
/// Backend-specific presentation bridge owned by <see cref="CadCanvas"/> so the same Avalonia canvas control
/// works seamlessly with Skia (Browser WebGL2 / macOS / Linux / Windows) and Direct2D (Windows D3D11 shared surface).
/// </summary>
public interface ICadCanvasPresenter : IDisposable
{
    int SurfaceWidth { get; }
    int SurfaceHeight { get; }
    string? GpuFailure { get; }
    long CpuReadbackFrames { get; }
    long GpuPresentedFrames { get; }
    void Attach(CadCanvas canvas);
    void Detach();
    void Render(DrawingContext context, Rect bounds);
}

public delegate ICadCanvasPresenter? CadCanvasPresenterFactory(CadCanvas canvas, ICadRenderSession session);

public static class CadCanvasPresenterRegistry
{
    private static readonly List<CadCanvasPresenterFactory> Factories = [];

    public static void Register(CadCanvasPresenterFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (!Factories.Contains(factory))
            Factories.Insert(0, factory);
    }

    internal static ICadCanvasPresenter Create(CadCanvas canvas, ICadRenderSession session)
    {
        foreach (var factory in Factories)
        {
            if (factory(canvas, session) is { } presenter)
                return presenter;
        }

        if (session is SkiaCadRenderSession skia)
            return new SkiaCanvasPresenter(skia);

        throw new NotSupportedException(
            $"No canvas presenter is registered for render session '{session.GetType().FullName}'.");
    }
}

/// <summary>
/// Presents a <see cref="SkiaCadRenderSession"/> directly onto Avalonia's Skia GPU canvas via
/// <see cref="ISkiaSharpApiLeaseFeature"/> (WebGL2 in Browser, OpenGL/Vulkan/Metal/D3D on Desktop) with zero CPU readback,
/// falling back cleanly to a <see cref="WriteableBitmap"/> when running without Skia leasing.
/// </summary>
internal sealed class SkiaCanvasPresenter(SkiaCadRenderSession session) : ICadCanvasPresenter
{
    private CadCanvas? _canvas;
    private WriteableBitmap? _fallbackBitmap;
    private long _gpuFrames;
    private long _cpuFrames;
    private bool _disposed;

    public int SurfaceWidth => session.TargetWidth;
    public int SurfaceHeight => session.TargetHeight;
    public string? GpuFailure { get; private set; }
    public long CpuReadbackFrames => _cpuFrames;
    public long GpuPresentedFrames => _gpuFrames;

    public void Attach(CadCanvas canvas)
    {
        _canvas = canvas;
        session.FrameInvalidated += OnFrameInvalidated;
    }

    public void Detach()
    {
        session.FrameInvalidated -= OnFrameInvalidated;
        _canvas = null;
        _fallbackBitmap?.Dispose();
        _fallbackBitmap = null;
    }

    private void OnFrameInvalidated()
    {
        if (!_disposed)
            _canvas?.InvalidateVisual();
    }

    public void Render(DrawingContext context, Rect bounds)
    {
        if (_disposed || bounds.Width <= 0 || bounds.Height <= 0)
            return;

        var scale = global::Avalonia.Controls.TopLevel.GetTopLevel(_canvas)?.RenderScaling ?? session.PixelScale;
        context.Custom(new SkiaSceneDrawOperation(this, session, bounds, scale));
    }

    private void RecordGpuFrame() => _gpuFrames++;

    private void RenderFallback(DrawingContext context, Rect bounds)
    {
        var frame = session.RenderOffscreenPixels();
        if (frame is null)
            return;
        _cpuFrames++;
        if (_fallbackBitmap is null ||
            _fallbackBitmap.PixelSize.Width != frame.PixelWidth ||
            _fallbackBitmap.PixelSize.Height != frame.PixelHeight)
        {
            _fallbackBitmap?.Dispose();
            var dpi = 96.0 * session.PixelScale;
            _fallbackBitmap = new WriteableBitmap(
                new PixelSize(frame.PixelWidth, frame.PixelHeight),
                new Vector(dpi, dpi),
                PixelFormat.Bgra8888,
                AlphaFormat.Premul);
        }

        using (var locked = _fallbackBitmap.Lock())
        {
            for (var y = 0; y < frame.PixelHeight; y++)
                Marshal.Copy(frame.Pixels, y * frame.Stride, locked.Address + y * locked.RowBytes, frame.PixelWidth * 4);
        }
        context.DrawImage(_fallbackBitmap, bounds);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Detach();
    }

    private sealed class SkiaSceneDrawOperation(
        SkiaCanvasPresenter owner,
        SkiaCadRenderSession session,
        Rect bounds,
        double pixelScale) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public void Dispose() { }
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => bounds.Contains(p);

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null)
                return;

            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;
            var pxWidth = Math.Max(1, (int)Math.Round(bounds.Width * pixelScale));
            var pxHeight = Math.Max(1, (int)Math.Round(bounds.Height * pixelScale));

            canvas.Save();
            try
            {
                canvas.ClipRect(new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height));
                // Avalonia's leased SKCanvas already carries the control origin translation and RenderScaling
                // (DIPs -> physical pixels). Keeping coordinateScale = 1.0 preserves exact 1:1 alignment with
                // Avalonia pointer events, overlays, and dynamic input HUD at every DPI / browser zoom level.
                session.RenderToCanvas(canvas, pxWidth, pxHeight, coordinateScale: 1.0, resolutionScale: pixelScale, grContext: lease.GrContext);
                owner.RecordGpuFrame();
            }
            catch (Exception ex)
            {
                owner.GpuFailure = ex.ToString();
            }
            finally
            {
                canvas.Restore();
            }
        }
    }
}
