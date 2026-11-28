using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Rendering.Direct2D.Resources;

/// <summary>Owned geometry near zero. IDs, styles and payloads remain owned by the document.</summary>
internal static class Direct2DLocalGeometry
{
    public static CadEntity Resolve(CadEntity entity, out CadPointD origin)
    {
        origin = entity.Bounds.IsEmpty ? default : entity.Bounds.Center;
        if (!Direct2DCoordinateSystem.NeedsOrigin(origin) || entity is CadBlockReference or CadOleObject) { origin = default; return entity; }
        return CadDetachedEntityCopies.CreateTranslatedCopy(entity, new(-origin.X, -origin.Y));
    }
}
