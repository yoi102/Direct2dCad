using System.Text;
using Direct2dCad.Windows.Interop;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// Both desktop hosts keep their OLE sessions in the shared Windows.Interop host (OleHost), which took over the
/// rules each host used to keep on its own: the WPF host's UI-thread-only draws, region clamping, aspect ratio
/// fallback and edit-close notification, and the Avalonia host's envelope limits and per-entity release.
/// </summary>
public sealed class OleHostConvergenceReviewTests
{
    [Fact]
    public void EnvelopeWrittenTheWayTheWpfHostWroteItDecodesAndEncodesByteForByte()
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            var magic = Encoding.ASCII.GetBytes("D2CAD-OLE1");
            writer.Write(magic.Length); writer.Write(magic); writer.Write("図面 sheet.xlsx"); writer.Write(1); writer.Write(3); writer.Write(new byte[] { 7, 8, 9 });
        }
        var written = stream.ToArray();

        var payload = OlePayload.Decode(written);

        Assert.Equal("図面 sheet.xlsx", payload.Name);
        Assert.Equal(written, payload.Encode());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(16)]
    public void EnvelopeWithAnUnknownDrawAspectIsRejected(int aspect)
    {
        Assert.Throws<InvalidDataException>(() => new OlePayload([1, 2, 3], aspect, "Sheet").Encode());
        Assert.Throws<InvalidDataException>(() => OlePayload.Decode(WriteRawEnvelope("Sheet", aspect, [1, 2, 3])));
    }

    [Fact]
    public void EnvelopeWithANameOverItsBudgetIsRejected()
    {
        var oversize = new string('x', 4097);
        Assert.Throws<InvalidDataException>(() => new OlePayload([1, 2, 3], 1, oversize).Encode());
        Assert.Throws<InvalidDataException>(() => OlePayload.Decode(WriteRawEnvelope(oversize, 1, [1, 2, 3])));
        Assert.Equal(new string('x', 4096), OlePayload.Decode(new OlePayload([1], 1, new string('x', 4096)).Encode()).Name);
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public Task HostValidatesConstructorBeforeApartmentAndChecksThreadOnEndEditSessions() =>
        RunOnStaThreadAsync(() =>
        {
            Assert.Throws<ArgumentNullException>(() => new OleHost<long>(null!));
            var disposed = new OleHost<long>(_ => { });
            disposed.Dispose();
            Assert.Throws<ObjectDisposedException>(() => disposed.EndEditSessions(Guid.NewGuid()));
        });

    [Theory]
    [InlineData(400, 300, 400.0 / 300)]
    [InlineData(0, 300, 4.0 / 3)]
    [InlineData(400, 0, 4.0 / 3)]
    [InlineData(-400, 300, 4.0 / 3)]
    [InlineData(int.MaxValue, 1, 1e6)]
    public void NaturalAspectRatioIsClampedAndFallsBackToFourThirds(int width, int height, double expected) =>
        Assert.Equal(expected, OleSession.ResolveAspectRatio(width, height), 9);

    [Fact]
    public void RegionsAreClampedToTheTileBudgetAndKeptInsideTheObject()
    {
        Assert.Equal((100, 80, 0, 0, 100, 80), OleHost<long>.ClampRegion(100, 80, 0, 0, 100, 80));
        Assert.Equal((5000, 4000, 2952, 0, 2048, 2048), OleHost<long>.ClampRegion(5000, 4000, 4000, -5, 3000, 3000));
        Assert.Equal((10, 1, 0, 0, 10, 1), OleHost<long>.ClampRegion(10, 0, 3, 2, 64, 64));
        Assert.Equal((1_048_576, 1, 1_046_528, 0, 2048, 1), OleHost<long>.ClampRegion(int.MaxValue, 1, int.MaxValue, 0, 4096, 1));
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public async Task HostRefusesCallsFromOtherThreadsBeforeTheyTouchASessionAndReleasesPerEntity()
    {
        var payload = await CreatePayloadAsync();
        await RunOnStaThreadAsync(() =>
        {
            using var host = new OleHost<long>(_ => throw new InvalidOperationException("No update is expected."));
            var view = Guid.NewGuid();
            Exception? foreign = null;
            var thread = new Thread(() => foreign = Record.Exception(() => host.Draw(view, 1, Guid.Empty, payload, 32, 32, 0, 0, 32, 32)));
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            Assert.IsType<InvalidOperationException>(foreign);
            Assert.Equal(0, host.SessionCount);

            var tile = host.Draw(view, 1, Guid.Empty, payload, 32, 32, 0, 0, 32, 32);
            Assert.Equal((32, 32, 128, 32 * 32 * 4), (tile.Width, tile.Height, tile.Stride, tile.Pixels.Length));
            host.Draw(view, 1, Guid.NewGuid(), payload, 32, 32, 0, 0, 32, 32);
            host.Draw(view, 2, Guid.Empty, payload, 32, 32, 0, 0, 32, 32);
            var transient = Guid.NewGuid();
            host.Draw(view, null, transient, payload, 32, 32, 0, 0, 32, 32);
            Assert.Equal(4, host.SessionCount);

            host.ReleaseRenderSession(view, 1);
            Assert.Equal(2, host.SessionCount);
            host.ReleaseTransientRenderSession(view, transient);
            Assert.Equal(1, host.SessionCount);
            host.ReleaseRenderSessions(view);
            Assert.Equal(0, host.SessionCount);
        });
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public async Task ServerHidingItsWindowIsAPersistedUpdate()
    {
        var payload = OlePayload.Decode(await CreatePayloadAsync());
        await RunOnStaThreadAsync(() =>
        {
            using var apartment = new OleApartment();
            using var session = OleSession.Load(payload.Storage, payload.Aspect);
            var notifications = new List<bool>();
            session.Changed = notifications.Add;

            session.Site!.OnShowWindow(true);
            session.Site.OnShowWindow(false);

            Assert.Equal([true], notifications);
            Assert.True(session.HasViewAdvise);
        });
    }

    private static byte[] WriteRawEnvelope(string name, int aspect, byte[] storage)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            var magic = Encoding.ASCII.GetBytes("D2CAD-OLE1");
            writer.Write(magic.Length);
            writer.Write(magic);
            writer.Write(name);
            writer.Write(aspect);
            writer.Write(storage.Length);
            writer.Write(storage);
        }
        return stream.ToArray();
    }

    private static async Task<byte[]> CreatePayloadAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"Direct2dCad-OleHost-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(path, "Direct2dCad OLE host");
            byte[] payload = [];
            await RunOnStaThreadAsync(() =>
            {
                using var apartment = new OleApartment();
                using var source = OleSession.FromFile(path);
                payload = source.CreateSnapshot().Payload;
            });
            return payload;
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static Task RunOnStaThreadAsync(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { action(); completion.SetResult(); }
            catch (Exception exception) { completion.SetException(exception); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
}
