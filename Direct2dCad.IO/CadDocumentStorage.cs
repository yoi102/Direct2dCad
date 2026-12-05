using Direct2dCad.Db.Cad;
using Direct2dCad.IO.FileFormat.Container;
using Direct2dCad.IO.FileFormat.Sections;
using Direct2dCad.IO.Versioning;
using MessagePack;

namespace Direct2dCad.IO;

public sealed partial class CadDocumentStorage : ICadDocumentWriter
{
    private const int MaxSectionCount = 4096;
    public CadDocumentLoadLimits LoadLimits { get; init; } = new();
    private static readonly MessagePackSerializerOptions Lz4Options =
        new MessagePackSerializerOptions(MessagePack.Resolvers.CompositeResolver.Create(
            CadStorageResolver.Instance, MessagePack.Resolvers.BuiltinResolver.Instance))
            .WithCompression(MessagePackCompression.Lz4BlockArray);

    private static readonly MessagePackSerializerOptions NoCompressionOptions =
        new(MessagePack.Resolvers.CompositeResolver.Create(
            CadStorageResolver.Instance, MessagePack.Resolvers.BuiltinResolver.Instance));

    public void Save(CadDocument document, string filePath)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.IsReadOnly) throw new InvalidOperationException(document.CompatibilityNotice);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        WriteSectionsAsync(CreateSectionPayloads(document), filePath, LoadLimits, asyncIo: false, CancellationToken.None)
            .GetAwaiter().GetResult();
    }

    public async Task SaveAsync(
        CadDocument document,
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.IsReadOnly) throw new InvalidOperationException(document.CompatibilityNotice);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        cancellationToken.ThrowIfCancellationRequested();

        // Capture mutable state on the editor thread. Image/OLE storage is immutable
        // after capture and can be shared until its section is written.
        var payloads = CreateSectionPayloads(document);
        await Task.Run(() => WriteSectionsAsync(payloads, filePath, LoadLimits, asyncIo: true, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteSectionsAsync(
        Queue<ISectionPayload> payloads,
        string filePath,
        CadDocumentLoadLimits limits,
        bool asyncIo,
        CancellationToken cancellationToken,
        CadFileRevision? expectedDestination = null,
        Action<CadFileRevision>? onCommitted = null)
    {
        var tableOffset = CadContainerFormat.FileHeaderLength;
        var tableLength = checked(payloads.Count * CadContainerFormat.SectionEntryLength);
        var entries = new List<CadSectionEntry>(payloads.Count);
        var destinationPath = PrepareDestinationPath(filePath);
        var temporaryPath = CreateTemporaryPath(destinationPath);
        try
        {
            CheckSaveLimits(payloads, limits, cancellationToken);
            DeleteStaleTemporaryFiles(destinationPath);
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 64 * 1024,
                       asyncIo ? FileOptions.Asynchronous : FileOptions.None))
            {
                // Reserve the directory, then release each DTO and compressed payload after writing.
                stream.Position = checked(tableOffset + tableLength);
                var budget = new CadDocumentLoadLimits.DecodeBudget(limits, cancellationToken);
                while (payloads.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var section = payloads.Dequeue().Serialize();
                    RequireReopenable(() =>
                    {
                        limits.CheckSectionBytes(section.Kind, section.Payload.Length);
                        budget.Validate(section.Payload, GetMessagePackOptions(section.Compression));
                    });
                    entries.Add(new CadSectionEntry(section.Kind,
                        CadSectionMigrationRegistry.GetCurrentVersion(section.Kind), section.Compression,
                        stream.Position, section.Payload.Length));
                    if (asyncIo)
                        await stream.WriteAsync(section.Payload, cancellationToken).ConfigureAwait(false);
                    else
                        stream.Write(section.Payload);
                }

                cancellationToken.ThrowIfCancellationRequested();
                RequireReopenable(() => limits.CheckFileBytes(stream.Position));
                stream.Position = 0;
                using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                {
                    CadContainerFormat.WriteHeader(writer, new CadFileHeader(
                        CadContainerFormat.CurrentContainerVersion, entries.Count, tableOffset, tableLength));
                    foreach (var entry in entries)
                        CadContainerFormat.WriteSectionEntry(writer, entry);
                }
                if (asyncIo)
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                FlushToDisk(stream);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var writtenRevision = onCommitted is null ? null : CadFileRevision.Capture(temporaryPath) with { FullPath = destinationPath };
            expectedDestination?.Verify();
            CommitTemporaryFile(temporaryPath, destinationPath);
            if (writtenRevision is not null) onCommitted?.Invoke(writtenRevision);
        }
        finally
        {
            payloads.Clear();
            DeleteTemporaryFile(temporaryPath);
        }
    }

    public CadDocument Load(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            FileOptions.SequentialScan);
        using var reader = new BinaryReader(stream);
        var entries = ReadSectionTable(reader);
        LoadLimits.ValidateTable(entries, stream.Length);
        var payloads = new Dictionary<CadSectionKind, SerializedSectionPayload>(entries.Count);
        foreach (var entry in entries.OrderBy(static entry => entry.PayloadOffset))
        {
            ValidateSectionEntry(entry, stream.Length);
            stream.Position = entry.PayloadOffset;
            var payload = reader.ReadBytes(entry.PayloadLength);
            if (payload.Length != entry.PayloadLength)
                throw new EndOfStreamException($"Unexpected end of section: {entry.Kind}");
            if (!payloads.TryAdd(entry.Kind, new SerializedSectionPayload(entry, payload)))
                throw new InvalidDataException($"Duplicate section: {entry.Kind}");
        }

        var document = LoadFromPayloads(payloads, LoadLimits);
        CadDocumentOrigin.Set(document, CadFileRevision.Capture(filePath));
        return document;
    }

    public async Task<CadDocument> LoadAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        cancellationToken.ThrowIfCancellationRequested();

        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var headerBytes = new byte[CadContainerFormat.FileHeaderLength];
        CadContainerFormat.RequireHeader(stream.Length);
        await stream.ReadExactlyAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        CadFileHeader header;
        using (var headerReader = new BinaryReader(new MemoryStream(headerBytes, writable: false)))
            header = CadContainerFormat.ReadHeader(headerReader);
        ValidateHeader(header);
        if (header.SectionTableOffset > stream.Length - header.SectionTableLength)
            throw new InvalidDataException("Section table extends beyond the end of the file.");

        stream.Position = header.SectionTableOffset;
        var tableBytes = new byte[header.SectionTableLength];
        await stream.ReadExactlyAsync(tableBytes, cancellationToken).ConfigureAwait(false);
        var entries = ReadSectionEntries(header, tableBytes, stream.Length);
        LoadLimits.ValidateTable(entries, stream.Length);

        var payloads = new Dictionary<CadSectionKind, SerializedSectionPayload>(entries.Count);
        foreach (var entry in entries.OrderBy(x => x.PayloadOffset))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateSectionEntry(entry, stream.Length);
            stream.Position = entry.PayloadOffset;
            var payload = new byte[entry.PayloadLength];
            await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
            if (!payloads.TryAdd(entry.Kind, new SerializedSectionPayload(entry, payload)))
                throw new InvalidDataException($"Duplicate section: {entry.Kind}");
        }

        return await Task.Run(() =>
        {
            var document = LoadFromPayloads(payloads, LoadLimits, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            CadDocumentOrigin.Set(document, CadFileRevision.Capture(filePath));
            return document;
        }, cancellationToken).ConfigureAwait(false);
    }

    public CadFileHeader ReadHeader(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        using var reader = new BinaryReader(stream);
        return CadContainerFormat.ReadHeader(reader);
    }

    public IReadOnlyList<CadSectionEntry> ReadSectionTable(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        using var reader = new BinaryReader(stream);
        return ReadSectionTable(reader);
    }

    public IReadOnlyList<CadSectionVersionInfo> GetCurrentSectionVersions()
    {
        return CadSectionMigrationRegistry.GetVersionInfo();
    }

    public TSection ReadSection<TSection>(string filePath, CadSectionKind kind)
    {
        using var stream = File.OpenRead(filePath);
        using var reader = new BinaryReader(stream);
        var entries = ReadSectionTable(reader);
        LoadLimits.ValidateTable(entries, stream.Length);
        var entry = entries.FirstOrDefault(x => x.Kind == kind);

        if (entry.Kind != kind)
            throw new InvalidDataException($"Section not found: {kind}");

        ValidateSectionEntry(entry, stream.Length);
        stream.Position = entry.PayloadOffset;
        var payload = reader.ReadBytes(entry.PayloadLength);
        if (payload.Length != entry.PayloadLength)
            throw new EndOfStreamException($"Unexpected end of section: {entry.Kind}");
        var decoded = new CadDocumentLoadLimits.DecodeBudget(LoadLimits, CancellationToken.None)
            .Validate(payload, GetMessagePackOptions(entry.Compression), captureUncompressed: entry.Compression != CadCompressionKind.None);
        var options = LoadLimits.Secure(NoCompressionOptions);
        return CadSectionMigrationRegistry.ReadCurrent<TSection>(
            entry.Kind,
            entry.Version,
            decoded ?? payload,
            options);
    }

    public CadSettingsSection ReadSettings(string filePath)
    {
        return ReadSection<CadSettingsSection>(filePath, CadSectionKind.Settings);
    }

    private static IReadOnlyList<CadSectionEntry> ReadSectionTable(BinaryReader reader)
    {
        var header = CadContainerFormat.ReadHeader(reader);
        ValidateHeader(header);
        if (header.SectionTableOffset > reader.BaseStream.Length - header.SectionTableLength)
            throw new InvalidDataException("Section table extends beyond the end of the file.");

        reader.BaseStream.Position = header.SectionTableOffset;

        var entries = new List<CadSectionEntry>(header.SectionCount);
        for (var i = 0; i < header.SectionCount; i++)
            entries.Add(CadContainerFormat.ReadSectionEntry(reader));

        ValidateSectionEntries(
            entries,
            reader.BaseStream.Length,
            checked(header.SectionTableOffset + header.SectionTableLength));
        return entries;
    }

    private static CadDocument LoadFromPayloads(
        IReadOnlyDictionary<CadSectionKind, SerializedSectionPayload> payloads,
        CadDocumentLoadLimits limits, CancellationToken cancellationToken = default, bool trustedPayloads = false)
    {
        var notices = new List<string>();
        if (payloads.Keys.Any(kind => !Enum.IsDefined(kind)))
            notices.Add("This drawing contains sections not supported by this version.");
        // Skip newer optional sections before decoding them, so a future compression or encoding on a skippable
        // section opens read-only instead of aborting the load.
        payloads = SkipNewerSections(payloads, notices);
        var budget = new CadDocumentLoadLimits.DecodeBudget(limits, cancellationToken);
        var decodedPayloads = new Dictionary<CadSectionKind, SerializedSectionPayload>(payloads.Count);
        foreach (var (kind, payload) in payloads)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The decode budget guards against hostile files; a snapshot's bytes were just written from memory.
            if (trustedPayloads || !Enum.IsDefined(kind))
            {
                decodedPayloads[kind] = payload;
                continue;
            }
            var uncompressed = budget.Validate(
                payload.Payload,
                GetMessagePackOptions(payload.Entry.Compression),
                captureUncompressed: payload.Entry.Compression != CadCompressionKind.None);
            decodedPayloads[kind] = uncompressed is null
                ? payload
                : new SerializedSectionPayload(
                    payload.Entry with { Compression = CadCompressionKind.None },
                    uncompressed);
        }
        payloads = decodedPayloads;
        var documentInfo = ReadRequiredSection<CadDocumentSection>(payloads, limits, CadSectionKind.Document);
        var settings = ReadRequiredSection<CadSettingsSection>(payloads, limits, CadSectionKind.Settings);
        var layers = ReadRequiredSection<CadLayerSection>(payloads, limits, CadSectionKind.Layers);
        var styles = ReadRequiredSection<CadStylesSection>(payloads, limits, CadSectionKind.Styles);
        var layouts = ReadOptionalSection(payloads, limits, CadSectionKind.Layouts, new CadLayoutsSection());
        var blocks = ReadOptionalSection(payloads, limits, CadSectionKind.Blocks, new CadBlocksSection());
        var lines = ReadRequiredSection<CadLinesSection>(payloads, limits, CadSectionKind.Lines);
        var circles = ReadRequiredSection<CadCirclesSection>(payloads, limits, CadSectionKind.Circles);
        var ellipses = ReadOptionalSection(payloads, limits, CadSectionKind.Ellipses, new CadEllipsesSection());
        var arcs = ReadRequiredSection<CadArcsSection>(payloads, limits, CadSectionKind.Arcs);
        var rectangles = ReadOptionalSection(payloads, limits, CadSectionKind.Rectangles, new CadRectanglesSection());
        var polylines = ReadOptionalSection(payloads, limits, CadSectionKind.Polylines, new CadPolylinesSection());
        var splines = ReadOptionalSection(payloads, limits, CadSectionKind.Splines, new CadSplinesSection());
        var compositePaths = ReadOptionalSection(payloads, limits, CadSectionKind.CompositePaths, new CadCompositePathsSection());
        var texts = ReadRequiredSection<CadTextsSection>(payloads, limits, CadSectionKind.Texts);
        var shapeTexts = ReadOptionalSection(payloads, limits, CadSectionKind.ShapeTexts, new CadShapeTextsSection());
        var images = ReadOptionalSection(payloads, limits, CadSectionKind.Images, new CadImagesSection());
        var oleObjects = ReadOptionalSection(payloads, limits, CadSectionKind.OleObjects, new CadOleObjectsSection());
        var blockReferences = ReadOptionalSection(payloads, limits, CadSectionKind.BlockReferences, new CadBlockReferencesSection());

        var regions = ReadOptionalSection(payloads, limits, CadSectionKind.Regions, new CadRegionsSection());
        var dimensions = ReadOptionalSection(payloads, limits, CadSectionKind.Dimensions, new CadDimensionsSection());
        object[] entitySections = [regions, dimensions, lines, circles, ellipses, arcs, rectangles, polylines, splines,
            compositePaths, texts, shapeTexts, images, oleObjects, blockReferences];
        limits.CheckEntities(CountEntities(entitySections));
        object[] modelSections = [documentInfo, settings, layers, styles, layouts, blocks];
        foreach (var section in modelSections) CadDocumentFiniteValidation.Validate(section, cancellationToken);
        foreach (var section in entitySections) CadDocumentFiniteValidation.Validate(section, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        CadDocumentReferenceValidation.ValidateExternalContent(blockReferences, images, limits, cancellationToken);
        CadDocument document;
        try
        {
            document = CadDocumentMapper.FromSections(
                documentInfo,
                settings,
                layers,
                styles,
                layouts,
                blocks,
                lines,
                circles,
                ellipses,
                arcs,
                rectangles,
                polylines,
                splines,
                compositePaths,
                texts,
                shapeTexts,
                images,
                oleObjects,
                blockReferences, cancellationToken, validateAndRefresh: false);
            CadRegionStorage.Restore(document, regions, cancellationToken);
            CadDimensionStorage.Restore(document, dimensions, cancellationToken);
            CadDocumentReferenceValidation.ValidateKnownReferences(document, cancellationToken);
            document.RefreshBlockReferenceBounds(cancellationToken);
            CadDocumentMapper.ApplyBlockEntityOrders(document, blocks);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException("The drawing contains invalid references or structure.", ex);
        }
        if (notices.Count > 0)
            document.SetCompatibilityReadOnly(string.Join(" ", notices) + " Open read-only or save a compatible copy.");
        return document;
    }

    // Entity sections that nothing else in the model refers to. A newer version of one is left out and the
    // drawing opens read-only, like an unknown section. A newer model section (document, settings, layers,
    // styles, layouts, blocks) or always-written entity section (lines, circles, arcs, texts) still fails to load.
    private static readonly HashSet<CadSectionKind> SkippableSections =
    [
        CadSectionKind.Ellipses, CadSectionKind.Rectangles, CadSectionKind.Polylines, CadSectionKind.Splines,
        CadSectionKind.CompositePaths, CadSectionKind.ShapeTexts, CadSectionKind.Images, CadSectionKind.OleObjects,
        CadSectionKind.BlockReferences, CadSectionKind.Regions, CadSectionKind.Dimensions
    ];

    private static IReadOnlyDictionary<CadSectionKind, SerializedSectionPayload> SkipNewerSections(
        IReadOnlyDictionary<CadSectionKind, SerializedSectionPayload> payloads, List<string> notices)
    {
        var skipped = payloads.Values
            .Where(p => SkippableSections.Contains(p.Entry.Kind) && CadSectionMigrationRegistry.IsNewerThanSupported(p.Entry.Kind, p.Entry.Version))
            .Select(p => p.Entry.Kind).OrderBy(kind => kind).ToArray();
        if (skipped.Length == 0) return payloads;
        notices.Add(
            $"This drawing was saved by a newer version of Direct2dCad. Its {string.Join(", ", skipped)} objects cannot be read by this version and are not shown.");
        return payloads.Where(p => !skipped.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value);
    }

    private static long CountEntities(IEnumerable<object> sections) => sections.Sum(static section => section switch
    {
        CadLinesSection s => (long)(s.Lines?.Count ?? throw new InvalidDataException("Missing lines collection.")),
        CadCirclesSection s => s.Circles?.Count ?? throw new InvalidDataException("Missing circles collection."),
        CadEllipsesSection s => (s.Ellipses?.Count ?? throw new InvalidDataException("Missing ellipses collection.")) + (long)(s.EllipseArcs?.Count ?? 0),
        CadArcsSection s => s.Arcs?.Count ?? throw new InvalidDataException("Missing arcs collection."),
        CadRectanglesSection s => s.Rectangles?.Count ?? throw new InvalidDataException("Missing rectangles collection."),
        CadPolylinesSection s => s.Polylines?.Count ?? throw new InvalidDataException("Missing polylines collection."),
        CadSplinesSection s => s.Splines?.Count ?? throw new InvalidDataException("Missing splines collection."),
        CadCompositePathsSection s => s.CompositePaths?.Count ?? throw new InvalidDataException("Missing composite paths collection."),
        CadTextsSection s => s.Texts?.Count ?? throw new InvalidDataException("Missing texts collection."),
        CadShapeTextsSection s => s.ShapeTexts?.Count ?? throw new InvalidDataException("Missing shape texts collection."),
        CadImagesSection s => s.Images?.Count ?? throw new InvalidDataException("Missing images collection."),
        CadOleObjectsSection s => s.OleObjects?.Count ?? throw new InvalidDataException("Missing OLE objects collection."),
        CadBlockReferencesSection s => s.BlockReferences?.Count ?? throw new InvalidDataException("Missing block references collection."),
        CadRegionsSection s => s.Regions?.Count ?? throw new InvalidDataException("Missing regions collection."),
        CadDimensionsSection s => s.Dimensions?.Count ?? throw new InvalidDataException("Missing dimensions collection."),
        _ => 0L
    });

    // Runs the loader's budgets and geometry checks on what is about to be written, so a save never produces a
    // file that cannot be reopened. The serialized budgets are checked per section while writing.
    private static void CheckSaveLimits(IEnumerable<ISectionPayload> payloads, CadDocumentLoadLimits limits, CancellationToken cancellationToken)
    {
        var sections = payloads.Select(p => p.Value).ToArray();
        RequireReopenable(() =>
        {
            limits.CheckEntities(CountEntities(sections));
            foreach (var section in sections) CadDocumentFiniteValidation.Validate(section, cancellationToken);
            CadDocumentReferenceValidation.ValidateExternalContent(
                sections.OfType<CadBlockReferencesSection>().FirstOrDefault() ?? new(),
                sections.OfType<CadImagesSection>().FirstOrDefault() ?? new(), limits, cancellationToken);
        });
    }

    private static void RequireReopenable(Action check)
    {
        try
        {
            check();
        }
        catch (InvalidDataException error)
        {
            throw new InvalidOperationException($"The drawing was not saved because the file could not be opened again. {error.Message}", error);
        }
    }

    private static TSection ReadRequiredSection<TSection>(
        IReadOnlyDictionary<CadSectionKind, SerializedSectionPayload> payloads,
        CadDocumentLoadLimits limits,
        CadSectionKind kind)
    {
        if (!payloads.TryGetValue(kind, out var section))
            throw new InvalidDataException($"Section not found: {kind}");

        return DeserializeSection<TSection>(section, limits);
    }

    private static TSection ReadOptionalSection<TSection>(
        IReadOnlyDictionary<CadSectionKind, SerializedSectionPayload> payloads,
        CadDocumentLoadLimits limits,
        CadSectionKind kind,
        TSection fallback)
    {
        return payloads.TryGetValue(kind, out var section)
            ? DeserializeSection<TSection>(section, limits)
            : fallback;
    }

    private static TSection DeserializeSection<TSection>(SerializedSectionPayload section, CadDocumentLoadLimits limits)
    {
        return CadSectionMigrationRegistry.ReadCurrent<TSection>(
            section.Entry.Kind,
            section.Entry.Version,
            section.Payload,
            limits.Secure(GetMessagePackOptions(section.Entry.Compression)));
    }

    private static IReadOnlyList<CadSectionEntry> ReadSectionEntries(
        CadFileHeader header,
        byte[] tableBytes,
        long fileLength)
    {
        using var reader = new BinaryReader(new MemoryStream(tableBytes, writable: false));
        var entries = new List<CadSectionEntry>(header.SectionCount);
        for (var index = 0; index < header.SectionCount; index++)
            entries.Add(CadContainerFormat.ReadSectionEntry(reader));

        ValidateSectionEntries(
            entries,
            fileLength,
            checked(header.SectionTableOffset + header.SectionTableLength));
        return entries;
    }

    private static void ValidateHeader(CadFileHeader header)
    {
        if (header.ContainerVersion != CadContainerFormat.CurrentContainerVersion)
            throw new NotSupportedException($"Unsupported .d2cad container version: {header.ContainerVersion}");
        if (header.SectionCount < 0 ||
            header.SectionCount > MaxSectionCount ||
            header.SectionCount > int.MaxValue / CadContainerFormat.SectionEntryLength ||
            header.SectionTableOffset < CadContainerFormat.FileHeaderLength ||
            header.SectionTableLength != header.SectionCount * CadContainerFormat.SectionEntryLength)
        {
            throw new InvalidDataException("Invalid .d2cad section table.");
        }
    }

    private static void ValidateSectionEntries(
        IReadOnlyList<CadSectionEntry> entries,
        long fileLength,
        long sectionTableEnd)
    {
        var kinds = new HashSet<CadSectionKind>();
        foreach (var entry in entries)
        {
            if (!kinds.Add(entry.Kind))
                throw new InvalidDataException($"Duplicate section: {entry.Kind}");

            ValidateSectionEntry(entry, fileLength, sectionTableEnd);
        }

        var previousPayloadEnd = sectionTableEnd;
        foreach (var entry in entries.OrderBy(static entry => entry.PayloadOffset))
        {
            if (entry.PayloadOffset < previousPayloadEnd)
            {
                throw new InvalidDataException(
                    $"Overlapping section payload: {entry.Kind}");
            }

            previousPayloadEnd = checked(entry.PayloadOffset + entry.PayloadLength);
        }
    }

    private static void ValidateSectionEntry(
        CadSectionEntry entry,
        long fileLength,
        long minimumPayloadOffset = 0)
    {
        if (entry.PayloadOffset < minimumPayloadOffset ||
            entry.PayloadLength < 0 ||
            entry.PayloadOffset > fileLength - entry.PayloadLength)
        {
            throw new InvalidDataException($"Invalid section bounds: {entry.Kind}");
        }
    }

    private static Queue<ISectionPayload> CreateSectionPayloads(CadDocument document)
    {
        var entities = CadDocumentMapper.IndexEntities(document);

        var payloads = new Queue<ISectionPayload>(
        [
            Capture(CadSectionKind.Document, CadDocumentMapper.ToDocumentSection(document)),
            Capture(CadSectionKind.Settings, CadDocumentMapper.ToSettingsSection(document)),
            Capture(CadSectionKind.Layers, CadDocumentMapper.ToLayerSection(document)),
            Capture(CadSectionKind.Styles, CadDocumentMapper.ToStylesSection(document)),
            Capture(CadSectionKind.Layouts, CadDocumentMapper.ToLayoutsSection(document)),
            Capture(CadSectionKind.Blocks, CadDocumentMapper.ToBlocksSection(document)),
            Capture(CadSectionKind.Lines, CadDocumentMapper.ToLinesSection(entities)),
            Capture(CadSectionKind.Circles, CadDocumentMapper.ToCirclesSection(entities)),
            Capture(CadSectionKind.Ellipses, CadDocumentMapper.ToEllipsesSection(entities)),
            Capture(CadSectionKind.Arcs, CadDocumentMapper.ToArcsSection(entities)),
            Capture(CadSectionKind.Rectangles, CadDocumentMapper.ToRectanglesSection(entities)),
            Capture(CadSectionKind.Polylines, CadDocumentMapper.ToPolylinesSection(entities)),
            Capture(CadSectionKind.Splines, CadDocumentMapper.ToSplinesSection(entities)),
            Capture(CadSectionKind.CompositePaths, CadDocumentMapper.ToCompositePathsSection(entities)),
            Capture(CadSectionKind.Texts, CadDocumentMapper.ToTextsSection(entities)),
            Capture(CadSectionKind.ShapeTexts, CadDocumentMapper.ToShapeTextsSection(entities)),
            Capture(CadSectionKind.Images, CadDocumentMapper.ToImagesSection(entities)),
            Capture(CadSectionKind.OleObjects, CadDocumentMapper.ToOleObjectsSection(entities)),
            Capture(CadSectionKind.BlockReferences, CadDocumentMapper.ToBlockReferencesSection(document, entities)),
            Capture(CadSectionKind.Dimensions, CadDimensionStorage.Capture(entities[typeof(Direct2dCad.Db.Data.Entities.CadDimension)]))
        ]);
        var regions = CadRegionStorage.Capture(entities[typeof(Direct2dCad.Db.Data.Entities.CadRegion)]);
        if (regions.Regions.Count > 0) payloads.Enqueue(Capture(CadSectionKind.Regions, regions));
        return payloads;
    }

    private static ISectionPayload Capture<TPayload>(CadSectionKind kind, TPayload payload) =>
        new SectionPayload<TPayload>(kind, payload);

    private static SerializedSection Serialize<TPayload>(CadSectionKind kind, TPayload payload, bool compress = true)
    {
        return compress
            ? new SerializedSection(kind, CadCompressionKind.MessagePackLz4BlockArray, MessagePackSerializer.Serialize(payload, Lz4Options))
            : new SerializedSection(kind, CadCompressionKind.None, MessagePackSerializer.Serialize(payload, NoCompressionOptions));
    }

    private static MessagePackSerializerOptions GetMessagePackOptions(CadCompressionKind compression)
    {
        return compression switch
        {
            CadCompressionKind.None => NoCompressionOptions,
            CadCompressionKind.MessagePackLz4BlockArray => Lz4Options,
            _ => throw new NotSupportedException($"Unsupported compression: {compression}")
        };
    }

    private static string PrepareDestinationPath(string filePath)
    {
        var destinationPath = Path.GetFullPath(filePath);
        if (Path.GetDirectoryName(destinationPath) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);
        return destinationPath;
    }

    private static string CreateTemporaryPath(string destinationPath)
    {
        var directory = Path.GetDirectoryName(destinationPath)
            ?? throw new InvalidDataException("Destination path has no parent directory.");
        var fileName = Path.GetFileName(destinationPath);
        return Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.tmp");
    }

    internal enum SaveStep { FlushedToDisk, Committing }

    /// <summary>Test seam: observes the save steps of this storage instance; none by default.</summary>
    internal Action<SaveStep>? SaveStepObserver { get; init; }

    // FlushAsync only empties managed buffers. The data must reach the disk before it replaces the old file,
    // or a power loss after the rename can leave an empty or torn drawing in its place.
    private void FlushToDisk(FileStream stream)
    {
        stream.Flush(flushToDisk: true);
        SaveStepObserver?.Invoke(SaveStep.FlushedToDisk);
    }

    private void CommitTemporaryFile(string temporaryPath, string destinationPath)
    {
        SaveStepObserver?.Invoke(SaveStep.Committing);
        File.Move(temporaryPath, destinationPath, overwrite: true);
    }

    internal static readonly TimeSpan StaleTemporaryFileAge = TimeSpan.FromHours(24);

    // A crash mid-save leaves ".<name>.<guid>.tmp" beside the drawing. Only this destination's temporary files
    // old enough that no save can still be writing them are removed, and nothing here may fail the save.
    private static void DeleteStaleTemporaryFiles(string destinationPath)
    {
        try
        {
            var prefix = $".{Path.GetFileName(destinationPath)}.";
            var cutoff = DateTime.UtcNow - StaleTemporaryFileAge;
            foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(destinationPath)!, prefix + "*.tmp"))
            {
                var name = Path.GetFileName(path);
                if (name.Length != prefix.Length + 36 || !name.StartsWith(prefix, StringComparison.Ordinal) ||
                    !name.EndsWith(".tmp", StringComparison.Ordinal) || !Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out _))
                    continue;
                try
                {
                    if (File.GetLastWriteTimeUtc(path) < cutoff) File.Delete(path);
                }
                catch
                {
                    // Locked or already removed by another process.
                }
            }
        }
        catch
        {
            // Cleanup is best effort; the directory may not be listable.
        }
    }

    private static void DeleteTemporaryFile(string temporaryPath)
    {
        try
        {
            File.Delete(temporaryPath);
        }
        catch
        {
            // A failed save must not hide its original exception because cleanup also failed.
        }
    }

    private sealed record SerializedSection(
        CadSectionKind Kind,
        CadCompressionKind Compression,
        byte[] Payload);

    private interface ISectionPayload
    {
        object Value { get; }
        SerializedSection Serialize(bool compress = true);
    }

    private sealed record SectionPayload<TPayload>(
        CadSectionKind Kind,
        TPayload Payload) : ISectionPayload
    {
        public object Value => Payload!;
        public SerializedSection Serialize(bool compress = true) =>
            CadDocumentStorage.Serialize(Kind, Payload, compress);
    }

    private sealed record SerializedSectionPayload(
        CadSectionEntry Entry,
        byte[] Payload);
}
