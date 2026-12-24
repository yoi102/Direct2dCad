using System.Runtime.Versioning;
using global::Avalonia.Media.Fonts;
using SkiaSharp;

namespace Direct2dCad.Browser.Services;

/// <summary>
/// Registers a runtime-fetched Pan-CJK OpenType/TrueType font into Avalonia's <see cref="global::Avalonia.Media.FontManager"/>
/// so Simplified Chinese, Japanese (Hiragana/Katakana/Kanji), and geometric UI symbols render cleanly in WebAssembly.
/// </summary>
[SupportedOSPlatform("browser")]
internal sealed class BrowserCjkFontCollection : FontCollectionBase
{
    public static readonly Uri CollectionKey = new("fonts:CadCjk", UriKind.Absolute);

    private byte[]? _fontBytes;

    public BrowserCjkFontCollection(byte[] fontBytes)
    {
        _fontBytes = fontBytes;
        FamilyName = DetectFamilyName(fontBytes) ?? "Noto Sans CJK JP";
    }

    public override Uri Key => CollectionKey;

    public string FamilyName { get; private set; }

    public void Load()
    {
        var bytes = _fontBytes;
        _fontBytes = null;
        if (bytes is null || bytes.Length == 0)
            return;

        using var stream = new MemoryStream(bytes, writable: false);
        if (TryAddGlyphTypeface(stream, out var glyphTypeface) && glyphTypeface is not null &&
            !string.IsNullOrWhiteSpace(glyphTypeface.FamilyName))
        {
            FamilyName = glyphTypeface.FamilyName;
        }
    }

    public static string DetectFamilyName(byte[] bytes)
    {
        try
        {
            using var data = SKData.CreateCopy(bytes);
            using var typeface = SKTypeface.FromData(data);
            return string.IsNullOrWhiteSpace(typeface?.FamilyName) ? "Noto Sans CJK JP" : typeface.FamilyName;
        }
        catch
        {
            return "Noto Sans CJK JP";
        }
    }
}
