using Direct2dCad.Db.Cad;
using Direct2dCad.IO.FileFormat.Container;
using Direct2dCad.IO.Versioning;

namespace Direct2dCad.IO;

public sealed partial class CadDocumentStorage
{
    /// <summary>
    /// Writes <paramref name="document"/> in the native <c>.d2cad</c> container format to a seekable
    /// <paramref name="destination"/> stream (for browser storage, downloads, or cloud object storage).
    /// </summary>
    public async Task SaveAsync(
        CadDocument document,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanSeek || !destination.CanWrite)
            throw new ArgumentException("Destination stream must be seekable and writable.", nameof(destination));
        if (document.IsReadOnly)
            throw new InvalidOperationException(document.CompatibilityNotice);
        cancellationToken.ThrowIfCancellationRequested();

        var payloads = CreateSectionPayloads(document);
        try
        {
            CheckSaveLimits(payloads, LoadLimits, cancellationToken);
            var startOffset = destination.Position;
            var tableOffset = CadContainerFormat.FileHeaderLength;
            var tableLength = checked(payloads.Count * CadContainerFormat.SectionEntryLength);
            var entries = new List<CadSectionEntry>(payloads.Count);
            destination.Position = checked(startOffset + tableOffset + tableLength);

            var budget = new CadDocumentLoadLimits.DecodeBudget(LoadLimits, cancellationToken);
            while (payloads.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var section = payloads.Dequeue().Serialize();
                RequireReopenable(() =>
                {
                    LoadLimits.CheckSectionBytes(section.Kind, section.Payload.Length);
                    budget.Validate(section.Payload, GetMessagePackOptions(section.Compression));
                });
                entries.Add(new CadSectionEntry(
                    section.Kind,
                    CadSectionMigrationRegistry.GetCurrentVersion(section.Kind),
                    section.Compression,
                    destination.Position - startOffset,
                    section.Payload.Length));
                await destination.WriteAsync(section.Payload, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var endOffset = destination.Position;
            RequireReopenable(() => LoadLimits.CheckFileBytes(endOffset - startOffset));
            destination.Position = startOffset;
            using (var writer = new BinaryWriter(destination, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                CadContainerFormat.WriteHeader(writer, new CadFileHeader(
                    CadContainerFormat.CurrentContainerVersion, entries.Count, tableOffset, tableLength));
                foreach (var entry in entries)
                    CadContainerFormat.WriteSectionEntry(writer, entry);
            }
            destination.Position = endOffset;
            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            payloads.Clear();
        }
    }

    /// <summary>
    /// Reads a <see cref="CadDocument"/> from a seekable <paramref name="source"/> stream
    /// (for browser uploads, virtual filesystems, or cloud storage).
    /// </summary>
    public async Task<CadDocument> LoadAsync(Stream source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanSeek || !source.CanRead)
            throw new ArgumentException("Source stream must be seekable and readable.", nameof(source));
        cancellationToken.ThrowIfCancellationRequested();

        var startOffset = source.Position;
        var length = source.Length - startOffset;
        CadContainerFormat.RequireHeader(length);
        var headerBytes = new byte[CadContainerFormat.FileHeaderLength];
        await source.ReadExactlyAsync(headerBytes, cancellationToken).ConfigureAwait(false);

        CadFileHeader header;
        using (var headerReader = new BinaryReader(new MemoryStream(headerBytes, writable: false)))
            header = CadContainerFormat.ReadHeader(headerReader);
        ValidateHeader(header);
        if (header.SectionTableOffset > length - header.SectionTableLength)
            throw new InvalidDataException("Section table extends beyond the end of the file.");

        source.Position = startOffset + header.SectionTableOffset;
        var tableBytes = new byte[header.SectionTableLength];
        await source.ReadExactlyAsync(tableBytes, cancellationToken).ConfigureAwait(false);
        var entries = ReadSectionEntries(header, tableBytes, length);
        LoadLimits.ValidateTable(entries, length);

        var payloads = new Dictionary<CadSectionKind, SerializedSectionPayload>(entries.Count);
        foreach (var entry in entries.OrderBy(static x => x.PayloadOffset))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateSectionEntry(entry, length);
            source.Position = startOffset + entry.PayloadOffset;
            var payload = new byte[entry.PayloadLength];
            await source.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
            if (!payloads.TryAdd(entry.Kind, new SerializedSectionPayload(entry, payload)))
                throw new InvalidDataException($"Duplicate section: {entry.Kind}");
        }

        return LoadFromPayloads(payloads, LoadLimits, cancellationToken);
    }
}
