using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>
/// EXPLODE keeps the dash lengths a scaled block drew by giving its children scaled line types ("Hidden x2") in
/// copies of their styles. These cover how many it makes, how fast, and which children get them.
/// </summary>
public sealed class ExplodeScaledLineTypeTests
{
    [Fact]
    public void ExplodingReferencesAtThousandsOfDistinctScalesGrowsLinearly()
    {
        // Each distinct scale adds a line type and a style per dashed style, and a fill style per scaled hatch. Each one
        // was looked up, and named, by scanning every style or line type (a name like "Pen 2", "Pen 3"... by scanning
        // them all for every number), and undo counted each one's users over every entity or style: 5,000 references
        // took 19 s to explode and 12 s to undo, and with a hatch in the block 352 s to explode.
        GrowthAssert.RoughlyLinear(400, count =>
        {
            var (document, references) = CreateScaledReferences(count);
            var command = new ExplodeEntitiesCommand(references);
            var (lineTypes, styles) = (document.LineTypes.Count, document.Styles.Count);
            return () =>
            {
                command.Execute(document);
                Assert.True(document.LineTypes.Count >= lineTypes + count, "Every distinct scale has its own dashes.");
                command.Undo(document);
                Assert.Equal((lineTypes, styles), (document.LineTypes.Count, document.Styles.Count));
                command.Execute(document);
            };
        }, "Explode, undo and redo of references at distinct scales");
    }

    [Theory]
    [InlineData(0.99999994)] // a float32 DXF scale of 1
    [InlineData(1.000000002)]
    [InlineData(1.0000008)]
    [InlineData(-0.99999994)]
    public void AScaleWithinRoundingNoiseOfOneKeepsTheLineType(double scale)
    {
        // Only scales more than 1e-9 from 1 were treated as 1: these made a "Hidden x1" line type and a "... x1" style
        // that stopped the child following its layer's default line type.
        var (document, hiddenStyle, block) = CreateDashedBlock();
        var reference = document.AddBlockReference(block, new(50, 0), scaleX: scale, scaleY: Math.Abs(scale));
        var (lineTypes, styles) = (document.LineTypes.Count, document.Styles.Count);

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var exploded = Exploded(document, command);
        Assert.Equal(hiddenStyle, exploded["Own"].GetGraphicStyleId());
        Assert.Null(exploded["Layer"].GetGraphicStyleId());
        Assert.Equal((lineTypes, styles), (document.LineTypes.Count, document.Styles.Count));
    }

    [Theory]
    [InlineData(0.99999994)]
    [InlineData(1.0000008)]
    public void AScaleWithinRoundingNoiseOfOneKeepsTheFill(double scale)
    {
        // The hatch's scale and origin came out off in the seventh digit, which made a near-copy "Lines fill 2" of its
        // style per explode.
        var document = CadDocument.Create("fills");
        var pattern = document.CreateHatchPattern("Lines", CadHatchPatternLines.Horizontal(2));
        var hatch = document.CreateHatchFillStyle("Lines fill", pattern, CadColor.Green, 1.5, 0.3, new CadPointD(0.7, -0.2));
        var gradient = document.CreateGradientFillStyle("Fade", CadGradientKind.Linear,
            [new CadGradientStop(0, CadColor.Red), new CadGradientStop(1, CadColor.Blue)], 0.5);
        var block = document.CreateBlockDefinition("Panel", new CadPointD(2, 1));
        document.MoveEntityToBlock(document.AddRectangle(CadRectD.FromLTRB(10, 0, 30, 5), fillStyleId: hatch, name: "Hatched").Id, block);
        document.MoveEntityToBlock(document.AddPolyline([new(0, 20), new(30, 20), new(0, 30)], true, fillStyleId: gradient, name: "Faded").Id, block);
        var reference = document.AddBlockReference(block, new(50, 0), scaleX: scale, scaleY: scale);
        var styles = document.Styles.Count;

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var exploded = Exploded(document, command);
        Assert.Equal(hatch, exploded["Hatched"].GetFillStyleId());
        Assert.Equal(gradient, exploded["Faded"].GetFillStyleId());
        Assert.Equal(styles, document.Styles.Count);
    }

    [Fact]
    public void NearlyEqualScalesShareOneLineTypeNamedWithSixDigits()
    {
        var (document, _, block) = CreateDashedBlock();
        var hidden = document.LineTypes.Values.Single(lineType => lineType.Name == "Hidden").Id;
        var references = new[] { 1.2345671, 1.2345674, -1.2345668 }
            .Select((scale, index) => document.AddBlockReference(block, new(50 * index, 0), scaleX: scale, scaleY: Math.Abs(scale)).Id)
            .ToArray();
        var lineTypesBefore = document.LineTypes.Keys.ToHashSet();

        var command = new ExplodeEntitiesCommand(references);
        command.Execute(document);

        var created = document.GetLineType(Assert.Single(document.LineTypes.Keys.Except(lineTypesBefore)));
        Assert.Equal("Hidden x1.23457", created.Name);
        Assert.Equal([5 * 1.23457, -2.5 * 1.23457], created.DashPattern);
        Assert.All(command.CreatedEntityIds.Select(document.GetEntity), entity =>
            Assert.Equal(created.Id, document.GetStyle<CadGraphicStyle>(entity.GetGraphicStyleId()!.Value).LineTypeId));
        Assert.NotEqual(hidden, created.Id);
    }

