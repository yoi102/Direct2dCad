using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Svg;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Handles;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// A child on layer 0 inside a block takes the block reference's layer (its effective layer; a layer-0 reference
/// inside another block hands that block's on), so it is drawn with that layer's default style: its line type, and
/// its weight when the child has none of its own. Print and SVG/PDF export (CadExportGeometryHelper
/// .TryResolveAppearance) and EXPLODE do this. The screen built a child's stroke once with layer 0 and only replaced
/// the colour and a ByLayer weight per reference, so such a child was drawn with layer 0's line type.
/// <para>
/// A line type replaces only an entity's own dash style: its caps and join apply to the line type's dashes, inside
/// blocks and out, as export writes them.
/// </para>
/// </summary>
[Collection("Native zoom pixel comparisons")]
[Trait("Category", "WindowsIntegration")]
public sealed class BlockLayerZeroStrokePixelTests
{
    private const int Width = 380;
    private const int Height = 200;
    private const double Zoom = 4;
    private static readonly CadLineWeight Weight = new(0.5);
    private static readonly CadColor Highlight = CadColor.FromArgb(255, 255, 214, 92);

    // Round caps and join with a dash style of their own, which a line type replaces.
    private static readonly CadStrokeStyle RoundDots = new(
        CadStrokeCap.Round, CadStrokeCap.Round, CadStrokeCap.Round, CadStrokeDashStyle.Dot, CadStrokeLineJoin.Round);
    private static readonly CadLineWeight Wide = new(1.0);
    private static readonly CadPointD RoundCorner = new(62, 5);
    private static readonly CadPointD MiterCorner = new(82, 5);
    private static readonly double[] LineTypeRows = [9, 14, 19, 24, 34, 39];
    private static readonly double[] DottedRows = [29, 44];
    private const double FlatRow = 4;

    public enum LineTypeOutput
    {
        Expanded,
        Recorded,
        PrintPage
    }

    [Theory]
    [InlineData(LineTypeOutput.Expanded)]
    [InlineData(LineTypeOutput.Recorded)]
    [InlineData(LineTypeOutput.PrintPage)]
    public void LineTypesReplaceTheDashStyleButKeepTheEntitysCapsAndJoin(LineTypeOutput output)
    {
        // An entity with caps, a join or a dash style of its own was drawn with that stroke style and without its line
        // type, on screen and on the print page, so a dashed line type came out continuous (or here, dotted). SVG/PDF
        // export drew the line type's dashes with the entity's caps and join.
        var document = LineTypeCapsDocument();
        byte[] pixels;
        switch (output)
        {
            case LineTypeOutput.Expanded:
                pixels = Direct2DOffscreenRenderer.Render(document, Viewport(), Options(), Width, Height).Pixels;
                break;
            case LineTypeOutput.Recorded:
                using (var host = CreateHost(document))
                    pixels = RenderRecorded(host);
                break;
            default:
                using (var page = new Direct2DVectorPage(document, Viewport(), new CadRenderOptions
                       {
                           DrawGrid = false,
                           DrawOrigin = false,
                           DrawGripHandles = false,
                           DrawLayoutGuides = false,
                           IsAntialiasingEnabled = false,
                           KeepStrokeWidthScreenConstant = false
                       }))
                {
                    pixels = page.Rasterize(1).Pixels;
                }
                break;
        }

        AssertLineTypeCapsAndJoin(pixels, output.ToString());
    }

    [Fact]
    public void SelectionHighlightsKeepTheLineTypeWithTheEntitysCapsAndJoin()
    {
        // The highlight took the entity's stroke style in place of its line type, like the entity itself.
        var document = LineTypeCapsDocument();
        using var host = CreateHost(document);
        var handles = new CadHandleScene();
        handles.Replace([.. document.GetEntitiesInBlock(BlockId.ModelSpace).Select(entity => new CadSelectionEntityReference(
            entity.Id, entity.Bounds, CadVectorD.Zero, new(Highlight, CadColor.Transparent, Size: 0, StrokeWidth: 1)))]);
        host.SetHandleScene(handles);
        host.Render(CadRenderInvalidation.Full);

        AssertLineTypeCapsAndJoin(host.CaptureBackBufferPixels(), "the selection highlight");
    }

