using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Dxf;

namespace Direct2dCad.IO.Tests;

/// <summary>Import robustness, export coverage and R2004 structure found in the DXF review.</summary>
public sealed class DxfReviewTests(ITestOutputHelper output)
{
    private const string Line = "0\nLINE\n8\n0\n10\n0\n20\n0\n30\n0\n11\n1\n21\n1\n31\n0\n";

    [Fact]
    public async Task InvalidEntitiesAreSkippedAndReportedInsteadOfAbortingTheImport()
    {
        var entities =
            "0\nTEXT\n8\n0\n10\n0\n20\n0\n30\n0\n40\n0\n1\nA\n" +
            "0\nCIRCLE\n8\n0\n10\n0\n20\n0\n30\n0\n40\n0\n" +
            "0\nARC\n8\n0\n10\n0\n20\n0\n30\n0\n40\n0\n50\n0\n51\n90\n" +
            "0\nSPLINE\n8\n0\n70\n8\n71\n3\n72\n8\n73\n5\n74\n0\n40\n0\n10\n0\n20\n0\n30\n0\n" +
            "0\nINSERT\n8\n0\n2\nPART\n10\n0\n20\n0\n30\n0\n41\n0\n" +
            Line;
        var blocks = "0\nBLOCK\n8\n0\n2\nPART\n70\n0\n10\n0\n20\n0\n30\n0\n" + Line + "0\nENDBLK\n8\n0\n";

        var result = await ImportAsync(Dxf(entities, blocks));

        Assert.Equal(2, result.Imported); // The model-space LINE and the LINE inside PART.
        Assert.Equal(1, result.Unsupported["TEXT with zero or negative height"]);
        Assert.Equal(1, result.Unsupported["CIRCLE with zero or negative radius"]);
        Assert.Equal(1, result.Unsupported["ARC with zero or negative radius"]);
        Assert.Equal(1, result.Unsupported["Invalid SPLINE"]);
        Assert.Equal(1, result.Unsupported["Invalid INSERT"]);
        Assert.DoesNotContain(result.Document.Entities.Values, e => e is CadBlockReference);
    }

    [Fact]
    public async Task PaddedAndBlankLayerNamesAreNormalizedLikeCreateLayer()
    {
        var tables = "0\nLAYER\n2\nA\n70\n0\n62\n1\n6\nCONTINUOUS\n0\nLAYER\n2\n A\n70\n0\n62\n1\n6\nCONTINUOUS\n";
        var entities = Line.Replace("8\n0\n", "8\n A \n") + Line.Replace("8\n0\n", "8\n\n");

        var result = await ImportAsync(Dxf(entities, tables: tables));

        var layer = Assert.Single(result.Document.Layers.Values, l => l.Id != LayerId.Default);
        Assert.Equal("A", layer.Name);
        var lines = result.Document.Entities.Values.OfType<CadLine>().ToArray();
        Assert.Equal(2, lines.Length);
        Assert.Contains(lines, l => l.LayerId == layer.Id);
        Assert.Contains(lines, l => l.LayerId == LayerId.Default);
    }

    [Fact]
    public async Task MalformedNumbersFailWithTheGroupCodeAndLine()
    {
        // The current-culture style of "1,5" used to be read as 15 through a raw double.Parse.
        var text = Dxf("0\nLWPOLYLINE\n8\n0\n90\n2\n70\n0\n10\n1,5\n20\n0\n10\n10\n20\n0\n");
        var codeLine = Array.IndexOf(text.Split('\n'), "1,5"); // 1-based line of the group code before the value.

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(text));

