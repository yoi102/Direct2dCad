using Direct2dCad.Db.Cad;
using Direct2dCad.Lang;

namespace Direct2dCad.ViewModels.Start;

/// <summary>
/// The name a drawing shows on its tab, in the document explorer and in its recovery copies. A name the program
/// chose (a new drawing's default, a template, the sample drawing, a recovery copy, or the file the drawing was last
/// saved to) follows the file the drawing is saved to or opened from. A name the user typed is kept.
/// </summary>
public static class CadDocumentNames
{
    public static string FromFilePath(string filePath) => Path.GetFileNameWithoutExtension(filePath.AsSpan().TrimEnd()).ToString();

    /// <summary>True when <paramref name="name"/> was chosen by the program rather than typed by the user.</summary>
    /// <param name="previousFilePath">The file the drawing was saved to or opened from before, if any.</param>
    public static bool IsAutomatic(string? name, string? previousFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        if (string.Equals(name, CadDocument.DefaultName, StringComparison.Ordinal)) return true;
        if (CadEngineeringTemplates.Keys.Contains(name, StringComparer.Ordinal)) return true;
        if (string.Equals(name, CadUiText.Get("StartSampleDrawingName"), StringComparison.Ordinal)) return true;
        if (name.EndsWith(RecoveredNameSuffix, StringComparison.Ordinal)) return true;
        return !string.IsNullOrWhiteSpace(previousFilePath) &&
            string.Equals(name, FromFilePath(previousFilePath), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The name of a drawing opened from a recovery copy of a drawing named <paramref name="name"/>.</summary>
    public static string Recovered(string name) => name + RecoveredNameSuffix;

    private static string RecoveredNameSuffix => " · " + CadUiText.Get(LangKeys.RecoveredSuffix);
}