    [Fact]
    public void ScreenDashesAndCapsAgreeWithSvgExport()
    {
        // With pens in drawing units the screen is the SVG (one unit a millimetre) at the zoom: each row's dashes are as
        // long as its SVG dash array, lengthened by its line cap, whether the line type or the dash style gives them.
        var document = LineTypeCapsDocument();
        var pixels = Direct2DOffscreenRenderer.Render(document, Viewport(), new CadRenderOptions
        {
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = false,
            IsAntialiasingEnabled = false,
            KeepStrokeWidthScreenConstant = false
        }, Width, Height).Pixels;
        using var stream = new MemoryStream();
        new CadSvgExporter().Export(document, stream, new CadSvgExportOptions(MarginMm: 0));
        stream.Position = 0;
        var top = document.GetEntitiesInBlock(BlockId.ModelSpace).Max(entity => entity.Bounds.MaxY);
        var strokes = XDocument.Load(stream).Descendants()
            .Where(element => element.Attribute("stroke-dasharray") is not null)
            .ToLookup(element => Math.Round(top - SvgStartY(element), 6));

        var failures = new List<string>();
        foreach (var row in LineTypeRows.Append(FlatRow).Concat(DottedRows))
        {
            var stroke = Assert.Single(strokes[row]);
            var dashes = Numbers((string)stroke.Attribute("stroke-dasharray")!);
            var width = Numbers((string)stroke.Attribute("stroke-width")!)[0];
            var cap = (string)stroke.Attribute("stroke-linecap")!;
            var join = (string)stroke.Attribute("stroke-linejoin")!;
            var expectedRun = (dashes[0] + (cap == "butt" ? 0 : width)) * Zoom;
            var runs = Runs(pixels, row);
            var lineType = !DottedRows.Contains(row);
            if (lineType && dashes is not [6, 3] || cap != (row == FlatRow ? "butt" : "round") ||
                join != (row == FlatRow ? "miter" : "round"))
            {
                failures.Add($"row {row}: SVG stroke-dasharray {string.Join(" ", dashes)}, {cap} caps, {join} joins");
            }
            if (Math.Abs(Median(runs) - expectedRun) > 1.5)
                failures.Add($"row {row}: dashes {string.Join(",", runs)} on screen, {expectedRun} pixels in the SVG");
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LayerZeroChildrenTakeTheLineTypeOfTheReferenceLayer(bool layerZeroDashed)
    {
        // Layer A's default style is dashed and layer 0's continuous, or the reverse. A layer-0 line drawn through a
        // reference on A, directly or through a layer-0 reference nested one level down, must look like a line on A.
        var document = CadDocument.Create("Layer-0 line types");
        var dash = document.CreateLineType("Dash2", [2, -2]);
        var layerA = document.CreateLayer("A", CadColor.Red, Weight,
            document.CreateGraphicStyle("A pen", CadColor.Red, CadLineWeight.ByLayer,
                layerZeroDashed ? LineTypeId.Continuous : dash));
        SetLayerZeroStyle(document, layerZeroDashed ? dash : LineTypeId.Continuous);
        var (tick, outer) = Blocks(document);
        document.AddBlockReference(tick, new(5, 5), layerA);
        document.AddBlockReference(outer, new(5, 12), layerA);
        // Dashes are drawing lengths: at scale 2 they are twice as long.
        document.AddBlockReference(tick, new(5, 19), layerA, scaleX: 2, scaleY: 2);
        document.AddLine(new(5, 26), new(45, 26), layerA).SetLineWeight(Weight);
        document.AddLine(new(5, 33), new(45, 33)).SetLineWeight(Weight);

        var pixels = Direct2DOffscreenRenderer.Render(document, Viewport(), Options(), Width, Height).Pixels;

        var onA = Runs(pixels, 26);
        Assert.Equal(!layerZeroDashed, onA.Count > 2);
        Assert.NotEqual(onA.Count, Runs(pixels, 33).Count);
        AssertSameRuns(onA, Runs(pixels, 5), "a layer-0 line in a reference on A");
        AssertSameRuns(onA, Runs(pixels, 12), "a layer-0 line in a layer-0 reference nested in a reference on A");
        var scaled = Runs(pixels, 19, toX: 85);
        if (layerZeroDashed)
            Assert.Single(scaled);
        else
            Assert.InRange(Median(scaled), 2 * Median(onA) - 2, 2 * Median(onA) + 2);
    }

    [Fact]
    public void RecordedDefinitionsKeepEachReferenceLayersLineTypeAndFollowItsStyle()
    {
        // The interactive host records a definition once for the references that share its key and replays it. The
        // references on A (dashed) and on B (continuous) must not share a recording, and once A's default style takes
        // another line type, A's references must not replay the recording made with the old one: a style edit marks
        // the references changed, not the recorded children.
        var document = CadDocument.Create("Recorded layer-0 line types");
        var dash = document.CreateLineType("Dash2", [2, -2]);
        var longDash = document.CreateLineType("Dash4", [4, -2]);
        var penA = document.CreateGraphicStyle("A pen", CadColor.Red, CadLineWeight.ByLayer, dash);
        var layerA = document.CreateLayer("A", CadColor.Red, Weight, penA);
        var layerB = document.CreateLayer("B", CadColor.Green, Weight,
            document.CreateGraphicStyle("B pen", CadColor.Green, CadLineWeight.ByLayer, LineTypeId.Continuous));
        var (tick, outer) = Blocks(document);
        // Two references per key: a definition is recorded once at least two references share it.
        foreach (var y in new[] { 5.0, 9.0 })
            document.AddBlockReference(tick, new(5, y), layerA);
        foreach (var y in new[] { 13.0, 17.0 })
            document.AddBlockReference(outer, new(5, y), layerA);
        foreach (var y in new[] { 21.0, 25.0 })
            document.AddBlockReference(tick, new(5, y), layerB);
        document.AddLine(new(5, 29), new(45, 29), layerA).SetLineWeight(Weight);
        document.AddLine(new(5, 33), new(45, 33), layerB).SetLineWeight(Weight);

        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Width, Height);
        host.SetScene(document, Viewport(), prepareResourcesInBackground: false);
        host.SetRenderOptions(Options());
        var dashed = RenderRecorded(host);
        AssertRows(dashed);
        Assert.True(Runs(dashed, 29).Count > 2, "the line on A is not dashed");
        Assert.Single(Runs(dashed, 33));

        host.ApplyChanges(document, new SetGraphicStylePropertiesCommand(penA, lineTypeId: longDash).Execute(document));
        var longDashed = RenderRecorded(host);
        AssertRows(longDashed);
        Assert.NotEqual(Runs(dashed, 29), Runs(longDashed, 29));

        static void AssertRows(byte[] pixels)
        {
            var onA = Runs(pixels, 29);
            var onB = Runs(pixels, 33);
            foreach (var y in new[] { 5, 9 })
                AssertSameRuns(onA, Runs(pixels, y), $"the recorded reference on A at {y}");
            foreach (var y in new[] { 13, 17 })
                AssertSameRuns(onA, Runs(pixels, y), $"the recorded nested reference on A at {y}");
            foreach (var y in new[] { 21, 25 })
                AssertSameRuns(onB, Runs(pixels, y), $"the recorded reference on B at {y}");
        }
    }

    [Fact]
    public void RecordedDefinitionsFollowTheReferenceLayersColourUnderExplicitlyColouredReferences()
    {
        // A ByLayer layer-0 child takes the colour of the reference's layer even when the reference itself is
        // explicitly coloured, so that colour is not in the key through the reference colour: after the layer's colour
        // changed, the references replayed the recording made with the old one.
        var document = CadDocument.Create("Recorded layer-0 colours");
        var layerA = document.CreateLayer("A", CadColor.Red, Weight);
        var magenta = document.CreateGraphicStyle("Magenta", CadColor.FromRgb(255, 0, 255), Weight, LineTypeId.Continuous);
        var (tick, _) = Blocks(document);
        foreach (var y in new[] { 5.0, 9.0 })
            document.AddBlockReference(tick, new(5, y), layerA, graphicStyleId: magenta);
        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Width, Height);
        host.SetScene(document, Viewport(), prepareResourcesInBackground: false);
        host.SetRenderOptions(Options());
        Assert.Equal(Bgra(CadColor.Red), Pixel(RenderRecorded(host), 25, 5));

        var green = CadColor.FromRgb(0, 200, 0);
        host.ApplyChanges(document, new SetLayerAppearanceCommand(layerA, green, Weight).Execute(document));
        var pixels = RenderRecorded(host);
        Assert.Equal(Bgra(green), Pixel(pixels, 25, 5));
        Assert.Equal(Bgra(green), Pixel(pixels, 25, 9));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SelectedLayerZeroChildrenAreHighlightedWithTheReferenceLayersLineType(bool layerZeroDashed)
    {
        // A selected reference is drawn by the selection renderer, which walks the block's children itself.
        var document = CadDocument.Create("Selected layer-0 line types");
        var dash = document.CreateLineType("Dash2", [2, -2]);
        var layerA = document.CreateLayer("A", CadColor.Red, Weight,
            document.CreateGraphicStyle("A pen", CadColor.Red, CadLineWeight.ByLayer,
                layerZeroDashed ? LineTypeId.Continuous : dash));
        SetLayerZeroStyle(document, layerZeroDashed ? dash : LineTypeId.Continuous);
        var (tick, outer) = Blocks(document);
        CadEntity[] selected =
        [
            document.AddBlockReference(tick, new(5, 5), layerA),
            document.AddBlockReference(outer, new(5, 12), layerA),
            document.AddLine(new(5, 19), new(45, 19), layerA),
            document.AddLine(new(5, 26), new(45, 26))
        ];
        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Width, Height);
        host.SetScene(document, Viewport(), prepareResourcesInBackground: false);
        host.SetRenderOptions(Options());
        var handles = new CadHandleScene();
        handles.Replace([.. selected.Select(entity => new CadSelectionEntityReference(entity.Id, entity.Bounds,
            CadVectorD.Zero, new(Highlight, CadColor.Transparent, Size: 0, StrokeWidth: 1)))]);
        host.SetHandleScene(handles);
        host.Render(CadRenderInvalidation.Full);
        var pixels = host.CaptureBackBufferPixels();

        var onA = Runs(pixels, 19);
        Assert.Equal(!layerZeroDashed, onA.Count > 2);
        Assert.NotEqual(onA.Count, Runs(pixels, 26).Count);
        AssertSameRuns(onA, Runs(pixels, 5), "the highlight of a layer-0 line in a reference on A");
        AssertSameRuns(onA, Runs(pixels, 12), "the highlight of a layer-0 line nested in a reference on A");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LayerZeroChildrenWithoutAWeightTakeTheReferenceLayersStyleOrLayerWeight(bool styleWeightByLayer)
    {
        // A child with no weight of its own that does not follow its layer's weight takes its graphic style's weight,
        // else its layer's (Direct2DResourceCache.ResolveStrokeWidth). On layer 0 in a block both are the effective
        // layer's: here 1.4 mm from A's default style or from A itself, where layer 0 gives 0.35 mm.
        var document = CadDocument.Create("Layer-0 weights");
        var thick = new CadLineWeight(1.4);
        var thin = new CadLineWeight(0.35);
        var layerA = document.CreateLayer("A", CadColor.Red, styleWeightByLayer ? thick : thin,
            document.CreateGraphicStyle("A pen", CadColor.Red, styleWeightByLayer ? CadLineWeight.ByLayer : thick,
                LineTypeId.Continuous));
        document.GetLayer(LayerId.Default).SetLineWeight(thin);
        var (tick, outer) = Blocks(document, child => child.SetLineWeightState(null, useLayerLineWeight: false));
        document.AddBlockReference(tick, new(5, 5), layerA);
        document.AddBlockReference(outer, new(5, 15), layerA);
        var plainOnA = document.AddLine(new(5, 25), new(45, 25), layerA);
        plainOnA.SetLineWeightState(null, useLayerLineWeight: false);
        var plainOnZero = document.AddLine(new(5, 35), new(45, 35));
        plainOnZero.SetLineWeightState(null, useLayerLineWeight: false);

        var pixels = Direct2DOffscreenRenderer.Render(document, Viewport(), Options(), Width, Height).Pixels;

        var onA = Thickness(pixels, 25);
        Assert.True(onA > Thickness(pixels, 35) + 1, $"A's weight drew {onA} pixels, layer 0's {Thickness(pixels, 35)}");
        Assert.Equal(onA, Thickness(pixels, 5));
        Assert.Equal(onA, Thickness(pixels, 15));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitlyColouredLayerZeroChildrenWithoutAStyleTakeTheReferenceLayersColour(bool recorded)
    {
        // An explicit colour without a graphic style of its own falls back to the colour of the entity's layer (its
        // default style's, else the layer's), and in a block a layer-0 child's layer is the reference's: SVG/PDF export
        // (CadExportGeometryHelper.TryResolveAppearance) and the same line outside a block show that colour. The screen
        // took layer 0's. Recorded definitions must also follow a change of the reference layer's colour.
        var document = CadDocument.Create("Explicit layer-0 colours");
        var grey = CadColor.FromRgb(200, 200, 200);
        var purple = CadColor.FromRgb(170, 60, 220);
        document.GetLayer(LayerId.Default).SetColor(grey);
        var layerA = document.CreateLayer("A", CadColor.Red, Weight);
        var layerD = document.CreateLayer("D", CadColor.Blue, Weight,
            document.CreateGraphicStyle("D pen", purple, CadLineWeight.ByLayer, LineTypeId.Continuous));
        var (tick, outer) = Blocks(document, child => child.SetColorSource(CadColorSource.Explicit));
        foreach (var y in new[] { 5.0, 9.0 })
            document.AddBlockReference(tick, new(5, y), layerA);
        foreach (var y in new[] { 13.0, 17.0 })
            document.AddBlockReference(outer, new(5, y), layerA);
        foreach (var y in new[] { 21.0, 25.0 })
            document.AddBlockReference(tick, new(5, y), layerD);
        foreach (var (y, layer) in new[] { (29.0, layerA), (33.0, LayerId.Default) })
        {
            var line = document.AddLine(new(5, y), new(45, y), layer);
            line.SetLineWeight(Weight);
            line.SetColorSource(CadColorSource.Explicit);
        }

        if (!recorded)
        {
            AssertColours(Direct2DOffscreenRenderer.Render(document, Viewport(), Options(), Width, Height).Pixels, CadColor.Red);
            return;
        }

        using var host = CreateHost(document);
        AssertColours(RenderRecorded(host), CadColor.Red);
        var green = CadColor.FromRgb(0, 200, 0);
        host.ApplyChanges(document, new SetLayerAppearanceCommand(layerA, green, Weight).Execute(document));
        AssertColours(RenderRecorded(host), green);

        void AssertColours(byte[] bgra, CadColor colorA)
        {
            var failures = new List<string>();
            foreach (var (y, expected) in new[]
                     {
                         (5.0, colorA), (9.0, colorA), (13.0, colorA), (17.0, colorA), (21.0, purple), (25.0, purple),
                         (29.0, colorA), (33.0, grey)
                     })
            {
                if (Pixel(bgra, 25, y) != Bgra(expected))
                    failures.Add($"row {y}: #{Pixel(bgra, 25, y) & 0xFFFFFF:X6} instead of #{Bgra(expected) & 0xFFFFFF:X6}");
            }
            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        }
    }

    // Lines from x 5 to 45 with the line type [6, -3]: at FlatRow with flat caps (the reference), at 9 round with the line
    // type of its own style, at 14 a round polyline on layer A (the line type of A's default style), at 19 and 34 a
    // reference on A to a round layer-0 line, at 24 and 39 a reference on A to a block holding a layer-0 reference to
    // it. At 29 and 44 a reference on B, whose style is continuous, to that line: its own dash style, round dots. Two
    // thick L-shaped polylines with the line type turn at RoundCorner (round join) and MiterCorner (mitred).
    private static CadDocument LineTypeCapsDocument()
    {
        var document = CadDocument.Create("Line types with caps and joins");
        var dash = document.CreateLineType("Dash6", [6, -3]);
        var dashed = document.CreateGraphicStyle("Dashed", CadColor.Red, Wide, dash);
        var layerA = document.CreateLayer("A", CadColor.Red, Wide,
            document.CreateGraphicStyle("A pen", CadColor.Red, CadLineWeight.ByLayer, dash));
        var layerB = document.CreateLayer("B", CadColor.Red, Wide,
            document.CreateGraphicStyle("B pen", CadColor.Red, CadLineWeight.ByLayer, LineTypeId.Continuous));
        document.AddLine(new(5, FlatRow), new(45, FlatRow), graphicStyleId: dashed);
        document.AddLine(new(5, 9), new(45, 9), graphicStyleId: dashed).SetStrokeStyle(RoundDots);
        var polyline = document.AddPolyline([new(5, 14), new(25, 14), new(45, 14)], layerId: layerA);
        polyline.SetLineWeight(Wide);
        polyline.SetStrokeStyle(RoundDots);
        var (tick, outer) = Blocks(document, child =>
        {
            child.SetLineWeight(Wide);
            child.SetStrokeStyle(RoundDots);
        });
        foreach (var y in new[] { 19.0, 34.0 })
            document.AddBlockReference(tick, new(5, y), layerA);
        foreach (var y in new[] { 24.0, 39.0 })
            document.AddBlockReference(outer, new(5, y), layerA);
        foreach (var y in new[] { 29.0, 44.0 })
            document.AddBlockReference(tick, new(5, y), layerB);
        // The corner is 12 units along, 3 into the dash from 9 to 15.
        foreach (var (corner, style) in new[] { (RoundCorner, RoundDots), (MiterCorner, CadStrokeStyle.Default) })
        {
            var turn = document.AddPolyline([corner + new CadVectorD(-12, 0), corner, corner + new CadVectorD(0, 10)],
                graphicStyleId: dashed);
            turn.SetLineWeight(new CadLineWeight(3));
            turn.SetStrokeStyle(style);
        }
        return document;
    }

    private static void AssertLineTypeCapsAndJoin(byte[] pixels, string what)
    {
        var failures = new List<string>();
        var flat = Runs(pixels, FlatRow);
        // 6 units on and 3 off at zoom 4.
        if (flat.Count < 4 || Math.Abs(Median(flat) - 24) > 2)
            failures.Add($"flat caps: dashes {string.Join(",", flat)}");
        foreach (var row in LineTypeRows)
        {
            // Round caps lengthen each dash by the pen width (about 4 pixels) and shorten each gap by as much.
            var runs = Runs(pixels, row);
            if (runs.Count != flat.Count || Median(runs) - Median(flat) is < 2 or > 6)
                failures.Add($"row {row}: dashes {string.Join(",", runs)}, with flat caps {string.Join(",", flat)}");
        }
        foreach (var row in DottedRows)
        {
            var runs = Runs(pixels, row);
            if (runs.Count < 2 * flat.Count || Median(runs) > 8)
                failures.Add($"row {row}: {string.Join(",", runs)} instead of the child's own round dots");
        }
        // Outside a corner a mitred join fills the square a round one rounds off.
        var (round, miter) = (OuterCornerCoverage(pixels, RoundCorner), OuterCornerCoverage(pixels, MiterCorner));
        if (round + 6 > miter)
            failures.Add($"the round join covered {round} pixels outside its corner, the mitred one {miter}");
        Assert.True(failures.Count == 0, $"{what}:{Environment.NewLine}{string.Join(Environment.NewLine, failures)}");
    }

    // Drawn pixels outside an L that runs right and then up, below and right of its corner (in screen pixels).
    private static int OuterCornerCoverage(byte[] bgra, CadPointD corner)
    {
        var at = Viewport().WorldToScreen(corner);
        var (x0, y0) = ((int)Math.Round(at.X), (int)Math.Round(at.Y));
        var count = 0;
        for (var y = y0 + 1; y <= y0 + 9; y++)
        for (var x = x0 + 1; x <= x0 + 9; x++)
            count += IsLit(bgra, x, y) ? 1 : 0;
        return count;
    }

    // Where an SVG line or path starts, its y.
    private static double SvgStartY(XElement element) => element.Name.LocalName == "line"
        ? Numbers((string)element.Attribute("y1")!)[0]
        : Numbers((string)element.Attribute("d")!)[1];

    private static double[] Numbers(string text) =>
    [
        .. System.Text.RegularExpressions.Regex.Matches(text, @"-?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?")
            .Select(match => double.Parse(match.Value, CultureInfo.InvariantCulture))
    ];

    private static Direct2DImageRenderHost CreateHost(CadDocument document)
    {
        var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Width, Height);
        host.SetScene(document, Viewport(), prepareResourcesInBackground: false);
        host.SetRenderOptions(Options());
        return host;
    }

    private static (BlockId Tick, BlockId Outer) Blocks(CadDocument document, Action<CadEntity>? setUp = null)
    {
        // A layer-0 line with no style of its own, and a block holding a layer-0 reference to it.
        var tick = document.CreateBlockDefinition("Tick", CadPointD.Origin);
        var line = document.AddLine(new(0, 0), new(40, 0));
        line.SetLineWeight(Weight);
        setUp?.Invoke(line);
        document.MoveEntityToBlock(line.Id, tick);
        var outer = document.CreateBlockDefinition("Outer", CadPointD.Origin);
        document.AddBlockReference(tick, CadPointD.Origin, ownerBlockId: outer);
        return (tick, outer);
    }

    private static void SetLayerZeroStyle(CadDocument document, LineTypeId lineType) =>
        document.SetLayerDefaultGraphicStyle(LayerId.Default,
            document.CreateGraphicStyle("0 pen", CadColor.White, CadLineWeight.ByLayer, lineType));

    private static byte[] RenderRecorded(Direct2DImageRenderHost host)
    {
        host.Render(CadRenderInvalidation.Full);
        var watch = Stopwatch.StartNew();
        while (host.PrepareRenderCacheStep())
            if (watch.Elapsed > TimeSpan.FromSeconds(20))
                throw new TimeoutException("The caches did not become ready.");
        host.Render(CadRenderInvalidation.Full);
        Assert.True(host.RenderStatistics.BlockDefinitionCommandListReplayCount > 0,
            "the references were not drawn from their definition recordings");
        return host.CaptureBackBufferPixels();
    }

    private static void AssertSameRuns(List<int> expected, List<int> actual, string what) =>
        Assert.True(expected.Count == actual.Count && expected.Zip(actual).All(pair => Math.Abs(pair.First - pair.Second) <= 1),
            $"{what}: dashes {string.Join(",", actual)} instead of {string.Join(",", expected)}.");

    private static CadViewport Viewport()
    {
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        // World (0, 0) at screen (10, Height - 10), y up.
        viewport.SetView(Zoom, new(10, Height - 10));
        return viewport;
    }

    private static CadRenderOptions Options() => new()
    {
        DrawGrid = false,
        DrawOrigin = false,
        DrawGripHandles = false,
        IsAntialiasingEnabled = false
    };

    private static int ScreenY(double worldY) => (int)Math.Round(Viewport().WorldToScreen(new CadPointD(0, worldY)).Y);

    private static uint Pixel(byte[] bgra, double worldX, double worldY)
    {
        var at = Viewport().WorldToScreen(new CadPointD(worldX, worldY));
        return BitConverter.ToUInt32(bgra, ((int)Math.Round(at.Y) * Width + (int)Math.Round(at.X)) * 4);
    }

    private static uint Bgra(CadColor color) => (uint)(color.B | color.G << 8 | color.R << 16 | color.A << 24);

    private static bool IsLit(byte[] bgra, int x, int y)
    {
        var index = (y * Width + x) * 4;
        return Math.Abs(bgra[index] - bgra[0]) + Math.Abs(bgra[index + 1] - bgra[1]) +
               Math.Abs(bgra[index + 2] - bgra[2]) > 96;
    }

    // Lengths of the runs of drawn pixels along the horizontal line at world y, which runs from x 5 to toX.
    private static List<int> Runs(byte[] bgra, double worldY, double toX = 45)
    {
        var viewport = Viewport();
        var y = ScreenY(worldY);
        var from = (int)Math.Round(viewport.WorldToScreen(new CadPointD(5, worldY)).X) - 2;
        var to = (int)Math.Round(viewport.WorldToScreen(new CadPointD(toX, worldY)).X) + 2;
        var runs = new List<int>();
        var run = 0;
        for (var x = from; x <= to; x++)
        {
            if (IsLit(bgra, x, y) || IsLit(bgra, x, y - 1) || IsLit(bgra, x, y + 1))
                run++;
            else if (run > 0)
            {
                runs.Add(run);
                run = 0;
            }
        }
        if (run > 0)
            runs.Add(run);
        return runs;
    }

    // Drawn pixels in the column through the middle of the horizontal line at world y.
    private static int Thickness(byte[] bgra, double worldY)
    {
        var x = (int)Math.Round(Viewport().WorldToScreen(new CadPointD(25, worldY)).X);
        var y = ScreenY(worldY);
        var count = 0;
        for (var row = y - 15; row <= y + 15; row++)
            count += IsLit(bgra, x, row) ? 1 : 0;
        return count;
    }

    private static int Median(List<int> values)
    {
        Assert.NotEmpty(values);
        var sorted = values.Order().ToArray();
        return sorted[sorted.Length / 2];
    }

    private sealed class ImageSource : ID3D11ImageSource
    {
        public int SurfaceWidth => Width;
        public int SurfaceHeight => Height;
        public void SetSize(int width, int height) { }
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}