        Assert.Contains("group 10", error.Message);
        Assert.Contains($"near line {codeLine}", error.Message);
        Assert.Contains("1,5", error.Message);
        await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(Dxf(
            "0\nSPLINE\n8\n0\n70\n8\n71\n1\n72\n4\n73\n2\n74\n0\n40\n0\n40\n0\n40\nx\n40\n1\n10\n0\n20\n0\n30\n0\n10\n1\n20\n0\n30\n0\n")));
    }

    [Fact]
    public async Task AnonymousBlocksAreImportedAndPaperSpaceLayoutsAreReported()
    {
        static string Block(string name, int flags, string items) =>
            $"0\nBLOCK\n8\n0\n2\n{name}\n70\n{flags}\n10\n0\n20\n0\n30\n0\n{items}0\nENDBLK\n8\n0\n";
        var blocks = Block("*Model_Space", 0, "") + Block("*Paper_Space", 0, "") +
            Block("*Paper_Space0", 0, Line + "0\nCIRCLE\n8\n0\n10\n0\n20\n0\n30\n0\n40\n2\n") + Block("*U3", 1, Line);
        var entities = "0\nINSERT\n8\n0\n2\n*U3\n10\n10\n20\n0\n30\n0\n" +
            Line.Replace("8\n0\n", "67\n1\n8\n0\n") +
            "0\nVIEWPORT\n67\n1\n8\n0\n10\n0\n20\n0\n30\n0\n40\n100\n41\n100\n69\n1\n";

        var result = await ImportAsync(Dxf(entities, blocks));

        var reference = Assert.Single(result.Document.Entities.Values.OfType<CadBlockReference>());
        Assert.Equal("*U3", result.Document.GetBlock(reference.DefinitionBlockId).Name);
        Assert.Single(result.Document.GetEntitiesInBlock(reference.DefinitionBlockId).OfType<CadLine>());
        Assert.Equal(3, result.Unsupported["Paper space layout content"]); // Two in *Paper_Space0, one in ENTITIES; the sheet viewport is not content.
        Assert.Single(result.Unsupported);
        Assert.Equal(2, result.Imported);
    }

    [Fact]
    public async Task EllipsesAndRectanglesRoundTripWithinTolerance()
    {
        var doc = CadDocument.Create("shapes");
        var ellipse = doc.AddEllipse(new(10, 20), 3, 8); ellipse.SetRotation(.4);
        var arc = doc.AddEllipseArc(new(-5, 5), 6, 2, .3, -1.1); arc.SetRotation(-.2);
        var sharp = doc.AddRectangle(CadRectD.FromLTRB(0, 0, 40, 20)); sharp.SetRotation(.3);
        var rounded = doc.AddRectangle(CadRectD.FromLTRB(50, 0, 90, 30), 5, 5); rounded.SetRotation(.7);
        var capsule = doc.AddRectangle(CadRectD.FromLTRB(100, 0, 120, 10), 5, 5);
        var elliptical = doc.AddRectangle(CadRectD.FromLTRB(0, 50, 40, 70), 6, 3);
        var rotatedElliptical = doc.AddRectangle(CadRectD.FromLTRB(60, 50, 100, 70), 6, 3); rotatedElliptical.SetRotation(-.25);
        var io = new CadDxfStorage();
        Assert.Empty(io.AnalyzeExport(doc));

        var loaded = (await RoundTripAsync(doc)).Document;

        var ellipseCopy = Assert.Single(loaded.Entities.Values.OfType<CadEllipse>());
        Assert.Equal(ellipse.Length, ellipseCopy.Length, 6);
        for (var t = 0d; t < Math.PI * 2; t += .37) AssertOnEllipse(ellipse.GetPointAtAngle(t), ellipseCopy.ToLocal, ellipseCopy.Center, ellipseCopy.RadiusX, ellipseCopy.RadiusY);
        var arcCopy = Assert.Single(loaded.Entities.Values.OfType<CadEllipseArc>());
        Assert.Equal(arc.Length, arcCopy.Length, 6);
        Assert.True(arc.StartPoint.NearEquals(arcCopy.StartPoint, 1e-9) && arc.EndPoint.NearEquals(arcCopy.EndPoint, 1e-9) ||
            arc.StartPoint.NearEquals(arcCopy.EndPoint, 1e-9) && arc.EndPoint.NearEquals(arcCopy.StartPoint, 1e-9));
        AssertOnEllipse(arc.GetPointAtAngle(arc.StartAngleRadians + arc.SweepAngleRadians / 2), arcCopy.ToLocal, arcCopy.Center, arcCopy.RadiusX, arcCopy.RadiusY);

        var polyline = Assert.Single(loaded.Entities.Values.OfType<CadPolyline>());
        Assert.True(polyline.Closed);
        var b = sharp.FrameBounds;
        Assert.Equal(new[] { new CadPointD(b.MinX, b.MinY), new(b.MaxX, b.MinY), new(b.MaxX, b.MaxY), new(b.MinX, b.MaxY) }.Select(sharp.GeometryTransform.TransformPoint), polyline.Points, new PointComparer());
        var paths = loaded.Entities.Values.OfType<CadCompositePath>().OrderBy(p => p.Bounds.MinX).ToArray();
        Assert.Equal(2, paths.Length);
        Assert.All(paths, p => Assert.True(p.Closed));
        Assert.Equal(rounded.Length, paths[0].Length, 6);
        Assert.Equal(capsule.Length, paths[1].Length, 6);
        Assert.True(capsule.Bounds.NearEquals(paths[1].Bounds, 1e-9));
        var splines = loaded.Entities.Values.OfType<CadSpline>().OrderBy(s => s.Bounds.MinX).ToArray();
        Assert.Equal(2, splines.Length);
        Assert.True(elliptical.Bounds.NearEquals(splines[0].Bounds, 1e-6));
        Assert.Equal(elliptical.Length, splines[0].Length, 3);
        Assert.Equal(rotatedElliptical.Length, splines[1].Length, 3);
    }

    [Fact]
    public void LossLabelsAreReadableAndDrawableEntitiesAreNotLosses()
    {
        var doc = CadDocument.Create("labels");
        doc.AddShapeText("A", default, 2.5);
        doc.AddEllipse(default, 2, 1); doc.AddEllipseArc(default, 2, 1, 0, 1); doc.AddRectangle(CadRectD.FromLTRB(0, 0, 1, 1));

        var losses = new CadDxfStorage().AnalyzeExport(doc);

        Assert.Equal(1, Assert.Single(losses, p => p.Key == "Shape text").Value);
        Assert.DoesNotContain(losses.Keys, key => key.StartsWith("Cad", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExportIsAStructurallyValidR2004File()
    {
        var doc = CadDocument.Create("structure");
        var thin = doc.CreateLayer("bad/name", CadColor.Red, new(.33));
        var block = doc.CreateBlockDefinition("PART", default); doc.MoveEntityToBlock(doc.AddLine(default, new(1, 0)).Id, block);
        var anonymous = doc.CreateBlockDefinition("*U7", default); doc.MoveEntityToBlock(doc.AddCircle(default, 1).Id, anonymous);
        doc.AddBlockReference(block, new(5, 5), thin); doc.AddBlockReference(anonymous, new(9, 9));
        doc.AddText("T", new(1, 1), 2.5); doc.AddEllipse(new(3, 3), 2, 1); doc.AddRectangle(CadRectD.FromLTRB(0, 0, 4, 2), 1, 1);
        doc.CreateLayout("Sheet 2");
        var losses = new CadDxfStorage().AnalyzeExport(doc);
        Assert.Equal(1, losses["Line weight rounded to a standard DXF value"]);
        Assert.Equal(1, losses["Layer or block name changed to a valid DXF name"]);

        await WithExport(doc, async path =>
        {
            var pairs = ReadPairs(path);
            var sections = Sections(pairs);
            Assert.Equal(["HEADER", "CLASSES", "TABLES", "BLOCKS", "ENTITIES", "OBJECTS"], sections.Keys);
            var handseed = Convert.ToInt64(HeaderValue(sections["HEADER"], "$HANDSEED"), 16);
            var handles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (_, records) in sections.Where(s => s.Key != "HEADER"))
                foreach (var record in Records(records))
                    foreach (var handle in record.Values.Where(p => p.Code is 5 or 105).Select(p => p.Value))
                    {
                        Assert.True(handles.TryAdd(handle, record.Type), $"Duplicate handle {handle}.");
                        Assert.True(Convert.ToInt64(handle, 16) < handseed, $"Handle {handle} is not below $HANDSEED.");
                    }
            var all = sections.Where(s => s.Key != "HEADER").SelectMany(s => Records(s.Value)).ToArray();
            foreach (var record in all)
                foreach (var pointer in record.Values.Where(p => p.Code is 330 or 340 or 350 or 360 && p.Value != "0"))
                    Assert.True(handles.ContainsKey(pointer.Value), $"{record.Type} points at missing handle {pointer.Value} (group {pointer.Code}).");

            var tables = Records(sections["TABLES"]).ToArray();
            var tableNames = tables.Where(r => r.Type == "TABLE").Select(r => r.Get(2)).ToArray();
            Assert.Equal(["VPORT", "LTYPE", "LAYER", "STYLE", "VIEW", "UCS", "APPID", "DIMSTYLE", "BLOCK_RECORD"], tableNames);
            Assert.Contains(tables, r => r.Type == "VPORT" && r.Get(2) == "*Active");
            Assert.Contains(tables, r => r.Type == "APPID" && r.Get(2) == "ACAD");
            Assert.Contains(tables, r => r.Type == "DIMSTYLE" && r.Get(2) == "Standard");
            var lineTypes = tables.Where(r => r.Type == "LTYPE").Select(r => r.Get(2)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Superset(new HashSet<string>(["ByBlock", "ByLayer", "Continuous"], StringComparer.OrdinalIgnoreCase), lineTypes);
            var layers = tables.Where(r => r.Type == "LAYER").Select(r => r.Get(2)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains("0", layers); Assert.Contains("bad_name", layers);
            var blockRecords = tables.Where(r => r.Type == "BLOCK_RECORD").ToArray();
            Assert.Contains(blockRecords, r => r.Get(2) == "*U7");

            var objects = Records(sections["OBJECTS"]).ToArray();
            var root = objects[0];
            Assert.Equal("DICTIONARY", root.Type); Assert.Equal("0", root.Get(330));
            Assert.Contains(root.Values, p => p.Code == 3 && p.Value == "ACAD_GROUP");
            Assert.Contains(root.Values, p => p.Code == 3 && p.Value == "ACAD_LAYOUT");
            var spaces = blockRecords.Where(r => r.Get(2).StartsWith("*Model_Space", StringComparison.OrdinalIgnoreCase) || r.Get(2).StartsWith("*Paper_Space", StringComparison.OrdinalIgnoreCase)).ToArray();
            Assert.Equal(3, spaces.Length); // Model, the default layout and "Sheet 2".
            foreach (var space in spaces)
            {
                var layout = Assert.Single(objects, o => o.Type == "LAYOUT" && o.Get(5) == space.Get(340));
                Assert.Equal(space.Get(5), layout.Values.Last(p => p.Code == 330).Value);
            }
            Assert.Contains(objects, o => o.Type == "LAYOUT" && o.Values.Any(p => p.Code == 1 && p.Value == "Sheet 2"));

            int[] valid = [-3, -2, -1, 0, 5, 9, 13, 15, 18, 20, 25, 30, 35, 40, 50, 53, 60, 70, 80, 90, 100, 106, 120, 140, 158, 200, 211];
            Assert.All(all.SelectMany(r => r.Values).Where(p => p.Code == 370), p => Assert.Contains(int.Parse(p.Value, CultureInfo.InvariantCulture), valid));
            Assert.Contains(tables, r => r.Type == "LAYER" && r.Get(2) == "bad_name" && r.Get(370) == "35");
            var used = Records(sections["ENTITIES"]).Concat(Records(sections["BLOCKS"])).ToArray();
            Assert.All(used.Where(r => r.Get(6).Length > 0), r => Assert.Contains(r.Get(6), lineTypes));
            Assert.All(used.Where(r => r.Get(8).Length > 0), r => Assert.Contains(r.Get(8), layers));
            Assert.DoesNotContain(File.ReadAllLines(path), line => line.Contains("NaN", StringComparison.Ordinal));

            var reloaded = await new CadDxfStorage().ImportAsync(path);
            var anonymousCopy = reloaded.Document.Entities.Values.OfType<CadBlockReference>().Single(r => reloaded.Document.GetBlock(r.DefinitionBlockId).Name == "*U7");
            Assert.Single(reloaded.Document.GetEntitiesInBlock(anonymousCopy.DefinitionBlockId).OfType<CadCircle>());
        });
    }

    /// <summary>Runs ezdxf's auditor when Python and ezdxf are installed (or DIRECT2DCAD_PYTHON names an interpreter that has it).</summary>
    [Fact]
    public async Task EzdxfAuditAcceptsTheExportWhenEzdxfIsAvailable()
    {
        var python = Environment.GetEnvironmentVariable("DIRECT2DCAD_PYTHON") ?? "python";
        if (Run(python, ["-c", "import ezdxf"], 60_000).ExitCode != 0) { output.WriteLine("Python with ezdxf is not available; the audit was not run."); return; }
        await WithExport(SampleDrawing(), path =>
        {
            const string script = "import sys, ezdxf\ndoc = ezdxf.readfile(sys.argv[1])\nauditor = doc.audit()\n" +
                "for e in auditor.errors: print('error:', e.message)\nfor f in auditor.fixes: print('fix:', f.message)\nsys.exit(1 if auditor.has_errors else 0)\n";
            var (exitCode, text) = Run(python, ["-c", script, path], 120_000);
            output.WriteLine(text);
            Assert.True(exitCode == 0, text);
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Opens the export with AutoCAD's headless core console when DIRECT2DCAD_ACCORECONSOLE names accoreconsole.exe.
    /// DXFIN discards the whole drawing on any structural error, so loading every entity is the pass condition.
    /// It is opt-in because the console takes several seconds to start.
    /// </summary>
    [Fact]
    public async Task AutoCadLoadsTheExportWhenItsCoreConsoleIsConfigured()
    {
        var console = Environment.GetEnvironmentVariable("DIRECT2DCAD_ACCORECONSOLE");
        if (string.IsNullOrEmpty(console) || !File.Exists(console)) { output.WriteLine("DIRECT2DCAD_ACCORECONSOLE is not set; AutoCAD was not run."); return; }
        var doc = SampleDrawing();
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()); Directory.CreateDirectory(directory);
        try
        {
            var dxf = Path.Combine(directory, "sample.dxf"); var marker = Path.Combine(directory, "count.txt").Replace('\\', '/');
            await new CadDxfStorage().ExportAsync(doc, dxf, true);
            var script = Path.Combine(directory, "load.scr");
            await File.WriteAllTextAsync(script, $"_.FILEDIA\r\n0\r\n_.DXFIN\r\n\"{dxf}\"\r\n" +
                $"(progn (setq f (open \"{marker}\" \"w\")) (write-line (itoa (if (ssget \"_X\") (sslength (ssget \"_X\")) 0)) f) (close f) (princ))\r\n_.QUIT\r\n_Y\r\n");
            var (_, text) = Run(console, ["/s", script], 180_000);
            Assert.True(File.Exists(marker), text);
            Assert.Equal(doc.GetEntitiesInBlock(BlockId.ModelSpace).Count(), int.Parse(File.ReadAllText(marker).Trim(), CultureInfo.InvariantCulture));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    [Trait("Category", "Scale")]
    public async Task ALargeGeneratedDrawingRoundTripsWithinTheDefaultLimits()
    {
        // 200k lines need 3.2M groups; the old 3M group default rejected the export of a drawing far below the entity limit.
        var doc = CadDocument.Create("large");
        for (var i = 0; i < 200_000; i++) doc.AddLine(new(i, 0), new(i, 1));
        for (var i = 0; i < 10_000; i++) doc.AddRectangle(CadRectD.FromLTRB(i, 10, i + .5, 11));

        var result = await RoundTripAsync(doc);

        Assert.Equal(210_000, result.Imported);
        Assert.Equal(10_000, result.Document.Entities.Values.OfType<CadPolyline>().Count(p => p.Closed && p.Points.Count == 4));
    }

    [Fact]
    public async Task NonFiniteCoordinatesFailTheExportAndNameTheEntity()
    {
        var doc = CadDocument.Create("nan");
        doc.AddLine(default, new(1, 1));
        var bad = doc.AddLine(new(double.NaN, 0), new(1, 1));
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()); Directory.CreateDirectory(directory);
        try
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => new CadDxfStorage().ExportAsync(doc, Path.Combine(directory, "nan.dxf"), true));
            Assert.Contains($"line with id {bad.Id.Value}", error.Message);
            Assert.Contains("non-finite", error.Message);
            Assert.Empty(Directory.GetFiles(directory));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task UnitScaledCoordinateOverflowIsSkippedForEntitiesAndRejectedForBlocks()
    {
        // $INSUNITS=6 (meters) scales coordinates by 1000x into millimeters; 1e307 * 1000 overflows to Infinity.
        var overflowLine = "0\nLINE\n8\n0\n10\n1e307\n20\n0\n30\n0\n11\n1\n21\n1\n31\n0\n";
        var meterDxf = Dxf(overflowLine + Line).Replace("$INSUNITS\n70\n4\n", "$INSUNITS\n70\n6\n");
        var result = await ImportAsync(meterDxf);
        Assert.Equal(1, result.Imported);
        Assert.Single(result.Document.Entities.Values.OfType<CadLine>());

        var overflowBlock = "0\nBLOCK\n8\n0\n2\nOVERFLOW\n70\n0\n10\n1e307\n20\n0\n30\n0\n" + Line + "0\nENDBLK\n8\n0\n";
        var blockDxf = Dxf(Line, overflowBlock).Replace("$INSUNITS\n70\n4\n", "$INSUNITS\n70\n6\n");
        await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(blockDxf));
    }

    [Fact]
    public async Task CompositePathWithFullCircleArcRoundTripsViaDxf()
    {
        var doc = CadDocument.Create("full-arc-path");
        var path = doc.AddCompositePath(
            new CadPointD(5, 0),
            [new CadCompositeArcSegment(CadPointD.Origin, Math.PI * 2)],
            closed: true);

        var loaded = (await RoundTripAsync(doc)).Document;
        var copy = Assert.Single(loaded.Entities.Values.OfType<CadCompositePath>());
        Assert.True(copy.Closed);
        Assert.Equal(path.Length, copy.Length, 6);
        Assert.True(path.Bounds.NearEquals(copy.Bounds, 1e-6));
    }

    [Fact]
    public async Task ACleanupFailureDoesNotHideWhyTheExportFailed()
    {
        // A watcher marks the temporary file read-only (attribute writes are not blocked by FileShare.None) and then cancels,
        // so the export fails while its cleanup cannot delete the file. The cancellation must be what surfaces.
        var doc = CadDocument.Create("cleanup");
        for (var i = 0; i < 200_000; i++) doc.AddLine(new(i, 0), new(i, 1));
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()); Directory.CreateDirectory(directory);
        using var cancel = new CancellationTokenSource();
        Exception? watcherError = null; string? temp = null;
        using var watcher = new FileSystemWatcher(directory, "*.tmp");
        watcher.Created += (_, e) =>
        {
            try { temp = e.FullPath; File.SetAttributes(e.FullPath, FileAttributes.ReadOnly); }
            catch (Exception ex) { watcherError = ex; }
            finally { cancel.Cancel(); }
        };
        watcher.EnableRaisingEvents = true;
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new CadDxfStorage().ExportAsync(doc, Path.Combine(directory, "out.dxf"), true, null, cancel.Token));
            Assert.Null(watcherError);
            Assert.NotNull(temp);
            Assert.True(File.Exists(temp), "The read-only temporary file should have survived the failed cleanup.");
        }
        finally
        {
            watcher.EnableRaisingEvents = false;
            foreach (var file in Directory.GetFiles(directory)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(directory, true);
        }
    }

    private static void AssertOnEllipse(CadPointD point, Func<CadPointD, CadPointD> toLocal, CadPointD center, double rx, double ry)
    {
        var local = toLocal(point);
        var value = Math.Pow((local.X - center.X) / rx, 2) + Math.Pow((local.Y - center.Y) / ry, 2);
        Assert.True(Math.Abs(value - 1) < 1e-9, $"{point} is off the imported ellipse ({value}).");
    }

    private sealed class PointComparer : IEqualityComparer<CadPointD>
    {
        public bool Equals(CadPointD a, CadPointD b) => a.NearEquals(b, 1e-9);
        public int GetHashCode(CadPointD point) => 0;
    }

    private sealed record DxfRecord(string Type, List<(int Code, string Value)> Values)
    {
        public string Get(int code) => Values.FirstOrDefault(p => p.Code == code).Value ?? "";
    }

    private static List<(int Code, string Value)> ReadPairs(string path)
    {
        var lines = File.ReadAllLines(path);
        Assert.True(lines.Length % 2 == 0);
        return Enumerable.Range(0, lines.Length / 2).Select(i => (int.Parse(lines[2 * i].Trim(), CultureInfo.InvariantCulture), lines[2 * i + 1])).ToList();
    }

    private static Dictionary<string, List<(int Code, string Value)>> Sections(List<(int Code, string Value)> pairs)
    {
        var result = new Dictionary<string, List<(int, string)>>();
        for (var i = 0; i < pairs.Count; i++)
        {
            if (pairs[i] is not (0, "SECTION")) continue;
            var name = pairs[++i].Value; var contents = new List<(int, string)>();
            while (pairs[++i] is not (0, "ENDSEC")) contents.Add(pairs[i]);
            result.Add(name, contents);
        }
        return result;
    }

    private static IEnumerable<DxfRecord> Records(List<(int Code, string Value)> pairs)
    {
        DxfRecord? current = null;
        foreach (var pair in pairs)
        {
            if (pair.Code == 0) { if (current is not null) yield return current; current = new(pair.Value, []); }
            else current?.Values.Add(pair);
        }
        if (current is not null) yield return current;
    }

    private static string HeaderValue(List<(int Code, string Value)> header, string name) =>
        header[header.FindIndex(p => p.Code == 9 && p.Value == name) + 1].Value;

    private static CadDocument SampleDrawing()
    {
        var doc = CadDocument.Create("audit");
        var layer = doc.CreateLayer("Outline", CadColor.Red, new(.33));
        doc.AddLine(default, new(10, 0), layer); doc.AddArc(default, 5, 0, 1); doc.AddCircle(new(3, 3), 2); doc.AddPolyline([new(0, 0), new(5, 5), new(9, 1)], true);
        doc.AddEllipse(new(20, 0), 4, 2); doc.AddEllipseArc(new(30, 0), 4, 2, 0, 2); doc.AddRectangle(CadRectD.FromLTRB(40, 0, 50, 5), 1, 1); doc.AddRectangle(CadRectD.FromLTRB(60, 0, 70, 5), 2, 1);
        doc.AddText("Audit", new(0, 20), 2.5);
        var block = doc.CreateBlockDefinition("PART", default); doc.MoveEntityToBlock(doc.AddLine(default, new(1, 1)).Id, block); doc.AddBlockReference(block, new(5, 30));
        doc.CreateLayout("Sheet 2");
        return doc;
    }

    private static (int ExitCode, string Output) Run(string program, IEnumerable<string> arguments, int timeoutMilliseconds)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMilliseconds)) { process.Kill(true); return (-1, program + " timed out."); }
            return (process.ExitCode, stdout.Result + stderr.Result);
        }
        catch (Win32Exception ex) { return (-1, ex.Message); }
    }

    private static string Dxf(string entities, string blocks = "", string tables = "") =>
        "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1018\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n" +
        (tables.Length > 0 ? $"0\nSECTION\n2\nTABLES\n0\nTABLE\n2\nLAYER\n70\n1\n{tables}0\nENDTAB\n0\nENDSEC\n" : "") +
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
}
