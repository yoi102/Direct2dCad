using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Transient;

namespace Direct2dCad.Windows.IntegrationTests;

public sealed class OleTransientReleaseTests
{
    [Fact]
    public void ClosingTheRendererReleasesTheSessionsOfTransientOlePreviews()
    {
        // The host opens a render session for each transient OLE preview it paints. Clearing the
        // renderer's caches (on close, device reset or budget pressure) must hand those sessions back.
        var renderId = Guid.NewGuid();
        var requested = new List<CadOleRenderKey>();
        var released = new List<CadOleRenderKey>();
        var document = CadDocument.Create("Transient OLE");
        var viewport = new CadViewport();
        viewport.SetSize(64, 64);
        viewport.SetView(1, new(32, 32));
        var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(64, 64);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions { DrawGrid = false, DrawOrigin = false, DrawGripHandles = false });
        host.SetOleDrawCallback(request =>
        {
            requested.Add(request.RenderKey);
            return new CadOleRenderData(request.PixelWidth, request.PixelHeight, request.PixelWidth * 4,
                Enumerable.Repeat((byte)200, request.PixelWidth * request.PixelHeight * 4).ToArray());
        });
        host.SetOleReleaseCallback(released.Add);
        var transient = new CadTransientScene();
        transient.Replace([new CadTransientOleObject(CadRectD.FromXYWH(-10, -10, 20, 20), new byte[] { 1, 2, 3 },
            CadTransientStyle.PastePreview, SourceEntityId: null, renderId)]);
        host.SetTransientScene(transient);
        host.Render(CadRenderInvalidation.Full);
        Assert.Contains(CadOleRenderKey.ForTransient(renderId), requested);

        host.Dispose();

        Assert.Contains(CadOleRenderKey.ForTransient(renderId), released);
    }

    private sealed class ImageSource : ID3D11ImageSource
    {
        public int SurfaceWidth => 64;
        public int SurfaceHeight => 64;
        public void SetSize(int width, int height) { }
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}
