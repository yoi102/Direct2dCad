using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Export;

/// <summary>
/// A BGRA bitmap with straight (not premultiplied) alpha, top row first.
/// </summary>
public sealed record CadExportRaster(int PixelWidth, int PixelHeight, int Stride, byte[] Pixels)
{
    internal bool IsValid =>
        PixelWidth > 0 &&
        PixelHeight > 0 &&
        Pixels is not null &&
        Stride >= (long)PixelWidth * 4 &&
        Pixels.LongLength >= (long)Stride * (PixelHeight - 1) + (long)PixelWidth * 4;
}

/// <summary>
/// Draws an OLE object's content into a bitmap of the given size, or returns null when it cannot (no OLE server,
/// a timeout). The vector exporters then draw the object's frame and report it.
/// </summary>
public delegate CadExportRaster? CadExportOleRasterizer(CadOleObject oleObject, int pixelWidth, int pixelHeight);

/// <summary>
/// What a vector export could not reproduce, as "kind: count" entries. Keys match the DXF loss report
/// (CadDxfReportText), so the same translations apply.
/// </summary>
public sealed class CadExportReport
{
    /// <summary>OLE objects drawn as their frame because their content could not be drawn.</summary>
    public const string OleObjectKey = "OLE object";

    /// <summary>Hatches omitted because the document or page hatch-line budget was reached.</summary>
    public const string FillOmittedKey = "Fill omitted";

    /// <summary>Block references skipped because the expanded block-instance budget was reached.</summary>
    public const string BlockExpansionLimitKey = "Block expansion limit reached";

    private readonly Dictionary<string, int> _losses = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, int> Losses => _losses;

    internal void Add(string key) => _losses[key] = _losses.TryGetValue(key, out var count) ? count + 1 : 1;
}

/// <summary>
/// The space-level rules every export (SVG, PDF and PNG) shares, so they show the same content.
/// </summary>
public static class CadExportContent
{
    /// <summary>
    /// Bounds of what is drawn in <paramref name="blockId"/> (model space or a block being edited): visible entities
    /// on visible, thawed layers. Empty when nothing is drawn.
    /// </summary>
    public static CadRectD ComputeBounds(CadDocument document, BlockId blockId)
    {
        ArgumentNullException.ThrowIfNull(document);
        return CadExportGeometryHelper.ComputeContentBounds(document, blockId);
    }
}
