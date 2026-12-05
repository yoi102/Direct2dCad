using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Dxf;
using Direct2dCad.IO.Pdf;
using Direct2dCad.IO.Svg;

namespace Direct2dCad.IO.Tests;

public sealed class Pass2IoAndExportReviewTests
{
    [Fact]
    public void SvgAndPdfExport_UnpremultiplySemiTransparentCadImageOnce()
    {
        var document = CadDocument.Create("SemiTransparentImage");
        // Straight red (255, 0, 0) at 50% alpha (128): premultiplied BGRA32 is (B=0, G=0, R=128, A=128).
        var premulBgra = new byte[] { 0, 0, 128, 128 };
        document.AddImage(CadRectD.FromXYWH(0, 0, 10, 10), 1, 1, 4, premulBgra);

        string svg;
        using (var ms = new MemoryStream())
        {
            new CadSvgExporter().Export(document, ms, new CadSvgExportOptions());
            svg = Encoding.UTF8.GetString(ms.ToArray());
        }
        var b64Match = Regex.Match(svg, @"data:image/png;base64,([A-Za-z0-9+/=]+)");
        Assert.True(b64Match.Success);
        var png = Convert.FromBase64String(b64Match.Groups[1].Value);
        var idat = ExtractPngIdat(png);
        // Filter byte 0, then R, G, B, A -> straight red R must be ~255 (not 128!).
        Assert.True(idat.Length >= 5);
        Assert.Equal(255, idat[1]);
        Assert.Equal(0, idat[2]);
        Assert.Equal(0, idat[3]);
        Assert.Equal(128, idat[4]);

        byte[] pdfBytes;
        using (var ms = new MemoryStream())
        {
            new CadPdfExporter().Export(document, ms, new CadPdfExportOptions(CompressStreams: false));
            pdfBytes = ms.ToArray();
        }
        var pdf = Encoding.Latin1.GetString(pdfBytes);
        // Find the RGB Image XObject stream and verify the unpremultiplied red sample is 255 (not 128).
        var imageMatch = Regex.Match(pdf, @"/Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8 /SMask \d+ 0 R /Length \d+ 0 R /Filter /FlateDecode >>\nstream\n");
        Assert.True(imageMatch.Success);
        var streamStart = imageMatch.Index + imageMatch.Length;
        var streamEnd = pdf.IndexOf("\nendstream", streamStart, StringComparison.Ordinal);
        Assert.True(streamEnd > streamStart);
        using var zlib = new ZLibStream(new MemoryStream(pdfBytes, streamStart, streamEnd - streamStart), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        zlib.CopyTo(raw);
        var rgb = raw.ToArray();
        Assert.Equal([255, 0, 0], rgb);
    }

    [Fact]
    public void PdfExport_GradientWithEarlyCollidingStops_KeepsTrailingWideInterval()
    {
        var document = CadDocument.Create("GradientBounds");
        var gradient = document.CreateGradientFillStyle(
            "EarlyCollide",
            CadGradientKind.Linear,
            [
                new CadGradientStop(0.0, CadColor.Red),
                new CadGradientStop(0.00001, CadColor.Green),
                new CadGradientStop(0.00002, CadColor.Blue),
                new CadGradientStop(1.0, CadColor.FromRgb(255, 255, 0))
            ]);
        document.AddRectangle(CadRectD.FromXYWH(0, 0, 20, 10), fillStyleId: gradient);

        using var ms = new MemoryStream();
        new CadPdfExporter().Export(document, ms, new CadPdfExportOptions(CompressStreams: false));
        var pdf = Encoding.Latin1.GetString(ms.ToArray());

        // Must preserve the [0.00002..1.0] Blue -> Yellow interval instead of collapsing to Red -> Green only.
        Assert.Contains("/C0 [0 0 1] /C1 [1 1 0]", pdf, StringComparison.Ordinal);
    }

    [Fact]
    public void PdfExport_DeduplicatesRepeatedBlockImageXObject()
    {
        var document = CadDocument.Create("DedupImage");
        var blockId = document.CreateBlockDefinition("ImgBlock", CadPointD.Origin);
        var img = document.AddImage(CadRectD.FromXYWH(0, 0, 5, 5), 1, 1, 4, [0, 0, 255, 255]);
        document.MoveEntityToBlock(img.Id, blockId);
        document.AddBlockReference(blockId, new CadPointD(0, 0));
        document.AddBlockReference(blockId, new CadPointD(10, 0));
        document.AddBlockReference(blockId, new CadPointD(20, 0));

        using var ms = new MemoryStream();
        new CadPdfExporter().Export(document, ms, new CadPdfExportOptions(CompressStreams: false));
        var pdf = Encoding.Latin1.GetString(ms.ToArray());

        var imageObjectCount = Regex.Matches(pdf, @"/Subtype /Image\b").Count;
        Assert.Equal(1, imageObjectCount);
    }

    [Fact]
    public void DxfDetectEncoding_FourByteUtf8Crossing64KiBBoundary_DoesNotThrow()
    {
        // Fill 65533 ASCII bytes followed by a 4-byte UTF-8 emoji (F0 9F 98 80) straddling the 65536 boundary,
        // then trailing ASCII bytes so the second chunk produces more UTF-16 code units than bytes if a surrogate pair completes.
        // The first 65536-byte read then ends inside the emoji after three of its bytes, and the second read decodes
        // its last byte and 65535 more: 65537 UTF-16 units from 65536 bytes.
        var prefix = new byte[65533];
        Array.Fill(prefix, (byte)'A');
        var emoji = Encoding.UTF8.GetBytes("😀");
        var suffix = new byte[65535];
        Array.Fill(suffix, (byte)'B');
        var data = new byte[prefix.Length + emoji.Length + suffix.Length];
        Buffer.BlockCopy(prefix, 0, data, 0, prefix.Length);
        Buffer.BlockCopy(emoji, 0, data, prefix.Length, emoji.Length);
        Buffer.BlockCopy(suffix, 0, data, prefix.Length + emoji.Length, suffix.Length);

        using var stream = new MemoryStream(data);
        var encoding = CadDxfStorage.DetectEncoding(stream, CancellationToken.None);
        Assert.Equal(Encoding.UTF8.CodePage, encoding.CodePage);
    }

    [Fact]
    public void DxfMText_RoundTripsLiteralBackslashUnicodeLookalikeLowercaseUnicodeAndAcadVerSpaces()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"d2cad-pass2-dxf-{Guid.NewGuid():N}", "nested.dxf");
        try
        {
            var document = CadDocument.Create("MTextBackslash");
            document.AddText("Line1\nLiteral \\U+0041 and \\{braces\\}", new CadPointD(0, 0), 3.0);

            var storage = new CadDxfStorage();
            // Export also creates missing parent directory automatically.
            storage.Export(document, temp, allowLoss: true);
            var raw = File.ReadAllText(temp);
            Assert.Contains(@"\\U+0041", raw, StringComparison.Ordinal);

            var imported = storage.Import(temp, CadUnit.Millimeter).Document;
            var importedText = Assert.Single(imported.Entities.Values.OfType<CadText>());
            Assert.Equal("Line1\nLiteral \\U+0041 and \\{braces\\}", importedText.Text);

            // Also verify lowercase \u+4e2d in MTEXT + trailing spaces on $ACADVER import cleanly.
            var handCrafted = temp + ".hand.dxf";
            File.WriteAllText(handCrafted,
                "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1027  \n9\n$INSUNITS\n70\n4\n0\nENDSEC\n" +
                "0\nSECTION\n2\nENTITIES\n0\nMTEXT\n8\n0\n10\n0\n20\n0\n40\n5\n1\n\\u+4e2d\\\\U+0041\n0\nENDSEC\n0\nEOF\n",
                new UTF8Encoding(false));
            var handDoc = storage.Import(handCrafted, CadUnit.Millimeter).Document;
            var handText = Assert.Single(handDoc.Entities.Values.OfType<CadText>());
            Assert.Equal("中\\U+0041", handText.Text);
        }
        finally
        {
            var dir = Path.GetDirectoryName(temp);
            if (dir is not null && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    private static byte[] ExtractPngIdat(byte[] png)
    {
        using var compressed = new MemoryStream();
        var offset = 8;
        while (offset + 12 <= png.Length)
        {
            var length = (png[offset] << 24) | (png[offset + 1] << 16) | (png[offset + 2] << 8) | png[offset + 3];
            var type = Encoding.ASCII.GetString(png, offset + 4, 4);
            if (type == "IDAT")
                compressed.Write(png, offset + 8, length);
            offset += 12 + length;
        }
        compressed.Position = 0;
        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        zlib.CopyTo(raw);
        return raw.ToArray();
    }
}
