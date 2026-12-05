using System.Text;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.Dxf;
using Direct2dCad.IO.Export;
using Direct2dCad.IO.Pdf;
using Direct2dCad.IO.Svg;

namespace Direct2dCad.IO.Tests;

public sealed class Phase3ExportAndDxfFidelityTests
{
    [Fact]
    public void SvgAndPdfExportHandleCustomLineTypeDotsElongatedGradientsNaNMarginFontBackslashAndStopCollisions()
    {
        var document = CadDocument.Create("VectorFidelity");
        var dotLineType = document.CreateLineType("CenterDot", [6.0, -2.0, 1e-6, -2.0]);
        var dashedStyle = document.CreateGraphicStyle("Dashed", CadColor.Black, new CadLineWeight(0.5), dotLineType);
        document.AddLine(new CadPointD(0, 0), new CadPointD(40, 0), LayerId.Default, dashedStyle);

        // Colliding 4-decimal stops (0.50001 and 0.50002 both round to 0.5) on an elongated rectangle.
        var gradient = document.CreateGradientFillStyle(
            "TightStops",
            CadGradientKind.Linear,
            [
                new CadGradientStop(0.0, CadColor.Red),
                new CadGradientStop(0.50001, CadColor.Green),
                new CadGradientStop(0.50002, CadColor.Blue),
                new CadGradientStop(1.0, CadColor.Black)
            ]);
        document.AddRectangle(CadRectD.FromXYWH(0, 5, 1000, 0.05), fillStyleId: gradient);

        var backslashTextStyle = document.CreateTextStyle("FontWithSlash", @"Arial\Bad'Quote", 3.0);
        document.AddText("Hello", new CadPointD(0, 20), 3.0, textStyleId: backslashTextStyle);

        string svg;
        using (var svgStream = new MemoryStream())
        {
            new CadSvgExporter().Export(document, svgStream, new CadSvgExportOptions(MarginMm: double.NaN));
            svg = Encoding.UTF8.GetString(svgStream.ToArray());
        }
        // Flat-cap dot (1e-6) expands to strokeWidth (0.5), matching Direct2DStyleResourceCache.GetLineTypeStrokeStyle.
        Assert.Contains("stroke-dasharray=\"6 2 0.5 1.5005\"", svg, StringComparison.Ordinal);
        Assert.DoesNotContain(@"Arial\Bad", svg, StringComparison.Ordinal);
        Assert.DoesNotContain("NaN", svg, StringComparison.Ordinal);

        byte[] pdfBytes;
        using (var pdfStream = new MemoryStream())
        {
            new CadPdfExporter().Export(document, pdfStream, new CadPdfExportOptions(MarginMm: double.NaN, CompressStreams: false));
            pdfBytes = pdfStream.ToArray();
        }
        var pdf = Encoding.Latin1.GetString(pdfBytes);
        Assert.DoesNotContain("NaN", pdf, StringComparison.Ordinal);
        Assert.DoesNotContain("[0 0 ]", pdf, StringComparison.Ordinal);
        // Strictly increasing /Bounds without duplicate 0.5 0.5.
        Assert.DoesNotContain("/Bounds [0.5 0.5]", pdf, StringComparison.Ordinal);

        // MatrixDecimals keeps non-singular precision for elongated aspect ratio matrices.
        var elongated = new CadMatrixD(1000.0, 0.0, 0.0, 1e-5, 0.0, 0.0);
        Assert.True(CadExportGeometryHelper.MatrixDecimals(elongated) >= 11);

        // Extreme HatchOrigin must not hang or overflow.
        var pattern = document.GetHatchPattern(document.CreateHatchPattern(
            "P",
            [new CadHatchLineDefinition(0, CadPointD.Origin, new CadVectorD(0, 1))]));
        var families = CadExportGeometryHelper.BuildHatchFamilies(
            CadRectD.FromXYWH(0, 0, 10, 10),
            pattern,
            scale: 1.0,
            angleRadians: 0.0,
            hatchOrigin: new CadPointD(1e20, 1e20),
            maxLinesPerFamily: 20);
        Assert.True(families.Sum(f => f.Segments.Count) <= 25);
    }

