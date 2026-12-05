using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Direct2dCad.Rendering.Direct2D.Hosting;

// Target lifetime is independent of the worker device and entity resource cache.
internal sealed class Direct2DWorkerRenderTarget : IDisposable
{
    private ID3D11Texture2D? _texture;
    private ID3D11Texture2D? _mainTexture;
    private IDXGIKeyedMutex? _workerMutex;
    private IDXGIKeyedMutex? _mainMutex;
    private bool _disposed;
    public ID2D1Bitmap1 Target { get; private set; } = null!;
    public ID2D1Bitmap1 MainReadableBitmap { get; private set; } = null!;

    /// <summary>Physical pixels per DIP this target was created for; workers must draw at the same density.</summary>
    public double PixelScale { get; private set; } = 1.0;

    public static Direct2DWorkerRenderTarget Create(
        ID3D11Device workerDevice, ID2D1DeviceContext workerContext,
        ID3D11Device mainDevice, ID2D1DeviceContext mainContext,
        int width, int height, bool crossDevice)
    {
        var result = new Direct2DWorkerRenderTarget();
        try
        {
            // width and height are DIPs. The worker draws at the main target's pixel density, so its bitmap
            // composites one to one; the worker context carries the same DPI.
            var pixelScale = ImageSourceDirect2DResource.GetPixelScale(mainContext);
            var dpi = (float)(96.0 * pixelScale);
            result.PixelScale = pixelScale;
            workerContext.Dpi = new(dpi, dpi);
            result._texture = workerDevice.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)ImageSourceDirect2DResource.ToPixels(width, pixelScale),
                Height = (uint)ImageSourceDirect2DResource.ToPixels(height, pixelScale),
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                MiscFlags = crossDevice ? ResourceOptionFlags.SharedKeyedMutex : ResourceOptionFlags.None
            });
            result.Target = CreateBitmap(workerContext, result._texture, BitmapOptions.Target, dpi);
            if (crossDevice)
            {
                result._workerMutex = result._texture.QueryInterface<IDXGIKeyedMutex>();
                using var resource = result._texture.QueryInterface<IDXGIResource>();
                result._mainTexture = mainDevice.OpenSharedResource<ID3D11Texture2D>(resource.SharedHandle);
                result._mainMutex = result._mainTexture.QueryInterface<IDXGIKeyedMutex>();
            }
            result.MainReadableBitmap = CreateBitmap(mainContext,
                result._mainTexture ?? result._texture, BitmapOptions.None, dpi);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    public void AcquireForDraw() => AcquireMutex(_workerMutex, 0, uint.MaxValue);
    public void FinishDraw(bool ready)
    {
        if (_disposed) return;
        _workerMutex?.ReleaseSync(ready ? 1u : 0u);
    }
    public void AcquireForRead() => AcquireMutex(_mainMutex, 1, uint.MaxValue);
    public void ReleaseRead()
    {
        if (_disposed) return;
        _mainMutex?.ReleaseSync(0);
    }
    public void ReleaseUnreadFrame()
    {
        if (_disposed) return;
        if (_mainMutex is not null && TryAcquireMutex(_mainMutex, 1, 0))
            _mainMutex.ReleaseSync(0);
    }

    private static unsafe void AcquireMutex(IDXGIKeyedMutex? mutex, ulong key, uint timeoutMilliseconds)
    {
        if (mutex is null)
            return;
        if (!TryAcquireMutex(mutex, key, timeoutMilliseconds))
            throw new TimeoutException($"Timed out acquiring worker DXGI keyed mutex for key {key}.");
    }

    private static unsafe bool TryAcquireMutex(IDXGIKeyedMutex mutex, ulong key, uint timeoutMilliseconds)
    {
        var pointer = mutex.NativePointer;
        var result = ((delegate* unmanaged[Stdcall]<nint, ulong, uint, int>)(*(nint**)pointer)[8])(pointer, key, timeoutMilliseconds);
        if (result == 258) // WAIT_TIMEOUT
            return false;
        System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(result);
        // S_OK (0) and WAIT_ABANDONED (0x80) both grant ownership of the mutex to the caller.
        if (result != 0 && result != 0x80)
            throw new InvalidOperationException($"Unexpected worker DXGI keyed mutex result 0x{result:X}.");
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        MainReadableBitmap?.Dispose();
        MainReadableBitmap = null!;
        Target?.Dispose();
        Target = null!;
        _mainMutex?.Dispose();
        _mainMutex = null;
        _mainTexture?.Dispose();
        _mainTexture = null;
        _workerMutex?.Dispose();
        _workerMutex = null;
        _texture?.Dispose();
        _texture = null;
    }

    private static ID2D1Bitmap1 CreateBitmap(ID2D1DeviceContext context,
        ID3D11Texture2D texture, BitmapOptions options, float dpi)
    {
        using var surface = texture.QueryInterface<IDXGISurface>();
        return context.CreateBitmapFromDxgiSurface(surface, new BitmapProperties1
        {
            PixelFormat = new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            DpiX = dpi,
            DpiY = dpi,
            BitmapOptions = options
        });
    }
}
