using System.Numerics;
using Direct2dCad.Db.Cad;
using Direct2dCad.Rendering.Direct2D.Entities;
using Direct2dCad.Rendering.Direct2D.Scene;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace Direct2dCad.Rendering.Direct2D.Hosting;

/// <summary>Records CAD geometry and text into a Direct2D command list for vector printing.</summary>
public sealed class Direct2DVectorPage : IDisposable
{
    private readonly ImageSourceDirect2DResource _resources = new();
    private readonly Direct2DSceneRender _renderer = new();
    private ID2D1CommandList? _commands;
    private readonly float _width;
    private readonly float _height;
    public nint DevicePointer => _resources.Device!.NativePointer;
    public nint CommandListPointer => _commands!.NativePointer;
    /// <summary>The largest side, in pixels, <see cref="Rasterize"/> can draw the page at on this page's device.</summary>
    public int MaximumBitmapSize => (int)_resources.Context!.MaximumBitmapSize;
    internal CadRenderStatistics RenderStatistics => _renderer.RenderStatistics;
    /// <param name="outputDpi">
    /// The resolution the page is printed (or previewed) at. OLE objects are rasterized at it (at least 96 DPI). Hatches
    /// do not depend on it, so a preview recorded at another resolution shows the lines that print.
    /// </param>
    public Direct2DVectorPage(
        CadDocument document, CadViewport viewport, CadRenderOptions options, CadOleRenderCallback? oleDrawCallback = null,
        CadScreenRect? outputClip = null, double outputDpi = 96)
        : this(document, viewport, options, oleDrawCallback, outputClip, outputDpi, Direct2DVectorHatchBudget.DefaultMaximumLines)
    {
    }

    /// <param name="hatchLineBudget">The hatch lines the page may hold (see <see cref="Direct2DVectorHatchBudget"/>).</param>
    internal Direct2DVectorPage(
        CadDocument document, CadViewport viewport, CadRenderOptions options, CadOleRenderCallback? oleDrawCallback,
        CadScreenRect? outputClip, double outputDpi, long hatchLineBudget)
    {
        try
        {
            _width = (float)viewport.ViewWidth;
            _height = (float)viewport.ViewHeight;
            var pageOptions = CreatePageOptions(options, viewport.Zoom);
            var context = _resources.Context!;
            _renderer.ResetDeviceResources(_resources.Factory, _resources.DwriteFactory, _resources.Device, context, document, false);
            _renderer.OleDrawCallback = oleDrawCallback;
            var pixelScale = double.IsFinite(outputDpi) && outputDpi > 0 ? outputDpi / 96 : 1;
            _renderer.OleRasterPixelScale = Math.Max(pixelScale, 1);
            var hatchBudget = new Direct2DVectorHatchBudget(hatchLineBudget);
            _renderer.VectorHatchBudget = hatchBudget;
            // The page is a recording handed to the print path; keep its strokes in world space.
            _renderer.DeviceSpaceLineStrokesEnabled = false;
            // And its hatches as lines: pattern tiles are screen-resolution bitmaps.
            _renderer.HatchPatternTilesEnabled = false;
            // And nothing the print control would have to rasterize (see Direct2DStyleResourceCache.IsVectorOutput).
            _renderer.IsVectorOutput = true;
            _commands = Record(context, document, viewport, pageOptions, outputClip);
            // A page of more hatch lines than its budget is recorded again with its densest families thinned.
            if (hatchBudget.TryTighten())
            {
                _commands.Dispose();
                _commands = null;
                _commands = Record(context, document, viewport, pageOptions, outputClip);
            }
        }
        catch { Dispose(); throw; }
    }

    private ID2D1CommandList Record(
        ID2D1DeviceContext context, CadDocument document, CadViewport viewport, CadRenderOptions pageOptions, CadScreenRect? outputClip)
    {
        var commands = context.CreateCommandList();
        try
        {
            context.Target = commands;
            context.BeginDraw();
            var completed = false;
            try
            {
                context.Transform = Matrix3x2.Identity;
                using var paper = context.CreateSolidColorBrush(new Color4(1, 1, 1, 1));
                context.FillRectangle(new Vortice.RawRectF(0, 0, (float)viewport.ViewWidth, (float)viewport.ViewHeight), paper);
                var clip = outputClip ?? new CadScreenRect(0, 0, (int)Math.Ceiling(viewport.ViewWidth), (int)Math.Ceiling(viewport.ViewHeight));
                context.PushAxisAlignedClip(new Vortice.RawRectF(clip.X, clip.Y, clip.X + clip.Width, clip.Y + clip.Height), AntialiasMode.Aliased);
                try { _renderer.BeginFrame(viewportZoom: viewport.Zoom); _renderer.Render(document, viewport, pageOptions); }
                finally { _renderer.CompleteFrame(); context.PopAxisAlignedClip(); }
                completed = true;
            }
            finally
            {
                var endResult = context.EndDraw();
                context.Target = null;
                context.Transform = Matrix3x2.Identity;
                if (completed)
                    endResult.CheckError();
            }
            commands.Close().CheckError();
            return commands;
        }
        catch
        {
            commands.Dispose();
            throw;
        }
    }
    public void Dispose() { _commands?.Dispose(); _commands = null; _renderer.Dispose(); _resources.Dispose(); }

