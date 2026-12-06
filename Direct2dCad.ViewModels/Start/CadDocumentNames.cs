using Direct2dCad.Db.Cad;
using Direct2dCad.IO;
using Direct2dCad.Lang;

namespace Direct2dCad.ViewModels.Start;

/// <summary>
/// The name a drawing shows on its tab, in the document explorer and in its recovery copies. A name the program
/// chose (a new drawing's default, a template, the sample drawing, a recovery copy, an imported DXF file, or the file
/// the drawing was last saved to) follows the file the drawing is saved to or opened from. A name the user typed is kept.
/// </summary>
public static class CadDocumentNames
{
    public static string FromFilePath(string filePath) => Path.GetFileNameWithoutExtension(filePath.AsSpan().TrimEnd()).ToString();

    /// <summary>
    /// True when the program chose <paramref name="document"/>'s name. What was recorded, in this session or in the
    /// file the drawing was opened from, decides; a drawing without a record (such as one opened from a file written
    /// before files stored it) has its name judged by <see cref="IsAutomatic(string?, string?)"/>.
    /// </summary>
    /// <param name="previousFilePath">The file the drawing was saved to or opened from before, if any.</param>
    public static bool IsAutomatic(CadDocument document, string? previousFilePath = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        return CadDocumentNameOrigin.Get(document) switch
        {
            CadDocumentNameSource.User => false,
            CadDocumentNameSource.Program => true,
            _ => IsAutomatic(document.Name, previousFilePath),
        };
    }

    /// <summary>True when <paramref name="name"/> looks chosen by the program rather than typed by the user.</summary>
    /// <param name="previousFilePath">The file the drawing was saved to or opened from before, if any.</param>
    public static bool IsAutomatic(string? name, string? previousFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        if (string.Equals(name, CadDocument.DefaultName, StringComparison.Ordinal)) return true;
        if (CadEngineeringTemplates.Keys.Contains(name, StringComparer.Ordinal)) return true;
        // A drawing keeps these in the language it was named under, which need not be the current one.
        if (CadUiText.GetInEveryLanguage("StartSampleDrawingName").Contains(name, StringComparer.Ordinal)) return true;
        if (CadUiText.GetInEveryLanguage(LangKeys.RecoveredSuffix).Any(suffix => name.EndsWith(Suffix(suffix), StringComparison.Ordinal)))
            return true;
        return !string.IsNullOrWhiteSpace(previousFilePath) &&
            string.Equals(name, FromFilePath(previousFilePath), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The name of a drawing opened from a recovery copy of a drawing named <paramref name="name"/>.</summary>
    public static string Recovered(string name) => name + Suffix(CadUiText.Get(LangKeys.RecoveredSuffix));

    private static string Suffix(string recovered) => " · " + recovered;
}
