using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.IO.Dxf;

namespace Direct2dCad.IO.Tests;

/// <summary>
/// DXF line types: the LTYPE table, group 6 on entities and layers, the group 48 and $LTSCALE scales, and the reports.
/// Export used to write only the stroke dash approximations and report every other line type as omitted; import read
/// neither the table nor any line type but those approximations.
/// </summary>
public sealed class DxfLineTypeTests(ITestOutputHelper output)
{
    private const double Inch = 25.4;

    [Fact]
    public async Task LineTypesRoundTripWithTheirNamesPatternsAndAssignments()
    {
        var doc = CadDocument.Create("line types");
        doc.DocumentSettings.SetUnit(CadUnit.Inch);
        var hidden = doc.CreateLineType("Hidden", [6.35, -3.175], "Hidden __ __ __");
        var center = doc.CreateLineType("Center", [31.75, -6.35, 6.35, -6.35], "Center ____ _ ____");
        var scaled = doc.CreateLineType("Center x0.5", [15.875, -3.175, 3.175, -3.175]);
        var odd = doc.CreateLineType("Odd/three", [3, -1, 1]);
        doc.CreateLineType("Unused", [2, -2]);
        var hiddenLayer = doc.CreateLayer(
            "Hidden edges", CadColor.Blue, CadLineWeight.Default, doc.CreateGraphicStyle("Hidden layer", CadColor.Blue, CadLineWeight.Default, hidden));
        var byLayer = doc.AddLine(new(0, 0), new(100, 0), hiddenLayer);
        var red = doc.AddLine(new(0, 10), new(100, 10));
        red.SetGraphicStyleId(doc.CreateGraphicStyle("Red center", CadColor.Red, CadLineWeight.Default, center));
        red.SetColorSource(CadColorSource.Explicit);
        var half = doc.AddCircle(new(50, 50), 20);
        half.SetGraphicStyleId(doc.CreateGraphicStyle("Half", CadColor.White, CadLineWeight.Default, scaled));
        var solidOnHidden = doc.AddLine(new(0, 20), new(100, 20), hiddenLayer);
        solidOnHidden.SetGraphicStyleId(doc.CreateGraphicStyle("Solid", CadColor.White, CadLineWeight.Default, LineTypeId.Continuous));
        var block = doc.CreateBlockDefinition("PART", default);
        var inBlock = doc.AddLine(new(0, 0), new(10, 0));
        inBlock.SetGraphicStyleId(doc.CreateGraphicStyle("Odd", CadColor.White, CadLineWeight.Default, odd));
        doc.MoveEntityToBlock(inBlock.Id, block);
        doc.AddBlockReference(block, new(0, 30));

        var losses = new CadDxfStorage().AnalyzeExport(doc);
        Assert.DoesNotContain("Custom line type omitted", losses.Keys);
        Assert.Equal(1, losses["Line type name changed to a valid DXF name"]);

        await WithExport(doc, async path =>
        {
            var records = ReadRecords(path);
            // Inch drawing: the dashes are written in drawing units with AutoCAD's sign convention.
            var hiddenRecord = Assert.Single(records, r => r.Type == "LTYPE" && r.Get(2) == "Hidden");
            Assert.Equal("Hidden __ __ __", hiddenRecord.Get(3));
            Assert.Equal("65", hiddenRecord.Get(72));
            Assert.Equal("2", hiddenRecord.Get(73));
            Assert.Equal(.375, hiddenRecord.Number(40), 12);
            Assert.Equal([.25, -.125], hiddenRecord.Numbers(49), new Tolerance(1e-12));
            var oddRecord = Assert.Single(records, r => r.Type == "LTYPE" && r.Get(2) == "Odd_three");
            Assert.Equal([3 / Inch, -1 / Inch, 1 / Inch, -3 / Inch, 1 / Inch, -1 / Inch], oddRecord.Numbers(49), new Tolerance(1e-12));
            Assert.Equal("Hidden", Assert.Single(records, r => r.Type == "LAYER" && r.Get(2) == "Hidden edges").Get(6));
            Assert.Contains(records, r => r.Type == "LTYPE" && r.Get(2) == "Unused");

            var result = await new CadDxfStorage().ImportAsync(path);
            Assert.DoesNotContain(result.Unsupported.Keys, key => key.Contains("line type", StringComparison.OrdinalIgnoreCase));
            var copy = result.Document;
            var lines = copy.GetEntitiesInBlock(BlockId.ModelSpace).OfType<CadLine>().ToDictionary(l => Math.Round(l.Start.Y, 6));
            var layerCopy = copy.Layers.Values.Single(l => l.Name == "Hidden edges");
            Assert.Null(lines[0].GetGraphicStyleId());
            AssertLineType(copy, lines[0], "Hidden", [6.35, -3.175]);
            Assert.Equal("Hidden __ __ __", EffectiveLineType(copy, lines[0]).Description);
            Assert.Equal(CadColor.Blue, Graphic(copy, layerCopy.DefaultGraphicStyleId)!.StrokeColor);
            AssertLineType(copy, lines[10], "Center", [31.75, -6.35, 6.35, -6.35]);
            Assert.Equal(CadColorSource.Explicit, lines[10].ColorSource);
            Assert.Equal(CadColor.Red, Graphic(copy, lines[10].GetGraphicStyleId())!.StrokeColor);
            var circle = Assert.Single(copy.Entities.Values.OfType<CadCircle>());
            AssertLineType(copy, circle, "Center x0.5", [15.875, -3.175, 3.175, -3.175]);
            Assert.Equal(CadColorSource.ByLayer, circle.ColorSource);
            AssertLineType(copy, lines[20], "Continuous", []);
            Assert.Equal(layerCopy.Id, lines[20].LayerId);
            var reference = Assert.Single(copy.Entities.Values.OfType<CadBlockReference>());
            var child = Assert.Single(copy.GetEntitiesInBlock(reference.DefinitionBlockId));
            AssertLineType(copy, child, "Odd_three", [3, -1, 1, -3, 1, -1]);
            Assert.Contains(copy.LineTypes.Values, l => l.Name == "Unused");
            // Shared styles: one per colour and line type, not one per entity.
            Assert.Equal(copy.Styles.Values.OfType<CadGraphicStyle>().Count(),
                copy.Styles.Values.OfType<CadGraphicStyle>().Select(s => (s.StrokeColor, s.LineTypeId)).Distinct().Count());

            // A second round trip writes the same table.
            await WithExport(copy, again =>
            {
                var second = ReadRecords(again).Where(r => r.Type == "LTYPE").ToDictionary(r => r.Get(2), r => r.Numbers(49));
                foreach (var first in records.Where(r => r.Type == "LTYPE"))
                    Assert.Equal(first.Numbers(49), second[first.Get(2)], new Tolerance(1e-12));
                return Task.CompletedTask;
            });
        });
    }

