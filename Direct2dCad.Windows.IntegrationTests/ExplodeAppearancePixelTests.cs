using System.Text;
using System.Text.RegularExpressions;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Svg;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// EXPLODE must not change what the screen shows. Each test renders a drawing with the screen renderer, explodes its
/// block references and renders it again: the dashes of a scaled block's line types, and the colour of every child
/// through ByBlock, ByLayer, layer 0 and explicit colours of nested references, must come out the same.
/// </summary>
[Collection("Native zoom pixel comparisons")]
[Trait("Category", "WindowsIntegration")]
public sealed class ExplodeAppearancePixelTests
{
    private const double Zoom = 4;
    private const double CellWidth = 10;
    private const double CellHeight = 7;
    private static readonly CadLineWeight Weight = new(1.0);

    private static readonly CadColor LayerZeroColor = CadColor.FromRgb(200, 200, 200);
    private static readonly CadColor ColorA = CadColor.FromRgb(230, 40, 40);
    private static readonly CadColor ColorB = CadColor.FromRgb(40, 180, 40);
    private static readonly CadColor ColorC = CadColor.FromRgb(60, 90, 240);
    private static readonly CadColor ColorD = CadColor.FromRgb(240, 240, 0);
    private static readonly CadColor ColorDStyle = CadColor.FromRgb(170, 60, 220);
    private static readonly CadColor ColorE1 = CadColor.FromRgb(255, 0, 255);
    private static readonly CadColor ColorE2 = CadColor.FromRgb(0, 230, 230);
    private static readonly CadColor ColorE3 = CadColor.FromRgb(255, 140, 0);

