using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Dxf;

namespace Direct2dCad.IO.Tests;

// The save and import test seams belong to one storage instance instead of a static, so they follow the
// work onto any thread and never leak into another storage running at the same time.
public sealed class StorageSeamReviewTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("Direct2dCad-seams-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task ConcurrentSavesReportOnlyToTheirOwnStoragesObserver()
    {
        var document = CadDocument.Create("Seams");
        document.AddLine(new(0, 0), new(1, 1));
        CadDocumentStorage.SaveStep[] once = [CadDocumentStorage.SaveStep.FlushedToDisk, CadDocumentStorage.SaveStep.Committing];
        var observed = Enumerable.Range(0, 4).Select(_ => new List<CadDocumentStorage.SaveStep>()).ToArray();
        var storages = observed.Select(steps => new CadDocumentStorage { SaveStepObserver = step => { lock (steps) steps.Add(step); } }).ToArray();
        await Task.WhenAll(storages.Select((storage, i) => storage.SaveAsync(document, Path.Combine(_directory, $"drawing{i}.d2cad"))));
        // A storage without an observer saves the same way and reports nothing anywhere.
        await new CadDocumentStorage().SaveAsync(document, Path.Combine(_directory, "plain.d2cad"));
        Assert.All(observed, steps => Assert.Equal(once, steps));
    }

    [Fact]
    public async Task TheDxfImportSeamFollowsTheImportOntoAWorkerThread()
    {
        var path = Path.Combine(_directory, "changed.dxf");
        var document = CadDocument.Create("changed");
        document.AddLine(new CadPointD(0, 0), new CadPointD(1, 0));
        new CadDxfStorage().Export(document, path);
        var original = File.ReadAllBytes(path);
        var seen = new List<string>();
        var changing = new CadDxfStorage { AfterEncodingDetected = read => { seen.Add(read); File.AppendAllText(read, "999\r\ncomment\r\n"); } };
        // ImportAsync parses on the thread pool, where a thread-static hook set by the caller was never seen.
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => changing.ImportAsync(path, CadUnit.Millimeter));
        Assert.Contains("changed while it was being read", error.Message);
        Assert.Equal([path], seen);
        File.WriteAllBytes(path, original);
        Assert.Equal(1, (await new CadDxfStorage().ImportAsync(path, CadUnit.Millimeter)).Imported);
    }
}
