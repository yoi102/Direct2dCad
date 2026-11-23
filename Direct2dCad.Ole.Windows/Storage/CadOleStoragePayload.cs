using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace Direct2dCad.Ole.Windows;

internal sealed class CadOleStoragePayload(byte[] storageBytes, DVASPECT drawAspect, string name)
{
    private static readonly byte[] StorageMagic = Encoding.ASCII.GetBytes("D2CAD-OLE1");

    // Same envelope budget as the Avalonia host's OlePayload reader.
    internal const int MaximumPayloadBytes = 64 * 1024 * 1024;

    public byte[] StorageBytes { get; } = storageBytes;

    public DVASPECT DrawAspect { get; } = drawAspect;

    public string Name { get; } = name;

    public byte[] ToBytes()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);

        writer.Write(StorageMagic.Length);
        writer.Write(StorageMagic);
        writer.Write(Name ?? string.Empty);
        writer.Write((int)DrawAspect);
        writer.Write(StorageBytes.Length);
        writer.Write(StorageBytes);
        writer.Flush();

        return stream.ToArray();
    }

    public static CadOleStoragePayload FromBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length > MaximumPayloadBytes)
            throw new InvalidDataException("OLE storage payload exceeds its size budget.");

        using var stream = new MemoryStream(bytes);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

        // Lengths are untrusted file data and BinaryReader.ReadBytes allocates the
        // declared size up front, so each one is checked against the bytes that remain.
        var magicLength = reader.ReadInt32();
        if (magicLength != StorageMagic.Length)
            throw new InvalidDataException("Invalid OLE storage payload.");
        var magic = reader.ReadBytes(magicLength);
        if (!magic.SequenceEqual(StorageMagic))
            throw new InvalidDataException("Invalid OLE storage payload.");

        var nameLength = reader.Read7BitEncodedInt();
        if (nameLength < 0 || nameLength > stream.Length - stream.Position)
            throw new EndOfStreamException("OLE storage payload name is truncated.");
        var name = Encoding.UTF8.GetString(reader.ReadBytes(nameLength));
        var drawAspect = (DVASPECT)reader.ReadInt32();
        var storageLength = reader.ReadInt32();
        if (storageLength <= 0)
            throw new InvalidDataException("OLE storage payload is empty.");
        if (storageLength > stream.Length - stream.Position)
            throw new EndOfStreamException("OLE storage payload is truncated.");

        var storageBytes = reader.ReadBytes(storageLength);
        if (storageBytes.Length != storageLength)
            throw new EndOfStreamException("OLE storage payload is truncated.");

        return new CadOleStoragePayload(storageBytes, drawAspect, name);
    }
}
