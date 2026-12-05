using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Direct3D9;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using D3D9Api = Vortice.Direct3D9.D3D9;
using D3D9Format = Vortice.Direct3D9.Format;
using DXGIFormat = Vortice.DXGI.Format;

namespace Direct2dCad.Rendering.Direct2D.Hosting;

internal sealed class ImageSourceDirect2DResource : IDisposable
{
    private readonly List<IntRect> _presentDirtyRects = new(8);
    private readonly CadScreenRect[] _singleDirtyRect = new CadScreenRect[1];
    private readonly Action _presentBackBuffer;
    private readonly Func<ID2D1DeviceContext, Result>? _endDrawOverride;
    private readonly Action? _beforeDeviceResourcesReleased;
    private ID2D1Factory1? _d2dFactory;
    private ID2D1Device? _d2dDevice;
    private ID2D1DeviceContext? _d2dContext;

    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private IDXGIDevice? _dxgiDevice;

    private IDirect3D9Ex? _d3d9;
    private IDirect3DDevice9Ex? _d3d9Device;

    private ID3D11Texture2D? _d3d11RenderTarget;
    private ID3D11Texture2D? _d3d11BackBuffer;
    private IDXGISurface? _dxgiSurface;
    private ID2D1Bitmap1? _targetBitmap;
    private ID3D11Texture2D? _baseSceneTexture;
    private ID3D11Texture2D? _interactionSnapshotTexture;
    private IDXGISurface? _interactionSnapshotSurface;
    private ID2D1Bitmap1? _interactionSnapshotBitmap;

    private IDirect3DTexture9? _sharedTexture9;
    private IDirect3DSurface9? _sharedSurface9;
    internal nint SharedSurface9Pointer => _sharedSurface9?.NativePointer ?? 0; // Diagnostics for tests.

    private IDWriteFactory? _dwriteFactory;
    private ID3D11ImageSource? _imageSource;

    // The renderer works in DIPs (_width x _height); the textures hold physical pixels. The device context
    // and every bitmap that is drawn back carry DPI 96 x _pixelScale, so Direct2D maps one to the other.
    private int _width;
    private int _height;
    private int _pixelWidth;
    private int _pixelHeight;
    private double _pixelScale = 1.0;

    private Vortice.Direct3D.FeatureLevel _featureLevel;
    private bool _usingWarp;
    private CadGraphicsDeviceMode _graphicsDeviceMode = CadGraphicsDeviceMode.Automatic;
    private bool _disposed;
    private bool _isDrawing;
    private bool _surfaceBound;
    private bool _surfaceBindingAttempted;
    private int _deviceGeneration;
    private IReadOnlyList<CadScreenRect>? _pendingPresentDirtyRects;

    /// <summary>Incremented each time device resources are torn down for recovery.</summary>
    internal int DeviceGeneration => _deviceGeneration;

    /// <summary>Target size in DIPs, the unit the renderer and viewport use.</summary>
    public int Width => _width;
    public int Height => _height;
    /// <summary>Target size in physical pixels: the textures, captures and shared frames.</summary>
    public int PixelWidth => _pixelWidth;
    public int PixelHeight => _pixelHeight;
    /// <summary>Physical pixels per DIP.</summary>
    public double PixelScale => _pixelScale;
    internal float Dpi => (float)(96.0 * _pixelScale);
    public bool UsingWarp => _usingWarp;
    public CadGraphicsDeviceMode GraphicsDeviceMode => _graphicsDeviceMode;
    public Vortice.Direct3D.FeatureLevel FeatureLevel => _featureLevel;

    public IDWriteFactory? DwriteFactory => _dwriteFactory;

    public Direct2DSharedGpuFrame CreateSharedGpuFrame()
    {
        ThrowIfDisposed(); EnsureTargetReady();
        return new(_d3dDevice!, _pixelWidth, _pixelHeight);
    }
    /// <summary>False once the device or size changed and the frame can never be published again.</summary>
    public bool IsSharedGpuFrameCurrent(Direct2DSharedGpuFrame frame) =>
        !_disposed && _d3dDevice is not null &&
        frame.Width == _pixelWidth && frame.Height == _pixelHeight && frame.DevicePointer == _d3dDevice.NativePointer;

    public bool TryPublishSharedGpuFrame(Direct2DSharedGpuFrame frame)
    {
        ThrowIfDisposed(); EnsureTargetReady();
        return frame.Width == _pixelWidth && frame.Height == _pixelHeight && frame.DevicePointer == _d3dDevice!.NativePointer &&
            frame.TryPublish(_d3dContext!, _d3d11BackBuffer!);
    }

    public ID3D11Device? D3DDevice
    {
        get
        {
            ThrowIfDisposed();
            return _d3dDevice;
        }
    }

    public ID2D1DeviceContext? Context
    {
        get
        {
            ThrowIfDisposed();
            return _d2dContext;
        }
    }

    public ID2D1Factory1? Factory
    {
        get
        {
            ThrowIfDisposed();
            return _d2dFactory;
        }
    }

    public ID2D1Device? Device
    {
        get
        {
            ThrowIfDisposed();
            return _d2dDevice;
        }
    }

    internal ID3D11ImageSource? ImageSource => _imageSource;

    public bool IsTargetReady => _surfaceBound &&
        _imageSource != null &&
        HasImageTargetResources;

    private bool HasImageTargetResources =>
        _d3d11BackBuffer != null &&
        _targetBitmap != null &&
        (!UsesD3D9Surface || _d3d11RenderTarget != null && _sharedSurface9 != null);

    // Only WPF's D3DImage shows frames through a D3D9 surface; other hosts take them from the back buffer.
    private bool UsesD3D9Surface => _imageSource?.UsesD3D9Surface ?? true;

