using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Tests;

/// <summary>The snapshot every export draws from: a full, independent copy, read back without the file budgets.</summary>
public sealed class ExportSnapshotTests
{
    [Fact]
    public async Task SnapshotIsAFullCopyThatLaterEditsDoNotReach()
    {
        var document = CadDocument.Create("live");
        var line = document.AddLine(new(0, 0), new(10, 0));
        var polyline = document.AddPolyline([new(0, 0), new(5, 5), new(10, 0)]);
        document.AddText("Label", new(0, 10), 2.5);
        var pixels = new byte[16];
        var image = document.AddImage(CadRectD.FromXYWH(0, 0, 2, 2), 2, 2, 8, pixels);

        var snapshot = await new CadDocumentStorage().CreateIndependentSnapshotAsync(
            document, new(() => true, _ => ValueTask.CompletedTask));
        var countAtSnapshot = document.Entities.Count;
        document.GetLayer(line.LayerId).SetColor(CadColor.Red);
        document.RemoveEntity(polyline.Id);

        Assert.Equal(countAtSnapshot, snapshot.Entities.Count);
        Assert.NotSame(document.GetEntity(line.Id), snapshot.GetEntity(line.Id));
        Assert.Equal(new CadPointD(10, 0), Assert.IsType<CadLine>(snapshot.GetEntity(line.Id)).End);
        Assert.Equal(3, Assert.IsType<CadPolyline>(snapshot.GetEntity(polyline.Id)).Points.Count);
        Assert.NotEqual(CadColor.Red, snapshot.GetLayer(line.LayerId).Color);
        Assert.Equal(16, Assert.IsType<CadImage>(snapshot.GetEntity(image.Id)).PixelMemory.Length);
    }

    [Fact]
    public async Task ASnapshotIsNotHeldToTheHostileFileDecodeBudget()
    {
        // Its bytes were just written from the document in memory; the budget that guards file loading made an
        // export of a drawing the app holds fail, and scanning every value cost a sixth of the snapshot's time.
        var document = CadDocument.Create("busy");
        for (var i = 0; i < 100; i++)
            document.AddLine(new(i, 0), new(i, 10));
        var storage = new CadDocumentStorage { LoadLimits = new CadDocumentLoadLimits { MaximumValues = 1000 } };

        var snapshot = await storage.CreateIndependentSnapshotAsync(document, new(() => true, _ => ValueTask.CompletedTask));

        Assert.Equal(100, snapshot.Entities.Values.OfType<CadLine>().Count());
    }
}
