using System.Diagnostics;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.FileFormat.Common;
using Direct2dCad.IO.FileFormat.Container;
using Direct2dCad.IO.FileFormat.Sections;
using MessagePack;
using MessagePack.Resolvers;
using Xunit.Abstractions;

namespace Direct2dCad.IO.Tests;

public sealed class StorageReviewTests(ITestOutputHelper output) : IDisposable
{
    private const int HeaderLength = 25;
    private const int EntryLength = 19;
    private static readonly MessagePackSerializerOptions Lz4 = MessagePackSerializerOptions.Standard
        .WithResolver(CompositeResolver.Create(CadStorageResolver.Instance, BuiltinResolver.Instance))
        .WithCompression(MessagePackCompression.Lz4BlockArray);
    private readonly string _directory = Directory.CreateTempSubdirectory("Direct2dCad-review-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }

    private string NewPath(string name = "drawing.d2cad") => Path.Combine(_directory, name);

    // 1. Durability -----------------------------------------------------------------------------------------

    // FlushToDisk cannot be observed on the disk itself, so the storage reports its save steps to an
    // AsyncLocal observer. The test asserts that every save path flushes to disk before it commits.
    [Fact]
    public async Task EverySavePathFlushesToDiskBeforeCommitting()
    {
        var storage = new CadDocumentStorage();
        var document = CadDocument.Create("Durable");
        document.AddLine(new(0, 0), new(1, 1));
        var steps = new List<CadDocumentStorage.SaveStep>();
        CadDocumentStorage.SaveStepObserver.Value = step => { lock (steps) steps.Add(step); };
        try
        {
            CadDocumentStorage.SaveStep[] expected = [CadDocumentStorage.SaveStep.FlushedToDisk, CadDocumentStorage.SaveStep.Committing];
            await storage.SaveAsync(document, NewPath());
            Assert.Equal(expected, steps);
            steps.Clear();
            await storage.SaveAsync(document, NewPath("recovery.d2cad"), new CadSnapshotCaptureOptions(() => true, _ => ValueTask.CompletedTask));
            Assert.Equal(expected, steps);
            steps.Clear();
            storage.Save(document, NewPath());
            Assert.Equal(expected, steps);
        }
        finally { CadDocumentStorage.SaveStepObserver.Value = null; }
    }

    // 2. Limits are consistent between save and load ----------------------------------------------------------

    [Fact]
    public async Task DrawingAtTheEntityLimitRoundTripsThroughFileAndSnapshot()
    {
        var limits = new CadDocumentLoadLimits();
        var document = CadDocument.Create("Large");
        for (var i = 0; i < limits.MaximumEntities; i++)
            document.AddLine(new(i, 0), new(i, 1));
        var storage = new CadDocumentStorage();
        var path = NewPath();
        var watch = Stopwatch.StartNew();
        await storage.SaveAsync(document, path);
        output.WriteLine($"save {watch.Elapsed}");
        var loaded = await storage.LoadAsync(path);
        output.WriteLine($"load {watch.Elapsed}");
        Assert.Equal(limits.MaximumEntities, loaded.Entities.Count);
        var snapshot = await storage.CreateIndependentSnapshotAsync(document, new(() => true, _ => ValueTask.CompletedTask));
        output.WriteLine($"snapshot {watch.Elapsed}");
        Assert.Equal(limits.MaximumEntities, snapshot.Entities.Count);
    }

    public static TheoryData<string> EntityKinds => new(EntityFactories.Keys);

    // The default value and byte budgets must admit MaximumEntities of any fixed-size entity in one section, so the
    // limits do not contradict each other. Measured on the real serializer, so a format change that makes entities
    // heavier fails here. Splines and long polylines cost per point; the save-time check covers those instead.
    [Theory]
    [MemberData(nameof(EntityKinds))]
    public void DefaultBudgetsAdmitMaximumEntitiesOfEveryKind(string kind)
    {
        const int count = 256;
        var empty = Measure(CadDocument.Create("Empty"));
        var document = CadDocument.Create(kind);
        for (var i = 0; i < count; i++) EntityFactories[kind](document, i);
        var full = Measure(document);
        var values = (double)(full.Values - empty.Values) / count;
        var bytes = (double)(full.Bytes - empty.Bytes) / count;
        output.WriteLine($"{kind}: {values} values, {bytes} bytes per entity");
        var limits = new CadDocumentLoadLimits();
        Assert.True(values * limits.MaximumEntities <= limits.MaximumValues, $"{kind} needs {values} values per entity.");
        Assert.True(bytes * limits.MaximumEntities <= Math.Min(limits.MaximumSectionBytes, limits.MaximumDecodedBytes), $"{kind} needs {bytes} bytes per entity.");
    }

    private static readonly Dictionary<string, Action<CadDocument, int>> EntityFactories = new()
    {
        ["Line"] = (d, i) => d.AddLine(new(i, 0.5), new(i + 0.25, 1.5)),
        ["Circle"] = (d, i) => d.AddCircle(new(i, 0.5), 1.5),
        ["Arc"] = (d, i) => d.AddArc(new(i, 0.5), 1.5, 0.25, 1.25),
        ["Ellipse"] = (d, i) => d.AddEllipse(new(i, 0.5), 2.5, 1.5),
        ["EllipseArc"] = (d, i) => d.AddEllipseArc(new(i, 0.5), 2.5, 1.5, 0.25, 1.25),
        ["Rectangle"] = (d, i) => d.AddRectangle(CadRectD.FromXYWH(i, 0.5, 2.5, 1.5), 0.25, 0.25),
        ["Polyline"] = (d, i) => d.AddPolyline([new(i, 0.5), new(i + 0.5, 1.5), new(i + 1.5, 0.25)], isClosed: true),
        ["Text"] = (d, i) => d.AddText("Text", new(i, 0.5), 2.5, rotationRadians: 0.25).SetLocalBounds(CadRectD.FromLTRB(0, -0.5, 10.5, 2.5)),
        ["ShapeText"] = (d, i) => d.AddShapeText("Text", new(i, 0.5), 2.5, rotationRadians: 0.25),
        ["BlockReference"] = (d, i) =>
        {
            if (!d.Blocks.Values.Any(b => b.Name == "Part")) d.CreateBlockDefinition("Part", new(0.5, 0.5));
            d.AddBlockReference(d.Blocks.Values.Single(b => b.Name == "Part").Id, new(i, 0.5), rotationRadians: 0.25, scaleX: 1.5, scaleY: 1.5);
        },
        ["Dimension"] = (d, i) => d.AddDimension(new(CadDimensionKind.Aligned, [new(new(i, 0.5), null), new(new(i + 10.5, 0.5), null)],
            new(i + 5.5, 4.5), CadDimensionStyles.Get("Fine"), 1, null)),
    };

    private static (long Values, long Bytes) Measure(CadDocument document)
    {
        var path = Path.Combine(Path.GetTempPath(), $"Direct2dCad-measure-{Guid.NewGuid():N}.d2cad");
        try
        {
            var storage = new CadDocumentStorage();
            storage.Save(document, path);
            var budget = new CadDocumentLoadLimits.DecodeBudget(storage.LoadLimits, CancellationToken.None);
            var bytes = File.ReadAllBytes(path);
            foreach (var entry in storage.ReadSectionTable(path))
                budget.Validate(bytes.AsSpan((int)entry.PayloadOffset, entry.PayloadLength).ToArray(), Lz4);
            return (budget.Values, budget.DecodedBytes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SaveRefusesAFileTheSameLimitsWouldNotReopen()
    {
        var document = CadDocument.Create("Scaled");
        for (var i = 0; i < 100; i++) document.AddLine(new(i, 0), new(i, 1));
        var path = NewPath();
        await File.WriteAllBytesAsync(path, "previous"u8.ToArray());
        var cases = new (CadDocumentLoadLimits Limits, string Name)[]
        {
            (new() { MaximumValues = 2_000 }, nameof(CadDocumentLoadLimits.MaximumValues)),
            (new() { MaximumEntities = 99 }, nameof(CadDocumentLoadLimits.MaximumEntities)),
            (new() { MaximumCollectionItems = 99 }, nameof(CadDocumentLoadLimits.MaximumCollectionItems)),
            (new() { MaximumDecodedBytes = 1_000 }, nameof(CadDocumentLoadLimits.MaximumDecodedBytes)),
            (new() { MaximumFileBytes = 1_000 }, nameof(CadDocumentLoadLimits.MaximumFileBytes)),
            (new() { MaximumSectionBytes = 1_000 }, nameof(CadDocumentLoadLimits.MaximumSectionBytes)),
        };
        foreach (var (limits, name) in cases)
        {
            var storage = new CadDocumentStorage { LoadLimits = limits };
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => storage.SaveAsync(document, path));
            Assert.Contains(name, error.Message);
            Assert.IsType<InvalidDataException>(error.InnerException);
            Assert.Contains(name, Assert.Throws<InvalidOperationException>(() => storage.Save(document, path)).Message);
            Assert.Equal("previous"u8.ToArray(), await File.ReadAllBytesAsync(path));
            Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
        }

        // Just inside the same limits the file saves and reopens.
        var exact = new CadDocumentStorage { LoadLimits = new() { MaximumEntities = 100, MaximumCollectionItems = 100 } };
        await exact.SaveAsync(document, path);
        Assert.Equal(100, (await exact.LoadAsync(path)).Entities.Count);

        // A section that compresses below MaximumSectionBytes but expands beyond it is named on save and on load.
        var compressible = CadDocument.Create("Compressible");
        compressible.AddText(new string('x', 50_000), new(0, 0), 2);
        var tight = new CadDocumentStorage { LoadLimits = new() { MaximumSectionBytes = 2_000 } };
        Assert.Contains("once decompressed", Assert.Throws<InvalidOperationException>(() => tight.Save(compressible, path)).Message);
        new CadDocumentStorage().Save(compressible, path);
        Assert.Contains("MaximumSectionBytes", (await Assert.ThrowsAsync<InvalidDataException>(() => tight.LoadAsync(path))).Message);
    }

    [Fact]
    public void SaveRefusesStringImageAndEmbeddedContentTheLoaderWouldReject()
    {
        var document = CadDocument.Create("Content");
        document.AddText(new string('x', 200), new(0, 0), 2);
        document.AddImage(CadRectD.FromXYWH(0, 0, 10, 10), 4, 4, 16, new byte[64]);
        var path = NewPath();
        foreach (var (limits, name) in new (CadDocumentLoadLimits, string)[]
                 {
                     (new() { MaximumStringBytes = 100 }, nameof(CadDocumentLoadLimits.MaximumStringBytes)),
                     (new() { MaximumEmbeddedBytes = 32 }, nameof(CadDocumentLoadLimits.MaximumEmbeddedBytes)),
                     (new() { MaximumImagePixels = 15 }, "Embedded image"),
                 })
            Assert.Contains(name, Assert.Throws<InvalidOperationException>(() => new CadDocumentStorage { LoadLimits = limits }.Save(document, path)).Message);
        Assert.False(File.Exists(path));
    }

    // 3. Budget errors surface their cause --------------------------------------------------------------------

    [Fact]
    public async Task ValueBudgetErrorSurfacesFromLoadAndLoadAsync()
    {
        var document = CadDocument.Create("Budget");
        for (var i = 0; i < 100; i++) document.AddLine(new(i, 0), new(i, 1));
        var path = NewPath();
        new CadDocumentStorage().Save(document, path);
        var tight = new CadDocumentStorage { LoadLimits = new() { MaximumValues = 2_000 } };
        var sync = Assert.Throws<InvalidDataException>(() => tight.Load(path));
        var async = await Assert.ThrowsAsync<InvalidDataException>(() => tight.LoadAsync(path));
        Assert.Equal("The drawing exceeds the load limit MaximumValues: it has more than 2000 stored values.", sync.Message);
        Assert.Equal(sync.Message, async.Message);
        Assert.Equal(sync.Message, Assert.Throws<InvalidDataException>(() => tight.ReadSection<CadLinesSection>(path, CadSectionKind.Lines)).Message);
    }

    // 4. Non-finite values ------------------------------------------------------------------------------------

    public static TheoryData<string> NonFiniteCases => new(["Line", "Circle", "Polyline", "Text", "Image", "Region"]);

    [Theory]
    [MemberData(nameof(NonFiniteCases))]
    public async Task NonFiniteGeometryIsRejectedNamingEntityAndField(string kind)
    {
        var document = CadDocument.Create("NaN");
        var nan = new CadPointData(double.NaN, 0);
        long id;
        var path = NewPath();
        switch (kind)
        {
            case "Line":
                id = document.AddLine(new(0, 0), new(1, 1)).Id.Value;
                new CadDocumentStorage().Save(document, path);
                RewriteSection<CadLinesSection>(path, CadSectionKind.Lines, s => s.Lines[0].End = nan);
                await AssertRejected(path, $"Line {id} has a non-finite end point");
                break;
            case "Circle":
                id = document.AddCircle(new(0, 0), 1).Id.Value;
                new CadDocumentStorage().Save(document, path);
                RewriteSection<CadCirclesSection>(path, CadSectionKind.Circles, s => s.Circles[0].Center = new(0, double.PositiveInfinity));
                await AssertRejected(path, $"Circle {id} has a non-finite center");
                break;
            case "Polyline":
                id = document.AddPolyline([new(0, 0), new(1, 1), new(2, 0)], isClosed: false).Id.Value;
                new CadDocumentStorage().Save(document, path);
                RewriteSection<CadPolylinesSection>(path, CadSectionKind.Polylines, s => s.Polylines[0].Points[2] = nan);
                await AssertRejected(path, $"Polyline {id} has a non-finite point 2");
                break;
            case "Text":
                id = document.AddText("T", new(0, 0), 1).Id.Value;
                new CadDocumentStorage().Save(document, path);
                RewriteSection<CadTextsSection>(path, CadSectionKind.Texts, s => s.Texts[0].Position = nan);
                await AssertRejected(path, $"Text {id} has a non-finite position");
                break;
            case "Region":
                id = document.AddRegion([new([CadPlanarPrimitive.Line(new(0, 0), new(1, 0)), CadPlanarPrimitive.Line(new(1, 0), new(1, 1)),
                    CadPlanarPrimitive.Line(new(1, 1), new(0, 0))])]).Id.Value;
                new CadDocumentStorage().Save(document, path);
                RewriteSection<CadRegionsSection>(path, CadSectionKind.Regions, s => s.Regions[0].Contours[0][1].End = nan);
                await AssertRejected(path, $"Region {id} has a non-finite boundary edge");
                break;
            default:
                id = document.AddImage(CadRectD.FromXYWH(0, 0, 1, 1), 1, 1, 4, new byte[4]).Id.Value;
                new CadDocumentStorage().Save(document, path);
                RewriteSection<CadImagesSection>(path, CadSectionKind.Images, s => s.Images[0].Max = new(double.NegativeInfinity, 1));
                await AssertRejected(path, $"Image {id} has a non-finite frame");
                break;
        }
    }

    [Fact]
    public async Task SaveRefusesNonFiniteGeometryThatCouldNotBeReopened()
    {
        var document = CadDocument.Create("NaN in memory");
        var line = document.AddLine(new(double.NaN, 0), new(1, 1));
        var path = NewPath();
        await File.WriteAllBytesAsync(path, "previous"u8.ToArray());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new CadDocumentStorage().SaveAsync(document, path));
        Assert.Contains($"Line {line.Id.Value} has a non-finite start point", error.Message);
        Assert.Equal("previous"u8.ToArray(), await File.ReadAllBytesAsync(path));
    }

    private static async Task AssertRejected(string path, string message)
    {
        var storage = new CadDocumentStorage();
        Assert.StartsWith(message, Assert.Throws<InvalidDataException>(() => storage.Load(path)).Message);
        Assert.StartsWith(message, (await Assert.ThrowsAsync<InvalidDataException>(() => storage.LoadAsync(path))).Message);
    }

    // 5. Newer section versions -------------------------------------------------------------------------------

    [Fact]
    public async Task NewerOptionalSectionOpensReadOnlyWithoutItsObjects()
    {
        var document = CadDocument.Create("Future");
        var line = document.AddLine(new(0, 0), new(1, 1));
        document.AddPolyline([new(0, 0), new(1, 1), new(2, 0)], isClosed: false);
        var path = NewPath();
        new CadDocumentStorage().Save(document, path);
        SetSectionVersion(path, CadSectionKind.Polylines, 99);

        var storage = new CadDocumentStorage();
        foreach (var loaded in new[] { storage.Load(path), await storage.LoadAsync(path) })
        {
            Assert.True(loaded.IsReadOnly);
            Assert.Contains("newer version", loaded.CompatibilityNotice);
            Assert.Contains("Polylines", loaded.CompatibilityNotice);
            Assert.EndsWith("Open read-only or save a compatible copy.", loaded.CompatibilityNotice);
            Assert.IsType<CadLine>(loaded.GetEntity(line.Id));
            Assert.Empty(loaded.Entities.Values.OfType<CadPolyline>());
            Assert.Throws<InvalidOperationException>(() => storage.Save(loaded, NewPath("copy.d2cad")));
        }
    }

    [Theory]
    [InlineData(CadSectionKind.Lines)]
    [InlineData(CadSectionKind.Settings)]
    [InlineData(CadSectionKind.Blocks)]
    public async Task NewerRequiredSectionFailsWithANewerVersionMessage(CadSectionKind kind)
    {
        var path = NewPath();
        new CadDocumentStorage().Save(CadDocument.Create("Future"), path);
        SetSectionVersion(path, kind, 99);
        var storage = new CadDocumentStorage();
        var sync = Assert.Throws<NotSupportedException>(() => storage.Load(path));
        var async = await Assert.ThrowsAsync<NotSupportedException>(() => storage.LoadAsync(path));
        Assert.Contains("saved by a newer version", sync.Message);
        Assert.Contains($"its {kind} section is version 99", sync.Message);
        Assert.Equal(sync.Message, async.Message);
    }

    // 7. Stale temporary files --------------------------------------------------------------------------------

    [Fact]
    public async Task SaveRemovesOnlyStaleTemporaryFilesOfTheSameDestination()
    {
        var path = NewPath();
        string Temp(string name) => Path.Combine(_directory, $".{name}.{Guid.NewGuid():N}.tmp");
        var stale = Temp("drawing.d2cad");
        var lockedStale = Temp("drawing.d2cad");
        var fresh = Temp("drawing.d2cad");
        var otherDrawing = Temp("other.d2cad");
        var notOurs = Path.Combine(_directory, ".drawing.d2cad.backup.tmp");
        foreach (var file in new[] { stale, lockedStale, fresh, otherDrawing, notOurs })
        {
            await File.WriteAllTextAsync(file, "partial");
            if (file != fresh) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
        }

        await using (new FileStream(lockedStale, FileMode.Open, FileAccess.Read, FileShare.None))
            await new CadDocumentStorage().SaveAsync(CadDocument.Create("Cleanup"), path);

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(lockedStale));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(otherDrawing));
        Assert.True(File.Exists(notOurs));
        Assert.Equal("Cleanup", new CadDocumentStorage().Load(path).Name);
    }