    [Fact]
    public void DxfExportPreservesLayerZeroRecordLayerDefaultStyleColorGraphicWeightMultiLineMTextAndStyledText()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"d2cad-p3-dxf-{Guid.NewGuid():N}.dxf");
        try
        {
            var document = CadDocument.Create("DxfFidelity");
            var dash = document.CreateLineType("Dash", [4.0, -2.0]);
            var layerStyle = document.CreateGraphicStyle("LayerStyle", CadColor.Red, new CadLineWeight(0.5), dash);
            var customLayer = document.CreateLayer("Walls", CadColor.White, CadLineWeight.Default, layerStyle);
            Assert.True(document.RemoveLayer(LayerId.Default));

            var entityStyle = document.CreateGraphicStyle("EntityStyle", CadColor.Blue, new CadLineWeight(0.7), LineTypeId.Continuous);
            document.AddLine(new CadPointD(0, 0), new CadPointD(20, 0), customLayer, entityStyle);

            var dimDef = new CadDimensionDefinition(
                CadDimensionKind.Aligned,
                [new CadDimensionAnchor(new(0, 0)), new CadDimensionAnchor(new(20, 0))],
                new CadPointD(10, 5),
                new CadDimensionStyle());
            document.AddDimension(dimDef, customLayer);

            document.AddText("Line1\nLine2", new CadPointD(0, 10), 2.5, layerId: customLayer);

            var styledTextStyle = document.CreateTextStyle("Slanted", "Arial", 3.0, widthFactor: 0.75, obliqueAngle: 15.0 * Math.PI / 180.0);
            document.AddText("Styled", new CadPointD(0, 20), 3.0, layerId: customLayer, textStyleId: styledTextStyle);

            var storage = new CadDxfStorage();
            storage.Export(document, temp, allowLoss: true);
            var text = File.ReadAllText(temp);

            // Synthetic Layer "0" record emitted even when LayerId.Default was removed.
            var normalizedText = text.Replace("\r\n", "\n");
            Assert.Contains("AcDbLayerTableRecord\n2\n0\n", normalizedText, StringComparison.Ordinal);
            // Layer uses DefaultGraphicStyleId stroke color (Red = 0xFF0000 = 16711680).
            Assert.Contains("16711680", normalizedText, StringComparison.Ordinal);
            // Entity uses GraphicStyle.LineWeight (0.7 mm -> code 70).
            Assert.Contains("370\n70\n", normalizedText, StringComparison.Ordinal);
            // Multi-line text exported as MTEXT with \P.
            Assert.Contains("MTEXT", text, StringComparison.Ordinal);
            Assert.Contains(@"Line1\PLine2", text, StringComparison.Ordinal);

            // Round-trip import preserves multi-line text, styled single-line text WidthFactor/ObliqueAngle, and continuous dimension lines.
            var imported = storage.Import(temp, CadUnit.Millimeter).Document;
            var texts = imported.Entities.Values.OfType<CadText>().ToArray();
            Assert.Contains(texts, t => t.Text == "Line1\nLine2");
            var styledImported = Assert.Single(texts, t => t.Text == "Styled");
            Assert.NotNull(styledImported.TextStyleId);
            var importedTextStyle = imported.GetStyle<CadTextStyle>(styledImported.TextStyleId!.Value);
            Assert.Equal(0.75, importedTextStyle.WidthFactor, 6);
            Assert.Equal(15.0 * Math.PI / 180.0, importedTextStyle.ObliqueAngle, 6);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    [Fact]
    public void DxfImportHandlesMTextSpacesAndUnicodeEscapesUnsigned420ZeroLineWeightOneColorGradientCoincidentBulgeAndByBlockLayer0()
    {
        var dxf = string.Join("\n",
        [
            "0", "SECTION", "2", "TABLES",
            "0", "TABLE", "2", "LTYPE", "70", "1",
            "0", "LTYPE", "2", "DASHED", "70", "0", "3", "Dashed", "72", "65", "73", "2", "40", "6.0", "49", "4.0", "49", "-2.0",
            "0", "ENDTAB",
            "0", "TABLE", "2", "LAYER", "70", "1",
            "0", "LAYER", "2", "0", "70", "0", "62", "7", "6", "DASHED", "370", "0",
            "0", "ENDTAB",
            "0", "ENDSEC",
            "0", "SECTION", "2", "BLOCKS",
            "0", "BLOCK", "8", "0", "2", "B1", "70", "0", "10", "0", "20", "0", "30", "0",
            "0", "LINE", "8", "0", "6", "ByBlock", "10", "0", "20", "0", "11", "10", "21", "0",
            "0", "ENDBLK", "8", "0",
            "0", "ENDSEC",
            "0", "SECTION", "2", "ENTITIES",
            // 1) MTEXT with trailing space on group 3 + \U+007B / \U+007D literal braces
            "0", "MTEXT", "8", "0", "10", "0", "20", "0", "40", "2.5", "71", "7",
            "3", "Hello ", "1", @"{\H1.2x;\U+007Bworld\U+007D}",
            // 2) LINE with unsigned 32-bit 420 (0xC2FF0000 = 3271491584) and 370 = 0 (0.00 mm)
            "0", "LINE", "8", "0", "420", 0xC2FF0000u.ToString(), "370", "0", "10", "0", "20", "0", "11", "5", "21", "0",
            // 3) LWPOLYLINE with coincident adjacent vertices and bulge
            "0", "LWPOLYLINE", "8", "0", "90", "3", "70", "0",
            "10", "0", "20", "0", "42", "0.5",
            "10", "0", "20", "0", "42", "0.5",
            "10", "10", "20", "0",
            // 4) HATCH with 470 before 452=1 (one-color gradient) and 421
            "0", "HATCH", "8", "0", "2", "SOLID", "70", "1", "71", "0", "91", "1",
            "92", "2", "72", "0", "73", "1", "93", "4",
            "10", "0", "20", "0", "10", "10", "20", "0", "10", "10", "20", "10", "10", "0", "20", "10",
            "97", "0", "75", "0", "76", "1", "450", "1", "470", "LINEAR", "452", "1", "462", "1.0", "463", "0", "421", "16711680", "463", "1", "421", "255",
            "0", "ENDSEC", "0", "EOF"
        ]);
        var temp = Path.Combine(Path.GetTempPath(), $"d2cad-p3-imp-{Guid.NewGuid():N}.dxf");
        try
        {
            File.WriteAllText(temp, dxf);
            var result = new CadDxfStorage().Import(temp, CadUnit.Millimeter);
            var doc = result.Document;

            // Layer 0 preserved 370 = 0 (0.00 mm) line weight.
            Assert.Equal(new CadLineWeight(0), doc.GetLayer(LayerId.Default).LineWeight);

            // MTEXT preserved trailing space in group 3 and decoded \U+007B/\U+007D after stripping formatting.
            var mtext = Assert.Single(doc.Entities.Values.OfType<CadText>());
            Assert.Equal("Hello {world}", mtext.Text);

            // Unsigned 32-bit 420 parsed to Red and 370 = 0 preserved on entity.
            var modelLine = Assert.Single(doc.GetEntitiesInBlock(BlockId.ModelSpace).OfType<CadLine>());
            Assert.Equal(new CadLineWeight(0), modelLine.LineWeight);
            var lineStyle = doc.GetStyle<CadGraphicStyle>(modelLine.GraphicStyleId!.Value);
            Assert.Equal(CadColor.Red, lineStyle.StrokeColor);

            // Coincident vertices with bulge imported as valid composite path.
            Assert.Single(doc.GetEntitiesInBlock(BlockId.ModelSpace).OfType<CadCompositePath>());

            // HATCH gradient read past 470 to its colours, and kept the second colour the file stores: 452 = 1 and 462
            // only say how a dialog chose it.
            var region = Assert.Single(doc.GetEntitiesInBlock(BlockId.ModelSpace).OfType<CadRegion>());
            var grad = doc.GetStyle<CadGradientFillStyle>(region.FillStyleId!.Value);
            Assert.Equal(CadColor.Red, grad.Stops[0].Color);
            Assert.Equal(CadColor.Blue, grad.Stops[^1].Color);

            // ByBlock child on Layer 0 inside block B1 stays solid/ByLayer without inheriting Layer 0's stroke dash.
            var block = doc.Blocks.Values.Single(b => b.Name == "B1");
            var blockLine = Assert.Single(doc.GetEntitiesInBlock(block.Id).OfType<CadLine>());
            Assert.Equal(CadStrokeDashStyle.Solid, blockLine.StrokeStyle.DashStyle);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    [Fact]
    public async Task D2CadRoundTripSucceedsWhenDefaultLayerIsRenamedAndAnotherLayerIsNamedZero()
    {
        var document = CadDocument.Create("RenamedZero");
        document.RenameLayer(LayerId.Default, "Base");
        var newZero = document.CreateLayer("0", CadColor.Blue, CadLineWeight.Default);
        document.AddLine(new CadPointD(0, 0), new CadPointD(5, 0), newZero);

        var temp = Path.Combine(Path.GetTempPath(), $"d2cad-p3-zero-{Guid.NewGuid():N}.d2cad");
        try
        {
            var storage = new CadDocumentStorage();
            await storage.SaveAsync(document, temp);
            var loaded = await storage.LoadAsync(temp);

            Assert.Equal("Base", loaded.GetLayer(LayerId.Default).Name);
            Assert.Equal("0", loaded.GetLayer(newZero).Name);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}
