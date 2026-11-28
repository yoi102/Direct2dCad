using System.Buffers.Binary;
using System.Text;

namespace Direct2dCad.Windows.Interop;

/// <summary>
/// The D2CAD-OLE1 envelope both desktop hosts store an OLE object in: the object's name, its draw aspect and
/// its compound-file storage. It is untrusted file data, so every length is checked against the bytes that
/// are actually present before anything is allocated.
/// </summary>
public sealed record OlePayload(byte[] Storage, int Aspect, string Name)
{
    /// <summary>The largest envelope either host reads or writes.</summary>
    public const int MaximumPayloadBytes = 64 * 1024 * 1024;
    private const int MaximumNameBytes = 4096;
    private static ReadOnlySpan<byte> Magic => "D2CAD-OLE1"u8;

    public byte[] Encode()
    {
        var name = Name ?? string.Empty;
        var nameByteCount = Encoding.UTF8.GetByteCount(name);
        if (nameByteCount > MaximumNameBytes)
            throw new InvalidDataException("OLE object name exceeds its budget.");
        if (Aspect is not (1 or 2 or 4 or 8))
            throw new InvalidDataException("Invalid OLE drawing aspect.");
        if (Storage is null || Storage.Length == 0)
            throw new InvalidDataException("OLE storage is empty.");
        var totalLength = (long)sizeof(int) + Magic.Length + Get7BitEncodedIntLength(nameByteCount) + nameByteCount + sizeof(int) + sizeof(int) + Storage.Length;
        if (totalLength > MaximumPayloadBytes)
            throw new InvalidDataException("OLE payload exceeds its size budget.");
        using var stream = new MemoryStream((int)totalLength);
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        writer.Write(Magic.Length);
        writer.Write(Magic);
        writer.Write(name);
        writer.Write(Aspect);
        writer.Write(Storage.Length);
        writer.Write(Storage);
        writer.Flush();
        return stream.ToArray();
    }

    private static int Get7BitEncodedIntLength(int value)
    {
        var length = 1;
        var remaining = (uint)value;
        while (remaining >= 0x80)
        {
            remaining >>= 7;
            length++;
        }
        return length;
    }

    public static OlePayload Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaximumPayloadBytes) throw new InvalidDataException("OLE payload exceeds its size budget.");
        var rest = bytes;
        if (ReadInt32(ref rest) != Magic.Length || !Take(ref rest, Magic.Length).SequenceEqual(Magic))
            throw new InvalidDataException("Invalid OLE payload signature.");
        var nameLength = Read7BitEncodedInt(ref rest);
        if (nameLength > MaximumNameBytes) throw new InvalidDataException("OLE object name exceeds its budget.");
        var name = Encoding.UTF8.GetString(Take(ref rest, nameLength));
        var aspect = ReadInt32(ref rest);
        if (aspect is not (1 or 2 or 4 or 8)) throw new InvalidDataException("Invalid OLE drawing aspect.");
        var length = ReadInt32(ref rest);
        if (length <= 0) throw new InvalidDataException("OLE storage is empty.");
        return new(Take(ref rest, length).ToArray(), aspect, name);
    }

    private static ReadOnlySpan<byte> Take(ref ReadOnlySpan<byte> rest, int count)
    {
        if (count < 0 || count > rest.Length) throw new EndOfStreamException("OLE payload is truncated.");
        var taken = rest[..count]; rest = rest[count..]; return taken;
    }

    private static int ReadInt32(ref ReadOnlySpan<byte> rest) => BinaryPrimitives.ReadInt32LittleEndian(Take(ref rest, 4));

    // BinaryWriter's string length prefix: seven bits per byte, low bits first, at most five bytes.
    private static int Read7BitEncodedInt(ref ReadOnlySpan<byte> rest)
    {
        uint value = 0;
        for (var shift = 0; shift < 35; shift += 7)
        {
            var current = Take(ref rest, 1)[0];
            if (shift == 28 && current > 0b_1111) throw new InvalidDataException("Invalid OLE payload name length.");
            value |= (uint)(current & 0x7F) << shift;
            if ((current & 0x80) == 0) return value > int.MaxValue ? throw new InvalidDataException("Invalid OLE payload name length.") : (int)value;
        }
        throw new InvalidDataException("Invalid OLE payload name length.");
    }
}
