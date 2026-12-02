using System.Diagnostics;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Overlays;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;
using Vortice;
using Vortice.Direct2D1;

namespace Direct2dCad.Rendering.Direct2D.Scene;

internal sealed class Direct2DLayoutRenderer(
    Direct2DStyleResourceCache styleResources,
    Direct2DRenderStatisticsCollector statistics,
    Direct2DSelectionRenderer selectionRenderer,
    Action<ID2D1DeviceContext, CadDocument, CadViewport, CadRenderOptions, CadTransientScene?, CadHandleScene?, CadLayoutViewport, bool> drawScene,
    Action<ID2D1DeviceContext, CadDocument, CadViewport, CadTransientScene?, CadRenderOptions> drawTransients)
{
    private readonly Direct2DStyleResourceCache _styleResources = styleResources;
    private readonly Direct2DRenderStatisticsCollector _statistics = statistics;
    private readonly Direct2DSelectionRenderer _selectionRenderer = selectionRenderer;
    private readonly Action<
        ID2D1DeviceContext, CadDocument, CadViewport, CadRenderOptions, CadTransientScene?, CadHandleScene?, CadLayoutViewport, bool> _drawScene = drawScene;

    // A redrawn region this small a share of what a viewport shows is drawn entity by entity: replaying a chunk
    // rasterizes all of it, so a 120 x 80 pixel redraw replayed 65-97 chunks and took 18-74 ms.
    private const double MaximumRetainedRegionShare = 0.125;
    private readonly Action<ID2D1DeviceContext, CadDocument, CadViewport, CadTransientScene?, CadRenderOptions> _drawTransients = drawTransients;

    public void DrawPaper(
        ID2D1DeviceContext context,
        CadLayout layout,
        bool drawLayoutGuides)
    {
        var bounds = ToRawRect(layout.PaperBounds);
        var paperBrush = _styleResources.GetBrush(context, layout.PaperColor);
        context.FillRectangle(bounds, paperBrush);
        if (!drawLayoutGuides)
            return;

        var edgeBrush = _styleResources.GetBrush(context, CadColor.FromRgb(64, 64, 64));
        var marginBrush = _styleResources.GetBrush(context, CadColor.FromArgb(217, 115, 115, 115));
        context.DrawRectangle(bounds, edgeBrush, 1f / Math.Max((float)CadEditorZoom(context), 1e-6f));
        context.DrawRectangle(
            ToRawRect(layout.PrintableBounds),
            marginBrush,
            0.75f / Math.Max((float)CadEditorZoom(context), 1e-6f));
    }

    public void DrawLayoutViewportsBase(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport paperViewport,
        CadLayout layout,
        CadTransientScene? transientScene,
        CadHandleScene? handleScene,
        CadRenderOptions options)
    {
        var paperTransform = context.Transform;
        var borderBrush = _styleResources.GetBrush(context, CadColor.FromArgb(230, 51, 115, 204));

        foreach (var layoutViewport in layout.Viewports)
        {
            if (!layoutViewport.IsVisible)
                continue;

            if (options.DirtyWorldBounds is { IsEmpty: false } dirty &&
                !layoutViewport.Bounds.Inflate(3.0 / Math.Max(paperViewport.Zoom, double.Epsilon)).Intersects(dirty))
                continue;
            var paperRegion = ResolvePaperRegion(paperViewport, layoutViewport, options);
            if (paperRegion.IsEmpty)
                continue;

            context.Transform = paperTransform;
            context.PushAxisAlignedClip(ToRawRect(layoutViewport.Bounds), AntialiasMode.PerPrimitive);
            try
            {
                using var modelCoordinates = Direct2DCoordinateSystem.Push(context, CreateModelToPaperWorldTransform(layoutViewport));

                var modelViewport = CreateModelViewport(paperViewport, layoutViewport);
                var isActiveViewport = options.ActiveLayoutViewportId == layoutViewport.Id;
                var modelOptions = CreateModelViewportOptions(
                    options,
                    layout,
                    layoutViewport,
                    paperRegion,
                    includeHiddenEntities: isActiveViewport);
                var allowRetained = options.DirtyWorldBounds is not { IsEmpty: false } ||
                    Area(paperRegion) > Area(ResolvePaperRegion(paperViewport, layoutViewport, null)) * MaximumRetainedRegionShare;

                var entityStarted = Stopwatch.GetTimestamp();
                try
                {
                    _drawScene(
                        context,
                        document,
                        modelViewport,
                        modelOptions,
                        isActiveViewport ? transientScene : null,
                        isActiveViewport ? handleScene : null,
                        layoutViewport,
                        allowRetained);
                }
                finally
                {
                    _statistics.RecordEntityRender(ElapsedMilliseconds(entityStarted));
                }

            }
            finally
            {
                context.PopAxisAlignedClip();
                context.Transform = paperTransform;
            }

            if (options.DrawLayoutGuides)
            {
                context.DrawRectangle(
                    ToRawRect(layoutViewport.Bounds),
                    borderBrush,
                    (options.ActiveLayoutViewportId == layoutViewport.Id ? 2f : 1f) /
                    Math.Max((float)paperViewport.Zoom, 1e-6f));
            }
        }
    }

    public void DrawLayoutViewportOverlays(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport paperViewport,
        CadLayout layout,
        CadTransientScene? transientScene,
        CadHandleScene? handleScene,
        CadRenderOptions options)
    {
        if (options.ActiveLayoutViewportId is not { } activeViewportId)
            return;

        var layoutViewport = layout.Viewports.FirstOrDefault(
            viewport => viewport.Id == activeViewportId && viewport.IsVisible);
        if (layoutViewport is null)
            return;

        var paperTransform = context.Transform;
        context.PushAxisAlignedClip(ToRawRect(layoutViewport.Bounds), AntialiasMode.PerPrimitive);
        try
        {
            using var modelCoordinates = Direct2DCoordinateSystem.Push(context, CreateModelToPaperWorldTransform(layoutViewport));
            var modelViewport = CreateModelViewport(paperViewport, layoutViewport);
            var activeModelOptions = CreateModelViewportOptions(
                options,
                layout,
                layoutViewport,
                ResolvePaperRegion(paperViewport, layoutViewport, options),
                drawGripHandles: true,
                includeHiddenEntities: true);

            var transientStarted = Stopwatch.GetTimestamp();
            try
            {
                _drawTransients(
                    context,
                    document,
                    modelViewport,
                    transientScene,
                    activeModelOptions);
            }
            finally
            {
                _statistics.RecordTransientRender(ElapsedMilliseconds(transientStarted));
            }

            var selectionStarted = Stopwatch.GetTimestamp();
            try
            {
                _selectionRenderer.Draw(
                    context,
                    document,
                    modelViewport,
                    handleScene,
                    activeModelOptions);
            }
            finally
            {
                _statistics.RecordSelectionRender(ElapsedMilliseconds(selectionStarted));
            }
        }
        finally
        {
            context.PopAxisAlignedClip();
            context.Transform = paperTransform;
        }
    }

    internal static System.Numerics.Matrix3x2 CreateModelToPaperTransform(
        CadLayoutViewport viewport) =>
        System.Numerics.Matrix3x2.CreateTranslation(
            (float)-viewport.ModelCenter.X,
            (float)-viewport.ModelCenter.Y) *
        System.Numerics.Matrix3x2.CreateRotation((float)viewport.RotationRadians) *
        System.Numerics.Matrix3x2.CreateScale((float)viewport.Scale) *
        System.Numerics.Matrix3x2.CreateTranslation(
            (float)viewport.Bounds.Center.X,
            (float)viewport.Bounds.Center.Y);

    internal static CadMatrixD CreateModelToPaperWorldTransform(CadLayoutViewport viewport) =>
        CadMatrixD.CreateTranslation(-viewport.ModelCenter.X, -viewport.ModelCenter.Y) *
        CadMatrixD.CreateRotation(viewport.RotationRadians) * CadMatrixD.CreateScale(viewport.Scale) *
        CadMatrixD.CreateTranslation(viewport.Bounds.Center.X, viewport.Bounds.Center.Y);

    internal static CadViewport CreateModelViewport(
        CadViewport paperViewport,
        CadLayoutViewport layoutViewport)
    {
        var viewport = new CadViewport();
        viewport.SetSize(paperViewport.ViewWidth, paperViewport.ViewHeight);
        var zoom = Math.Max(paperViewport.Zoom * layoutViewport.Scale, 1e-6);
        var screenCenter = paperViewport.WorldToScreen(layoutViewport.Bounds.Center);
        viewport.SetView(zoom, new CadPointD(
            screenCenter.X - layoutViewport.ModelCenter.X * zoom,
            screenCenter.Y + layoutViewport.ModelCenter.Y * zoom));
        return viewport;
    }

    /// <summary>
    /// The part of <paramref name="layoutViewport"/> to draw: what the paper view shows of it, within the redrawn region
    /// if any. Culling to the whole viewport drew all of it however far the paper was zoomed in. Empty when
    /// nothing of it is to be drawn.
    /// </summary>
    internal static CadRectD ResolvePaperRegion(
        CadViewport paperViewport,
        CadLayoutViewport layoutViewport,
        CadRenderOptions? options)
    {
        var region = options?.DirtyWorldBounds is { IsEmpty: false } dirty ? dirty : paperViewport.VisibleWorldBounds;
        return region.IsEmpty ? layoutViewport.Bounds : layoutViewport.Bounds.Intersection(region);
    }

    private static double Area(CadRectD bounds) => bounds.IsEmpty ? 0 : bounds.Width * bounds.Height;

    /// <summary>
    /// The options the model is drawn with through <paramref name="layoutViewport"/>. Line weights are plotted
    /// millimetres on the sheet: <see cref="CadRenderOptions.EntityLineWeightWorldScale"/> of the sheet (1 on
    /// screen, see <see cref="Hosting.Direct2DVectorPage"/> for print) over the viewport scale. Inverted text knocks
    /// out in the paper colour, as WPF print does (CadVectorPrintRenderer).
    /// </summary>
    internal static CadRenderOptions CreateModelViewportOptions(
        CadRenderOptions options,
        CadLayout layout,
        CadLayoutViewport layoutViewport,
        CadRectD paperRegion,
        bool drawGripHandles = false,
        bool includeHiddenEntities = true) => new()
        {
            ActiveOwnerBlockId = BlockId.ModelSpace,
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = drawGripHandles,
            IsAntialiasingEnabled = options.IsAntialiasingEnabled,
            IsTextAntialiasingEnabled = options.IsTextAntialiasingEnabled,
            EnableGeometryRealizations = options.EnableGeometryRealizations,
            IsLevelOfDetailEnabled = options.IsLevelOfDetailEnabled,
            AllowApproximateTileScaleFallback = options.AllowApproximateTileScaleFallback,
            TransformScaleMultiplier = options.TransformScaleMultiplier,
            KeepStrokeWidthScreenConstant = false,
            MinimumScreenStrokeWidth = options.MinimumScreenStrokeWidth,
            EntityLineWeightWorldScale = ResolveSheetLineWeightScale(options) / Math.Max(layoutViewport.Scale, double.Epsilon),
            BackgroundColorOverride = layout.PaperColor,
            EntityBoundsQuery = options.EntityBoundsQuery,
            EntityBoundsQueryInto = options.EntityBoundsQueryInto,
            EntityBoundsCount = options.EntityBoundsCount,
            DirtyWorldBounds = CadLayoutViewportMapper.PaperToModelBounds(
                layoutViewport,
                paperRegion.IsEmpty ? layoutViewport.Bounds : paperRegion),
            HiddenEntityIds = includeHiddenEntities
            ? options.HiddenEntityIds
            : CadRenderOptions.NoHiddenEntities
        };

    /// <summary>
    /// The options a layout's paper space is drawn with. Inverted text knocks out in the paper colour, as in WPF
    /// print (CadVectorPrintRenderer); the model background it took before is dark by default.
    /// </summary>
    internal static CadRenderOptions CreatePaperSpaceOptions(
        CadLayout layout,
        CadRenderOptions options) => new()
        {
            ActiveOwnerBlockId = layout.PaperSpaceBlockId,
            ActiveLayoutId = layout.Id,
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = options.DrawGripHandles,
            IsAntialiasingEnabled = options.IsAntialiasingEnabled,
            IsTextAntialiasingEnabled = options.IsTextAntialiasingEnabled,
            EnableGeometryRealizations = options.EnableGeometryRealizations,
            IsLevelOfDetailEnabled = options.IsLevelOfDetailEnabled,
            AllowApproximateTileScaleFallback = options.AllowApproximateTileScaleFallback,
            TransformScaleMultiplier = options.TransformScaleMultiplier,
            KeepStrokeWidthScreenConstant = false,
            MinimumScreenStrokeWidth = options.MinimumScreenStrokeWidth,
            EntityLineWeightWorldScale = ResolveSheetLineWeightScale(options),
            BackgroundColorOverride = layout.PaperColor,
            HiddenEntityIds = options.HiddenEntityIds,
            DirtyWorldBounds = options.DirtyWorldBounds,
            EntityBoundsQuery = options.EntityBoundsQuery,
            EntityBoundsQueryInto = options.EntityBoundsQueryInto,
            EntityBoundsCount = options.EntityBoundsCount
        };

    // Sheet units (paper millimetres) per plotted millimetre of line weight: 1 on screen, where a weight follows the
    // paper zoom; a print page scaled to fit or to a custom size passes its own (see Direct2DVectorPage).
    private static double ResolveSheetLineWeightScale(CadRenderOptions options) =>
        double.IsFinite(options.EntityLineWeightWorldScale) && options.EntityLineWeightWorldScale > double.Epsilon
            ? options.EntityLineWeightWorldScale
            : 1.0;

    private static double CadEditorZoom(ID2D1DeviceContext context)
    {
        var transform = context.Transform;
        return Math.Sqrt(transform.M11 * transform.M11 + transform.M12 * transform.M12);
    }

    private static RawRectF ToRawRect(CadRectD bounds) => new(
        (float)bounds.MinX, (float)bounds.MinY, (float)bounds.MaxX, (float)bounds.MaxY);

    private static double ElapsedMilliseconds(long started) =>
        Stopwatch.GetElapsedTime(started).TotalMilliseconds;
}