    [Fact]
    public async Task ADrawingsOwnDashedLineTypeIsNotTakenForTheStrokeDashApproximation()
    {
        // Stroke dash styles are written as DASHED 4,-2; a document line type of that name and pattern takes the name,
        // the approximation becomes DASHED_1, and each reads back as what it was.
        var doc = CadDocument.Create("dashed");
        var dashed = doc.CreateLineType("DASHED", [4, -2]);
        var own = doc.AddLine(new(0, 0), new(10, 0));
        own.SetGraphicStyleId(doc.CreateGraphicStyle("Dashed", CadColor.White, CadLineWeight.Default, dashed));
        var stroke = doc.AddLine(new(0, 10), new(10, 10));
        stroke.SetStrokeStyle(stroke.StrokeStyle with { DashStyle = CadStrokeDashStyle.Dash });

        var result = await RoundTripAsync(doc);

        var lines = result.Document.Entities.Values.OfType<CadLine>().ToDictionary(l => Math.Round(l.Start.Y));
        AssertLineType(result.Document, lines[0], "DASHED", [4, -2]);
        Assert.Equal(CadStrokeDashStyle.Solid, lines[0].StrokeStyle.DashStyle);
        AssertLineType(result.Document, lines[10], "Continuous", []);
        Assert.Equal(CadStrokeDashStyle.Dash, lines[10].StrokeStyle.DashStyle);
        Assert.Empty(result.Unsupported);
    }