    [Fact]
    public void AHugeScaleGetsAShortName()
    {
        // The scale was written with every digit before the decimal point: a name 300 digits long.
        var (document, _, block) = CreateDashedBlock(line: new CadPointD(1e-300, 0));
        var reference = document.AddBlockReference(block, new(0, 0), scaleX: 1e300, scaleY: 1e300);
        var lineTypesBefore = document.LineTypes.Keys.ToHashSet();

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var created = document.GetLineType(Assert.Single(document.LineTypes.Keys.Except(lineTypesBefore)));
        Assert.Equal("Hidden x1E+300", created.Name);
        Assert.Equal([5e300, -2.5e300], created.DashPattern);
    }

    [Fact]
    public void AScaleWhoseDashesWouldNotBeFiniteKeepsTheLineType()
    {
        // 5 * 5e307 overflows: creating the line type threw "Line type dash values must be finite and non-zero" and the
        // whole explode failed.
        var (document, hiddenStyle, block) = CreateDashedBlock(line: new CadPointD(1, 0));
        var reference = document.AddBlockReference(block, new(0, 0), scaleX: 5e307, scaleY: 5e307);
        var (lineTypes, styles) = (document.LineTypes.Count, document.Styles.Count);

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var exploded = Exploded(document, command);
        Assert.Equal(hiddenStyle, exploded["Own"].GetGraphicStyleId());
        Assert.Equal(5e307, ((CadLine)exploded["Own"]).End.X);
        Assert.Null(exploded["Layer"].GetGraphicStyleId());
        Assert.Equal((lineTypes, styles), (document.LineTypes.Count, document.Styles.Count));
    }

    [Fact]
    public void OnlyKindsTheScreenDashesGetScaledLineTypes()
    {
        // Direct2DResourceCache.UsesStrokeStyle draws text solid whatever its line type, so a scaled copy of a text's
        // style only added a line type and a style and detached the text from its layer's default style. Shape text is
        // stroked, dashes included, and does get one.
        var document = CadDocument.Create("text");
        var hidden = document.CreateLineType("Hidden", [5, -2.5]);
        var hiddenStyle = document.CreateGraphicStyle("Hidden pen", CadColor.Red, CadLineWeight.Default, hidden);
        var dashedLayer = document.CreateLayer("Notes", CadColor.Green, CadLineWeight.Default,
            document.CreateGraphicStyle("Notes pen", CadColor.Green, CadLineWeight.Default, hidden));
        var block = document.CreateBlockDefinition("Label", CadPointD.Origin);
        var text = document.AddText("A", new(0, 0), 2.5, graphicStyleId: hiddenStyle, name: "Text");
        var layerText = document.AddText("B", new(0, 5), 2.5, layerId: dashedLayer, name: "Layer text");
        var shapeText = document.AddShapeText("C", new(0, 10), 2.5, graphicStyleId: hiddenStyle, name: "Shape text");
        foreach (var child in new CadEntity[] { text, layerText, shapeText })
            document.MoveEntityToBlock(child.Id, block);
        var reference = document.AddBlockReference(block, new(50, 0), scaleX: 2, scaleY: 2);
        var lineTypesBefore = document.LineTypes.Keys.ToHashSet();

        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);

