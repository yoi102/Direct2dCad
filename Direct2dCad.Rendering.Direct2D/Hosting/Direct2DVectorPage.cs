using System.Numerics;
using Direct2dCad.Db.Cad;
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
    public nint DevicePointer => _resources.Device!.NativePointer;
    public nint CommandListPointer => _commands!.NativePointer;
    internal CadRenderStatistics RenderStatistics => _renderer.RenderStatistics;
    /// <param name="oleRasterDpi">
    /// The print resolution OLE objects are rasterized at (at least 96), as WPF print rasterizes them.
    /// </param>
    public Direct2DVectorPage(
        CadDocument document, CadViewport viewport, CadRenderOptions options, CadOleRenderCallback? oleDrawCallback = null,
        CadScreenRect? outputClip = null, double oleRasterDpi = 96)
    {
        try
        {
            var pageOptions = CreatePageOptions(options, viewport.Zoom);
            var context = _resources.Context!;
            _renderer.ResetDeviceResources(_resources.Factory, _resources.DwriteFactory, _resources.Device, context, document, false);
            _renderer.OleDrawCallback = oleDrawCallback;
            _renderer.OleRasterPixelScale = double.IsFinite(oleRasterDpi) ? Math.Max(oleRasterDpi, 96) / 96 : 1;
            // The page is a recording handed to the print path; keep its strokes in world space.
            _renderer.DeviceSpaceLineStrokesEnabled = false;
            // And its hatches as lines: pattern tiles are screen-resolution bitmaps.
            _renderer.HatchPatternTilesEnabled = false;
            // And nothing the print control would have to rasterize (see Direct2DStyleResourceCache.IsVectorOutput).
            _renderer.IsVectorOutput = true;
            _commands = context.CreateCommandList(); context.Target = _commands;
            context.BeginDraw();
            try
            {
                context.Transform = Matrix3x2.Identity;
                using var paper = context.CreateSolidColorBrush(new Color4(1, 1, 1, 1));
                context.FillRectangle(new Vortice.RawRectF(0, 0, (float)viewport.ViewWidth, (float)viewport.ViewHeight), paper);
                var clip = outputClip ?? new CadScreenRect(0, 0, (int)Math.Ceiling(viewport.ViewWidth), (int)Math.Ceiling(viewport.ViewHeight));
                context.PushAxisAlignedClip(new Vortice.RawRectF(clip.X, clip.Y, clip.X + clip.Width, clip.Y + clip.Height), AntialiasMode.Aliased);
                try { _renderer.BeginFrame(viewportZoom: viewport.Zoom); _renderer.Render(document, viewport, pageOptions); }
                finally { _renderer.CompleteFrame(); context.PopAxisAlignedClip(); }
            }
            finally { context.EndDraw().CheckError(); context.Target = null; }
            _commands.Close().CheckError();
        }
        catch { Dispose(); throw; }
    }
    public void Dispose() { _commands?.Dispose(); _commands = null; _renderer.Dispose(); _resources.Dispose(); }

    /// <summary>
    /// The page's options: a white page unless the caller gives another background, and every line weight at its
    /// plotted width on the sheet, as WPF print draws it (CadVectorPrintStyleResolver.CreatePen). The page is in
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
