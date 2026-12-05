using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;

namespace Direct2dCad.Rendering.Direct2D.Scene;

/// <summary>
/// The document settings that recorded or rasterized entity output depends on: the background (inverted text is
/// knocked out in it) and the unit and precisions measured text is written in. A view settings change is raised
/// for snap, grid and origin settings as well, which touch none of that output: toggling snap in a large drawing
/// threw away every tile, chunk and block recording. Caches compare this instead.
/// </summary>
internal readonly record struct Direct2DContentSettings(
    CadColor BackgroundColor,
    CadUnit Unit,
    int LengthPrecision,
    int AnglePrecision)
{
    public static Direct2DContentSettings From(CadDocument document) => new(
        document.ViewSettings.BackgroundColor,
        document.DocumentSettings.Unit,
        document.DocumentSettings.LengthPrecision,
        document.DocumentSettings.AnglePrecision);

    /// <summary>
    /// Whether the settings differ from <paramref name="known"/>, which then holds the current ones. Settings
    /// not seen before count as changed.
    /// </summary>
    public static bool Changed(ref Direct2DContentSettings? known, CadDocument document)
    {
        var current = From(document);
        var changed = known != current;
        known = current;
        return changed;
    }
}