    public bool HasBaseSceneSnapshot => _baseSceneTexture is not null;

    public ImageSourceDirect2DResource(
        Func<ID2D1DeviceContext, Result>? endDrawOverride = null,
        Action? beforeDeviceResourcesReleased = null)
    {
        _endDrawOverride = endDrawOverride;
        _beforeDeviceResourcesReleased = beforeDeviceResourcesReleased;
        _presentBackBuffer = PresentBackBuffer;
        try
        {
            CreateD2DFactory();
            CreateD3D11Device();
            CreateD2DDeviceAndContext();
            GetDWriteFactory();
        }
        catch
        {
            ReleaseDeviceResources();
            throw;
        }
    }

    public void SetTarget(ID3D11ImageSource imageSource) => SetTarget(imageSource, _pixelScale);

    /// <summary>Renders into <paramref name="imageSource"/>, whose surface is <paramref name="pixelScale"/> pixels per DIP.</summary>
    public void SetTarget(ID3D11ImageSource imageSource, double pixelScale)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(imageSource);
        pixelScale = NormalizePixelScale(pixelScale);
        if (ReferenceEquals(_imageSource, imageSource) && _surfaceBound)
            return;
        if (_isDrawing)
            throw new InvalidOperationException("Cannot change target between BeginDraw and EndDraw.");

        // A failed detach must leave the previous owner and its native surface alive.
        if (!ReferenceEquals(_imageSource, imageSource))
        {
            DetachImageSurface();
            _imageSource = imageSource;
        }

        // The image source reports its surface in physical pixels. When it is the surface this target sized,
        // keep the DIP size it was sized for; otherwise derive one that the pixels cover.
        var pixelWidth = Math.Max(1, imageSource.SurfaceWidth);
        var pixelHeight = Math.Max(1, imageSource.SurfaceHeight);
        var sameScale = pixelScale == _pixelScale;
        var width = sameScale && _width > 0 && pixelWidth == _pixelWidth
            ? _width
            : Math.Max(1, (int)Math.Ceiling(pixelWidth / pixelScale - 1e-3));
        var height = sameScale && _height > 0 && pixelHeight == _pixelHeight
            ? _height
            : Math.Max(1, (int)Math.Ceiling(pixelHeight / pixelScale - 1e-3));