    [Fact]
    public void DashesOfScaledAndMirroredBlocksKeepTheirLengthWhenExploded()
    {
        // The block draws a [3, -3] pattern three times as long at scale 3; the exploded copies were drawn with the
        // pattern as it was, so their dashes came out a third as long.
        const int width = 520;
        const int height = 240;
        var document = CadDocument.Create("Exploded dashes");
        var dashed = document.CreateLineType("Dash3", [3, -3]);
        var style = document.CreateGraphicStyle("Dashed", CadColor.Red, Weight, dashed);
        var axesStyle = document.CreateGraphicStyle("Axes", CadColor.Red, CadLineWeight.ByLayer, dashed);
        var axes = document.CreateLayer("Axes", CadColor.Blue, Weight, axesStyle);
        var block = document.CreateBlockDefinition("Dashed", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddLine(new(0, 0), new(30, 0), graphicStyleId: style).Id, block);
        // Its line type comes from its layer's default style.
        document.MoveEntityToBlock(document.AddLine(new(0, 4), new(30, 4), axes).Id, block);
        // Each line on a row of its own: y 2 and 14, 22 and 34 (mirrored), 46 and 44 (scale 0.5, flipped).
        var references = new[]
        {
            document.AddBlockReference(block, new(5, 2), scaleX: 3, scaleY: 3),
            document.AddBlockReference(block, new(115, 22), scaleX: -3, scaleY: 3),
            document.AddBlockReference(block, new(5, 46), scaleX: 0.5, scaleY: -0.5),
        };
        var viewport = Viewport(width, height);
        var before = Render(document, viewport, width, height);

        new ExplodeEntitiesCommand(references.Select(reference => reference.Id)).Execute(document);
        var after = Render(document, viewport, width, height);

        foreach (var row in new[] { 2.0, 14, 22, 34, 46, 44 })
        {
            // The renderer rounds a dash scale to 1/64 octave (Direct2DStyleResourceCache.GetLineTypeStrokeStyle),
            // which differs a little between a pen scaled by 3 and one that is not: up to a pixel per dash, and a
            // sliver where a line ends on a dash.
            var y = (int)Math.Round(viewport.WorldToScreen(new CadPointD(0, row)).Y);
            var expected = LitRuns(before, width, y).Where(run => run > 2).ToList();
            var actual = LitRuns(after, width, y).Where(run => run > 2).ToList();
            Assert.True(expected.Count > 2, $"Row {row} drew no dashes before exploding.");
            Assert.True(expected.Count == actual.Count &&
                        expected.Zip(actual).All(pair => Math.Abs(pair.First - pair.Second) <= 1),
                $"Row {row}: dashes {string.Join(",", expected)} became {string.Join(",", actual)}.");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LayerZeroChildrenKeepTheReferenceLayersLineTypeAndWeightWhenExplodedAndExported(bool layerZeroDashed)
    {
        // A layer-0 child without a style of its own is drawn with the default style of the layer the block hands on:
        // its line type, and its weight when the child has none of its own and does not follow its layer's. The
        // screen took layer 0's. Explode moves the child to that layer, or, for a ByBlock child of an explicitly
        // coloured reference, gives it a style of its own; SVG export resolves the same style. All must agree.
        const int width = 520;
        const int height = 240;
        var document = CadDocument.Create("Exploded layer-0 line types");
        var dashed = document.CreateLineType("Dash2", [2, -2]);
        var layerA = document.CreateLayer("A", ColorA, Weight, document.CreateGraphicStyle(
            "A pen", ColorA, CadLineWeight.ByLayer, layerZeroDashed ? LineTypeId.Continuous : dashed));
        document.SetLayerDefaultGraphicStyle(LayerId.Default, document.CreateGraphicStyle(
            "0 pen", LayerZeroColor, CadLineWeight.ByLayer, layerZeroDashed ? dashed : LineTypeId.Continuous));
        document.GetLayer(LayerId.Default).SetLineWeight(new CadLineWeight(0.35));
        var block = document.CreateBlockDefinition("Ticks", CadPointD.Origin);
        var byLayer = document.AddLine(new(0, 0), new(30, 0));
        var byBlock = document.AddLine(new(0, 3), new(30, 3));
        byBlock.SetColorSource(CadColorSource.ByBlock);
        var styleWeight = document.AddLine(new(0, 6), new(30, 6));
        styleWeight.SetLineWeightState(null, useLayerLineWeight: false);
        foreach (var child in new[] { byLayer, byBlock, styleWeight })
            document.MoveEntityToBlock(child.Id, block);
        var e1 = document.CreateGraphicStyle("E1", ColorE1, Weight, LineTypeId.Continuous);
        var references = new[]
        {
            document.AddBlockReference(block, new(5, 2), layerA),
            // Scaled, so the dashes scale too, and explicitly coloured, so its ByBlock child needs a style of its own.
            Style(document.AddBlockReference(block, new(5, 20), layerA, scaleX: 2, scaleY: 2), CadColorSource.Explicit, e1),
        };
        double[] rows = [2, 5, 8, 20, 26, 32];
        var viewport = Viewport(width, height);
        var before = Render(document, viewport, width, height);
        using var svg = new MemoryStream();
        new CadSvgExporter().Export(document, svg);
        var exportedDashes = Regex.Count(Encoding.UTF8.GetString(svg.ToArray()), "stroke-dasharray=");

        new ExplodeEntitiesCommand(references.Select(reference => reference.Id)).Execute(document);
        var after = Render(document, viewport, width, height);

        Assert.Equal(layerZeroDashed ? 0 : rows.Length, exportedDashes);
        var background = Pixel(before, width, new(1, 1));
        var failures = new List<string>();
        foreach (var row in rows)
        {
            var y = (int)Math.Round(viewport.WorldToScreen(new CadPointD(0, row)).Y);
            var expected = LitRuns(before, width, y).Where(run => run > 2).ToList();
            var actual = LitRuns(after, width, y).Where(run => run > 2).ToList();
            if (expected.Count > 2 == layerZeroDashed)
                failures.Add($"Row {row} was drawn with layer 0's line type: dashes {string.Join(",", expected)}.");
            if (expected.Count != actual.Count || expected.Zip(actual).Any(pair => Math.Abs(pair.First - pair.Second) > 1))
                failures.Add($"Row {row}: dashes {string.Join(",", expected)} became {string.Join(",", actual)}.");
            var x = (int)Math.Round(viewport.WorldToScreen(new CadPointD(5, row)).X) + 1;
            var (thickness, explodedThickness) = (Thickness(before, width, (x, y), background), Thickness(after, width, (x, y), background));
            if (thickness != explodedThickness)
                failures.Add($"Row {row}: {thickness} pixels thick became {explodedThickness}.");
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        // The child without a weight of its own took A's weight (1 mm) like the ByBlock child following its layer's,
        // not layer 0's (0.35 mm).
        var column = (int)Math.Round(viewport.WorldToScreen(new CadPointD(5, 0)).X) + 1;
        int RowAt(double row) => (int)Math.Round(viewport.WorldToScreen(new CadPointD(0, row)).Y);
        Assert.Equal(Thickness(before, width, (column, RowAt(5)), background), Thickness(before, width, (column, RowAt(8)), background));
    }

    [Fact]
    public void ExplicitLayerZeroChildrenWithoutAStyleKeepTheReferenceLayersColourWhenExplodedAndExported()
    {
        // An explicitly coloured child without a graphic style of its own falls back to its layer's colour, and on
        // layer 0 in a block that is the layer the block hands on (AutoCAD's layer-0 rule). SVG export coloured it so;
        // the screen and EXPLODE took layer 0's colour. A reference on A, one on D (whose default style has a colour of
        // its own) and, inside a block shown through a reference on A, a layer-0 reference exploded inside that block.
        const int width = 520;
        const int height = 240;
        var document = CadDocument.Create("Explicit layer-0 colours");
        document.GetLayer(LayerId.Default).SetColor(LayerZeroColor);
        var layerA = document.CreateLayer("A", ColorA, Weight);
        var layerD = document.CreateLayer("D", ColorD, Weight,
            document.CreateGraphicStyle("D style", ColorDStyle, CadLineWeight.ByLayer, LineTypeId.Continuous));
        var block = document.CreateBlockDefinition("Tick", CadPointD.Origin);
        var child = document.AddLine(new(0, 0), new(30, 0));
        child.SetLineWeight(Weight);
        child.SetColorSource(CadColorSource.Explicit);
        document.MoveEntityToBlock(child.Id, block);
        var outer = document.CreateBlockDefinition("Outer", CadPointD.Origin);
        var nested = document.AddBlockReference(block, CadPointD.Origin, ownerBlockId: outer);
        EntityId[] exploded =
        [
            document.AddBlockReference(block, new(5, 2), layerA).Id,
            document.AddBlockReference(block, new(5, 8), layerD).Id,
            nested.Id
        ];
        document.AddBlockReference(outer, new(5, 14), layerA);
        (double Row, CadColor Color)[] expected = [(2, ColorA), (8, ColorDStyle), (14, ColorA)];
        var viewport = Viewport(width, height);
        var before = Render(document, viewport, width, height);
        using var svg = new MemoryStream();
        new CadSvgExporter().Export(document, svg);
        var exported = Encoding.UTF8.GetString(svg.ToArray());
        var styles = document.Styles.Count;

        new ExplodeEntitiesCommand(exploded).Execute(document);
        var after = Render(document, viewport, width, height);

        var failures = new List<string>();
        foreach (var (row, color) in expected)
        {
            var at = viewport.WorldToScreen(new CadPointD(20, row));
            var point = ((int)Math.Round(at.X), (int)Math.Round(at.Y));
            if (Pixel(before, width, point) != Bgra(color))
                failures.Add($"Row {row}: drawn {Describe(Pixel(before, width, point))} instead of {Describe(Bgra(color))}.");
            if (Pixel(after, width, point) != Bgra(color))
                failures.Add($"Row {row}: exploded {Describe(Pixel(after, width, point))} instead of {Describe(Bgra(color))}.");
        }
        foreach (var (color, count) in new[] { (ColorA, 2), (ColorDStyle, 1), (LayerZeroColor, 0) })
        {
            var strokes = Regex.Count(exported, $"stroke=\"{Describe(Bgra(color))}\"");
            if (strokes != count)
                failures.Add($"SVG: {strokes} strokes in {Describe(Bgra(color))} instead of {count}.");
        }
        // Each exploded child kept its explicit colour source without a style: its new layer gives that colour.
        if (document.Styles.Count != styles)
            failures.Add($"Explode made {document.Styles.Count - styles} styles.");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    public static TheoryData<bool, string, CadColorSource> Contexts() => new()
    {
        { false, "", CadColorSource.ByLayer },
        { true, "0", CadColorSource.ByLayer },
        { true, "0", CadColorSource.ByBlock },
        { true, "0", CadColorSource.Explicit },
        { true, "A", CadColorSource.ByLayer },
        { true, "A", CadColorSource.ByBlock },
        { true, "A", CadColorSource.Explicit },
        { true, "D", CadColorSource.ByLayer },
        { true, "D", CadColorSource.ByBlock },
        { true, "D", CadColorSource.Explicit },
    };

    /// <summary>
    /// Every combination of the exploded reference R (layer 0, C, or D whose default style has its own colour; ByLayer,
    /// ByBlock or explicit) and its child (a line, or a nested reference N with a ByBlock line on layer B and a ByLayer
    /// line on layer 0; on layer 0 or B; ByBlock, ByLayer or explicit), with R in model space or inside a block O shown
    /// through a reference X (on layer 0, A or D; ByLayer, ByBlock or explicit). The colour and the stroke thickness
    /// (a layer-0 child takes the line weight of the layer the block hands on) must stay. Only one combination may
    /// differ, the one ExplodeBlockAppearance.ResolveColor documents: a ByBlock child on a layer other than 0 of a
    /// ByLayer layer-0 R inside O takes the colour of X's layer, which nothing expresses; it stays ByBlock and takes
    /// X's colour, which differs only when X is explicit.
    /// </summary>
    [Theory]
    [MemberData(nameof(Contexts))]
    public void ExplodedChildrenKeepTheColourTheScreenDrewThemIn(bool nested, string outerLayer, CadColorSource outerSource)
    {
        // Each layer has its own line weight too: a layer-0 child takes the weight of the layer the block hands on.
        var document = CadDocument.Create("Exploded colours");
        var layers = new Dictionary<string, LayerId>
        {
            ["0"] = LayerId.Default,
            ["A"] = document.CreateLayer("A", ColorA, new CadLineWeight(1.0)),
            ["B"] = document.CreateLayer("B", ColorB, new CadLineWeight(1.4)),
            ["C"] = document.CreateLayer("C", ColorC, new CadLineWeight(1.8)),
            ["D"] = document.CreateLayer("D", ColorD, new CadLineWeight(1.0),
                document.CreateGraphicStyle("D style", ColorDStyle, CadLineWeight.ByLayer, LineTypeId.Continuous)),
        };
        document.GetLayer(LayerId.Default).SetColor(LayerZeroColor);
        document.GetLayer(LayerId.Default).SetLineWeight(new CadLineWeight(0.7));
        var e1 = document.CreateGraphicStyle("E1", ColorE1, Weight, LineTypeId.Continuous);
        var e2 = document.CreateGraphicStyle("E2", ColorE2, Weight, LineTypeId.Continuous);
        var e3 = document.CreateGraphicStyle("E3", ColorE3, Weight, LineTypeId.Continuous);
        // N's own children: a ByBlock line on layer B and a ByLayer line on layer 0.
        var leaf = document.CreateBlockDefinition("Leaf", CadPointD.Origin);
        var leafByBlock = Line(document, 2, layers["B"]);
        document.MoveEntityToBlock(leafByBlock, leaf);
        Style(document.GetEntity(leafByBlock), CadColorSource.ByBlock, null);
        document.MoveEntityToBlock(Line(document, 4.5, LayerId.Default), leaf);

        var sources = new[] { CadColorSource.ByLayer, CadColorSource.ByBlock, CadColorSource.Explicit };
        var cases = new List<(string Name, CadPointD Probe, bool Inexact)>();
        var exploded = new List<EntityId>();
        var row = 0;
        foreach (var referenceLayer in new[] { "0", "C", "D" })
        foreach (var referenceSource in sources)
        {
            var column = 0;
            foreach (var nestedChild in new[] { false, true })
            foreach (var childLayer in new[] { "0", "B" })
            foreach (var childSource in sources)
            {
                var origin = new CadPointD(column * CellWidth, row * CellHeight);
                var definition = document.CreateBlockDefinition($"R{row}-{column}", CadPointD.Origin);
                CadEntity child = nestedChild
                    ? document.AddBlockReference(leaf, CadPointD.Origin, layers[childLayer])
                    : document.GetEntity(Line(document, 2, layers[childLayer]));
                document.MoveEntityToBlock(child.Id, definition);
                Style(child, childSource, e2);

                CadBlockReference reference;
                if (nested)
                {
                    var owner = document.CreateBlockDefinition($"O{row}-{column}", CadPointD.Origin);
                    reference = document.AddBlockReference(definition, CadPointD.Origin, layers[referenceLayer], ownerBlockId: owner);
                    Style(document.AddBlockReference(owner, origin, layers[outerLayer]), outerSource, e3);
                }
                else
                {
                    reference = document.AddBlockReference(definition, origin, layers[referenceLayer]);
                }
                Style(reference, referenceSource, e1);
                exploded.Add(reference.Id);

                var name = $"R({referenceLayer}, {referenceSource}) {(nestedChild ? "N" : "line")}({childLayer}, {childSource})";
                // The documented case: X's layer colour handed on through a ByLayer layer-0 R to a ByBlock child on
                // another layer; for a nested reference, to its own ByBlock child.
                var inexact = nested && referenceLayer == "0" && referenceSource == CadColorSource.ByLayer &&
                              childSource == CadColorSource.ByBlock && childLayer != "0";
                cases.Add((name + (nestedChild ? " ByBlock child" : ""), origin + new CadVectorD(4.5, 2), inexact));
                if (nestedChild)
                    cases.Add((name + " layer-0 child", origin + new CadVectorD(4.5, 4.5), false));
                column++;
            }
            row++;
        }

        const int width = (int)(12 * CellWidth * Zoom) + 20;
        const int height = (int)(9 * CellHeight * Zoom) + 20;
        var viewport = Viewport(width, height);
        var before = Render(document, viewport, width, height);
        new ExplodeEntitiesCommand(exploded).Execute(document);
        var after = Render(document, viewport, width, height);

        var background = Pixel(before, width, new(1, 1));
        var failures = new List<string>();
        foreach (var (name, probe, inexact) in cases)
        {
            var at = viewport.WorldToScreen(probe);
            var point = ((int)Math.Round(at.X), (int)Math.Round(at.Y));
            var expected = Pixel(before, width, point);
            var actual = Pixel(after, width, point);
            Assert.False(expected == background, $"{name}: nothing was drawn before exploding.");
            var (thickness, explodedThickness) = (Thickness(before, width, point, background), Thickness(after, width, point, background));
            if (thickness != explodedThickness)
                failures.Add($"{name}: {thickness} pixels thick became {explodedThickness}");
            if (inexact && outerSource == CadColorSource.Explicit)
            {
                if (actual != Bgra(ColorE3))
                    failures.Add($"{name}: {Describe(actual)} instead of the outer reference's colour");
            }
            else if (expected != actual)
            {
                failures.Add($"{name}: {Describe(expected)} became {Describe(actual)}");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static EntityId Line(CadDocument document, double y, LayerId layer) => document.AddLine(new(1, y), new(8, y), layer).Id;

    // Drawn pixels in the column through a horizontal line, within 5 rows of its middle (lines are 10 rows apart).
    private static int Thickness(byte[] bgra, int width, (int X, int Y) at, uint background)
    {
        var count = 0;
        for (var y = at.Y - 5; y <= at.Y + 5; y++)
            count += Pixel(bgra, width, (at.X, y)) != background ? 1 : 0;
        return count;
    }

    private static CadEntity Style(CadEntity entity, CadColorSource source, StyleId? explicitStyle)
    {
        if (source == CadColorSource.Explicit)
        {
            entity.SetGraphicStyleId(explicitStyle);
            entity.SetColorSource(CadColorSource.Explicit);
        }
        else
        {
            entity.SetColorSource(source);
        }
        return entity;
    }

    private static CadViewport Viewport(int width, int height)
    {
        var viewport = new CadViewport();
        viewport.SetSize(width, height);
        // World (0, 0) at screen (10, height - 10), y up.
        viewport.SetView(Zoom, new(10, height - 10));
        return viewport;
    }

    private static byte[] Render(CadDocument document, CadViewport viewport, int width, int height) =>
        Direct2DOffscreenRenderer.Render(document, viewport, new CadRenderOptions
        {
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = false,
            IsAntialiasingEnabled = false,
            IsLevelOfDetailEnabled = false
        }, width, height).Pixels;

    private static uint Pixel(byte[] bgra, int width, (int X, int Y) at) =>
        BitConverter.ToUInt32(bgra, (at.Y * width + at.X) * 4);

    private static uint Bgra(CadColor color) => (uint)(color.B | color.G << 8 | color.R << 16 | color.A << 24);

    private static string Describe(uint bgra) =>
        $"#{bgra >> 16 & 0xFF:X2}{bgra >> 8 & 0xFF:X2}{bgra & 0xFF:X2}";

    // Lengths of the runs of drawn pixels along the row y, the line ends excluded.
    private static List<int> LitRuns(byte[] bgra, int width, int y)
    {
        var runs = new List<int>();
        var run = 0;
        for (var x = 30; x < width - 30; x++)
        {
            var lit = false;
            for (var row = y - 1; row <= y + 1; row++)
            {
                var index = (row * width + x) * 4;
                lit |= Math.Abs(bgra[index] - bgra[0]) + Math.Abs(bgra[index + 1] - bgra[1]) +
                       Math.Abs(bgra[index + 2] - bgra[2]) > 96;
            }
            if (lit)
                run++;
            else if (run > 0)
            {
                runs.Add(run);
                run = 0;
            }
        }
        return runs;
    }
}
