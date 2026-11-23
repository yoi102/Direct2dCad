using Direct2dCad.Commands.Clipboard;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class PasteAtomicityAndMappingTests
{
    [Fact]
    public void PasteIntoABlockThatFailsOnACycleLeavesTheBlockUnchanged()
    {
        var document = CadDocument.Create("Cycle");
        var blockId = document.CreateBlockDefinition("Part", CadPointD.Origin);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        var reference = document.AddBlockReference(blockId, new CadPointD(20, 0));
        var snapshot = Assert.IsType<CadClipboardSnapshot>(
            CadClipboardSnapshotFactory.Create(document, [line.Id, reference.Id]));
        var before = TableCensus.Of(document);
        var command = new PasteEntitiesCommand(snapshot, new CadVectorD(5, 5), ownerBlockId: blockId);

        // The line is created first; the reference to the block being edited then fails.
        Assert.Throws<InvalidOperationException>(() => command.Execute(document));

        Assert.Empty(document.GetBlock(blockId).EntityIds);
        Assert.Empty(command.CreatedEntityIds);
        before.AssertSame(TableCensus.Of(document));
    }

    [Fact]
    public void FailedCrossDocumentPasteRemovesEverythingItCreated()
    {
        var (source, items) = CreateStyledSource();
        var snapshot = Assert.IsType<CadClipboardSnapshot>(CadClipboardSnapshotFactory.Create(source, items));
        var first = snapshot.Items[0];
        var invalidText = first with
        {
            Entity = new CadTextClipboardSnapshot(
                first.Entity.State, "bad", CadPointD.Origin, 0, 0, false, 0.12, CadRectD.Empty, true)
        };
        snapshot = snapshot with { Items = [.. snapshot.Items, invalidText] };
        var target = CadDocument.Create("Target");
        var before = TableCensus.Of(target);
        var command = new PasteEntitiesCommand(snapshot, new CadVectorD(1, 2));

        Assert.Throws<ArgumentOutOfRangeException>(() => command.Execute(target));

        before.AssertSame(TableCensus.Of(target));
        Assert.Empty(command.CreatedEntityIds);
    }

    [Fact]
    public void PasteUndoRemovesCreatedTableEntriesAndRedoRestoresTheSameIds()
    {
        var (source, items) = CreateStyledSource();
        var snapshot = Assert.IsType<CadClipboardSnapshot>(CadClipboardSnapshotFactory.Create(source, items));
        var target = CadDocument.Create("Target");
        var before = TableCensus.Of(target);
        var command = new PasteEntitiesCommand(snapshot, new CadVectorD(1, 2));

        command.Execute(target);
        var created = command.CreatedEntityIds.Select(target.GetEntity).ToArray();
        var line = Assert.Single(created.OfType<CadLine>());
        var circle = Assert.Single(created.OfType<CadCircle>());
        var text = Assert.Single(created.OfType<CadText>());
        var reference = Assert.Single(created.OfType<CadBlockReference>());
        var layerId = line.LayerId;
        var graphicStyleId = Assert.IsType<StyleId>(line.GraphicStyleId);
        var lineTypeId = target.GetStyle<CadGraphicStyle>(graphicStyleId).LineTypeId;
        var fillStyleId = Assert.IsType<StyleId>(circle.FillStyleId);
        var patternId = target.GetStyle<CadHatchFillStyle>(fillStyleId).PatternId;
        var textStyleId = Assert.IsType<StyleId>(text.TextStyleId);
        var blockId = reference.DefinitionBlockId;

        command.Undo(target);

        before.AssertSame(TableCensus.Of(target, includeErasedEntities: false));
        Assert.All(created, entity => Assert.True(entity.IsErased));

        command.Execute(target);

        Assert.Equal("Pipes", target.GetLayer(layerId).Name);
        Assert.Equal(lineTypeId, target.GetStyle<CadGraphicStyle>(graphicStyleId).LineTypeId);
        Assert.Equal([4.0, -2.0], target.GetLineType(lineTypeId).DashPattern);
        Assert.Equal(patternId, target.GetStyle<CadHatchFillStyle>(fillStyleId).PatternId);
        Assert.True(target.HatchPatterns.ContainsKey(patternId));
        Assert.IsType<CadTextStyle>(target.Styles[textStyleId]);
        Assert.True(target.Blocks.ContainsKey(blockId));
        Assert.All(created, entity => Assert.False(entity.IsErased));
    }

    [Fact]
    public void CrossDocumentPasteMapsTheLineTypeByNameInsteadOfCopyingItsId()
    {
        var source = CadDocument.Create("Source");
        var hidden = source.CreateLineType("Hidden", [2, -1], "Hidden edges");
        var style = source.CreateGraphicStyle("Hidden style", CadColor.Blue, CadLineWeight.Default, hidden);
        var line = source.AddLine(CadPointD.Origin, new CadPointD(10, 0), graphicStyleId: style);
        var snapshot = Assert.IsType<CadClipboardSnapshot>(CadClipboardSnapshotFactory.Create(source, [line.Id]));

        // The target uses the source's raw id for another line type, and has no "Hidden".
        var missing = CadDocument.Create("Missing");
        var center = missing.CreateLineType("Center", [8, -2, 2, -2]);
        Assert.Equal(hidden, center);
        new PasteEntitiesCommand(snapshot, CadVectorD.Zero).Execute(missing);
        var created = LineTypeOf(missing, missing.Entities.Values.OfType<CadLine>().Single());
        Assert.Equal("Hidden", created.Name);
        Assert.Equal([2.0, -1.0], created.DashPattern);
        Assert.NotEqual(center, created.Id);

        // A target that already has the name keeps its own definition.
        var existing = CadDocument.Create("Existing");
        existing.CreateLineType("Center", [8, -2, 2, -2]);
        var targetHidden = existing.CreateLineType("HIDDEN", [3, -3]);
        new PasteEntitiesCommand(snapshot, CadVectorD.Zero).Execute(existing);
        Assert.Equal(targetHidden, LineTypeOf(existing, existing.Entities.Values.OfType<CadLine>().Single()).Id);
        Assert.Equal(3, existing.LineTypes.Count);
    }

    [Fact]
    public void SnapshotsWithoutALineTypeDefinitionStillPaste()
    {
        var source = CadDocument.Create("Source");
        var hidden = source.CreateLineType("Hidden", [2, -1]);
        var style = source.CreateGraphicStyle("Hidden style", CadColor.Blue, CadLineWeight.Default, hidden);
        var line = source.AddLine(CadPointD.Origin, new CadPointD(10, 0), graphicStyleId: style);
        var snapshot = Assert.IsType<CadClipboardSnapshot>(CadClipboardSnapshotFactory.Create(source, [line.Id]));
        // The shape of a snapshot built before the line type definition was carried.
        var item = snapshot.Items[0];
        var legacy = snapshot with
        {
            Items =
            [
                item with
                {
                    GraphicStyle = ((CadGraphicStyleClipboardSnapshot)item.GraphicStyle!) with
                    {
                        LineType = null,
                        SourceStyleId = null
                    }
                }
            ]
        };

        var other = CadDocument.Create("Other");
        new PasteEntitiesCommand(legacy, CadVectorD.Zero).Execute(other);
        Assert.Equal(LineTypeId.Continuous, LineTypeOf(other, other.Entities.Values.OfType<CadLine>().Single()).Id);

        var command = new PasteEntitiesCommand(legacy, new CadVectorD(0, 5));
        command.Execute(source);
        Assert.Equal(hidden, LineTypeOf(source, (CadLine)source.GetEntity(command.CreatedEntityIds.Single())).Id);
    }

    [Fact]
    public void SameDocumentDuplicateKeepsTheStyleEvenWhenALookAlikeStyleComesFirst()
    {
        var document = CadDocument.Create("Styles");
        document.CreateGraphicStyle("First", CadColor.Red, CadLineWeight.Default, LineTypeId.Continuous);
        var second = document.CreateGraphicStyle("Second", CadColor.Red, CadLineWeight.Default, LineTypeId.Continuous);
        var text = document.CreateTextStyle("Body", "Arial", 2.5);
        var bodyCopy = document.CreateTextStyle("Body copy", "Arial", 2.5);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0), graphicStyleId: second);
        var label = document.AddText("A", CadPointD.Origin, 2.5, textStyleId: bodyCopy);
        var styleCount = document.Styles.Count;

        var duplicate = new DuplicateEntitiesCommand([line.Id, label.Id], new CadVectorD(0, 10));
        duplicate.Execute(document);
        var array = new ArrayEntitiesCommand([line.Id], rows: 1, columns: 2, spacingX: 20, spacingY: 0);
        array.Execute(document);

        var copies = duplicate.CreatedEntityIds.Concat(array.CreatedEntityIds).Select(document.GetEntity).ToArray();
        Assert.All(copies.OfType<CadLine>(), copy => Assert.Equal(second, copy.GraphicStyleId));
        Assert.Equal(bodyCopy, Assert.Single(copies.OfType<CadText>()).TextStyleId);
        Assert.NotEqual(text, bodyCopy);
        Assert.Equal(styleCount, document.Styles.Count);
    }

    [Fact]
    public void CrossDocumentPastePrefersTheStyleWithTheSameNameAndLooks()
    {
        var source = CadDocument.Create("Source");
        var style = source.CreateGraphicStyle("Pipe", CadColor.Red, CadLineWeight.Default, LineTypeId.Continuous);
        var line = source.AddLine(CadPointD.Origin, new CadPointD(10, 0), graphicStyleId: style);
        var snapshot = Assert.IsType<CadClipboardSnapshot>(CadClipboardSnapshotFactory.Create(source, [line.Id]));
        var target = CadDocument.Create("Target");
        target.CreateGraphicStyle("Other", CadColor.Red, CadLineWeight.Default, LineTypeId.Continuous);
        var pipe = target.CreateGraphicStyle("Pipe", CadColor.Red, CadLineWeight.Default, LineTypeId.Continuous);

        var command = new PasteEntitiesCommand(snapshot, CadVectorD.Zero);
        command.Execute(target);

        Assert.Equal(pipe, ((CadLine)target.GetEntity(command.CreatedEntityIds.Single())).GraphicStyleId);
    }

    private static CadLineTypeDefinition LineTypeOf(CadDocument document, CadLine line) =>
        document.GetLineType(document.GetStyle<CadGraphicStyle>(line.GraphicStyleId!.Value).LineTypeId);

    private static (CadDocument Document, EntityId[] Items) CreateStyledSource()
    {
        var source = CadDocument.Create("Source");
        var layerId = source.CreateLayer("Pipes", CadColor.Blue, CadLineWeight.Default);
        var dashed = source.CreateLineType("Dash", [4, -2]);
        var graphic = source.CreateGraphicStyle("Pipe", CadColor.Red, new CadLineWeight(0.5), dashed);
        var pattern = source.CreateHatchPattern(
            "Brick",
            [new CadHatchLineDefinition(0, CadPointD.Origin, new CadVectorD(10, 0))]);
        var fill = source.CreateHatchFillStyle("Brick fill", pattern, CadColor.Red);
        var textStyle = source.CreateTextStyle("Notes", "Arial", 2.5);
        var line = source.AddLine(CadPointD.Origin, new CadPointD(10, 0), layerId, graphic);
        var circle = source.AddCircle(new CadPointD(20, 0), 3, layerId, graphic, fill);
        var text = source.AddText("Note", new CadPointD(0, 10), 2.5, layerId: layerId, textStyleId: textStyle);
        var blockId = source.CreateBlockDefinition("Valve", CadPointD.Origin);
        var inner = source.AddLine(CadPointD.Origin, new CadPointD(1, 1), layerId, graphic);
        source.MoveEntityToBlock(inner.Id, blockId);
        var reference = source.AddBlockReference(blockId, new CadPointD(30, 0), layerId);
        return (source, [line.Id, circle.Id, text.Id, reference.Id]);
    }

    private sealed record TableCensus(
        long[] Layers,
        long[] Styles,
        long[] LineTypes,
        long[] HatchPatterns,
        long[] Blocks,
        long[] Entities)
    {
        public static TableCensus Of(CadDocument document, bool includeErasedEntities = true) => new(
            document.Layers.Keys.Select(id => id.Value).Order().ToArray(),
            document.Styles.Keys.Select(id => id.Value).Order().ToArray(),
            document.LineTypes.Keys.Select(id => id.Value).Order().ToArray(),
            document.HatchPatterns.Keys.Select(id => id.Value).Order().ToArray(),
            document.Blocks.Keys.Select(id => id.Value).Order().ToArray(),
            document.Entities.Values
                .Where(entity => includeErasedEntities || !entity.IsErased)
                .Select(entity => entity.Id.Value)
                .Order()
                .ToArray());

        public void AssertSame(TableCensus actual)
        {
            Assert.Equal(Layers, actual.Layers);
            Assert.Equal(Styles, actual.Styles);
            Assert.Equal(LineTypes, actual.LineTypes);
            Assert.Equal(HatchPatterns, actual.HatchPatterns);
            Assert.Equal(Blocks, actual.Blocks);
            Assert.Equal(Entities, actual.Entities);
        }
    }
}
