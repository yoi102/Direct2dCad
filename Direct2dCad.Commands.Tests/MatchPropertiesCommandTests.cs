using Direct2dCad.ChangeTracking;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class MatchPropertiesCommandTests
{
    private static readonly CadStrokeStyle Dashed = CadStrokeStyle.Default with { DashStyle = CadStrokeDashStyle.Dash };

    [Fact]
    public void TargetsTakeEveryPropertyOfTheSourceAndUndoGivesThemBack()
    {
        var document = CadDocument.Create("match");
        var layer = document.CreateLayer("Walls", CadColor.Red, new CadLineWeight(0.35));
        var red = document.CreateGraphicStyle("Red", CadColor.Red, new CadLineWeight(0.5), LineTypeId.Continuous);
        var fill = document.CreateSolidFillStyle("Fill", CadColor.Blue);
        var source = document.AddCircle(new(0, 0), 5, layer, red, fill);
        source.SetLineWeightState(new CadLineWeight(0.7), useLayerLineWeight: false);
        source.SetStrokeStyle(Dashed);
        var target = document.AddCircle(new(20, 0), 3);
        var before = Describe(target);
        var command = new MatchPropertiesCommand(source.Id, [target.Id, source.Id]);

        command.Execute(document);

        Assert.True(command.MatchedLayer);
        Assert.Equal(layer, target.LayerId);
        Assert.Equal(CadColorSource.Explicit, target.ColorSource);
        Assert.Equal(red, target.GraphicStyleId);
        Assert.Equal(new CadLineWeight(0.7), target.LineWeight);
        Assert.False(target.UseLayerLineWeight);
        Assert.Equal(Dashed, target.StrokeStyle);
        Assert.Equal(fill, target.FillStyleId);

        command.Undo(document);
        Assert.Equal(before, Describe(target));

        command.Execute(document);
        Assert.Equal(layer, target.LayerId);
        Assert.Equal(red, target.GraphicStyleId);
    }

    [Fact]
    public void TextStyleAndOpacityGoOnlyToTargetsThatHaveThem()
    {
        var document = CadDocument.Create("match");
        var notes = document.CreateTextStyle("Notes", "Arial", 2.5);
        var sourceText = document.AddText("Source", new(0, 0), 2.5, textStyleId: notes);
        var targetText = document.AddText("Target", new(0, 10), 2.5);
        var sourceImage = document.AddImage(CadRectD.FromXYWH(0, 20, 4, 2), 2, 2, 8, new byte[16], opacity: 0.4);
        var targetImage = document.AddImage(CadRectD.FromXYWH(0, 30, 4, 2), 2, 2, 8, new byte[16]);
        var targetOle = document.AddOleObject(CadRectD.FromXYWH(0, 40, 4, 2), [1, 2, 3]);

        new MatchPropertiesCommand(sourceText.Id, [targetText.Id]).Execute(document);
        var command = new MatchPropertiesCommand(sourceImage.Id, [targetImage.Id, targetOle.Id]);
        command.Execute(document);

        Assert.Equal(notes, targetText.TextStyleId);
        Assert.Equal(0.4, targetImage.Opacity);
        Assert.Equal(0.4, targetOle.Opacity);
        command.Undo(document);
        Assert.Equal(1.0, targetImage.Opacity);
        Assert.Equal(1.0, targetOle.Opacity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASourceOnALockedOrFrozenLayerGivesEverythingButItsLayer(bool frozen)
    {
        // The source pick allows a source on a locked layer, and every target then failed with "Layer is locked".
        var document = CadDocument.Create("match");
        var locked = document.CreateLayer("Reference", CadColor.Green, CadLineWeight.Default);
        var red = document.CreateGraphicStyle("Red", CadColor.Red, new CadLineWeight(0.5), LineTypeId.Continuous);
        var source = document.AddLine(new(0, 0), new(10, 0), locked, red);
        source.SetStrokeStyle(Dashed);
        if (frozen)
            document.GetLayer(locked).SetFrozen(true);
        else
            document.GetLayer(locked).SetLocked(true);
        var target = document.AddLine(new(0, 5), new(10, 5));
        var command = new MatchPropertiesCommand(source.Id, [target.Id]);

        command.Execute(document);

        Assert.False(command.MatchedLayer);
        Assert.Equal(LayerId.Default, target.LayerId);
        Assert.Equal(red, target.GraphicStyleId);
        Assert.Equal(CadColorSource.Explicit, target.ColorSource);
        Assert.Equal(Dashed, target.StrokeStyle);
        command.Undo(document);
        Assert.Null(target.GraphicStyleId);
        Assert.Equal(CadColorSource.ByLayer, target.ColorSource);
    }

    [Fact]
    public void TargetsWithoutAGraphicStyleKeepTheirColourWeightAndStroke()
    {
        // Colour source, line weight and stroke style were set on every target, images, OLE objects and dimensions
        // included, although Set Entity Color Source refuses them.
        var document = CadDocument.Create("match");
        var layer = document.CreateLayer("Walls", CadColor.Red, CadLineWeight.Default);
        var red = document.CreateGraphicStyle("Red", CadColor.Red, new CadLineWeight(0.5), LineTypeId.Continuous);
        var source = document.AddLine(new(0, 0), new(10, 0), layer, red);
        source.SetLineWeightState(new CadLineWeight(0.7), useLayerLineWeight: false);
        source.SetStrokeStyle(Dashed);
        var image = document.AddImage(CadRectD.FromXYWH(0, 20, 4, 2), 2, 2, 8, new byte[16]);
        var ole = document.AddOleObject(CadRectD.FromXYWH(0, 30, 4, 2), [1, 2, 3]);
        var dimension = document.AddDimension(new CadDimensionDefinition(CadDimensionKind.Aligned,
            [new CadDimensionAnchor(new CadPointD(0, 40)), new CadDimensionAnchor(new CadPointD(10, 40))],
            new CadPointD(5, 43), new CadDimensionStyle()));
        var targets = new CadEntity[] { image, ole, dimension };
        var before = targets.Select(Describe).ToArray();

        new MatchPropertiesCommand(source.Id, targets.Select(target => target.Id)).Execute(document);

        foreach (var (target, previous) in targets.Zip(before))
        {
            Assert.Equal(layer, target.LayerId);
            Assert.Equal(previous with { LayerId = layer }, Describe(target));
        }
    }

    [Fact]
    public void ASourceWithoutAGraphicStyleLeavesTheTargetStrokeAlone()
    {
        // An image source has no stroke: matching it cleared a line's graphic style and colour.
        var document = CadDocument.Create("match");
        var red = document.CreateGraphicStyle("Red", CadColor.Red, new CadLineWeight(0.5), LineTypeId.Continuous);
        var image = document.AddImage(CadRectD.FromXYWH(0, 20, 4, 2), 2, 2, 8, new byte[16]);
        var line = document.AddLine(new(0, 0), new(10, 0), graphicStyleId: red);
        line.SetStrokeStyle(Dashed);
        var before = Describe(line);

        new MatchPropertiesCommand(image.Id, [line.Id]).Execute(document);

        Assert.Equal(before, Describe(line));
    }

    [Fact]
    public void StrokeStylesPassOnlyBetweenCurves()
    {
        // Text has no stroke style of its own: a text source reset a dashed line to solid, and a dashed line source
        // gave text a dash style nothing draws.
        var document = CadDocument.Create("match");
        var text = document.AddText("Label", new(0, 10), 2.5);
        var line = document.AddLine(new(0, 0), new(10, 0));
        line.SetStrokeStyle(Dashed);

        new MatchPropertiesCommand(text.Id, [line.Id]).Execute(document);
        Assert.Equal(Dashed, line.StrokeStyle);

        new MatchPropertiesCommand(line.Id, [text.Id]).Execute(document);
        Assert.Equal(CadStrokeStyle.Default, text.StrokeStyle);
    }

    [Fact]
    public void ALockedTargetFailsTheWholeMatchWithoutChangingAnything()
    {
        var document = CadDocument.Create("match");
        var layer = document.CreateLayer("Walls", CadColor.Red, CadLineWeight.Default);
        var source = document.AddLine(new(0, 0), new(10, 0), layer);
        var free = document.AddLine(new(0, 5), new(10, 5));
        var locked = document.AddLine(new(0, 9), new(10, 9));
        locked.SetLocked(true);

        Assert.Throws<InvalidOperationException>(() =>
            new MatchPropertiesCommand(source.Id, [free.Id, locked.Id]).Execute(document));

        Assert.Equal(LayerId.Default, free.LayerId);
        Assert.Equal(LayerId.Default, locked.LayerId);
    }

    [Fact]
    public void AnErasedSourceOrNoTargetIsRefused()
    {
        var document = CadDocument.Create("match");
        var source = document.AddLine(new(0, 0), new(10, 0));
        var target = document.AddLine(new(0, 5), new(10, 5));
        source.Erase();

        Assert.Throws<InvalidOperationException>(() => new MatchPropertiesCommand(source.Id, [target.Id]).Execute(document));
        Assert.Throws<ArgumentException>(() => new MatchPropertiesCommand(source.Id, [source.Id]));
        Assert.Throws<ArgumentNullException>(() => new MatchPropertiesCommand(source.Id, null!));
        Assert.Equal(CadDocumentChangeSet.Empty, new MatchPropertiesCommand(target.Id, [source.Id]).Undo(document));
    }

    private sealed record Appearance(
        LayerId LayerId,
        CadColorSource ColorSource,
        StyleId? GraphicStyleId,
        CadLineWeight? LineWeight,
        bool UseLayerLineWeight,
        CadStrokeStyle StrokeStyle,
        StyleId? FillStyleId);

    private static Appearance Describe(CadEntity entity) => new(
        entity.LayerId,
        entity.ColorSource,
        entity.GetGraphicStyleId(),
        entity.LineWeight,
        entity.UseLayerLineWeight,
        entity.StrokeStyle,
        entity.GetFillStyleId());
}
