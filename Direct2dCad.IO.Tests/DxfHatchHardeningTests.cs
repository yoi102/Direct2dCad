using Direct2dCad.Db.Data.Entities;
using Direct2dCad.IO.Dxf;

namespace Direct2dCad.IO.Tests;

/// <summary>Malformed HATCH values from an untrusted DXF must not hang the import or reserve memory for absent data.</summary>
public sealed class DxfHatchHardeningTests
{
    private const string Line = "0\nLINE\n8\n0\n10\n0\n20\n0\n30\n0\n11\n10\n21\n0\n31\n0\n";

    [Fact]
    public async Task ArcAndEllipseEdgesWithHugeAnglesFinishTheImport()
    {
        // -1e20 + 360 == -1e20: wrapping the sweep by adding 360 in a loop never ended, and the loop ignored cancellation.
        static string Hatch(string edge) =>
            "0\nHATCH\n8\n0\n10\n0\n20\n0\n30\n0\n210\n0\n220\n0\n230\n1\n2\nSOLID\n70\n1\n71\n0\n91\n1\n92\n0\n93\n1\n" +
            edge + "97\n0\n75\n0\n76\n1\n98\n0\n";
        var arc = Hatch("72\n2\n10\n0\n20\n0\n40\n5\n50\n1e20\n51\n90\n73\n1\n");
        var ellipse = Hatch("72\n3\n10\n0\n20\n0\n11\n10\n21\n0\n40\n0.5\n50\n1e20\n51\n90\n73\n1\n");
        var clockwise = Hatch("72\n2\n10\n0\n20\n0\n40\n5\n50\n0\n51\n-1e20\n73\n0\n");

        var path = Write(Wrap(arc + ellipse + clockwise + Line));
        try
        {
            var result = await Task.Run(() => new CadDxfStorage().Import(path)).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Single(result.Document.Entities.Values.OfType<CadLine>());
            // Each hatch is imported or reported ("HATCH" or "Invalid HATCH" when its boundary does not close).
            var reportedHatches = result.Unsupported.Where(p => p.Key.EndsWith("HATCH", StringComparison.Ordinal)).Sum(p => p.Value);
            Assert.Equal(4, result.Imported + reportedHatches);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void BoundaryCountsDoNotReserveMemoryForEntriesTheFileDoesNotContain()
    {
        // A 93 vertex count of 20M asked for a 480 MB list and a 91 loop count of 20M for 160 MB before reading
        // anything; 2e9 in a 150-byte file asked for about 48 GB.
        const string square = "10\n0\n20\n0\n10\n10\n20\n0\n10\n10\n20\n5\n10\n0\n20\n5\n";
        var manyVertices =
            "0\nHATCH\n8\n0\n10\n0\n20\n0\n30\n0\n210\n0\n220\n0\n230\n1\n2\nSOLID\n70\n1\n71\n0\n91\n1\n92\n2\n72\n0\n73\n1\n93\n20000000\n" +
            square + "97\n0\n75\n0\n76\n1\n98\n0\n";
        var manyLoops =
            "0\nHATCH\n8\n0\n10\n0\n20\n0\n30\n0\n210\n0\n220\n0\n230\n1\n2\nSOLID\n70\n1\n71\n0\n91\n20000000\n92\n2\n72\n0\n73\n1\n93\n4\n" +
            square + "97\n0\n75\n0\n76\n1\n98\n0\n";
        var path = Write(Wrap(manyVertices + manyLoops));
        try
        {
            // Import runs on the calling thread, so this counts only its own allocations.
            var before = GC.GetAllocatedBytesForCurrentThread();
            var result = new CadDxfStorage().Import(path);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(allocated < 64L * 1024 * 1024, $"The import allocated {allocated / (1024 * 1024)} MB.");
            var region = Assert.Single(result.Document.Entities.Values.OfType<CadRegion>());
            Assert.Equal(50.0, region.Area, 6);
            Assert.Equal(1, result.Unsupported["HATCH"]); // the 20M-loop hatch names loops it does not have
        }
        finally { File.Delete(path); }
    }

    private static string Wrap(string entities) =>
        "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1018\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n" +
        $"0\nSECTION\n2\nENTITIES\n{entities}0\nENDSEC\n0\nEOF\n";

    private static string Write(string dxf)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        File.WriteAllText(path, dxf);
        return path;
    }
}
