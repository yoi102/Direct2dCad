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
    public const string DefaultFamilyName = "Noto Sans CJK JP";

    public static BrowserCjkFontCollection? Current { get; private set; }

    private byte[]? _pendingBytes;
    private bool _loaded;

    public BrowserCjkFontCollection(byte[]? fontBytes)
    {
        _pendingBytes = fontBytes;
        FamilyName = fontBytes is { Length: > 0 } ? DetectFamilyName(fontBytes) : DefaultFamilyName;
        Current = this;
    }

    public override Uri Key => CollectionKey;

    public string FamilyName { get; private set; }

    public bool IsLoaded => _loaded;

    public void Load()
    {
        var bytes = _pendingBytes;
        _pendingBytes = null;
        if (bytes is { Length: > 0 })
            LoadBytes(bytes);
    }

    public bool LoadBytes(byte[] bytes)
    {
        if (_loaded || bytes is null || bytes.Length == 0)
            return false;

        using var stream = new MemoryStream(bytes, writable: false);
        if (TryAddGlyphTypeface(stream, out var glyphTypeface) && glyphTypeface is not null)
        {
            if (!string.IsNullOrWhiteSpace(glyphTypeface.FamilyName))
                FamilyName = glyphTypeface.FamilyName;
            _loaded = true;
            return true;
        }
        return false;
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