    // 8. Corrupt input on the sync paths ----------------------------------------------------------------------

    [Fact]
    public void ZeroLengthFileIsRejectedBySyncLoadAndSectionReading()
    {
        var path = NewPath();
        File.WriteAllBytes(path, []);
        AssertSyncCorrupt(path);
    }

    [Fact]
    public async Task FileShorterThanTheHeaderIsRejectedBySyncLoadAndSectionReading()
    {
        var path = NewPath();
        new CadDocumentStorage().Save(CadDocument.Create("Short"), path);
        File.WriteAllBytes(path, File.ReadAllBytes(path)[..(HeaderLength - 1)]);
        var error = AssertSyncCorrupt(path);
        Assert.Contains("too short", error.Message);
        Assert.Contains("too short", Assert.Throws<InvalidDataException>(() => new CadDocumentStorage().ReadHeader(path)).Message);
        Assert.Equal(error.Message, (await Assert.ThrowsAsync<InvalidDataException>(() => new CadDocumentStorage().LoadAsync(path))).Message);
    }

    [Fact]
    public void TruncatedSectionTableIsRejectedBySyncLoadAndSectionReading()
    {
        var path = NewPath();
        new CadDocumentStorage().Save(CadDocument.Create("Table"), path);
        File.WriteAllBytes(path, File.ReadAllBytes(path)[..(HeaderLength + EntryLength * 2 + 7)]);
        AssertSyncCorrupt(path);
    }

