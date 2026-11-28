using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;

namespace Direct2dCad.ViewModels;

/// <summary>
/// Maps between the screen and the space the user edits: the screen viewport's own space, or model space
/// through the active layout viewport when one is given.
/// </summary>
internal sealed class CadInteractionViewportMapper
{
    // Reused so pointer moves inside a layout viewport do not allocate a viewport each time.
    private readonly CadViewport _layoutInteractionViewport = new();

    /// <summary>Screen pixels per unit of the edited space.</summary>
    public static double Zoom(CadViewport screenViewport, CadLayoutViewport? layoutViewport) =>
        layoutViewport is not null
            ? Math.Max(screenViewport.Zoom * layoutViewport.Scale, 1e-6)
            : screenViewport.Zoom;

    /// <summary>
    /// A viewport that maps the edited space to the screen. Inside a layout viewport it ignores the layout
    /// viewport's rotation, and the returned instance is reused by the next call.
    /// </summary>
    public CadViewport Viewport(CadViewport screenViewport, CadLayoutViewport? layoutViewport)
    {
        if (layoutViewport is null)
            return screenViewport;

        var viewport = _layoutInteractionViewport;
        viewport.SetSize(screenViewport.ViewWidth, screenViewport.ViewHeight);
        var screenCenter = screenViewport.WorldToScreen(layoutViewport.Bounds.Center);
        var zoom = Zoom(screenViewport, layoutViewport);
        viewport.SetView(
            zoom,
            new CadPointD(
                screenCenter.X - layoutViewport.ModelCenter.X * zoom,
                screenCenter.Y + layoutViewport.ModelCenter.Y * zoom));
        return viewport;
    }

    public static CadPointD ScreenToWorld(CadViewport screenViewport, CadLayoutViewport? layoutViewport, CadPointD screen) =>
        layoutViewport is not null
            ? CadLayoutViewportMapper.ScreenToModel(screenViewport, layoutViewport, screen)
            : screenViewport.ScreenToWorld(screen);

    public static CadPointD WorldToScreen(CadViewport screenViewport, CadLayoutViewport? layoutViewport, CadPointD world) =>
        layoutViewport is not null
            ? CadLayoutViewportMapper.ModelToScreen(screenViewport, layoutViewport, world)
            : screenViewport.WorldToScreen(world);

    /// <summary>Model units per paper unit, for line weights shown through a layout viewport; 1 otherwise.</summary>
    public static double EntityLineWeightWorldScale(CadLayoutViewport? layoutViewport) =>
        layoutViewport is not null
            ? 1.0 / Math.Max(layoutViewport.Scale, double.Epsilon)
            : 1.0;
}
