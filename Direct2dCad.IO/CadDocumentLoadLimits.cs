using System.Runtime.ExceptionServices;
using Direct2dCad.IO.FileFormat.Container;
using MessagePack;
using MessagePack.Formatters;

namespace Direct2dCad.IO;

/// <summary>
/// Budgets for opening untrusted drawings. Saving checks the same budgets, so a saved file always reopens.
/// The defaults admit MaximumEntities of any fixed-size entity in one section: MaximumValues gives 64 stored
/// values per entity (a line needs 27, a text 36) and MaximumSectionBytes about 530 bytes (a dimension needs 386).
/// A hostile file is still capped at 512 MB read, 512 MB decompressed in total and 64M scanned values.
/// </summary>
public sealed record CadDocumentLoadLimits
{
    public long MaximumFileBytes { get; init; } = 512L * 1024 * 1024;
    public int MaximumSectionBytes { get; init; } = 512 * 1024 * 1024;
    public long MaximumDecodedBytes { get; init; } = 512L * 1024 * 1024;
    public long MaximumEmbeddedBytes { get; init; } = 256L * 1024 * 1024;
    public int MaximumCollectionItems { get; init; } = 1_000_000;
    public int MaximumEntities { get; init; } = 1_000_000;
    public long MaximumValues { get; init; } = 64_000_000;
    public int MaximumDepth { get; init; } = 64;
    public int MaximumBlockDepth { get; init; } = 32;
    public long MaximumExpandedBlockInstances { get; init; } = 1_000_000;
    public long MaximumImagePixels { get; init; } = 64L * 1024 * 1024;
    public int MaximumStringBytes { get; init; } = 16 * 1024 * 1024;

    internal void ValidateTable(IReadOnlyList<CadSectionEntry> entries, long fileLength)
    {
        CheckFileBytes(fileLength);
        foreach (var entry in entries) CheckSectionBytes(entry.Kind, entry.PayloadLength);
    }

    internal void CheckFileBytes(long length)
    {
        if (length > MaximumFileBytes) throw Exceeded(nameof(MaximumFileBytes), MaximumFileBytes, "bytes in the file");
    }

    internal void CheckSectionBytes(CadSectionKind kind, long length)
    {
        if (length > MaximumSectionBytes) throw Exceeded(nameof(MaximumSectionBytes), MaximumSectionBytes, $"bytes in its {kind} section");
    }

    internal void CheckEntities(long count)
    {
        if (count > MaximumEntities) throw Exceeded(nameof(MaximumEntities), MaximumEntities, "entities");
    }

    internal static InvalidDataException Exceeded(string limit, long value, string what) =>
        new($"The drawing exceeds the load limit {limit}: it has more than {value} {what}.");

    internal MessagePackSerializerOptions Secure(MessagePackSerializerOptions options, int? maxDecompressedBytes = null) => options.WithSecurity(
        MessagePackSecurity.UntrustedData.WithMaximumObjectGraphDepth(MaximumDepth)
            .WithMaximumDecompressedSize(Math.Max(0, maxDecompressedBytes ?? MaximumSectionBytes)));