    private static InvalidDataException AssertSyncCorrupt(string path)
    {
        var storage = new CadDocumentStorage();
        var error = Assert.Throws<InvalidDataException>(() => storage.Load(path));
        Assert.Equal(error.Message, Assert.Throws<InvalidDataException>(() => storage.ReadSectionTable(path)).Message);
        Assert.Equal(error.Message, Assert.Throws<InvalidDataException>(() => storage.ReadSettings(path)).Message);
        Assert.Equal(error.Message, Assert.Throws<InvalidDataException>(() => storage.ReadSection<CadLinesSection>(path, CadSectionKind.Lines)).Message);
        return error;
    }

    // Helpers -------------------------------------------------------------------------------------------------

    private static int EntryOffset(string path, CadSectionKind kind) =>
        HeaderLength + new CadDocumentStorage().ReadSectionTable(path).ToList().FindIndex(e => e.Kind == kind) * EntryLength;

    private static void SetSectionVersion(string path, CadSectionKind kind, int version)
    {
        var offset = EntryOffset(path, kind);
        using var stream = File.Open(path, FileMode.Open, FileAccess.Write);
        stream.Position = offset + 2;
        stream.Write(BitConverter.GetBytes(version));
    }

    private static void RewriteSection<TSection>(string path, CadSectionKind kind, Action<TSection> change)
    {
        var section = new CadDocumentStorage().ReadSection<TSection>(path, kind);
        change(section);
        var payload = MessagePackSerializer.Serialize(section, Lz4);
        var offset = EntryOffset(path, kind);
        using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite);
        var payloadOffset = stream.Length;
        stream.Position = payloadOffset;
        stream.Write(payload);
        stream.Position = offset + 7;
        stream.Write(BitConverter.GetBytes(payloadOffset));
        stream.Write(BitConverter.GetBytes(payload.Length));
    }
}
