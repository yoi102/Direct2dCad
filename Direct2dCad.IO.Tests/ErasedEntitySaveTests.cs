using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Tests;

public sealed class ErasedEntitySaveTests
{
    // Undo leaves erased entities behind for redo, and they can point at a layer, style or
    // block that the same undo removed. Saving those made the file impossible to open.
    [Fact]
    public void ErasedEntitiesWithRemovedReferencesDoNotBreakSaveAndLoad()
    {
        var document = CadDocument.Create("Erased");
        var layer = document.CreateLayer("Temporary", CadColor.Green, CadLineWeight.Default);
        var blockId = document.CreateBlockDefinition("Temporary", CadPointD.Origin);
        var kept = document.AddLine(CadPointD.Origin, new CadPointD(5, 0));
        var erasedButValid = document.AddLine(CadPointD.Origin, new CadPointD(0, 5));
        var onRemovedLayer = document.AddLine(CadPointD.Origin, new CadPointD(1, 1), layer);
        var toRemovedBlock = document.AddBlockReference(blockId, CadPointD.Origin);
        erasedButValid.Erase();
        onRemovedLayer.Erase();
        toRemovedBlock.Erase();
        document.RemoveLayer(layer);
        document.RemoveBlockDefinition(blockId);
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.d2c");
        try
        {
            new CadDocumentStorage().Save(document, path);
            var loaded = new CadDocumentStorage().Load(path);

            Assert.Equal(
                new[] { kept.Id, erasedButValid.Id }.Order(),
                loaded.Entities.Keys.Order());
            Assert.False(loaded.GetEntity(kept.Id).IsErased);
            Assert.True(Assert.IsType<CadLine>(loaded.GetEntity(erasedButValid.Id)).IsErased);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