    internal sealed class DecodeBudget(CadDocumentLoadLimits limits, CancellationToken token)
    {
        private long _decoded, _embedded, _values;
        internal long Values => _values;
        internal long DecodedBytes => _decoded;
        public byte[]? Validate(byte[] payload, MessagePackSerializerOptions options, bool captureUncompressed = false)
        {
            var remaining = limits.MaximumDecodedBytes - _decoded;
            if (remaining < 0)
                throw Exceeded(nameof(MaximumDecodedBytes), limits.MaximumDecodedBytes, "decompressed bytes");
            var sectionLimit = (int)Math.Min(limits.MaximumSectionBytes, remaining);
            Stamp stamp;
            try
            {
                stamp = MessagePackSerializer.Deserialize<Stamp>(payload,
                    limits.Secure(options, sectionLimit).WithResolver(new StampResolver(this, captureUncompressed)), token);
            }
            catch (MessagePackSerializationException error) when (error.InnerException is InvalidDataException inner)
            {
                // MessagePack reports formatter errors as "Failed to deserialize ...Stamp value"; surface the budget itself.
                ExceptionDispatchInfo.Throw(inner);
                throw;
            }
            catch (MessagePackSerializationException error) when (error.InnerException is MessagePackSerializationException { InnerException: null } lz4 &&
                                                                   lz4.Message.Contains("decompressed", StringComparison.OrdinalIgnoreCase))
            {
                if (sectionLimit < limits.MaximumSectionBytes)
                    throw new InvalidDataException(
                        $"The drawing exceeds the load limit {nameof(MaximumDecodedBytes)}: it has more than {limits.MaximumDecodedBytes} decompressed bytes.", error);
                throw new InvalidDataException(
                    $"The drawing exceeds the load limit {nameof(MaximumSectionBytes)}: a section has more than {limits.MaximumSectionBytes} bytes once decompressed.", error);
            }
            _decoded = checked(_decoded + stamp.Bytes);
            if (_decoded > limits.MaximumDecodedBytes)
                throw Exceeded(nameof(MaximumDecodedBytes), limits.MaximumDecodedBytes, "decompressed bytes");
            return stamp.UncompressedBytes;
        }
        private void Scan(ref MessagePackReader reader, int depth)
        {
            if (++_values > limits.MaximumValues) throw Exceeded(nameof(MaximumValues), limits.MaximumValues, "stored values");
            if (depth > limits.MaximumDepth) throw Exceeded(nameof(MaximumDepth), limits.MaximumDepth, "levels of nesting");
            if ((_values & 1023) == 0) token.ThrowIfCancellationRequested();
            switch (reader.NextMessagePackType)
            {
                case MessagePackType.Array:
                    var count = reader.ReadArrayHeader();
                    CheckCount(count);
                    for (var i = 0; i < count; i++) Scan(ref reader, depth + 1);
                    break;
                case MessagePackType.Map:
                    var pairs = reader.ReadMapHeader();
                    CheckCount(pairs);
                    for (var i = 0; i < pairs; i++) { Scan(ref reader, depth + 1); Scan(ref reader, depth + 1); }
                    break;
                case MessagePackType.Binary:
                    _embedded = checked(_embedded + (reader.ReadBytes()?.Length ?? 0));
                    if (_embedded > limits.MaximumEmbeddedBytes)
                        throw Exceeded(nameof(MaximumEmbeddedBytes), limits.MaximumEmbeddedBytes, "bytes of embedded content");
                    break;
                case MessagePackType.String:
                    if ((reader.ReadStringSequence()?.Length ?? 0) > limits.MaximumStringBytes)
                        throw Exceeded(nameof(MaximumStringBytes), limits.MaximumStringBytes, "bytes in one string");
                    break;
                default: reader.Skip(); break;
            }
        }
        private void CheckCount(int count)
        {
            if (count > limits.MaximumCollectionItems)
                throw Exceeded(nameof(MaximumCollectionItems), limits.MaximumCollectionItems, "items in one collection");
        }
        internal readonly record struct Stamp(long Bytes, byte[]? UncompressedBytes);
        private sealed class StampResolver(DecodeBudget budget, bool captureUncompressed) : IFormatterResolver
        {
            public IMessagePackFormatter<T>? GetFormatter<T>() => typeof(T) == typeof(Stamp)
                ? (IMessagePackFormatter<T>)(object)new StampFormatter(budget, captureUncompressed) : null;
        }
        [ExcludeFormatterFromSourceGeneratedResolver]
        internal sealed class StampFormatter(DecodeBudget budget, bool captureUncompressed) : IMessagePackFormatter<Stamp>
        {
            public void Serialize(ref MessagePackWriter writer, Stamp value, MessagePackSerializerOptions options) => throw new NotSupportedException();
            public Stamp Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
            {
                var sequence = reader.Sequence;
                var start = reader.Consumed;
                budget.Scan(ref reader, 0);
                if (!reader.End) throw new InvalidDataException("Trailing data in a drawing section.");
                byte[]? captured = null;
                if (captureUncompressed)
                {
                    captured = new byte[sequence.Length];
                    System.Buffers.BuffersExtensions.CopyTo(sequence, captured);
                }
                return new(reader.Consumed - start, captured);
            }
        }
    }
}
