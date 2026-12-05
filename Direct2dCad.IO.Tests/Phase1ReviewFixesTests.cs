using System.Text;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Dxf;
using Direct2dCad.IO.Export;
using Direct2dCad.IO.FileFormat.Common;
using Direct2dCad.IO.FileFormat.Container;
using Direct2dCad.IO.FileFormat.Sections;
using Direct2dCad.IO.Pdf;
using Direct2dCad.IO.Svg;
using MessagePack;

namespace Direct2dCad.IO.Tests;

public sealed class Phase1ReviewFixesTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "d2c-phase1-" + Guid.NewGuid().ToString("N"));

    public Phase1ReviewFixesTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task SmallPaperLayoutUnder20mmRoundTripsAndSnapshotsCleanly()
    {
        var document = CadDocument.Create("SmallPaper");
        var layoutId = document.CreateLayout("Label", 100, 100);
        document.GetLayout(layoutId).SetPaper(15, 15, 1, 1, 1, 1);

        var path = Path.Combine(_directory, "small-paper.d2cad");
        var storage = new CadDocumentStorage();
        storage.Save(document, path);

        var loaded = storage.Load(path);
        var loadedLayout = loaded.GetLayout(layoutId);
        Assert.Equal(15, loadedLayout.PaperWidth);
        Assert.Equal(15, loadedLayout.PaperHeight);
        Assert.Equal(1, loadedLayout.MarginLeft);
        Assert.Equal(1, loadedLayout.MarginTop);
        Assert.Equal(1, loadedLayout.MarginRight);
        Assert.Equal(1, loadedLayout.MarginBottom);

        var snapshot = await storage.CreateIndependentSnapshotAsync(
            loaded,
            new CadSnapshotCaptureOptions(() => true, _ => ValueTask.CompletedTask));
        var snapshotLayout = snapshot.GetLayout(layoutId);
        Assert.Equal(15, snapshotLayout.PaperWidth);
    }

    [Fact]
    public void NativeLoadRejectsNonFiniteBlockBasePointAndNullCollectionsAsInvalidData()
    {
        var document = CadDocument.Create("Base");
        var blockId = document.CreateBlockDefinition("B", new CadPointD(1, 2));
        var path = Path.Combine(_directory, "base.d2cad");
        var storage = new CadDocumentStorage();
        storage.Save(document, path);

        var badBasePoint = Path.Combine(_directory, "nan-block.d2cad");
        RewriteSection(path, badBasePoint, CadSectionKind.Blocks, () =>
            MessagePackSerializer.Serialize(new CadBlocksSection
            {
                Blocks =
                [
                    new CadBlockDefinitionData
                    {
                        Id = blockId.Value,
                        Name = "B",
                        BasePoint = new CadPointData(double.NaN, 0)
                    }
                ]
            }));
        Assert.Throws<InvalidDataException>(() => storage.Load(badBasePoint));

        var nullLayers = Path.Combine(_directory, "null-layers.d2cad");
        RewriteSection(path, nullLayers, CadSectionKind.Layers, () =>
            MessagePackSerializer.Serialize(new CadLayerSection { Layers = null! }));
        Assert.Throws<InvalidDataException>(() => storage.Load(nullLayers));
    }

    [Fact]
    public void SaveChecksDimensionJsonLengthBudgetBeforeWriting()
    {
        var document = CadDocument.Create("OversizedDimension");
        var hugeStyle = new CadDimensionStyle { Name = new string('A', 70_000) };
        var def = new CadDimensionDefinition(
            CadDimensionKind.Aligned,
            [new CadDimensionAnchor(new CadPointD(0, 0)), new CadDimensionAnchor(new CadPointD(10, 0))],
            new CadPointD(5, 5),
            Style: hugeStyle);
        document.AddDimension(def, LayerId.Default);

        var path = Path.Combine(_directory, "huge-dim.d2cad");
        var storage = new CadDocumentStorage();
        Assert.Throws<InvalidOperationException>(() => storage.Save(document, path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void SkippableNewerSectionWithUnknownCompressionOpensReadOnly()
    {
        var document = CadDocument.Create("ForwardCompat");
        document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var path = Path.Combine(_directory, "source.d2cad");
        var storage = new CadDocumentStorage();
        storage.Save(document, path);

        var future = Path.Combine(_directory, "future-compression.d2cad");
        AppendRawSection(path, future, CadSectionKind.Dimensions, version: 99, compression: (CadCompressionKind)99, payload: [1, 2, 3, 4]);

        var loaded = storage.Load(future);
        Assert.True(loaded.IsReadOnly);
        Assert.Single(loaded.Entities);
    }

    [Fact]
    public void DxfImportSkipsStandard999CommentsAnywhereInFile()
    {
        var dxf = """
            999
            dxflib 3.26.4.0
            0
            SECTION
            999
            comment between SECTION and name
            2
            HEADER
            999
            comment inside HEADER
            9
            $INSUNITS
            70
            4
            0
            ENDSEC
            999
            comment between sections
            0
            SECTION
            2
            ENTITIES
            999
            comment before entity
            0
            LINE
            8
            0
            10
            0
            20
            0
            999
            comment inside entity
            11
            25
            21
            15
            0
            ENDSEC
            0
            EOF
            """;
        var path = Path.Combine(_directory, "comments.dxf");
        File.WriteAllText(path, dxf, Encoding.UTF8);

        var result = new CadDxfStorage().Import(path);
        Assert.Equal(1, result.Imported);
        var line = Assert.IsType<CadLine>(Assert.Single(result.Document.Entities.Values));
        Assert.Equal(new CadPointD(25, 15), line.End);
    }

    [Fact]
    public void SvgAndPdfEnforceDocumentHatchAndBlockExpansionBudgets()
    {
        var document = CadDocument.Create("Budgets");
        var patternId = document.CreateHatchPattern("Dense", [new CadHatchLineDefinition(0, CadPointD.Origin, new CadVectorD(0, 1))]);
        var hatchId = document.CreateHatchFillStyle("DenseFill", patternId, CadColor.Black, 1.0, 0.0, CadPointD.Origin);
        var blockId = document.CreateBlockDefinition("Tile", CadPointD.Origin);
        var rect = document.AddRectangle(CadRectD.FromLTRB(0, 0, 50, 50), layerId: LayerId.Default);
        rect.SetFillStyleId(hatchId);
        document.MoveEntitiesToBlock([rect.Id], blockId);
        for (var i = 0; i < 6; i++)
            document.AddBlockReference(blockId, new CadPointD(i * 60, 0), LayerId.Default);

        using var svgStream = new MemoryStream();
        var svgReport = new CadSvgExporter().Export(document, svgStream, new CadSvgExportOptions
        {
            MaximumHatchLines = 60,
            MaximumExpandedBlockInstances = 4
        });
        Assert.True(svgReport.Losses.TryGetValue(CadExportReport.FillOmittedKey, out var svgOmitted) && svgOmitted > 0);
        Assert.True(svgReport.Losses.TryGetValue(CadExportReport.BlockExpansionLimitKey, out var svgSkipped) && svgSkipped == 2);

        using var pdfStream = new MemoryStream();
        var pdfReport = new CadPdfExporter().Export(document, pdfStream, new CadPdfExportOptions
        {
            MaximumHatchLines = 60,
            MaximumExpandedBlockInstances = 4
        });
        Assert.True(pdfReport.Losses.TryGetValue(CadExportReport.FillOmittedKey, out var pdfOmitted) && pdfOmitted > 0);
        Assert.True(pdfReport.Losses.TryGetValue(CadExportReport.BlockExpansionLimitKey, out var pdfSkipped) && pdfSkipped == 2);
    }

    private static void RewriteSection(string sourcePath, string destinationPath, CadSectionKind targetKind, Func<byte[]> createPayload)
    {
        var bytes = File.ReadAllBytes(sourcePath);
        using var input = new MemoryStream(bytes);
        using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        var header = CadContainerFormat.ReadHeader(reader);
        input.Position = header.SectionTableOffset;
        var entries = new List<CadSectionEntry>(header.SectionCount);
        for (var i = 0; i < header.SectionCount; i++)
            entries.Add(CadContainerFormat.ReadSectionEntry(reader));

        var sections = new List<(CadSectionKind Kind, int Version, CadCompressionKind Compression, byte[] Payload)>();
        foreach (var entry in entries)
        {
            if (entry.Kind == targetKind)
            {
                sections.Add((entry.Kind, entry.Version, CadCompressionKind.None, createPayload()));
            }
            else
            {
                var slice = new byte[entry.PayloadLength];
                Array.Copy(bytes, entry.PayloadOffset, slice, 0, entry.PayloadLength);
                sections.Add((entry.Kind, entry.Version, entry.Compression, slice));
            }
        }
        WriteContainer(destinationPath, header, sections);
    }

    private static void AppendRawSection(
        string sourcePath,
        string destinationPath,
        CadSectionKind kind,
        int version,
        CadCompressionKind compression,
        byte[] payload)
    {
        var bytes = File.ReadAllBytes(sourcePath);
        using var input = new MemoryStream(bytes);
        using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        var header = CadContainerFormat.ReadHeader(reader);
        input.Position = header.SectionTableOffset;
        var entries = new List<CadSectionEntry>(header.SectionCount);
        for (var i = 0; i < header.SectionCount; i++)
            entries.Add(CadContainerFormat.ReadSectionEntry(reader));

        var sections = new List<(CadSectionKind Kind, int Version, CadCompressionKind Compression, byte[] Payload)>();
        foreach (var entry in entries)
        {
            if (entry.Kind == kind)
                continue;
            var slice = new byte[entry.PayloadLength];
            Array.Copy(bytes, entry.PayloadOffset, slice, 0, entry.PayloadLength);
            sections.Add((entry.Kind, entry.Version, entry.Compression, slice));
        }
        sections.Add((kind, version, compression, payload));
        WriteContainer(destinationPath, header, sections);
    }

    private static void WriteContainer(
        string destinationPath,
        CadFileHeader originalHeader,
        List<(CadSectionKind Kind, int Version, CadCompressionKind Compression, byte[] Payload)> sections)
    {
        using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        var tableOffset = CadContainerFormat.FileHeaderLength;
        var tableLength = checked(sections.Count * CadContainerFormat.SectionEntryLength);
        output.Position = checked(tableOffset + tableLength);
        var entries = new List<CadSectionEntry>(sections.Count);
        foreach (var (kind, version, compression, payload) in sections)
        {
            var offset = output.Position;
            writer.Write(payload);
            entries.Add(new CadSectionEntry(kind, version, compression, offset, payload.Length));
        }
        output.Position = 0;
        CadContainerFormat.WriteHeader(writer, originalHeader with
        {
            SectionCount = entries.Count,
            SectionTableOffset = tableOffset,
            SectionTableLength = tableLength
        });
        foreach (var entry in entries)
            CadContainerFormat.WriteSectionEntry(writer, entry);
    }
}
