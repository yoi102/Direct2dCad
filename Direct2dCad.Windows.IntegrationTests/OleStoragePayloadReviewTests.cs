using System.Text;
using Direct2dCad.Windows.Interop;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// An OLE object inside a .d2cad file is untrusted data: its length fields must be checked against
/// the bytes that are actually present before anything is allocated.
/// </summary>
public sealed class OleStoragePayloadReviewTests
{
    private const int Content = 1; // DVASPECT_CONTENT

    [Fact]
    public void ValidPayloadStillRoundTrips()
    {
        var payload = new OlePayload([1, 2, 3], Content, "Sheet");
        var read = OlePayload.Decode(payload.Encode());
        Assert.Equal(new byte[] { 1, 2, 3 }, read.Storage);
        Assert.Equal(Content, read.Aspect);
        Assert.Equal("Sheet", read.Name);
    }

    [Fact]
    public void StorageLengthClaimingTwoGigabytesIsRejectedWithoutAllocatingIt()
    {
        var bytes = Envelope(writer => { writer.Write("Sheet"); writer.Write(Content); writer.Write(int.MaxValue); writer.Write(new byte[16]); });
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
        var bytes = new OlePayload(new byte[64], Content, "Sheet").Encode();
        AssertRejected(bytes[..^10]);
        AssertRejected(bytes[..8]);
    }

    [Fact]
    public void PayloadOverTheEnvelopeBudgetIsRejected()
    {
        Assert.Throws<InvalidDataException>(() => new OlePayload(new byte[OlePayload.MaximumPayloadBytes], Content, "Sheet").Encode());
        var oversized = Envelope(writer =>
        {
            writer.Write("Sheet");
            writer.Write(Content);
            writer.Write(OlePayload.MaximumPayloadBytes);
            writer.Write(new byte[OlePayload.MaximumPayloadBytes]);
        });
        Assert.Throws<InvalidDataException>(() => OlePayload.Decode(oversized));
    }

    [Fact]
    public void OversizedEncodeRejectsBeforeAllocatingFullEnvelope()
    {
        var storage = new byte[OlePayload.MaximumPayloadBytes];
        var payload = new OlePayload(storage, Content, "Sheet");
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => payload.Encode());
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1024 * 1024, "Encode allocated the oversized payload before rejecting it.");
    }

    private static void AssertRejected(byte[] bytes)
    {
        var exception = Record.Exception(() => OlePayload.Decode(bytes));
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