        SetSize(width, height, pixelScale, pixelWidth, pixelHeight);
    }

    public void SetGraphicsDeviceMode(CadGraphicsDeviceMode mode)
    {
        ThrowIfDisposed();

        if (!Enum.IsDefined(mode))
            mode = CadGraphicsDeviceMode.Automatic;

        if (_graphicsDeviceMode == mode)
            return;

        _graphicsDeviceMode = mode;
        RecoverFromDeviceLoss();
    }

    internal void DetachTarget()
    {
        ThrowIfDisposed();
        if (_isDrawing)
            throw new InvalidOperationException("Cannot detach target between BeginDraw and EndDraw.");
        DetachImageSurface();
        _imageSource = null;
    }

    public void SetSize(int width, int height) => SetSize(width, height, _pixelScale);

    /// <summary>Sizes the target in DIPs, backed by <paramref name="pixelScale"/> physical pixels per DIP.</summary>
    public void SetSize(int width, int height, double pixelScale)
    {
        pixelScale = NormalizePixelScale(pixelScale);
        SetSize(width, height, pixelScale, ToPixels(width, pixelScale), ToPixels(height, pixelScale));
    }

    /// <summary>
    /// Sizes the target in whole DIPs over exactly <paramref name="pixelWidth"/> x <paramref name="pixelHeight"/>
    /// physical pixels: the size the host shows. A control 1000.8 DIPs wide at 125% is 1251 pixels, a fraction
    /// of a DIP short of its whole-DIP view; a 1252-pixel surface would be resampled into it and blur.
    /// </summary>
    public void SetSize(int width, int height, double pixelScale, int pixelWidth, int pixelHeight)
    {
        ThrowIfDisposed();

        if (_imageSource == null)
            throw new InvalidOperationException("ID3D11ImageSource is not set. Call SetTarget first.");

        width = Math.Max(1, width);
        height = Math.Max(1, height);
        pixelScale = NormalizePixelScale(pixelScale);
        pixelWidth = ClampPixels(pixelWidth, width, pixelScale);
        pixelHeight = ClampPixels(pixelHeight, height, pixelScale);

        if (_width == width && _height == height && _pixelScale == pixelScale &&
            _pixelWidth == pixelWidth && _pixelHeight == pixelHeight && HasImageTargetResources)
        {
            if (!_surfaceBound) BindImageSurface();
            return;
        }

        if (_isDrawing)
            throw new InvalidOperationException("Cannot resize target between BeginDraw and EndDraw.");

        if (NeedsDeviceRecovery)
        {
            // There is no device to create a target on (a driver reset that has not recovered yet). Keep the
            // size; recovery creates the target at it.
            _width = width;
            _height = height;
            _pixelScale = pixelScale;
            _pixelWidth = pixelWidth;
            _pixelHeight = pixelHeight;
            return;
        }

        DetachImageSurface();
        _width = width;
        _height = height;
        _pixelScale = pixelScale;
        _pixelWidth = pixelWidth;
        _pixelHeight = pixelHeight;

        ReleaseImageTarget();

        try
        {
            BeforeSetSizeTextureCreationForTesting?.Invoke();
            CreateD3D11RenderTargetTexture();
            CreateD2DTargetBitmap();
            if (UsesD3D9Surface)
                CreateD3D9SharedSurface();

            if (_d2dFactory is null || _dwriteFactory is null || _d2dContext is null)
                throw new InvalidOperationException("Failed to create necessary Direct2D resources.");

            _d2dContext.Target = _targetBitmap;
            ApplyContextDpi();

            BindImageSurface();
        }
        catch (Exception ex) when (Direct2DDeviceFailureClassifier.IsRecoverable(ex))
        {
            // A GPU reset, RDP reconnect or display switch often fires WM_DPICHANGED / SizeChanged before EndDraw()
            // observes the lost device. Enter the normal recovery path instead of crashing the UI thread or leaving
            // IsTargetReady=false with NeedsDeviceRecovery=false.
            _surfaceBound = false;
            ReleaseImageTarget();
            NeedsDeviceRecovery = true;
            try
            {
                RecoverFromDeviceLoss();
            }
            catch
            {
                // NeedsDeviceRecovery stays true; the host retries on its next frame.
            }
        }
        catch
        {
            _surfaceBound = false;
            ReleaseImageTarget();
            throw;
        }
    }

    /// <summary>Supported range of physical pixels per DIP; anything else is treated as 1.</summary>
    internal static double NormalizePixelScale(double pixelScale) =>
        double.IsFinite(pixelScale) && pixelScale >= 0.5 && pixelScale <= 8.0 ? pixelScale : 1.0;

    // A tiny tolerance keeps 1000 DIPs at 125% at 1250 pixels instead of 1251, and a layout size such as
    // 1000.8 DIPs (1251 pixels at 125%, give or take rounding noise) at 1251.
    internal static int ToPixels(double dips, double pixelScale) =>
        Math.Max(1, (int)Math.Ceiling(dips * pixelScale - 1e-3));

    // Pixels for a whole-DIP extent: never more than it covers, and at most one DIP short of it.
    private static int ClampPixels(int pixels, int dips, double pixelScale) =>
        Math.Clamp(pixels, ToPixels(Math.Max(1, dips - 1), pixelScale), ToPixels(dips, pixelScale));

    /// <summary>Physical pixels per DIP of a device context, from its DPI.</summary>
    internal static double GetPixelScale(ID2D1DeviceContext context) =>
        NormalizePixelScale(context.Dpi.Width / 96.0);

    private void ApplyContextDpi()
    {
        if (_d2dContext is not null)
            _d2dContext.Dpi = new(Dpi, Dpi);
    }

    /// <summary>The physical pixels a DIP rectangle touches, clipped to the target.</summary>
    private bool TryGetPixelBounds(CadScreenRect rect, out int left, out int top, out int right, out int bottom)
    {
        left = (int)Math.Clamp(Math.Floor(rect.X * _pixelScale), 0, _pixelWidth);
        top = (int)Math.Clamp(Math.Floor(rect.Y * _pixelScale), 0, _pixelHeight);
        right = (int)Math.Clamp(Math.Ceiling(((long)rect.X + rect.Width) * _pixelScale), left, _pixelWidth);
        bottom = (int)Math.Clamp(Math.Ceiling(((long)rect.Y + rect.Height) * _pixelScale), top, _pixelHeight);
        return right > left && bottom > top;
    }

    private void DetachImageSurface()
    {
        if (_surfaceBindingAttempted && _imageSource is not null && _sharedSurface9 is not null)
            _imageSource.SetSurface(nint.Zero);
        _surfaceBound = false;
        _surfaceBindingAttempted = false;
    }

    private void BindImageSurface()
    {
        _surfaceBound = false;
        _surfaceBindingAttempted = true;
        _imageSource!.SetSurface(_sharedSurface9?.NativePointer ?? nint.Zero);
        _surfaceBound = true;
        _imageSource.Invalidate();
    }

    public void BeginDraw()
    {
        ThrowIfDisposed();
        EnsureTargetReady();

        if (_isDrawing)
            throw new InvalidOperationException("BeginDraw has already been called.");

        _d2dContext.BeginDraw();
        _isDrawing = true;
    }

    public void EndDraw(CadScreenRect? dirtyRect = null, bool present = true)
    {
        if (dirtyRect is not { IsEmpty: false } rect)
        {
            EndDraw((IReadOnlyList<CadScreenRect>?)null, present);
            return;
        }

        _singleDirtyRect[0] = rect;
        EndDraw(_singleDirtyRect, present);
    }

    public void EndDraw(
        IReadOnlyList<CadScreenRect>? dirtyRects,
        bool present = true)
    {
        ThrowIfDisposed();

        if (_d2dContext is null)
            throw new InvalidOperationException("Direct2D device context is not created.");

        if (!_isDrawing)
            throw new InvalidOperationException("BeginDraw has not been called.");

        try
        {
            var result = _endDrawOverride is null
                ? _d2dContext.EndDraw()
                : _endDrawOverride(_d2dContext);
            _isDrawing = false;

            if (result.Failure)
            {
                if (Direct2DDeviceFailureClassifier.IsRecoverable(result))
                {
                    try
                    {
                        RecoverFromDeviceLoss();
                    }
                    catch
                    {
                        // NeedsDeviceRecovery stays set; the host retries before its next frame.
                    }
                    throw new Direct2DDeviceResourcesRecreatedException(result);
                }

                result.CheckError();
            }

            if (!present)
                return;

            _pendingPresentDirtyRects = dirtyRects;
            try
            {
                if (_imageSource is not null)
                    _imageSource.Present(
                        _presentBackBuffer,
                        dirtyRects is { Count: > 0 }
                            ? PrepareIntRects(dirtyRects)
                            : null);
                else
                    PresentBackBuffer();
            }
            finally
            {
                _pendingPresentDirtyRects = null;
            }
        }
        finally
        {
            _isDrawing = false;
        }
    }

    public void DrawFrame(
        Action<ID2D1DeviceContext> drawAction,
        CadScreenRect? dirtyRect = null,
        bool present = true)
    {
        if (drawAction == null)
            throw new ArgumentNullException(nameof(drawAction));

        EnsureTargetReady();

        BeginDraw();
        try
        {
            drawAction(_d2dContext);
        }
        catch
        {
            AbortDraw();
            throw;
        }
        EndDraw(dirtyRect, present);
    }

    public void DrawFrame(
        Action<ID2D1DeviceContext> drawAction,
        IReadOnlyList<CadScreenRect>? dirtyRects,
        bool present = true)
    {
        if (drawAction == null)
            throw new ArgumentNullException(nameof(drawAction));

        EnsureTargetReady();

        BeginDraw();
        try
        {
            drawAction(_d2dContext);
        }
        catch
        {
            AbortDraw();
            throw;
        }
        EndDraw(dirtyRects, present);
    }

    private void AbortDraw()
    {
        try
        {
            // End the native batch without publishing a partially drawn frame.
            _d2dContext?.EndDraw();
        }
        catch
        {
            // Preserve the original callback exception.
        }
        finally
        {
            _isDrawing = false;
        }
    }

    public bool CaptureBaseScene(IReadOnlyList<CadScreenRect>? dirtyRects)
    {
        ThrowIfDisposed();
        EnsureTargetReady();
        if (_isDrawing || _d3dDevice is null || _d3dContext is null)
            return false;

        try
        {
            EnsureBaseSceneResources();
            CopyTextureRegions(
                _d3d11BackBuffer!,
                _baseSceneTexture,
                dirtyRects);
            return true;
        }
        catch (Exception exception)
        {
            // A lost device or failed GPU copy only costs the cache: the next frame redraws in full.
            // Anything else is a defect and is logged and rethrown, not retried as if the device were lost.
            ReleaseBaseScene();
            if (!Direct2DFailureFilter.IsGraphicsFailure(exception, "base scene capture"))
                throw;
            return false;
        }
    }

    public bool RestoreBaseScene(IReadOnlyList<CadScreenRect>? dirtyRects)
    {
        ThrowIfDisposed();
        EnsureTargetReady();
        if (_isDrawing || _d3dContext is null || _baseSceneTexture is null)
            return false;

        try
        {
            CopyTextureRegions(
                _baseSceneTexture,
                _d3d11BackBuffer!,
                dirtyRects);
            return true;
        }
        catch (Exception exception)
        {
            ReleaseBaseScene();
            if (!Direct2DFailureFilter.IsGraphicsFailure(exception, "base scene restore"))
                throw;
            return false;
        }
    }

    [MemberNotNull(nameof(_baseSceneTexture))]
    private void EnsureBaseSceneResources()
    {
        if (_baseSceneTexture is not null)
            return;
        if (_d3dDevice is null)
            throw new InvalidOperationException("Direct3D device resources are not ready.");

        _baseSceneTexture = _d3dDevice.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_pixelWidth,
            Height = (uint)_pixelHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGIFormat.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        });
    }

    private void CopyTextureRegions(
        ID3D11Texture2D source,
        ID3D11Texture2D destination,
        IReadOnlyList<CadScreenRect>? dirtyRects)
    {
        if (_d3dContext is null)
            throw new InvalidOperationException("Direct3D device context is not ready.");
        BeforeSnapshotCopyForTesting?.Invoke();

        if (dirtyRects is not { Count: > 0 })
        {
            _d3dContext.CopyResource(destination, source);
            // Both textures stay on this device. Submission order is sufficient;
            // the shared WPF surface is still flushed by PresentBackBuffer.
            return;
        }

        foreach (var dirtyRect in dirtyRects)
        {
            if (!TryGetPixelBounds(dirtyRect, out var left, out var top, out var right, out var bottom))
                continue;

            _d3dContext.CopySubresourceRegion(
                destination,
                0,
                (uint)left,
                (uint)top,
                0,
                source,
                0,
                new Box(left, top, 0, right, bottom, 1));
        }
    }

    public bool CaptureFrameSnapshot()
    {
        ThrowIfDisposed();
        EnsureTargetReady();
        if (_isDrawing || _d3dDevice is null || _d3dContext is null || _d2dContext is null)
            return false;

        try
        {
            EnsureFrameSnapshotResources();
            BeforeSnapshotCopyForTesting?.Invoke();
            _d3dContext.CopyResource(_interactionSnapshotTexture, _d3d11BackBuffer);
            _d3dContext.Flush();
            return true;
        }
        catch (Exception exception)
        {
            ReleaseFrameSnapshot();
            if (!Direct2DFailureFilter.IsGraphicsFailure(exception, "frame snapshot capture"))
                throw;
            return false;
        }
    }

    internal byte[] CaptureBackBufferPixels()
    {
        ThrowIfDisposed();
        EnsureTargetReady();
        if (_isDrawing ||
            _d3dDevice is null ||
            _d3dContext is null ||
            _d3d11BackBuffer is null)
        {
            return [];
        }

        return CaptureTexturePixels(_d3d11BackBuffer);
    }

    internal byte[] CapturePresentedPixels()
    {
        ThrowIfDisposed();
        EnsureTargetReady();
        // Without a D3D9 surface the back buffer is what the host presents.
        var presented = UsesD3D9Surface ? _d3d11RenderTarget : _d3d11BackBuffer;
        if (_isDrawing ||
            _d3dDevice is null ||
            _d3dContext is null ||
            presented is null)
        {
            return [];
        }

        return CaptureTexturePixels(presented);
    }

    private byte[] CaptureTexturePixels(ID3D11Texture2D source)
    {
        if (_d3dDevice is null || _d3dContext is null)
            return [];

        using var staging = _d3dDevice.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_pixelWidth,
            Height = (uint)_pixelHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGIFormat.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        });
        _d3dContext.CopyResource(staging, source);
        _d3dContext.Flush();

        _d3dContext.Map(
            staging,
            0,
            MapMode.Read,
            Vortice.Direct3D11.MapFlags.None,
            out var mapped).CheckError();
        try
        {
            var rowBytes = checked(_pixelWidth * 4);
            var pixels = new byte[checked(rowBytes * _pixelHeight)];
            for (var row = 0; row < _pixelHeight; row++)
            {
                Marshal.Copy(
                    IntPtr.Add(mapped.DataPointer, checked((int)(row * mapped.RowPitch))),
                    pixels,
                    row * rowBytes,
                    rowBytes);
            }

            return pixels;
        }
        finally
        {
            _d3dContext.Unmap(staging, 0);
        }
    }

    public bool DrawFrameSnapshot(
        System.Numerics.Matrix3x2 screenTransform,
        Color4 background,
        Vortice.Direct2D1.InterpolationMode interpolationMode,
        Action<ID2D1DeviceContext>? drawAfterSnapshot = null)
    {
        ThrowIfDisposed();
        if (_interactionSnapshotBitmap is null || !IsTargetReady)
            return false;

        DrawFrame(context =>
        {
            var previousTransform = context.Transform;
            var previousAntialiasMode = context.AntialiasMode;
            try
            {
                context.Transform = System.Numerics.Matrix3x2.Identity;
                context.Clear(background);
                context.Transform = screenTransform;
                context.AntialiasMode = AntialiasMode.Aliased;
                // The snapshot's own size in DIPs, so its pixels land one to one on the target's.
                context.DrawBitmap(
                    _interactionSnapshotBitmap,
                    new RawRectF(0, 0, (float)(_pixelWidth / _pixelScale), (float)(_pixelHeight / _pixelScale)),
                    1.0f,
                    interpolationMode,
                    null,
                    null);
            }
            finally
            {
                context.AntialiasMode = previousAntialiasMode;
                context.Transform = previousTransform;
            }

            drawAfterSnapshot?.Invoke(context);
        });
        return true;
    }

    [MemberNotNull(
        nameof(_interactionSnapshotTexture),
        nameof(_interactionSnapshotSurface),
        nameof(_interactionSnapshotBitmap))]
    private void EnsureFrameSnapshotResources()
    {
        if (_interactionSnapshotTexture is not null &&
            _interactionSnapshotSurface is not null &&
            _interactionSnapshotBitmap is not null)
        {
            return;
        }

        if (_d3dDevice is null || _d2dContext is null)
            throw new InvalidOperationException("Direct2D device resources are not ready.");

        ReleaseFrameSnapshot();
        try
        {
            var description = new Texture2DDescription
            {
                Width = (uint)_pixelWidth,
                Height = (uint)_pixelHeight,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGIFormat.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None
            };
            _interactionSnapshotTexture = _d3dDevice.CreateTexture2D(description);
            _interactionSnapshotSurface =
                _interactionSnapshotTexture.QueryInterface<IDXGISurface>();
            _interactionSnapshotBitmap = _d2dContext.CreateBitmapFromDxgiSurface(
                _interactionSnapshotSurface,
                new BitmapProperties1
                {
                    PixelFormat = new PixelFormat(
                        DXGIFormat.B8G8R8A8_UNorm,
                        Vortice.DCommon.AlphaMode.Ignore),
                    DpiX = Dpi,
                    DpiY = Dpi,
                    BitmapOptions = BitmapOptions.None
                });
        }
        catch
        {
            ReleaseFrameSnapshot();
            throw;
        }
    }

    public void ReleaseFrameSnapshot()
    {
        _interactionSnapshotBitmap?.Dispose();
        _interactionSnapshotBitmap = null;

        _interactionSnapshotSurface?.Dispose();
        _interactionSnapshotSurface = null;

        _interactionSnapshotTexture?.Dispose();
        _interactionSnapshotTexture = null;
    }

    public void ReleaseBaseScene()
    {
        _baseSceneTexture?.Dispose();
        _baseSceneTexture = null;
    }

    private IReadOnlyList<IntRect> PrepareIntRects(IReadOnlyList<CadScreenRect> dirtyRects)
    {
        _presentDirtyRects.Clear();
        if (_presentDirtyRects.Capacity < dirtyRects.Count)
            _presentDirtyRects.Capacity = dirtyRects.Count;
        // Hosts invalidate their surface in physical pixels.
        for (var i = 0; i < dirtyRects.Count; i++)
        {
            if (TryGetPixelBounds(dirtyRects[i], out var left, out var top, out var right, out var bottom))
                _presentDirtyRects.Add(new IntRect(left, top, right - left, bottom - top));
        }

        return _presentDirtyRects;
    }

    private void PresentBackBuffer()
    {
        if (_d3dContext is null || _d3d11RenderTarget is null || _d3d11BackBuffer is null)
            return;

        if (_pendingPresentDirtyRects is { Count: > 0 } dirtyRects)
        {
            var copiedAnyRegion = false;
            foreach (var dirtyRect in dirtyRects)
            {
                if (!TryGetPixelBounds(dirtyRect, out var left, out var top, out var right, out var bottom))
                    continue;

                _d3dContext.CopySubresourceRegion(
                    _d3d11RenderTarget,
                    0,
                    (uint)left,
                    (uint)top,
                    0,
                    _d3d11BackBuffer,
                    0,
                    new Box(left, top, 0, right, bottom, 1));
                copiedAnyRegion = true;
            }

            if (copiedAnyRegion)
                _d3dContext.Flush();
            return;
        }

        _d3dContext.CopyResource(_d3d11RenderTarget, _d3d11BackBuffer);
        _d3dContext.Flush();
    }

    public void Clear(float r, float g, float b, float a)
    {
        ThrowIfDisposed();

        if (!_isDrawing)
            throw new InvalidOperationException("Clear must be called between BeginDraw and EndDraw.");

        _d2dContext?.Clear(new Vortice.Mathematics.Color4(r, g, b, a));
    }

    [MemberNotNull(nameof(_d2dFactory))]
    private void CreateD2DFactory()
    {
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(
            Vortice.Direct2D1.FactoryType.MultiThreaded);
    }

    private IDWriteFactory GetDWriteFactory()
    {
        if (_dwriteFactory != null)
            return _dwriteFactory;

        _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>();
        return _dwriteFactory;
    }

    private void CreateD3D11Device()
    {
        var featureLevels = new[]
        {
            Vortice.Direct3D.FeatureLevel.Level_11_1,
            Vortice.Direct3D.FeatureLevel.Level_11_0,
            Vortice.Direct3D.FeatureLevel.Level_10_1,
            Vortice.Direct3D.FeatureLevel.Level_10_0,
            Vortice.Direct3D.FeatureLevel.Level_9_3,
            Vortice.Direct3D.FeatureLevel.Level_9_2,
            Vortice.Direct3D.FeatureLevel.Level_9_1
        };

        switch (_graphicsDeviceMode)
        {
            case CadGraphicsDeviceMode.Hardware:
                if (TryCreateD3D11Device(DriverType.Hardware, featureLevels, false))
                    return;
                break;

            case CadGraphicsDeviceMode.Warp:
                if (TryCreateD3D11Device(DriverType.Warp, featureLevels, true))
                    return;
                break;

            default:
                if (TryCreateD3D11Device(DriverType.Hardware, featureLevels, false))
                    return;

                if (TryCreateD3D11Device(DriverType.Warp, featureLevels, true))
                    return;
                break;
        }

        throw new InvalidOperationException(
            $"Failed to create D3D11 device using {_graphicsDeviceMode} mode.");
    }

    private bool TryCreateD3D11Device(
        DriverType driverType,
        Vortice.Direct3D.FeatureLevel[] featureLevels,
        bool usingWarp)
    {
        ID3D11Device? d3dDevice = null;
        ID3D11DeviceContext? d3dContext = null;

        try
        {
            var flags = DeviceCreationFlags.BgraSupport;

            var result = D3D11.D3D11CreateDevice(
                IntPtr.Zero,
                driverType,
                flags,
                featureLevels,
                out d3dDevice,
                out _featureLevel,
                out d3dContext);

            if (result.Failure)
                return false;

            _d3dDevice = d3dDevice;
            _d3dContext = d3dContext;
            _usingWarp = usingWarp;
            _dxgiDevice = _d3dDevice.QueryInterface<IDXGIDevice>();

            return true;
        }
        catch
        {
            d3dContext?.Dispose();
            d3dDevice?.Dispose();

            _dxgiDevice?.Dispose();
            _dxgiDevice = null;

            _d3dContext?.Dispose();
            _d3dContext = null;

            _d3dDevice?.Dispose();
            _d3dDevice = null;

            return false;
        }
    }

    private void CreateD2DDeviceAndContext()
    {
        if (_d2dFactory is null)
            throw new InvalidOperationException("Direct2D factory is not created.");

        if (_dxgiDevice is null)
            throw new InvalidOperationException("DXGI device is not created.");

        _d2dDevice = _d2dFactory.CreateDevice(_dxgiDevice);

        if (_d2dDevice is null)
            throw new InvalidOperationException("Failed to create Direct2D device.");

        _d2dContext = _d2dDevice.CreateDeviceContext(
            DeviceContextOptions.EnableMultithreadedOptimizations);

        if (_d2dContext is null)
            throw new InvalidOperationException("Failed to create Direct2D device context.");
    }

    private void CreateD3D9Device()
    {
        var presentParams = new Vortice.Direct3D9.PresentParameters
        {
            Windowed = true,
            SwapEffect = Vortice.Direct3D9.SwapEffect.Discard,
            DeviceWindowHandle = NativeMethods.GetDesktopWindow(),
            PresentationInterval = PresentInterval.Default
        };

        var createFlags =
            CreateFlags.HardwareVertexProcessing |
            CreateFlags.Multithreaded |
            CreateFlags.FpuPreserve;

        _d3d9 = D3D9Api.Direct3DCreate9Ex();

        _d3d9Device = _d3d9.CreateDeviceEx(
            0,
            DeviceType.Hardware,
            IntPtr.Zero,
            createFlags,
            presentParams);
    }

    [MemberNotNull(
        nameof(_d3dDevice),
        nameof(_d3d11BackBuffer),
        nameof(_dxgiSurface))]
    private void CreateD3D11RenderTargetTexture()
    {
        if (_d3dDevice is null)
            throw new InvalidOperationException("D3D11 device is not created.");

        var desc = new Texture2DDescription
        {
            Width = (uint)_pixelWidth,
            Height = (uint)_pixelHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGIFormat.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,

            // Required for D3D11 -> D3D9Ex sharing
            MiscFlags = ResourceOptionFlags.Shared
        };

        // The shared copy target exists only for hosts that show frames through a D3D9 surface.
        if (UsesD3D9Surface)
            _d3d11RenderTarget = _d3dDevice.CreateTexture2D(desc);

        desc.BindFlags = BindFlags.RenderTarget;
        desc.MiscFlags = ResourceOptionFlags.None;
        _d3d11BackBuffer = _d3dDevice.CreateTexture2D(desc);
        _dxgiSurface = _d3d11BackBuffer.QueryInterface<IDXGISurface>();
    }

    [MemberNotNull(nameof(_d2dContext), nameof(_dxgiSurface), nameof(_targetBitmap))]
    private void CreateD2DTargetBitmap()
    {
        if (_d2dContext is null)
            throw new InvalidOperationException("Direct2D device context is not created.");

        if (_dxgiSurface is null)
            throw new InvalidOperationException("DXGI surface is not created.");

        var bitmapProperties = new BitmapProperties1
        {
            PixelFormat = new PixelFormat(
                DXGIFormat.B8G8R8A8_UNorm,
                Vortice.DCommon.AlphaMode.Ignore),
            DpiX = Dpi,
            DpiY = Dpi,
            BitmapOptions = BitmapOptions.Target | BitmapOptions.CannotDraw
        };

        _targetBitmap = _d2dContext.CreateBitmapFromDxgiSurface(
            _dxgiSurface,
            bitmapProperties);
    }
    [MemberNotNull(nameof(_sharedSurface9))]
    private void CreateD3D9SharedSurface()
    {
        // Created on first use: hosts that do not present through D3D9 never pay for the device.
        if (_d3d9Device is null)
            CreateD3D9Device();
        if (_d3d9Device is null)
            throw new InvalidOperationException("D3D9Ex device is not created.");

        if (_d3d11RenderTarget is null)
            throw new InvalidOperationException("D3D11 render target is not created.");

        var sharedHandle = GetSharedHandle(_d3d11RenderTarget);

        if (sharedHandle == IntPtr.Zero)
            throw new InvalidOperationException("Failed to get shared handle from D3D11 texture.");

        _sharedTexture9 = _d3d9Device.CreateTexture(
            (uint)_pixelWidth,
            (uint)_pixelHeight,
            1,
            Vortice.Direct3D9.Usage.RenderTarget,
            D3D9Format.A8R8G8B8,
            Pool.Default,
            ref sharedHandle);

        _sharedSurface9 = _sharedTexture9.GetSurfaceLevel(0);
    }

    private static IntPtr GetSharedHandle(ID3D11Texture2D texture)
    {
        using var resource = texture.QueryInterface<IDXGIResource>();
        return resource.SharedHandle;
    }

    /// <summary>
    /// True after a device recreation failed part way (for example while the driver was still resetting).
    /// The device and target are then released, and <see cref="TryRecoverDevice"/> must succeed before
    /// anything can be drawn again.
    /// </summary>
    internal bool NeedsDeviceRecovery { get; private set; }

    /// <summary>Test hook: when it returns true, recreating the device fails as a driver reset would.</summary>
    internal Func<bool>? FailDeviceCreationForTesting { get; set; }

    /// <summary>Test hook: runs before the base scene or frame snapshot texture is copied, and may throw.</summary>
    internal Action? BeforeSnapshotCopyForTesting { get; set; }

    /// <summary>Test hook: runs before SetSize allocates the new D3D11 render target texture, and may throw.</summary>
    internal Action? BeforeSetSizeTextureCreationForTesting { get; set; }

    /// <summary>
    /// Marks the device as needing recovery after a recoverable failure outside <see cref="EndDraw(CadScreenRect?, bool)"/>
    /// and attempts immediate recovery. Returns true once the device and target exist again.
    /// </summary>
    internal bool HandleRecoverableDeviceLoss()
    {
        if (_disposed)
            return false;
        NeedsDeviceRecovery = true;
        return TryRecoverDevice();
    }

    /// <summary>Retries a failed device recreation. Returns true once the device and target exist again.</summary>
    internal bool TryRecoverDevice()
    {
        if (!NeedsDeviceRecovery || _disposed)
            return false;
        try
        {
            RecoverFromDeviceLoss();
            return true;
        }
        catch
        {
            // Still unavailable; the caller retries later.
            return false;
        }
    }

    internal void RecoverFromDeviceLoss()
    {
        ThrowIfDisposed();

        var width = Math.Max(1, _width);
        var height = Math.Max(1, _height);
        var hasImageSource = _imageSource is not null;
        NeedsDeviceRecovery = true;

        if (hasImageSource)
        {
            try
            {
                _imageSource!.SetSurface(nint.Zero);
            }
            catch
            {
                // The old shared surface may already be invalid when the device is lost.
            }
        }

        _surfaceBound = false;
        _deviceGeneration++;
        _beforeDeviceResourcesReleased?.Invoke();
        ReleaseImageTarget();
        ReleaseDeviceResources();

        try
        {
            if (FailDeviceCreationForTesting?.Invoke() == true)
                throw new InvalidOperationException("Device creation failed (test).");

            CreateD2DFactory();
            CreateD3D11Device();
            CreateD2DDeviceAndContext();
            GetDWriteFactory();
            // A new context starts at 96 DPI.
            ApplyContextDpi();

            if (hasImageSource)
            {
                _width = width;
                _height = height;
                _pixelWidth = _pixelWidth > 0 ? ClampPixels(_pixelWidth, width, _pixelScale) : ToPixels(width, _pixelScale);
                _pixelHeight = _pixelHeight > 0 ? ClampPixels(_pixelHeight, height, _pixelScale) : ToPixels(height, _pixelScale);

                CreateD3D11RenderTargetTexture();
                CreateD2DTargetBitmap();
                if (UsesD3D9Surface)
                    CreateD3D9SharedSurface();

                if (_d2dFactory is null || _dwriteFactory is null || _d2dContext is null)
                    throw new InvalidOperationException("Failed to recreate Direct2D device resources.");

                _d2dContext.Target = _targetBitmap;
                BindImageSurface();
            }
        }
        catch
        {
            // Leave nothing half-built: the next TryRecoverDevice starts from scratch.
            _surfaceBound = false;
            ReleaseImageTarget();
            ReleaseDeviceResources();
            _width = width;
            _height = height;
            throw;
        }

        NeedsDeviceRecovery = false;
    }

    private void ReleaseImageTarget()
    {
        ReleaseBaseScene();
        ReleaseFrameSnapshot();

        if (_d2dContext != null)
            _d2dContext.Target = null;

        _targetBitmap?.Dispose();
        _targetBitmap = null;

        _dxgiSurface?.Dispose();
        _dxgiSurface = null;

        _sharedSurface9?.Dispose();
        _sharedSurface9 = null;

        _sharedTexture9?.Dispose();
        _sharedTexture9 = null;

        _d3d11RenderTarget?.Dispose();
        _d3d11RenderTarget = null;

        _d3d11BackBuffer?.Dispose();
        _d3d11BackBuffer = null;
    }

    private void ReleaseDeviceResources()
    {
        _dwriteFactory?.Dispose();
        _dwriteFactory = null;

        _d2dContext?.Dispose();
        _d2dContext = null;

        _d2dDevice?.Dispose();
        _d2dDevice = null;

        _d2dFactory?.Dispose();
        _d2dFactory = null;

        _dxgiDevice?.Dispose();
        _dxgiDevice = null;

        _d3dContext?.Dispose();
        _d3dContext = null;

        _d3dDevice?.Dispose();
        _d3dDevice = null;

        _d3d9Device?.Dispose();
        _d3d9Device = null;

        _d3d9?.Dispose();
        _d3d9 = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        if (_isDrawing)
        {
            try
            {
                _d2dContext?.EndDraw();
            }
            catch
            {
                // ignored
            }
            finally
            {
                _isDrawing = false;
            }
        }

        try
        {
            _imageSource?.SetSurface(nint.Zero);
        }
        catch
        {
            // ignored
        }

        ReleaseImageTarget();
        ReleaseDeviceResources();

        _imageSource = null;
        _width = 0;
        _height = 0;
        _pixelWidth = 0;
        _pixelHeight = 0;
        _disposed = true;
    }

    [MemberNotNull(
        nameof(_imageSource),
        nameof(_d2dContext),
        nameof(_d3d11BackBuffer),
        nameof(_targetBitmap))]
    private void EnsureTargetReady()
    {
        if (_imageSource == null)
            throw new InvalidOperationException("ID3D11ImageSource is not set. Call SetTarget first.");

        if (_d2dContext == null)
            throw new InvalidOperationException("Direct2D device context is not created.");

        if (_d3d11BackBuffer == null)
            throw new InvalidOperationException("D3D11 back buffer is not created.");

        if (_targetBitmap == null)
            throw new InvalidOperationException("Direct2D target bitmap is not created.");

        if (UsesD3D9Surface && _d3d11RenderTarget == null)
            throw new InvalidOperationException("D3D11 shared render target is not created.");

        if (UsesD3D9Surface && _sharedSurface9 == null)
            throw new InvalidOperationException("D3D9 shared surface is not created.");
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(ImageSourceDirect2DResource));
    }

    private static class NativeMethods
    {
        [DllImport("user32.dll", SetLastError = false)]
        public static extern IntPtr GetDesktopWindow();
    }
}