    [Fact]
    public async Task AnAutoCadStyleTableWithScalesAndComplexElementsIsImported()
    {
        // acad.lin definitions in an inch drawing at LTSCALE 2. GAS_LINE embeds the text "GAS" in its first gap.
        var tables = LineTypeTable(
            AutoCadLineType("HIDDEN", "Hidden __ __ __ __", .25, -.125),
            AutoCadLineType("CENTER", "Center ____ _ ____", 1.25, -.25, .25, -.25),
            AutoCadLineType("DOT", "Dot . . . .", 0, -.25),
            "0\nLTYPE\n5\n20\n330\n5\n100\nAcDbSymbolTableRecord\n100\nAcDbLinetypeTableRecord\n2\nGAS_LINE\n70\n0\n" +
            "3\nGas line ----GAS----GAS----\n72\n65\n73\n3\n40\n0.95\n49\n0.5\n74\n0\n" +
            "49\n-0.2\n74\n2\n75\n0\n340\n11\n46\n0.1\n50\n0.0\n44\n-0.1\n45\n-0.05\n9\nGAS\n49\n-0.25\n74\n0\n") +
            LayerTable(Layer("Hid", 1, "HIDDEN"));
        var entities =
            Line(0, "Hid") +
            Line(10, "0", "6\nCENTER\n48\n0.5\n") +
            Line(20, "0", "6\ndot\n") +
            Line(30, "0", "6\nGAS_LINE\n") +
            Line(40, "Hid", "6\nContinuous\n") +
            Line(50, "Hid", "62\n1\n") +
            Line(60, "Hid", "6\nhidden\n") +
            Line(70, "0", "6\nByLayer\n48\n2\n");

        var result = await ImportAsync(Dxf(entities, tables, unit: 1, header: "9\n$LTSCALE\n40\n2.0\n9\n$CELTSCALE\n40\n0.5\n"));

        var doc = result.Document;
        var lines = doc.Entities.Values.OfType<CadLine>().ToDictionary(l => Math.Round(l.Start.Y / Inch, 6));
        Assert.Equal(8, lines.Count);
        // Inch to millimetres and LTSCALE 2: a quarter inch is 12.7 mm.
        AssertLineType(doc, lines[0], "HIDDEN", [12.7, -6.35]);
        Assert.Null(lines[0].GetGraphicStyleId());
        Assert.Equal("Hidden __ __ __ __", doc.LineTypes.Values.Single(l => l.Name == "HIDDEN").Description);
        AssertLineType(doc, lines[10], "CENTER x0.5", [31.75, -6.35, 6.35, -6.35]);
        Assert.Equal(CadColorSource.ByLayer, lines[10].ColorSource);
        var dot = EffectiveLineType(doc, lines[20]);
        Assert.Equal("DOT", dot.Name);
        Assert.Equal(2, dot.DashPattern.Count);
        Assert.InRange(dot.DashPattern[0], double.Epsilon, 1e-3);
        Assert.Equal(-12.7, dot.DashPattern[1], 9);
        // The text's gap and the next one join; the text itself is reported.
        AssertLineType(doc, lines[30], "GAS_LINE", [25.4, -22.86]);
        AssertLineType(doc, lines[40], "Continuous", []);
        AssertLineType(doc, lines[50], "HIDDEN", [12.7, -6.35]);
        Assert.Equal(CadColorSource.Explicit, lines[50].ColorSource);
        Assert.Equal(CadColor.FromRgb(255, 0, 0), Graphic(doc, lines[50].GetGraphicStyleId())!.StrokeColor);
        Assert.Null(lines[60].GetGraphicStyleId());
        AssertLineType(doc, lines[60], "HIDDEN", [12.7, -6.35]);
        AssertLineType(doc, lines[70], "Continuous", []);
        Assert.Equal(1, result.Unsupported["Complex line type simplified"]);
        Assert.Equal(1, result.Unsupported["Line type scale omitted"]);
        Assert.DoesNotContain("Custom line type substituted", result.Unsupported.Keys);
    }

    [Fact]
    public async Task ByBlockLineTypesFollowTheLayerAndAreReportedWhereThatDiffers()
    {
        var tables = LineTypeTable(AutoCadLineType("HIDDEN", "", 5, -2.5), AutoCadLineType("CENTER", "", 30, -5, 5, -5)) +
            LayerTable(Layer("Hid", 7, "HIDDEN"));
        var blocks = "0\nBLOCK\n8\n0\n2\nB\n70\n0\n10\n0\n20\n0\n30\n0\n" +
            Line(0, "0", "6\nBYBLOCK\n") + Line(10, "Hid", "6\nByBlock\n") + Line(20, "0", "6\nCONTINUOUS\n") + "0\nENDBLK\n8\n0\n";
        var entities = Insert("B", "Hid", "") + Insert("B", "0", "6\nCENTER\n") + Line(20, "Hid", "6\nBYBLOCK\n");

        var result = await ImportAsync(Dxf(entities, tables, blocks));

        var doc = result.Document;
        var block = doc.Blocks.Values.Single(b => b.Name == "B");
        var children = doc.GetEntitiesInBlock(block.Id).OfType<CadLine>().ToDictionary(l => Math.Round(l.Start.Y, 6));
        // Without a style of its own, a layer-0 child takes the reference's layer line type, as AutoCAD draws ByBlock
        // under a ByLayer reference; the child on another layer follows that layer instead, which is reported.
        Assert.Null(children[0].GetGraphicStyleId());
        Assert.Null(children[10].GetGraphicStyleId());
        // An explicit Continuous on layer 0 is not the reference layer's line type, so it keeps a style of its own.
        AssertLineType(doc, children[20], "Continuous", []);
        Assert.NotNull(children[20].GetGraphicStyleId());
        // Outside a block AutoCAD draws ByBlock continuous.
        var modelLine = Assert.Single(doc.GetEntitiesInBlock(BlockId.ModelSpace).OfType<CadLine>());
        AssertLineType(doc, modelLine, "Continuous", []);
        // The child on Hid, and the reference whose own CENTER its ByBlock children would take.
        Assert.Equal(2, result.Unsupported["ByBlock line type approximated"]);
    }