    /// <summary>
    /// Draws the recorded page into premultiplied BGRA pixels, <paramref name="pixelScale"/> pixels to a DIP, so a
    /// print preview shows exactly what is printed.
    /// </summary>
    public Direct2DRenderedFrame Rasterize(double pixelScale)
    {
        ObjectDisposedException.ThrowIf(_commands is null, this);
        if (!double.IsFinite(pixelScale) || pixelScale <= 0)
            throw new ArgumentOutOfRangeException(nameof(pixelScale));
        var context = _resources.Context!;
        var size = new Vortice.Mathematics.SizeI(
            Math.Max(1, (int)Math.Ceiling(_width * pixelScale)), Math.Max(1, (int)Math.Ceiling(_height * pixelScale)));
        var maximum = (int)context.MaximumBitmapSize;
        if (size.Width > maximum || size.Height > maximum)
            throw new ArgumentOutOfRangeException(nameof(pixelScale), "The page is larger than the device can rasterize.");
        var format = new Vortice.DCommon.PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied);
        using var target = context.CreateBitmap(size, IntPtr.Zero, 0, new BitmapProperties1(format, 96, 96, BitmapOptions.Target | BitmapOptions.CannotDraw));
        using var readback = context.CreateBitmap(size, IntPtr.Zero, 0, new BitmapProperties1(format, 96, 96, BitmapOptions.CpuRead | BitmapOptions.CannotDraw));
        context.Target = target;
        context.BeginDraw();
        var completed = false;
        try
        {
            context.Transform = Matrix3x2.CreateScale((float)pixelScale);
            context.Clear(new Color4(1, 1, 1, 1));
            context.DrawImage(_commands!, null, null, InterpolationMode.Linear, CompositeMode.SourceOver);
            completed = true;
        }
        finally
        {
            var endResult = context.EndDraw();
            context.Target = null;
            context.Transform = Matrix3x2.Identity;
            if (completed)
                endResult.CheckError();
        }
        readback.CopyFromBitmap(target);
        var stride = checked(size.Width * 4);
        var pixels = new byte[checked(stride * size.Height)];
        var mapped = readback.Map(MapOptions.Read);
        try
        {
            for (var row = 0; row < size.Height; row++)
                System.Runtime.InteropServices.Marshal.Copy(mapped.Bits + row * (nint)mapped.Pitch, pixels, row * stride, stride);
        }
        finally { readback.Unmap(); }
        return new Direct2DRenderedFrame(size.Width, size.Height, stride, pixels);
    }

    /// <summary>
    /// The page's options: a white page unless the caller gives another background, and every line weight at its
    /// plotted width on the sheet (CadLineWeight is millimetres of paper, as the layout renderer draws it). The page is in
    /// DIPs, so a weight of w mm is w * 96 / 25.4 DIPs wide, <paramref name="zoom"/> DIPs to a drawing unit. In
    /// drawing units (or sheet units, which the layout renderer turns into model units through each viewport) the
    /// weight grew and shrank with a page scaled to fit or to a custom size, and in model space a 1 mm weight was one
    /// model unit wide whatever the scale.
    /// </summary>
    internal static CadRenderOptions CreatePageOptions(CadRenderOptions options, double zoom) => new()
    {
        ActiveOwnerBlockId = options.ActiveOwnerBlockId,
        ActiveLayoutId = options.ActiveLayoutId,
        ActiveLayoutViewportId = options.ActiveLayoutViewportId,
        DrawGrid = options.DrawGrid,
        DrawOrigin = options.DrawOrigin,
        DrawGripHandles = options.DrawGripHandles,
        DrawLayoutGuides = options.DrawLayoutGuides,
        IsAntialiasingEnabled = options.IsAntialiasingEnabled,
        IsTextAntialiasingEnabled = options.IsTextAntialiasingEnabled,
        IsLevelOfDetailEnabled = options.IsLevelOfDetailEnabled,
        AllowApproximateTileScaleFallback = options.AllowApproximateTileScaleFallback,
        IsParallelRenderingEnabled = options.IsParallelRenderingEnabled,
        ParallelRenderingWorkerCount = options.ParallelRenderingWorkerCount,
        ParallelRenderingEntityThreshold = options.ParallelRenderingEntityThreshold,
        EnableGeometryRealizations = options.EnableGeometryRealizations,
        TransformScaleMultiplier = options.TransformScaleMultiplier,
        KeepStrokeWidthScreenConstant = options.KeepStrokeWidthScreenConstant,
        MinimumScreenStrokeWidth = options.MinimumScreenStrokeWidth,
        EntityLineWeightWorldScale = double.IsFinite(zoom) && zoom > double.Epsilon
            ? CadLineWeightDisplay.DipsPerMillimeter / zoom
            : options.EntityLineWeightWorldScale,
        HiddenEntityIds = options.HiddenEntityIds,
        BackgroundColorOverride = options.BackgroundColorOverride ?? CadColor.White,
        DirtyWorldBounds = options.DirtyWorldBounds,
        EntityBoundsQuery = options.EntityBoundsQuery,
        EntityBoundsQueryInto = options.EntityBoundsQueryInto,
        EntityBoundsCount = options.EntityBoundsCount
    };
}
