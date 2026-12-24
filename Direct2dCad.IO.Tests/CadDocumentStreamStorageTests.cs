using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Tests;

public sealed class CadDocumentStreamStorageTests
{
    [Fact]
    public async Task RoundTripsDocumentThroughSeekableMemoryStream()
    {
        var doc = CadDocument.Create("stream-test");
        var layer = doc.CreateLayer("Walls", CadColor.FromRgb(120, 200, 255), CadLineWeight.Default);
        doc.AddLine(new(0, 0), new(100, 50), layer);
        doc.AddCircle(new(25, 25), 12.5, layer);
        doc.AddText("Stream CAD", new(5, 5), 6, layerId: layer);

        var storage = new CadDocumentStorage();
        using var stream = new MemoryStream();
        await storage.SaveAsync(doc, stream);
        Assert.True(stream.Length > 0);

        stream.Position = 0;
        var reloaded = await storage.LoadAsync(stream);
        Assert.Equal("stream-test", reloaded.Name);
        Assert.Equal(doc.Entities.Count, reloaded.Entities.Count);
    }
}
