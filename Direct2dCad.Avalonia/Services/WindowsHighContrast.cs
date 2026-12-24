using System.Runtime.InteropServices;

namespace Direct2dCad.Avalonia.Services;

internal static partial class WindowsHighContrast
{
    public static void Install() => HighContrastPalette.SystemColorProvider = GetSysColor;

    [LibraryImport("user32.dll")]
    private static partial uint GetSysColor(int index);
}
