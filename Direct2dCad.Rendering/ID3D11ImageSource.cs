namespace Direct2dCad.Rendering;

public interface ID3D11ImageSource
{
    int SurfaceWidth { get; }
    int SurfaceHeight { get; }
    void SetSize(int width, int height);
    void SetSurface(nint surface9Ptr);
    void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null);
    void Invalidate();
    void Invalidate(IntRect dirtyRect);
    void Invalidate(IReadOnlyList<IntRect> dirtyRects);

    /// <summary>
    /// True when the host shows frames through the D3D9 surface passed to <see cref="SetSurface"/> (WPF's
    /// D3DImage). A host that takes GPU frames another way returns false, and the renderer then creates no
    /// D3D9 device or shared surface and skips the per-frame copy into it.
    /// </summary>
    bool UsesD3D9Surface => true;
}