    [Fact]
    public async Task TheExportReportListsOnlyWhatALineTypeLoses()
    {
        var doc = CadDocument.Create("report");
        var hidden = doc.CreateLineType("Hidden", [5, -2.5]);
        var line = doc.AddLine(default, new(10, 0));
        line.SetGraphicStyleId(doc.CreateGraphicStyle("Hidden", CadColor.White, CadLineWeight.Default, hidden));
        var layer = doc.CreateLayer("Dashed layer", CadColor.Red, CadLineWeight.Default,
            doc.CreateGraphicStyle("Layer", CadColor.Red, CadLineWeight.Default, doc.CreateLineType("Dash|dot", [6, -2, 1, -2])));
        doc.AddLine(default, new(0, 10), layer);
        // Seven elements repeat to fourteen, past the 12 AutoCAD accepts: it discards the whole file over one such LTYPE.
        var seven = doc.CreateLineType("Seven", [4, -1, 1, -1, 1, -1, 2]);
        doc.AddLine(default, new(10, 10)).SetGraphicStyleId(doc.CreateGraphicStyle("Seven", CadColor.White, CadLineWeight.Default, seven));

        var losses = new CadDxfStorage().AnalyzeExport(doc);

        Assert.DoesNotContain("Custom line type omitted", losses.Keys);
        Assert.Equal(1, losses["Line type name changed to a valid DXF name"]);
        Assert.Equal(1, losses["Line type shortened to 12 dashes and gaps"]);
        Assert.Equal(2, losses.Count);
        await WithExport(doc, path =>
        {
            var lineTypes = ReadRecords(path).Where(r => r.Type == "LTYPE").ToArray();
            Assert.All(lineTypes, r => Assert.InRange(r.Numbers(49).Length, 0, 12));
            Assert.All(lineTypes, r => Assert.Equal(r.Numbers(49).Length.ToString(CultureInfo.InvariantCulture), r.Get(73)));
            Assert.Equal([4, -1, 1, -1, 1, -1, 2, -4, 1, -1, 1, -1], Assert.Single(lineTypes, r => r.Get(2) == "Seven").Numbers(49));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task MalformedLineTypeEntriesAreSkippedOrRepairedWithoutFailingTheImport()
    {
        static string Entry(string name, string groups) =>
            $"0\nLTYPE\n100\nAcDbSymbolTableRecord\n100\nAcDbLinetypeTableRecord\n2\n{name}\n70\n0\n3\n\n72\n65\n{groups}";
        var many = string.Concat(Enumerable.Repeat("49\n1\n74\n0\n49\n-1\n74\n0\n", 1000));
        var tables = LineTypeTable(
            Entry("NOCOUNT", "40\n7\n49\n5\n49\n-2\n"),
            Entry("MISMATCH", "73\n7\n40\n4\n49\n3\n74\n0\n49\n-1\n74\n0\n"),
            Entry("HUGECOUNT", "73\n2147483647\n40\n2\n49\n1\n49\n-1\n"),
            Entry("NAN", "73\n2\n40\n2\n49\nNaN\n49\n-1\n"),
            Entry("HUGE", "73\n2\n40\n2\n49\n1e300\n49\n-1\n"),
            Entry("LOCALE", "73\n2\n40\n2\n49\n1,5\n49\n-1\n"),
            Entry("GAPS", "73\n2\n40\n3\n49\n-1\n49\n-2\n"),
            Entry("MANY", "73\n2000\n" + many),
            Entry("ROTATED", "73\n3\n49\n-1\n49\n4\n49\n-2\n"),
            Entry("SOLIDLY", "73\n2\n49\n0\n49\n0\n"),
            Entry("DUP", "73\n2\n49\n2\n49\n-1\n"),
            Entry("dup", "73\n2\n49\n9\n49\n-9\n"),
            Entry("", "73\n2\n49\n2\n49\n-1\n"),
            Entry("BYLAYER", "73\n2\n49\n2\n49\n-1\n"));
        string[] names = ["NOCOUNT", "MISMATCH", "HUGECOUNT", "NAN", "HUGE", "LOCALE", "GAPS", "MANY", "ROTATED", "SOLIDLY", "DUP"];
        var entities = string.Concat(names.Select((name, i) => Line(i * 10, "0", $"6\n{name}\n")));

        var result = await ImportAsync(Dxf(entities, tables)).WaitAsync(TimeSpan.FromSeconds(60));

        var doc = result.Document;
        var lines = doc.Entities.Values.OfType<CadLine>().ToDictionary(l => names[(int)Math.Round(l.Start.Y / 10)]);
        Assert.Equal(names.Length, lines.Count);
        AssertLineType(doc, lines["NOCOUNT"], "NOCOUNT", [5, -2]);
        AssertLineType(doc, lines["MISMATCH"], "MISMATCH", [3, -1]);
        AssertLineType(doc, lines["HUGECOUNT"], "HUGECOUNT", [1, -1]);
        // A pattern that starts with a gap starts with its first dash instead, keeping the cycle.
        AssertLineType(doc, lines["ROTATED"], "ROTATED", [4, -3]);
        AssertLineType(doc, lines["DUP"], "DUP", [2, -1]);
        foreach (var name in new[] { "NAN", "HUGE", "LOCALE", "GAPS", "MANY", "SOLIDLY" })
            AssertLineType(doc, lines[name], "Continuous", []);
        Assert.Equal(5, result.Unsupported["Invalid line type replaced by Continuous"]);
        Assert.DoesNotContain(doc.LineTypes.Values, l => l.Name.Equals("BYLAYER", StringComparison.OrdinalIgnoreCase));
        Assert.Single(doc.LineTypes.Values, l => l.Name.Equals("DUP", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task LineTypesStopAtABudgetSoAHostileFileCannotMakeEndlessOnes()
    {
        // The document checks each new line type and style name against all others, so their number is bounded.
        var records = Enumerable.Range(0, 6000).Select(i => AutoCadLineType("T" + i.ToString(CultureInfo.InvariantCulture), "", 1 + i, -1)).ToArray();
        var table = await ImportAsync(Dxf(Line(0, "0", "6\nT5999\n"), LineTypeTable(records))).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(4097, table.Document.LineTypes.Count);
        Assert.Equal(6000 - 4096, table.Unsupported["Invalid line type replaced by Continuous"]);

        var scales = new StringBuilder();
        for (var i = 0; i < 6000; i++)
            scales.Append(Line(i, "0", $"6\nHIDDEN\n48\n{(2 + i * 0.001).ToString("R", CultureInfo.InvariantCulture)}\n"));
        var scaled = await ImportAsync(Dxf(scales.ToString(), LineTypeTable(AutoCadLineType("HIDDEN", "", 5, -2.5)))).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(4097, scaled.Document.LineTypes.Count);
        Assert.Equal(6000 - 4095, scaled.Unsupported["Line type scale omitted"]);
    }

    [Fact]
    public async Task EntityScalesShareScaledLineTypesAndStyles()
    {
        // Float32 noise around 1 keeps the line type; equal scales share one scaled line type and one style.
        var tables = LineTypeTable(AutoCadLineType("HIDDEN", "", 5, -2.5)) + LayerTable(Layer("Hid", 7, "HIDDEN"));
        var entities = new StringBuilder();
        for (var i = 0; i < 200; i++)
            entities.Append(Line(i, "Hid", i % 2 == 0 ? "48\n0.5\n" : "48\n0.99999994\n"));

        var result = await ImportAsync(Dxf(entities.ToString(), tables));

        var doc = result.Document;
        Assert.Equal(["Continuous", "HIDDEN", "HIDDEN x0.5"], doc.LineTypes.Values.Select(l => l.Name).Order(StringComparer.Ordinal));
        Assert.Equal(2, doc.Styles.Values.OfType<CadGraphicStyle>().Count(s => s.Id != StyleId.DefaultGraphic));
        Assert.All(doc.Entities.Values.OfType<CadLine>().Where(l => Math.Round(l.Start.Y) % 2 == 1), l => Assert.Null(l.GetGraphicStyleId()));
        Assert.Empty(result.Unsupported);
    }

    /// <summary>
    /// Opens the export in AutoCAD's core console when DIRECT2DCAD_ACCORECONSOLE names accoreconsole.exe, checks the
    /// line types and their assignments there, then has AutoCAD load another line type, change LTSCALE and write a DXF
    /// of its own, which is imported back.
    /// </summary>
    [Fact]
    public async Task AutoCadReadsTheLineTypesAndWritesOnesThatImportWhenItsCoreConsoleIsConfigured()
    {
        var console = Environment.GetEnvironmentVariable("DIRECT2DCAD_ACCORECONSOLE");
        if (string.IsNullOrEmpty(console) || !File.Exists(console)) { output.WriteLine("DIRECT2DCAD_ACCORECONSOLE is not set; AutoCAD was not run."); return; }
        var doc = CadDocument.Create("autocad");
        doc.DocumentSettings.SetUnit(CadUnit.Inch);
        var hidden = doc.CreateLineType("HIDDEN", [6.35, -3.175], "Hidden __ __ __");
        var center = doc.CreateLineType("CENTER", [31.75, -6.35, 6.35, -6.35], "Center ____ _ ____");
        var custom = doc.CreateLineType("Custom x0.5", [5, -1, 1e-6, -1]);
        var layer = doc.CreateLayer("Hid", CadColor.Blue, CadLineWeight.Default, doc.CreateGraphicStyle("Hid", CadColor.Blue, CadLineWeight.Default, hidden));
        doc.AddLine(new(0, 0), new(100, 0), layer);
        doc.AddLine(new(0, 10), new(100, 10)).SetGraphicStyleId(doc.CreateGraphicStyle("Center", CadColor.White, CadLineWeight.Default, center));
        doc.AddLine(new(0, 20), new(100, 20)).SetGraphicStyleId(doc.CreateGraphicStyle("Custom", CadColor.White, CadLineWeight.Default, custom));
        doc.AddLine(new(0, 30), new(100, 30), layer).SetGraphicStyleId(doc.CreateGraphicStyle("Solid", CadColor.White, CadLineWeight.Default, LineTypeId.Continuous));
        // Fourteen elements once repeated: AutoCAD would discard the whole file unless it is shortened to 12.
        var seven = doc.CreateLineType("Seven", [4, -1, 1, -1, 1, -1, 2]);
        doc.AddLine(new(0, 40), new(100, 40)).SetGraphicStyleId(doc.CreateGraphicStyle("Seven", CadColor.White, CadLineWeight.Default, seven));
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(directory);
        try
        {
            var dxf = Path.Combine(directory, "line-types.dxf");
            var written = Path.Combine(directory, "autocad.dxf").Replace('\\', '/');
            var dump = Path.Combine(directory, "dump.txt").Replace('\\', '/');
            await new CadDxfStorage().ExportAsync(doc, dxf, true);
            const string lisp =
                "(defun d2c-dump (path / f lt la ss i e) (setq f (open path \"w\"))" +
                " (setq lt (tblnext \"LTYPE\" T)) (while lt (write-line (strcat \"LTYPE|\" (cdr (assoc 2 lt)) \"|\"" +
                " (apply 'strcat (mapcar '(lambda (p) (if (= (car p) 49) (strcat (rtos (cdr p) 2 8) \",\") \"\")) lt))) f) (setq lt (tblnext \"LTYPE\")))" +
                " (setq la (tblnext \"LAYER\" T)) (while la (write-line (strcat \"LAYER|\" (cdr (assoc 2 la)) \"|\" (cdr (assoc 6 la))) f) (setq la (tblnext \"LAYER\")))" +
                " (setq ss (ssget \"_X\") i 0) (while (< i (sslength ss)) (setq e (entget (ssname ss i)))" +
                " (write-line (strcat \"ENT|\" (rtos (caddr (assoc 10 e)) 2 6) \"|\" (cdr (assoc 8 e)) \"|\" (if (assoc 6 e) (cdr (assoc 6 e)) \"BYLAYER\")) f) (setq i (1+ i)))" +
                " (close f) (princ))";
            var script = Path.Combine(directory, "check.scr");
            await File.WriteAllTextAsync(script,
                $"_.FILEDIA\r\n0\r\n_.DXFIN\r\n\"{dxf}\"\r\n{lisp}\r\n(d2c-dump \"{dump}\")\r\n" +
                "_.-LINETYPE\r\n_L\r\nHIDDEN2\r\nacad.lin\r\n\r\n" +
                "(setvar \"LTSCALE\" 2.0)\r\n" +
                "(entmake '((0 . \"LINE\") (8 . \"0\") (6 . \"HIDDEN2\") (48 . 0.5) (10 0.0 2.0 0.0) (11 4.0 2.0 0.0)))\r\n" +
                $"_.DXFOUT\r\n\"{written}\"\r\n16\r\n_.QUIT\r\n_Y\r\n");
            var (_, text) = Run(console, ["/s", script], 240_000);
            output.WriteLine(text);
            Assert.True(File.Exists(dump), text);
            var lines = File.ReadAllLines(dump);
            output.WriteLine(string.Join(Environment.NewLine, lines));
            double[] Pattern(string name) => lines.Single(l => l.StartsWith($"LTYPE|{name}|", StringComparison.OrdinalIgnoreCase))
                .Split('|')[2].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
            Assert.Equal([.25, -.125], Pattern("HIDDEN"), new Tolerance(1e-8));
            Assert.Equal([1.25, -.25, .25, -.25], Pattern("CENTER"), new Tolerance(1e-8));
            // The model's 1e-6 mm dash is a dot, which AutoCAD writes as 0.
            Assert.Equal([5 / Inch, -1 / Inch, 0, -1 / Inch], Pattern("Custom x0.5"), new Tolerance(1e-8));
            Assert.Contains("LAYER|Hid|HIDDEN", lines);
            var entities = lines.Where(l => l.StartsWith("ENT|", StringComparison.Ordinal)).Select(l => l.Split('|'))
                .ToDictionary(p => Math.Round(double.Parse(p[1], CultureInfo.InvariantCulture) * Inch), p => (Layer: p[2], LineType: p[3]));
            Assert.Equal(("Hid", "BYLAYER"), entities[0]);
            Assert.Equal(("0", "CENTER"), entities[10]);
            Assert.Equal(("0", "Custom x0.5"), entities[20]);
            Assert.Equal(("Hid", "Continuous"), entities[30]);
            Assert.Equal(("0", "Seven"), entities[40]);
            Assert.Equal(12, Pattern("Seven").Length);

            Assert.True(File.Exists(written), text);
            var result = await new CadDxfStorage().ImportAsync(written);
            output.WriteLine(string.Join(Environment.NewLine, result.Unsupported.Select(p => $"{p.Key}: {p.Value}")));
            var copy = result.Document;
            var copyLines = copy.Entities.Values.OfType<CadLine>().ToDictionary(l => Math.Round(l.Start.Y, 3));
            // LTSCALE 2 now doubles every pattern; HIDDEN2 is acad.lin's (.125, -.0625) at LTSCALE 2 and group 48 0.5.
            AssertLineType(copy, copyLines[0], "HIDDEN", [12.7, -6.35]);
            AssertLineType(copy, copyLines[10], "CENTER", [63.5, -12.7, 12.7, -12.7]);
            AssertLineType(copy, copyLines[30], "Continuous", []);
            var hidden2 = EffectiveLineType(copy, copyLines[Math.Round(2 * Inch, 3)]);
            Assert.StartsWith("HIDDEN2", hidden2.Name, StringComparison.Ordinal);
            Assert.Equal([.125 * Inch, -.0625 * Inch], hidden2.DashPattern, new Tolerance(1e-6));
        }
        finally { Directory.Delete(directory, true); }
    }

    private static CadLineTypeDefinition EffectiveLineType(CadDocument doc, CadEntity entity)
    {
        var style = Graphic(doc, entity.GetGraphicStyleId() ?? doc.GetLayer(entity.LayerId).DefaultGraphicStyleId);
        return doc.GetLineType(style?.LineTypeId ?? LineTypeId.Continuous);
    }

    private static CadGraphicStyle? Graphic(CadDocument doc, StyleId? id) =>
        id is { } styleId && doc.TryGetStyle(styleId, out var style) ? style as CadGraphicStyle : null;

    private static void AssertLineType(CadDocument doc, CadEntity entity, string name, double[] pattern)
    {
        var lineType = EffectiveLineType(doc, entity);
        Assert.Equal(name, lineType.Name);
        Assert.Equal(pattern, lineType.DashPattern, new Tolerance(1e-9));
    }

    private sealed class Tolerance(double tolerance) : IEqualityComparer<double>
    {
        public bool Equals(double x, double y) => Math.Abs(x - y) <= tolerance * Math.Max(1, Math.Abs(x));
        public int GetHashCode(double value) => 0;
    }

    private static string AutoCadLineType(string name, string description, params double[] elements) =>
        "0\nLTYPE\n5\n1F\n330\n5\n100\nAcDbSymbolTableRecord\n100\nAcDbLinetypeTableRecord\n" +
        $"2\n{name}\n70\n0\n3\n{description}\n72\n65\n73\n{elements.Length}\n40\n{elements.Sum(Math.Abs).ToString("R", CultureInfo.InvariantCulture)}\n" +
        string.Concat(elements.Select(e => $"49\n{e.ToString("R", CultureInfo.InvariantCulture)}\n74\n0\n"));

    private static string LineTypeTable(params string[] records) =>
        $"0\nTABLE\n2\nLTYPE\n70\n{records.Length}\n" + string.Concat(records) + "0\nENDTAB\n";

    private static string LayerTable(params string[] records) =>
        $"0\nTABLE\n2\nLAYER\n70\n{records.Length}\n" + string.Concat(records) + "0\nENDTAB\n";

    private static string Layer(string name, int color, string lineType) => $"0\nLAYER\n2\n{name}\n70\n0\n62\n{color}\n6\n{lineType}\n";

    private static string Line(double y, string layer, string groups = "") =>
        $"0\nLINE\n8\n{layer}\n{groups}10\n0\n20\n{y.ToString("R", CultureInfo.InvariantCulture)}\n30\n0\n11\n10\n21\n{y.ToString("R", CultureInfo.InvariantCulture)}\n31\n0\n";

    private static string Insert(string block, string layer, string groups) =>
        $"0\nINSERT\n8\n{layer}\n{groups}2\n{block}\n10\n0\n20\n100\n30\n0\n";

    private static string Dxf(string entities, string tables = "", string blocks = "", int unit = 4, string header = "") =>
        $"0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1018\n9\n$INSUNITS\n70\n{unit}\n{header}0\nENDSEC\n" +
        (tables.Length > 0 ? $"0\nSECTION\n2\nTABLES\n{tables}0\nENDSEC\n" : "") +
        (blocks.Length > 0 ? $"0\nSECTION\n2\nBLOCKS\n{blocks}0\nENDSEC\n" : "") +
        $"0\nSECTION\n2\nENTITIES\n{entities}0\nENDSEC\n0\nEOF\n";

    private static async Task<CadDxfResult> ImportAsync(string text)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        await File.WriteAllTextAsync(path, text);
        try { return await new CadDxfStorage().ImportAsync(path); }
        finally { File.Delete(path); }
    }

    private static async Task<CadDxfResult> RoundTripAsync(CadDocument doc)
    {
        CadDxfResult? result = null;
        await WithExport(doc, async path => result = await new CadDxfStorage().ImportAsync(path));
        return result!;
    }

    private static async Task WithExport(CadDocument doc, Func<string, Task> check)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        try { await new CadDxfStorage().ExportAsync(doc, path, true); await check(path); }
        finally { File.Delete(path); }
    }

    private sealed record DxfRecord(string Type, List<(int Code, string Value)> Pairs)
    {
        public string Get(int code) => Pairs.FirstOrDefault(p => p.Code == code).Value ?? "";
        public double Number(int code) => double.Parse(Get(code), CultureInfo.InvariantCulture);
        public double[] Numbers(int code) => Pairs.Where(p => p.Code == code).Select(p => double.Parse(p.Value, CultureInfo.InvariantCulture)).ToArray();
    }

    private static List<DxfRecord> ReadRecords(string path)
    {
        var lines = File.ReadAllLines(path, Encoding.UTF8);
        var records = new List<DxfRecord>();
        DxfRecord? current = null;
        for (var i = 0; i + 1 < lines.Length; i += 2)
        {
            var code = int.Parse(lines[i].Trim(), CultureInfo.InvariantCulture);
            if (code == 0)
                records.Add(current = new(lines[i + 1], []));
            else
                current?.Pairs.Add((code, lines[i + 1]));
        }
        return records;
    }

    private static (int ExitCode, string Output) Run(string program, IEnumerable<string> arguments, int timeoutMilliseconds)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMilliseconds)) { process.Kill(true); return (-1, program + " timed out."); }
            return (process.ExitCode, stdout.Result + stderr.Result);
        }
        catch (Win32Exception ex) { return (-1, ex.Message); }
    }
}
