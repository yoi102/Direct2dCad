using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;

namespace Direct2dCad.Commands;

/// <summary>
/// The geometry of some entities before a transform. Undo copies it back instead of applying
/// the inverse transform, so undo is bit-exact and repeated undo/redo cannot drift. Only the
/// state before the edit is kept (redo applies the transform again to that exact state), and
/// the copies hold geometry only: raster and OLE contents stay with the live entities.
/// </summary>
internal sealed class CadEntityGeometrySnapshot
{
    private readonly CadEntity[] _before;

    private CadEntityGeometrySnapshot(CadEntity[] before) => _before = before;

    public static CadEntityGeometrySnapshot Capture(CadDocument document, IReadOnlyList<EntityId> entityIds)
    {
        var before = new CadEntity[entityIds.Count];
        for (var index = 0; index < before.Length; index++)
            before[index] = CadScaleGeometryPlan.Copy(document.GetEntity(entityIds[index]));
        return new CadEntityGeometrySnapshot(before);
    }

    public void Restore(CadDocument document)
    {
        var entities = new CadEntity[_before.Length];
        for (var index = 0; index < entities.Length; index++)
        {
            entities[index] = document.GetEntity(_before[index].Id);
            if (entities[index].GetType() != _before[index].GetType())
                throw new InvalidOperationException("The entity type changed after the transform.");
        }

        for (var index = 0; index < entities.Length; index++)
            CadScaleGeometryPlan.CopyTo(_before[index], entities[index]);
    }
}
