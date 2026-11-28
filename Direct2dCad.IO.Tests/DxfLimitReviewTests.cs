using System.Diagnostics;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Dxf;

namespace Direct2dCad.IO.Tests;

public sealed class DxfLimitReviewTests
{
    [Fact]
    [Trait("Category", "Scale")]
    public void DefaultLimitsExchangeADrawingAtTheNativeEntityLimit()
    {
        // The native format opens 1M entities; DXF used to stop at 500k objects, and importing that many needed
        // about 3 GB because the group pairs were copied per section and again per record.
        var entities = new CadDocumentLoadLimits().MaximumEntities;
        var document = CadDocument.Create("limit");
        for (var i = 0; i < entities; i++)
            document.AddLine(new CadPointD(i, 0), new CadPointD(i, 1));
        var path = Path.Combine(Path.GetTempPath(), $"d2cad-dxf-limit-{Guid.NewGuid():N}.dxf");
        try
        {
            var storage = new CadDxfStorage();
            storage.Export(document, path);
            document = null!;
            var before = GC.GetAllocatedBytesForCurrentThread();
            var watch = Stopwatch.StartNew();
            var result = storage.Import(path, CadUnit.Millimeter);
            watch.Stop();

            Assert.Equal(entities, result.Imported);
            Assert.Empty(result.Unsupported);
            // Import runs on this thread, so its allocations alone are counted (other tests run in parallel). Measured:
            // 2.4 GB after the change, 3.2 GB before (with three copies of every pair alive at once).
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated < 2_900L * 1024 * 1024, $"Import allocated {allocated / 1048576} MB in {watch.Elapsed}.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AFileThatChangesBetweenTheTwoReadsIsRejected()
    {
        // Import detects the encoding from the whole file, then streams it again; a different length means the
        // parse would not match what was checked.
        var path = Path.Combine(Path.GetTempPath(), $"d2cad-dxf-changed-{Guid.NewGuid():N}.dxf");
        var document = CadDocument.Create("changed");
        document.AddLine(new CadPointD(0, 0), new CadPointD(1, 0));
        try
        {
            new CadDxfStorage().Export(document, path);
            var original = File.ReadAllBytes(path);
            // The file grows after the encoding pass and before the parse opens it again.
            var changing = new CadDxfStorage { Limits = new CadDxfLimits(), AfterEncodingDetected = read => File.AppendAllText(read, "999\r\ncomment\r\n") };
            var error = Assert.Throws<InvalidDataException>(() => changing.Import(path, CadUnit.Millimeter));
            Assert.Contains("changed while it was being read", error.Message);
            File.WriteAllBytes(path, original);
            var storage = new CadDxfStorage { Limits = new CadDxfLimits() };
            Assert.Equal(1, storage.Import(path, CadUnit.Millimeter).Imported);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void DxfImportRejectsOversizedLineHandlesMinIntColorAndRejectsExponentialBlockDag()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "d2cad-dxf-p0-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var storage = new CadDxfStorage();

            // 1. Oversized single line (> 65536 chars) is rejected with InvalidDataException.
            var longLinePath = Path.Combine(tempDir, "long-line.dxf");
            File.WriteAllText(longLinePath, "0\nSECTION\n2\nENTITIES\n0\nTEXT\n1\n" + new string('A', 70000) + "\n0\nENDSEC\n0\nEOF\n");
            Assert.Throws<InvalidDataException>(() => storage.Import(longLinePath, CadUnit.Millimeter));

            // 2. Group 62 = int.MinValue must not throw OverflowException.
            var minColorPath = Path.Combine(tempDir, "min-color.dxf");
            File.WriteAllText(minColorPath,
                "0\nSECTION\n2\nENTITIES\n0\nLINE\n8\n0\n62\n-2147483648\n10\n0\n20\n0\n11\n10\n21\n0\n0\nENDSEC\n0\nEOF\n");
            var minColorResult = storage.Import(minColorPath, CadUnit.Millimeter);
            Assert.Equal(1, minColorResult.Imported);

            // 3. 22-level binary block DAG (2^22 > 1_000_000 expanded instances) is rejected.
            var dagPath = Path.Combine(tempDir, "dag.dxf");
            var sb = new System.Text.StringBuilder();
            sb.Append("0\nSECTION\n2\nBLOCKS\n");
            sb.Append("0\nBLOCK\n8\n0\n2\nB0\n10\n0\n20\n0\n0\nLINE\n8\n0\n10\n0\n20\n0\n11\n1\n21\n0\n0\nENDBLK\n");
            for (var level = 1; level <= 22; level++)
            {
                sb.Append($"0\nBLOCK\n8\n0\n2\nB{level}\n10\n0\n20\n0\n");
                sb.Append($"0\nINSERT\n8\n0\n2\nB{level - 1}\n10\n0\n20\n0\n");
                sb.Append($"0\nINSERT\n8\n0\n2\nB{level - 1}\n10\n1\n20\n0\n");
                sb.Append("0\nENDBLK\n");
            }
            sb.Append("0\nENDSEC\n0\nSECTION\n2\nENTITIES\n0\nINSERT\n8\n0\n2\nB22\n10\n0\n20\n0\n0\nENDSEC\n0\nEOF\n");
            File.WriteAllText(dagPath, sb.ToString());
            Assert.Throws<InvalidDataException>(() => storage.Import(dagPath, CadUnit.Millimeter));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
