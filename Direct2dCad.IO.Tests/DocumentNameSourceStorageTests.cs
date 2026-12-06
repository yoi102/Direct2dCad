using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.FileFormat.Container;
using Direct2dCad.IO.FileFormat.Sections;
using MessagePack;
using MessagePack.Formatters;
using MessagePack.Resolvers;

namespace Direct2dCad.IO.Tests;

/// <summary>
/// A drawing file records who named the drawing, so a name the user typed is still known as typed after the drawing is
/// closed and opened again. Before this the record lived only in memory: a typed name equal to its file's name looked
/// like one taken from the file once reopened, and the next Save As renamed the drawing.
/// </summary>
public sealed class DocumentNameSourceStorageTests
{
    [Theory]
    [InlineData(CadDocumentNameSource.Unknown, CadDocumentNameSource.Unknown)]
    [InlineData(CadDocumentNameSource.Program, CadDocumentNameSource.Program)]
    [InlineData(CadDocumentNameSource.User, CadDocumentNameSource.User)]
    // A value a later release might add is read as not recorded.
    [InlineData((CadDocumentNameSource)7, CadDocumentNameSource.Unknown)]
    public async Task WhoNamedTheDrawingRoundTripsThroughTheFile(CadDocumentNameSource stored, CadDocumentNameSource expected)
    {
        var path = CreateTempPath();
        try
        {
            var document = CadDocument.Create("Bracket");
            CadDocumentNameOrigin.Set(document, stored);
            var storage = new CadDocumentStorage();
            storage.Save(document, path);

            Assert.Equal(expected, CadDocumentNameOrigin.Get(storage.Load(path)));
            var loaded = await storage.LoadAsync(path);
            Assert.Equal(expected, CadDocumentNameOrigin.Get(loaded));
            Assert.Equal("Bracket", loaded.Name);
            var snapshot = await storage.CreateIndependentSnapshotAsync(loaded, new(() => true, _ => ValueTask.CompletedTask));
            Assert.Equal(expected, CadDocumentNameOrigin.Get(snapshot));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task NameGivenForTheFileIsRecordedAsTheProgramsAndTheDrawingsOwnRecordIsKeptOtherwise()
    {
        var named = CreateTempPath();
        var kept = CreateTempPath();
        try
        {
            var document = CadDocument.Create("Bracket");
            CadDocumentNameOrigin.Set(document, CadDocumentNameSource.User);
            var storage = new CadDocumentStorage();

            await storage.SaveAsync(document, named, new CadSnapshotCaptureOptions(() => true, _ => ValueTask.CompletedTask) { DocumentName = "Plate" });
            await storage.SaveAsync(document, kept, new CadSnapshotCaptureOptions(() => true, _ => ValueTask.CompletedTask));

            var loaded = await storage.LoadAsync(named);
            Assert.Equal("Plate", loaded.Name);
            Assert.Equal(CadDocumentNameSource.Program, CadDocumentNameOrigin.Get(loaded));
            Assert.Equal(CadDocumentNameSource.User, CadDocumentNameOrigin.Get(await storage.LoadAsync(kept)));
            // Saving does not change the record of the drawing in memory; the caller does that once the save commits.
            Assert.Equal(CadDocumentNameSource.User, CadDocumentNameOrigin.Get(document));
        }
        finally
        {
            File.Delete(named);
            File.Delete(kept);
        }
    }

    [Fact]
    public async Task FileWrittenBeforeTheRecordOpensWithoutOne()
    {
        var path = CreateTempPath();
        try
        {
            var document = CadDocument.Create("Bracket");
            document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
            CadDocumentNameOrigin.Set(document, CadDocumentNameSource.User);
            var storage = new CadDocumentStorage();
            storage.Save(document, path);
            // What 0.2.2 and earlier write: the same section version with the two-element document section.
            RewriteDocumentSection(path, payload =>
            {
                var section = MessagePackSerializer.Deserialize<CadDocumentSection>(payload, CurrentOptions);
                return MessagePackSerializer.Serialize(new ReleaseDocumentSection { Id = section.Id, Name = section.Name }, ReleaseOptions);
            });

            var loaded = await storage.LoadAsync(path);

            Assert.Equal(CadDocumentNameSource.Unknown, CadDocumentNameOrigin.Get(loaded));
            Assert.Equal("Bracket", loaded.Name);
            Assert.Equal(document.Id, loaded.Id);
            Assert.Equal(document.Entities.Count, loaded.Entities.Count);
            Assert.False(loaded.IsReadOnly);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ReleasesUpTo022ReadTheDocumentSectionAsBefore()
    {
        // 0.2.1 and 0.2.2 accept document section versions 1 and 2 and refuse unknown sections, and their document
        // section formatter skips array elements past the two keys it knows. The record changes neither the section
        // table nor what that formatter reads.
        var withRecord = CreateTempPath();
        var withoutRecord = CreateTempPath();
        try
        {
            var document = CadDocument.Create("Bracket");
            var storage = new CadDocumentStorage();
            storage.Save(document, withoutRecord);
            CadDocumentNameOrigin.Set(document, CadDocumentNameSource.User);
            storage.Save(document, withRecord);

            var entries = storage.ReadSectionTable(withRecord);
            Assert.Equal(storage.ReadSectionTable(withoutRecord).Select(e => (e.Kind, e.Version, e.Compression)),
                entries.Select(e => (e.Kind, e.Version, e.Compression)));
            Assert.Equal(2, entries.Single(e => e.Kind == CadSectionKind.Document).Version);

            var payload = ReadDocumentPayload(withRecord, entries);
            var asRelease = MessagePackSerializer.Deserialize<ReleaseDocumentSection>(payload, ReleaseOptions);
            Assert.Equal(document.Id.Value, asRelease.Id);
            Assert.Equal("Bracket", asRelease.Name);
            // The record is there for this build, past the elements the release reads.
            var elements = MessagePackSerializer.Deserialize<object[]>(payload, RawOptions);
            Assert.Equal(3, elements.Length);
            Assert.Equal((int)CadDocumentNameSource.User, Convert.ToInt32(elements[2], System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(CadDocumentNameSource.User, CadDocumentNameOrigin.Get(await storage.LoadAsync(withRecord)));
        }
        finally
        {
            File.Delete(withRecord);
            File.Delete(withoutRecord);
        }
    }

    [Theory]
    [InlineData(CadDocumentNameSource.Unknown)]
    [InlineData(CadDocumentNameSource.User)]
    public async Task UnchangedDrawingSavesToTheSameBytes(CadDocumentNameSource source)
    {
        var first = CreateTempPath();
        var second = CreateTempPath();
        try
        {
            var document = CadDocument.Create("Bracket");
            document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
            CadDocumentNameOrigin.Set(document, source);
            var storage = new CadDocumentStorage();
            storage.Save(document, first);

            await storage.SaveAsync(await storage.LoadAsync(first), second);

            Assert.Equal(await File.ReadAllBytesAsync(first), await File.ReadAllBytesAsync(second));
        }
        finally
        {
            File.Delete(first);
            File.Delete(second);
        }
    }

    // What the storage itself uses.
    private static readonly MessagePackSerializerOptions CurrentOptions = MessagePackSerializerOptions.Standard
        .WithResolver(CompositeResolver.Create(CadStorageResolver.Instance, BuiltinResolver.Instance))
        .WithCompression(MessagePackCompression.Lz4BlockArray);

    private static readonly MessagePackSerializerOptions RawOptions =
        MessagePackSerializerOptions.Standard.WithCompression(MessagePackCompression.Lz4BlockArray);

    private static readonly MessagePackSerializerOptions ReleaseOptions = MessagePackSerializerOptions.Standard
        .WithResolver(CompositeResolver.Create([new ReleaseDocumentSectionFormatter()], [StandardResolver.Instance]))
        .WithCompression(MessagePackCompression.Lz4BlockArray);

    private static byte[] ReadDocumentPayload(string path, IReadOnlyList<CadSectionEntry> entries)
    {
        var entry = entries.Single(e => e.Kind == CadSectionKind.Document);
        using var stream = File.OpenRead(path);
        stream.Position = entry.PayloadOffset;
        var payload = new byte[entry.PayloadLength];
        stream.ReadExactly(payload);
        return payload;
    }

    // Replaces the document section's payload, keeping every other section, the table order and the section versions.
    private static void RewriteDocumentSection(string path, Func<byte[], byte[]> rewrite)
    {
        const int headerLength = 25;
        const int entryLength = 19;
        var storage = new CadDocumentStorage();
        var entries = storage.ReadSectionTable(path);
        var bytes = File.ReadAllBytes(path);
        var payloads = entries.Select(e => e.Kind == CadSectionKind.Document
            ? rewrite(bytes.AsSpan((int)e.PayloadOffset, e.PayloadLength).ToArray())
            : bytes.AsSpan((int)e.PayloadOffset, e.PayloadLength).ToArray()).ToArray();
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream);
        writer.Write("D2CAD"u8.ToArray());
        writer.Write(1);
        writer.Write(entries.Count);
        writer.Write((long)headerLength);
        writer.Write(entries.Count * entryLength);
        long offset = headerLength + entries.Count * entryLength;
        for (var i = 0; i < entries.Count; i++)
        {
            writer.Write((ushort)entries[i].Kind);
            writer.Write(entries[i].Version);
            writer.Write((byte)entries[i].Compression);
            writer.Write(offset);
            writer.Write(payloads[i].Length);
            offset += payloads[i].Length;
        }
        foreach (var payload in payloads) writer.Write(payload);
    }

    /// <summary>The document section of 0.2.1 and 0.2.2.</summary>
    public sealed class ReleaseDocumentSection
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "Untitled";
    }

    /// <summary>
    /// The formatter MessagePack 3.1.12 generated for the document section of 0.2.1 and 0.2.2 (same source and package
    /// version as at those tags), with only the type renamed.
    /// </summary>
    internal sealed class ReleaseDocumentSectionFormatter : IMessagePackFormatter<ReleaseDocumentSection?>
    {
        public void Serialize(ref MessagePackWriter writer, ReleaseDocumentSection? value, MessagePackSerializerOptions options)
        {
            if (value == null)
            {
                writer.WriteNil();
                return;
            }

            var formatterResolver = options.Resolver;
            writer.WriteArrayHeader(2);
            formatterResolver.GetFormatterWithVerify<Guid>().Serialize(ref writer, value.Id, options);
            formatterResolver.GetFormatterWithVerify<string>().Serialize(ref writer, value.Name, options);
        }

        public ReleaseDocumentSection? Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            if (reader.TryReadNil())
            {
                return null;
            }

            options.Security.DepthStep(ref reader);
            var formatterResolver = options.Resolver;
            var length = reader.ReadArrayHeader();
            var result = new ReleaseDocumentSection();

            for (var i = 0; i < length; i++)
            {
                switch (i)
                {
                    case 0:
                        result.Id = formatterResolver.GetFormatterWithVerify<Guid>().Deserialize(ref reader, options);
                        break;
                    case 1:
                        result.Name = formatterResolver.GetFormatterWithVerify<string>().Deserialize(ref reader, options);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            reader.Depth--;
            return result;
        }
    }

    private static string CreateTempPath() => Path.Combine(Path.GetTempPath(), $"Direct2dCad-names-{Guid.NewGuid():N}.d2cad");
}
