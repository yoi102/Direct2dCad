using System.Diagnostics;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// Opt-in timing probe for the entity search panel on large drawings; it asserts nothing about time. Run it with
/// D2DCAD_SEARCH_PROBE set to the entity count, for example 1000000, and read the test output.
/// </summary>
public sealed class EntitySearchScaleProbe(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "Perf")]
    public void MeasureSearchPanelUpdatesOnALargeDrawing()
    {
        var setting = Environment.GetEnvironmentVariable("D2DCAD_SEARCH_PROBE");
        Assert.SkipUnless(int.TryParse(setting, out var count) && count > 0, "Set D2DCAD_SEARCH_PROBE to an entity count to run.");

        using var fixture = new CadToolboxTestContext();
        var document = fixture.Document.CadEditor.Document;
        var layers = new[]
        {
            LayerId.Default,
            document.CreateLayer("Walls", CadColor.Blue, CadLineWeight.Default),
            document.CreateLayer("Doors", CadColor.Red, CadLineWeight.Default)
        };
        for (var i = 0; i < count; i++)
        {
            var layer = layers[i % layers.Length];
            var name = i % 10 == 0 ? $"Part {i}" : "";
            if (i % 2 == 0)
                document.AddLine(new CadPointD(i, 0), new CadPointD(i, 10), layer, name: name);
            else
                document.AddCircle(new CadPointD(i, 0), 2, layer, name: name);
        }
        fixture.Document.ReplaceEditor(new CadEditor(document));
        var editor = fixture.Document.CadEditor;
        var search = fixture.Search;

        Measure("open (full refresh)", () => { search.IsOpen = true; search.Attach(fixture.Document); });
        foreach (var query in new[] { "P", "Pa", "Par", "Part", "Part 1", "Part 12", "Part 1", "", "1", "12", "" })
            Measure($"type \"{query}\"", () => search.SearchText = query);

        EntityId created = default;
        Measure("create line + publish", () => { created = editor.AddLine(CadPointD.Origin, new CadPointD(5, 5)); fixture.Publish(); });
        Measure("rename + publish", () => { editor.Execute(new RenameEntityCommand(created, "Part renamed")); fixture.Publish(); });
        Measure("z-order + publish", () => { editor.Execute(new SetEntityZIndexCommand([created], 5)); fixture.Publish(); });
        Measure("change layer + publish", () => { editor.Execute(new ChangeLayerCommand([created], layers[1])); fixture.Publish(); });
        Measure("delete + publish", () => { editor.DeleteEntities([created]); fixture.Publish(); });
        Measure("undo delete + publish", () => { editor.Undo(); fixture.Publish(); });
        search.SearchText = "Part";
        Measure("[\"Part\"] create named + publish", () => { created = editor.AddLine(CadPointD.Origin, new CadPointD(5, 5), name: "Part new"); fixture.Publish(); });
        Measure("[\"Part\"] delete + publish", () => { editor.DeleteEntities([created]); fixture.Publish(); });
        output.WriteLine($"results: {search.Results.Count}");

        void Measure(string label, Action action)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var watch = Stopwatch.StartNew();
            action();
            watch.Stop();
            var megabytes = (GC.GetAllocatedBytesForCurrentThread() - allocated) / (1024.0 * 1024.0);
            output.WriteLine($"{label,-36} {watch.Elapsed.TotalMilliseconds,9:0.0} ms {megabytes,9:0.0} MB  rows {search.Results.Count}");
        }
    }
}
