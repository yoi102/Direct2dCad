using Direct2dCad.ChangeTracking;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Editor.Tests;

public sealed class SpatialIndexReviewTests
{
    [Fact]
    public void EraseAndRestoreInOneChangeSetKeepsTheEntityIndexed()
    {
        var editor = new CadEditor(CadDocument.Create("Erase and restore"));
        var id = editor.AddLine(new(0, 0), new(10, 10));
        var entity = editor.Document.GetEntity(id);
        entity.Erase(); entity.Restore();
        var changes = CadDocumentChangeSet.Combine([CadDocumentChangeSet.ForEntity(id, CadEntityChangeKind.Deleted),
            CadDocumentChangeSet.ForEntity(id, CadEntityChangeKind.Created)]);
        Assert.Equal(CadEntityChangeKind.Created | CadEntityChangeKind.Deleted, Assert.Single(changes.EntityChanges).Kind);
        editor.PublishDocumentChanges(changes);
        Assert.Contains(id, editor.SpatialIndex.Query(new(-1, -1, 11, 11)));
    }

    [Fact]
    public void RestoredEntityFlaggedDeletedIsReinsertedAtItsCurrentBounds()
    {
        var editor = new CadEditor(CadDocument.Create("Restore elsewhere"));
        var id = editor.AddLine(new(0, 0), new(10, 10));
        var line = (Direct2dCad.Db.Data.Entities.CadLine)editor.Document.GetEntity(id);
        line.Erase();
        editor.PublishDocumentChanges(CadDocumentChangeSet.ForEntity(id, CadEntityChangeKind.Deleted));
        Assert.Empty(editor.SpatialIndex.Query(new(-1, -1, 11, 11)));
        line.Restore(); line.SetGeometry(new(100, 100), new(110, 110));
        editor.PublishDocumentChanges(CadDocumentChangeSet.ForEntity(id, CadEntityChangeKind.Deleted | CadEntityChangeKind.Created));
        Assert.Contains(id, editor.SpatialIndex.Query(new(99, 99, 111, 111)));
        Assert.Empty(editor.SpatialIndex.Query(new(-1, -1, 11, 11)));
    }

    [Fact]
    public void ErasedEntityIsStillRemovedWhateverTheFlags()
    {
        var editor = new CadEditor(CadDocument.Create("Erased"));
        var id = editor.AddLine(new(0, 0), new(10, 10));
        editor.Document.GetEntity(id).Erase();
        editor.PublishDocumentChanges(CadDocumentChangeSet.ForEntity(id, CadEntityChangeKind.Created | CadEntityChangeKind.Deleted));
        Assert.Empty(editor.SpatialIndex.Query(new(-1, -1, 11, 11)));
    }
}