        var exploded = Exploded(document, command);
        Assert.Equal(hiddenStyle, exploded["Text"].GetGraphicStyleId());
        Assert.Null(exploded["Layer text"].GetGraphicStyleId());
        var shapeStyle = document.GetStyle<CadGraphicStyle>(exploded["Shape text"].GetGraphicStyleId()!.Value);
        Assert.Equal([10.0, -5], document.GetLineType(shapeStyle.LineTypeId).DashPattern);
        Assert.Single(document.LineTypes.Keys.Except(lineTypesBefore));
    }

    [Fact]
    public void RedoAddsTheLineTypesBackEvenWhenTheirNamesWereTakenMeanwhile()
    {
        // Redo checks the names of all the line types it adds back at once; a clash still fails it as a single add did.
        var (document, _, block) = CreateDashedBlock();
        var reference = document.AddBlockReference(block, new(50, 0), scaleX: 3, scaleY: 3);
        var command = new ExplodeEntitiesCommand([reference.Id]);
        command.Execute(document);
        var created = document.LineTypes.Values.Single(lineType => lineType.Name == "Hidden x3");
        command.Undo(document);
        Assert.False(document.LineTypes.ContainsKey(created.Id));

        document.CreateLineType("HIDDEN X3", [1, -1]);
        var lineTypes = document.LineTypes.Keys.ToHashSet();
        Assert.Throws<InvalidOperationException>(() => command.Execute(document));
        Assert.Equal(lineTypes, document.LineTypes.Keys.ToHashSet());
    }

    /// <summary>A block with a line in a dashed style of its own and a layer-0 line under layer 0's dashed default.</summary>
    private static (CadDocument Document, StyleId HiddenStyle, BlockId Block) CreateDashedBlock(CadPointD? line = null)
    {
        var document = CadDocument.Create("dashes");
        var hidden = document.CreateLineType("Hidden", [5, -2.5], "Hidden ___ ___");
        var hiddenStyle = document.CreateGraphicStyle("Hidden edge", CadColor.Red, new CadLineWeight(0.35), hidden);
        document.SetLayerDefaultGraphicStyle(LayerId.Default,
            document.CreateGraphicStyle("Layer 0 pen", CadColor.White, CadLineWeight.ByLayer, hidden));
        var block = document.CreateBlockDefinition("Frame", CadPointD.Origin);
        var end = line ?? new CadPointD(10, 0);
        document.MoveEntityToBlock(document.AddLine(CadPointD.Origin, end, graphicStyleId: hiddenStyle, name: "Own").Id, block);
        document.MoveEntityToBlock(document.AddLine(new CadPointD(0, end.X), new CadPointD(end.X, end.X), name: "Layer").Id, block);
        return (document, hiddenStyle, block);
    }

    private static Dictionary<string, CadEntity> Exploded(CadDocument document, ExplodeEntitiesCommand command) =>
        command.CreatedEntityIds.Select(document.GetEntity).ToDictionary(entity => entity.Name);

    /// <summary>
    /// <paramref name="count"/> references at distinct scales and turns, some mirrored, of a block with a line in a
    /// dashed style, a layer-0 line under the reference layer's dashed default, a ByBlock arc of an explicitly coloured
    /// reference, a hatched rectangle and a polyline with a linear gradient.
    /// </summary>
    private static (CadDocument Document, EntityId[] References) CreateScaledReferences(int count)
    {
        var document = CadDocument.Create("scales");
        var hidden = document.CreateLineType("Hidden", [5, -2.5]);
        var center = document.CreateLineType("Center", [12, -3, 3, -3]);
        var hiddenStyle = document.CreateGraphicStyle("Hidden pen", CadColor.Green, new CadLineWeight(0.25), hidden);
        var red = document.CreateGraphicStyle("Red", CadColor.Red, new CadLineWeight(0.5), LineTypeId.Continuous);
        var axes = document.CreateLayer("Axes", CadColor.Blue, CadLineWeight.Default,
            document.CreateGraphicStyle("Axes pen", CadColor.Blue, CadLineWeight.ByLayer, center));
        var pattern = document.CreateHatchPattern("Lines", CadHatchPatternLines.Horizontal(2));
        var hatch = document.CreateHatchFillStyle("Lines fill", pattern, CadColor.Green, 1, 0.3);
        var gradient = document.CreateGradientFillStyle("Fade", CadGradientKind.Linear,
            [new CadGradientStop(0, CadColor.Red), new CadGradientStop(1, CadColor.Blue)], 0.5);
        var block = document.CreateBlockDefinition("Symbol", CadPointD.Origin);
        var arc = document.AddArc(new(20, 0), 6, 0.2, 2.6, graphicStyleId: hiddenStyle);
        arc.SetColorSource(CadColorSource.ByBlock);
        var children = new CadEntity[]
        {
            document.AddLine(new(0, 0), new(40, 3), graphicStyleId: hiddenStyle),
            document.AddLine(new(0, 5), new(40, 8)),
            arc,
            document.AddRectangle(CadRectD.FromLTRB(2, 10, 18, 14), fillStyleId: hatch),
            document.AddPolyline([new(0, 20), new(30, 20), new(0, 30)], true, fillStyleId: gradient),
        };
        foreach (var child in children)
            document.MoveEntityToBlock(child.Id, block);

        var references = new EntityId[count];
        for (var i = 0; i < count; i++)
        {
            var scale = 1.5 + i * 0.0013;
            references[i] = document.AddBlockReference(
                block,
                new CadPointD(i % 50 * 60, i / 50 * 60),
                layerId: axes,
                graphicStyleId: red,
                rotationRadians: i % 7 * 0.3,
                scaleX: i % 5 == 0 ? -scale : scale,
                scaleY: scale).Id;
            document.GetEntity(references[i]).SetColorSource(CadColorSource.Explicit);
        }
        return (document, references);
    }
}
