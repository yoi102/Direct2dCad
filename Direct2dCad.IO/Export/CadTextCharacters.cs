using System.Buffers;
using System.Globalization;
using System.Text;

namespace Direct2dCad.IO.Export;

/// <summary>Character properties the exporters and the DXF import share.</summary>
internal static class CadTextCharacters
{
    /// <summary>
    /// Unicode's Default_Ignorable_Code_Point (DerivedCoreProperties.txt): joiners, variation selectors, the soft hyphen,
    /// bidirectional and other format controls, Hangul fillers and tags. Text renderers draw nothing for them and give
    /// them no advance.
    /// </summary>
    public static bool IsDefaultIgnorable(int codePoint) => codePoint is
        0x00AD or 0x034F or 0x061C or
        >= 0x115F and <= 0x1160 or
        >= 0x17B4 and <= 0x17B5 or
        >= 0x180B and <= 0x180F or
        >= 0x200B and <= 0x200F or
        >= 0x202A and <= 0x202E or
        >= 0x2060 and <= 0x206F or
        0x3164 or
        >= 0xFE00 and <= 0xFE0F or
        0xFEFF or
        0xFFA0 or
        >= 0xFFF0 and <= 0xFFF8 or
        >= 0x1BCA0 and <= 0x1BCA3 or
        >= 0x1D173 and <= 0x1D17A or
        >= 0xE0000 and <= 0xE0FFF;

    /// <summary>
    /// Whether a grapheme cluster is drawn from one fallback font, shaped as a whole: it has a character beyond the Basic
    /// Multilingual Plane, a symbol with an emoji presentation selector (U+FE0F) or is a keycap (a digit, '#' or '*' with
    /// U+20E3). The last two, without a text presentation selector (U+FE0E), are emoji presentation sequences, taken from
    /// a colour font before a black-and-white one; <paramref name="color"/> is false when U+FE0E asks for black and white.
    /// </summary>
    public static bool IsFallbackCluster(ReadOnlySpan<char> cluster, out bool emojiPresentation, out bool color)
    {
        bool supplementary = false, emojiSelector = false, keycap = false, textSelector = false;
        for (var i = 0; i < cluster.Length; i++)
        {
            switch (cluster[i])
            {
                case '\uFE0F':
                    emojiSelector = true;
                    break;
                case '\uFE0E':
                    textSelector = true;
                    break;
                case '\u20E3':
                    keycap = true;
                    break;
                default:
                    // A variation selector or tag beyond the BMP leaves the character it follows in its own font.
                    supplementary |= i + 1 < cluster.Length && char.IsSurrogatePair(cluster[i], cluster[i + 1]) &&
                        !IsDefaultIgnorable(char.ConvertToUtf32(cluster[i], cluster[i + 1]));
                    break;
            }
        }
        // A letter or digit has no emoji presentation, and only digits, '#' and '*' make keycaps.
        if (cluster.Length > 0)
        {
            keycap &= cluster[0] is >= '0' and <= '9' or '#' or '*';
            emojiSelector &= Rune.DecodeFromUtf16(cluster, out var first, out _) == OperationStatus.Done &&
                Rune.GetUnicodeCategory(first) is not (>= UnicodeCategory.UppercaseLetter and
                    <= UnicodeCategory.OtherLetter or
                    >= UnicodeCategory.DecimalDigitNumber and <= UnicodeCategory.OtherNumber);
        }
        color = !textSelector;
        emojiPresentation = color && (emojiSelector || keycap);
        return cluster.Length > 1 && (supplementary || emojiSelector || keycap);
    }
}
