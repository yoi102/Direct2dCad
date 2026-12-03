using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class PurgeCommandTests
{
    [Fact]
    public void PurgedLayersTakeTheirDrawOrderPriorityAlongAndUndoBringsItBack()
    {
        // The priority entry of a purged layer stayed behind and was saved with the drawing (Delete Layer and Create
        // Layer clean it up).
        var document = CadDocument.Create("priorities");
        var empty = document.CreateLayer("Empty", CadColor.Red, CadLineWeight.Default);
        var used = document.CreateLayer("Used", CadColor.Blue, CadLineWeight.Default);
        document.AddLine(new(0, 0), new(1, 0), used);
        var priorities = document.DocumentSettings.LayerDrawingPriority;
        priorities.SetPriority(empty, 7);
        priorities.SetPriority(used, 3);
        var purge = new PurgeDocumentCommand();

        purge.Execute(document);

        Assert.False(document.Layers.ContainsKey(empty));
        Assert.False(priorities.Priorities.ContainsKey(empty));
        Assert.Equal(3, priorities.Priorities[used]);

        purge.Undo(document);
        Assert.Equal(7, priorities.Priorities[empty]);

        purge.Execute(document);
        Assert.False(priorities.Priorities.ContainsKey(empty));
    }

    [Fact]
    public void PurgingThousandsOfUnusedLineTypesGrowsLinearly()
    {
        // Each line type's use was counted over every style, and undo put them back one name check at a time, so
        // purging the scaled line types thousands of exploded references leave grew with the square of their count.
        GrowthAssert.RoughlyLinear(1000, count =>
        {
            var document = CadDocument.Create("line types");
            var kept = new List<StyleId>();
            for (var i = 0; i < count; i++)
            {
                var used = document.CreateLineType($"Used {i}", [1 + i * 0.001, 0.5]);
                kept.Add(document.CreateGraphicStyle($"Style {i}", CadColor.Red, CadLineWeight.Default, used));
                document.CreateLineType($"Unused {i}", [2 + i * 0.001, 0.5]);
            }
            var purge = new PurgeDocumentCommand(() => new PurgeProtection(StyleIds: kept));
            var lineTypes = document.LineTypes.Count;
            return () =>
            {
                purge.Execute(document);
                Assert.Equal(lineTypes - count, document.LineTypes.Count);
                purge.Undo(document);
                Assert.Equal(lineTypes, document.LineTypes.Count);
                purge.Execute(document);
                Assert.Equal(lineTypes - count, document.LineTypes.Count);
            };
        }, "Purging unused line types");
    }

    [Fact]
    public void AnEmptyLayerWithoutAPriorityComesBackWithoutOne()
    {
        var document = CadDocument.Create("priorities");
        var empty = document.CreateLayer("Empty", CadColor.Red, CadLineWeight.Default);
        var purge = new PurgeDocumentCommand();

        purge.Execute(document);
        purge.Undo(document);

        Assert.True(document.Layers.ContainsKey(empty));
        Assert.False(document.DocumentSettings.LayerDrawingPriority.Priorities.ContainsKey(empty));
    }

    [Fact]
    public void APurgeThatFailsMidwayPutsBackWhatItHadRemoved()
    {
        // A layout whose paper space is an ordinary block (a damaged file) makes detaching that block fail after an
        // unused block was already detached; that block stayed gone, with nothing on the undo stack.
        var document = CadDocument.Create("rollback");
        var unused = document.CreateBlockDefinition("Unused", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddLine(new(0, 0), new(1, 1)).Id, unused);
        var sheet = document.CreateBlockDefinition("Sheet", CadPointD.Origin);
        document.RestoreLayout(new CadLayout(new LayoutId(9000), "Damaged", sheet, 297, 210));
        var blocks = document.Blocks.Keys.ToHashSet();
        var entities = document.Entities.Keys.ToHashSet();
        var purge = new PurgeDocumentCommand();

        Assert.Throws<InvalidOperationException>(() => purge.Execute(document));

        Assert.Equal(blocks, document.Blocks.Keys.ToHashSet());
        Assert.Equal(entities, document.Entities.Keys.ToHashSet());
        Assert.Equal(0, purge.TotalPurgedCount);
    }

    [Fact]
    public void ADrawingWithoutTheDefaultLayerKeepsOneEmptyLayer()
    {
        // Every empty layer was removed and the last removal threw "Document must contain at least one layer",
        // leaving the others removed.
        var document = CadDocument.Create("no default");
        var first = document.CreateLayer("First", CadColor.Red, CadLineWeight.Default);
        var second = document.CreateLayer("Second", CadColor.Blue, CadLineWeight.Default);
        Assert.True(document.RemoveLayer(LayerId.Default));
        var purge = new PurgeDocumentCommand();

        purge.Execute(document);

        Assert.Equal(new[] { first }, document.Layers.Keys);
        Assert.Equal(1, purge.PurgedLayerCount);
        // The kept layer is not reported as purgeable either, or every purge would be an empty undo step.
        Assert.True(new PurgeDocumentCommand().FindsNothingToPurge(document));
        purge.Undo(document);
        Assert.True(document.Layers.ContainsKey(second));
    }

    [Fact]
    public void RedoKeepsAStyleThatBecameProtectedAfterTheUndo()
    {
        // The protected styles were captured at the first run, so a style that had since become a drawing default
        // was purged again on redo and the next entity was drawn without it.
        var document = CadDocument.Create("protection");
        var fill = document.CreateSolidFillStyle("Next fill", CadColor.Red);
        var protectedStyles = new List<StyleId>();
        var purge = new PurgeDocumentCommand(() => new PurgeProtection(StyleIds: protectedStyles));

        purge.Execute(document);
        Assert.False(document.Styles.ContainsKey(fill));
        purge.Undo(document);
        protectedStyles.Add(fill);
        purge.Execute(document);

        Assert.True(document.Styles.ContainsKey(fill));
        // Undo after the partial redo still leaves the document as it was.
        purge.Undo(document);
        Assert.True(document.Styles.ContainsKey(fill));
    }

    [Fact]
    public void RedoKeepsALayerAndABlockThatBecameProtectedAndWhatTheyNeed()
    {
        var document = CadDocument.Create("protection");
        var layerStyle = document.CreateGraphicStyle("Layer style", CadColor.Red, CadLineWeight.Default, LineTypeId.Continuous);
        var layer = document.CreateLayer("Current", CadColor.Red, CadLineWeight.Default, layerStyle);
        var inner = document.CreateBlockDefinition("Inner", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddLine(new(0, 0), new(1, 0)).Id, inner);
        var outer = document.CreateBlockDefinition("Outer", CadPointD.Origin);
        document.AddBlockReference(inner, CadPointD.Origin, ownerBlockId: outer);
        var protection = PurgeProtection.None;
        var purge = new PurgeDocumentCommand(() => protection);

        purge.Execute(document);
        Assert.Equal(2, purge.PurgedBlockCount);
        Assert.False(document.Layers.ContainsKey(layer));
        Assert.False(document.Styles.ContainsKey(layerStyle));

        purge.Undo(document);
        // The user makes the layer current and opens the outer block for editing.
        protection = new PurgeProtection(BlockId: outer, LayerId: layer);
        purge.Execute(document);

        Assert.True(document.Blocks.ContainsKey(outer));
        Assert.True(document.Blocks.ContainsKey(inner));
        Assert.True(document.Layers.ContainsKey(layer));
        Assert.True(document.Styles.ContainsKey(layerStyle));
    }

    [Fact]
    public void FindsNothingToPurgeAsksTheProtectionEachTime()
    {
        var document = CadDocument.Create("protection");
        new PurgeDocumentCommand().Execute(document); // whatever a new document starts with
        var kept = document.CreateSolidFillStyle("Kept", CadColor.Blue);
        var protectedStyles = new List<StyleId> { kept };
        var purge = new PurgeDocumentCommand(() => new PurgeProtection(StyleIds: protectedStyles));

        Assert.True(purge.FindsNothingToPurge(document));
        protectedStyles.Clear();
        Assert.False(purge.FindsNothingToPurge(document));
    }

    [Fact]
    public void TheFixedProtectionOverloadStillKeepsItsStyles()
    {
        var document = CadDocument.Create("protection");
        var kept = document.CreateSolidFillStyle("Kept", CadColor.Red);
        var purge = new PurgeDocumentCommand(protectedStyleIds: [kept]);

        purge.Execute(document);
        purge.Undo(document);
        purge.Execute(document);

        Assert.True(document.Styles.ContainsKey(kept));
        Assert.Throws<ArgumentNullException>(() => new PurgeDocumentCommand((Func<PurgeProtection>)null!));
    }
}
