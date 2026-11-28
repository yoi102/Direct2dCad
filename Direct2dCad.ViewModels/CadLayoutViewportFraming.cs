using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.ViewModels;

/// <summary>How a layout viewport frames model space when the user zooms in it or fits it.</summary>
internal static class CadLayoutViewportFraming
{
    public const double MinimumScale = 1e-6;
    public const double MaximumScale = 1e6;

    /// <summary>
    /// The viewport's view after zooming by <paramref name="factor"/> about <paramref name="paperPoint"/>:
    /// the model point under the paper point stays put, the viewport's rotation included.
    /// </summary>
    public static CadLayoutViewportSnapshot ZoomAbout(CadLayoutViewport viewport, CadPointD paperPoint, double factor)
    {
        var anchoredModelPoint = Direct2dCad.Rendering.CadLayoutViewportMapper.PaperToModel(viewport, paperPoint);
        var targetScale = Math.Clamp(viewport.Scale * factor, MinimumScale, MaximumScale);
        var dx = (paperPoint.X - viewport.Bounds.Center.X) / targetScale;
        var dy = (paperPoint.Y - viewport.Bounds.Center.Y) / targetScale;
        var cos = Math.Cos(viewport.RotationRadians);
        var sin = Math.Sin(viewport.RotationRadians);
        var center = new CadPointD(
            anchoredModelPoint.X - dx * cos - dy * sin,
            anchoredModelPoint.Y + dx * sin - dy * cos);
        return CadLayoutViewportSnapshot.From(viewport) with
        {
            ModelCenter = center,
            Scale = targetScale
        };
    }

    /// <summary>
    /// The centre and scale that fit every visible model space entity into 90% of
    /// <paramref name="viewportBounds"/>; the origin at scale 1 when model space is empty.
    /// </summary>
    public static (CadPointD ModelCenter, double Scale) FitModel(CadDocument document, CadRectD viewportBounds)
    {
        var modelBounds = document.Entities.Values
            .Where(entity =>
                !entity.IsErased &&
                entity.IsVisible &&
                entity.OwnerBlockId.Equals(BlockId.ModelSpace))
            .Aggregate(CadRectD.Empty, static (bounds, entity) => bounds.Union(entity.Bounds));
        if (modelBounds.IsEmpty)
            return (CadPointD.Origin, 1);

        return (modelBounds.Center, Math.Clamp(Math.Min(
            viewportBounds.Width * 0.9 / Math.Max(modelBounds.Width, 1e-9),
            viewportBounds.Height * 0.9 / Math.Max(modelBounds.Height, 1e-9)), MinimumScale, MaximumScale));
    }
}
