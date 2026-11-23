using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Direct2dCad.Ole.Windows;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// An OLE object inside a .d2cad file is untrusted data: its length fields must be checked against
/// the bytes that are actually present before anything is allocated.
/// </summary>
public sealed class OleStoragePayloadReviewTests
{
    [Fact]
    public void ValidPayloadStillRoundTrips()
    {
        var payload = new CadOleStoragePayload([1, 2, 3], DVASPECT.DVASPECT_CONTENT, "Sheet");
        var read = CadOleStoragePayload.FromBytes(payload.ToBytes());
        Assert.Equal(new byte[] { 1, 2, 3 }, read.StorageBytes);
        Assert.Equal(DVASPECT.DVASPECT_CONTENT, read.DrawAspect);
        Assert.Equal("Sheet", read.Name);
    }

    [Fact]
    public void StorageLengthClaimingTwoGigabytesIsRejectedWithoutAllocatingIt()
    {
        var bytes = Envelope(writer => { writer.Write("Sheet"); writer.Write((int)DVASPECT.DVASPECT_CONTENT); writer.Write(int.MaxValue); writer.Write(new byte[16]); });
        AssertRejectedCheaply(bytes);
    }

    [Fact]
    public void MagicLengthClaimingTwoGigabytesIsRejectedWithoutAllocatingIt()
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true)) { writer.Write(int.MaxValue); writer.Write(new byte[32]); }
        AssertRejectedCheaply(stream.ToArray());
    }

    [Fact]
    public void NameLengthPastTheEndIsRejectedWithoutAllocatingIt()
    {
        var bytes = Envelope(writer => { writer.Write7BitEncodedInt(int.MaxValue); writer.Write(new byte[16]); });
        AssertRejectedCheaply(bytes);
    }

    [Fact]
    public void TruncatedStorageIsRejected()
    {
        var bytes = new CadOleStoragePayload(new byte[64], DVASPECT.DVASPECT_CONTENT, "Sheet").ToBytes();
        AssertRejected(bytes[..^10]);
        AssertRejected(bytes[..8]);
    }

    [Fact]
    public void PayloadOverTheEnvelopeBudgetIsRejected()
    {
        var oversized = new CadOleStoragePayload(new byte[CadOleStoragePayload.MaximumPayloadBytes], DVASPECT.DVASPECT_CONTENT, "Sheet").ToBytes();
        Assert.Throws<InvalidDataException>(() => CadOleStoragePayload.FromBytes(oversized));
    }

    private static void AssertRejected(byte[] bytes)
    {
        var exception = Record.Exception(() => CadOleStoragePayload.FromBytes(bytes));
        Assert.True(exception is InvalidDataException or EndOfStreamException, $"Unexpected result: {exception}");
    }

    // A crafted header must fail before BinaryReader.ReadBytes allocates the declared size.
    private static void AssertRejectedCheaply(byte[] bytes)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        AssertRejected(bytes);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1024 * 1024, "The reader allocated the declared length up front.");
    }

    private static byte[] Envelope(Action<BinaryWriter> rest)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            var magic = Encoding.ASCII.GetBytes("D2CAD-OLE1");
            writer.Write(magic.Length);
            writer.Write(magic);
            rest(writer);
        }
        return stream.ToArray();
    }
}