internal sealed class Direct2DDeviceResourcesRecreatedException : Exception
{
    public Direct2DDeviceResourcesRecreatedException(Result result)
        : base($"Direct2D device resources were recreated after EndDraw failed with {result}.")
    {
        Result = result;
    }

    public Result Result { get; }
}

/// <summary>
/// Sorts the exceptions caught around optional GPU work. A lost device is expected and handled by device
/// recovery; another Direct3D or Direct2D failure is logged; anything else is a defect, which is logged and
/// must reach the caller instead of being retried as if the device had been lost.
/// </summary>
internal static class Direct2DFailureFilter
{
    /// <summary>True for a native failure whose HRESULT means the device was removed, reset or must be recreated.</summary>
    internal static bool IsDeviceLoss(Exception exception) => exception switch
    {
        SharpGenException native => Direct2DDeviceFailureClassifier.IsRecoverable(native.ResultCode),
        COMException native => Direct2DDeviceFailureClassifier.IsRecoverable(new Result(native.HResult)),
        _ => false
    };

    /// <summary>
    /// True when the operation may give up and fall back: a lost device (not logged) or another native
    /// graphics failure (logged as a warning). False, after logging it as an error, for any other exception,
    /// which the caller must rethrow.
    /// </summary>
    internal static bool IsGraphicsFailure(Exception exception, string operation)
    {
        Log(exception, operation);
        return exception is SharpGenException or COMException;
    }

    /// <summary>Logs a caught failure: nothing for a lost device, a warning for another native failure, an error otherwise.</summary>
    internal static void Log(Exception exception, string operation)
    {
        if (IsDeviceLoss(exception))
            return;
        if (exception is SharpGenException or COMException)
            System.Diagnostics.Trace.TraceWarning($"Direct2D {operation} failed: {exception.Message}");
        else
            System.Diagnostics.Trace.TraceError($"Direct2D {operation} failed with an unexpected error: {exception}");
    }

    /// <summary>
    /// Runs a release step whose failure must not hide the error being handled or stop the remaining
    /// releases. A lost device or an already released object is expected; anything else is logged.
    /// </summary>
    internal static void Release<T>(T state, Action<T> release, string operation)
    {
        try
        {
            release(state);
        }
        catch (Exception exception) when (exception is ObjectDisposedException || IsDeviceLoss(exception))
        {
            // Device recovery rebuilds what could not be released.
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceError($"Direct2D {operation} failed during cleanup: {exception}");
        }
    }
}
