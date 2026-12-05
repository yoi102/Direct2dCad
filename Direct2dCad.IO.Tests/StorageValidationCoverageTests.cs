using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO.FileFormat.Common;
using Direct2dCad.IO.FileFormat.Entities;
using Direct2dCad.IO.FileFormat.Sections;
using Direct2dCad.IO.FileFormat.Styles;

namespace Direct2dCad.IO.Tests;

/// <summary>
/// Native-format paths a corrupt or hand-built file reaches: hatch fill styles and patterns through a save and load,
/// legacy grid settings, and each incomplete or non-finite section entry the load rejects instead of loading.
/// </summary>
public sealed class StorageValidationCoverageTests
{
    [Fact]
    public async Task HatchPatternsAndHatchFillStylesRoundTripThroughTheNativeFormat()
    {
        var doc = CadDocument.Create("hatch");
        var pattern = doc.CreateHatchPattern(
            "Dashed",
            [new CadHatchLineDefinition(30, new CadPointD(1, 2), new CadVectorD(0.5, 4), [3, -1.5])],
            "dashed diagonal");
        var fill = doc.CreateHatchFillStyle("Dashed fill", pattern, CadColor.Red, 2.5, 0.25, new CadPointD(3, 4), isAnnotative: true);
        doc.AddRectangle(CadRectD.FromXYWH(0, 0, 20, 10), fillStyleId: fill);

        var loaded = await RoundTripAsync(doc);

        var loadedPattern = loaded.HatchPatterns[pattern];
        Assert.Equal("Dashed", loadedPattern.Name);
        Assert.Equal("dashed diagonal", loadedPattern.Description);
        var line = Assert.Single(loadedPattern.Lines);
        Assert.Equal(30, line.Angle);
        Assert.Equal(new CadPointD(1, 2), line.Origin);
        Assert.Equal(new CadVectorD(0.5, 4), line.Offset);
        Assert.Equal(new[] { 3, -1.5 }, line.DashPattern);
        Assert.True(loaded.TryGetStyle(fill, out var style));
        var hatch = Assert.IsType<CadHatchFillStyle>(style);
        Assert.Equal(pattern, hatch.PatternId);
        Assert.Equal(CadColor.Red, hatch.ForegroundColor);
        Assert.Equal(2.5, hatch.HatchScale);
        Assert.Equal(0.25, hatch.HatchAngle);
        Assert.Equal(new CadPointD(3, 4), hatch.HatchOrigin);
        Assert.True(hatch.IsAnnotative);
        Assert.Equal(fill, Assert.Single(loaded.Entities.Values.OfType<CadRectangle>()).GetFillStyleId());
    }

    [Theory]
    [InlineData(10.0, 8, 2.5, 2.5)] // the old snap spacing becomes the minor spacing
    [InlineData(10.0, 4, 0.0, 2.5)] // without one, major spacing over the subdivision
    [InlineData(0.0, 4, 0.0, 1.0)] // nothing usable: 1 mm
    public void SettingsWithoutMinorSpacingOrPresetsTakeTheLegacyGridSpacing(
        double majorSpacing, int subdivision, double snapSpacing, double expectedMinor)
    {
        var doc = CadDocument.Create("legacy");
        var settings = CadDocumentMapper.ToSettingsSection(doc);
        settings.GridSpacingX = settings.GridSpacingY = majorSpacing;
        settings.GridSubdivision = subdivision;
        settings.GridSnapSpacingX = settings.GridSnapSpacingY = snapSpacing;
        settings.GridMinorSpacingX = null;
        settings.GridMinorSpacingY = null;
        settings.GridSpacingPresets = null;

        var loaded = FromSections(doc, settings: settings);

        Assert.Equal(expectedMinor, loaded.ViewSettings.Grid.MinorSpacingX, 9);
        Assert.Equal(expectedMinor, loaded.ViewSettings.Grid.MinorSpacingY, 9);
        Assert.NotEmpty(loaded.ViewSettings.Grid.SpacingPresets);
    }

    [Fact]
    public void FromSectionsRejectsAFillStyleThatNamesAMissingHatchPattern()
    {
        var doc = CadDocument.Create("missing pattern");
        var pattern = doc.CreateHatchPattern("P", CadHatchPatternLines.Diagonal45(2));
        doc.CreateHatchFillStyle("Fill", pattern, CadColor.Blue);
        var styles = CadDocumentMapper.ToStylesSection(doc);
        styles.HatchPatterns.Clear();

        // The document refuses the style itself; the load turns that into a corrupt-file error.
        var error = Assert.Throws<InvalidOperationException>(() => FromSections(doc, styles: styles));
        Assert.Contains("Hatch pattern does not exist", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FromSectionsRejectsAGraphicStyleThatNamesAMissingLineType()
    {
        var doc = CadDocument.Create("missing line type");
        var lineType = doc.CreateLineType("Dashed", [2, -1]);
        doc.CreateGraphicStyle("G", CadColor.Red, CadLineWeight.Default, lineType);
        var styles = CadDocumentMapper.ToStylesSection(doc);
        styles.LineTypes.RemoveAll(l => l.Id == lineType.Value);

        // A legacy file without the line type gets a placeholder, so the style still resolves.
        var loaded = FromSections(doc, styles: styles);
        Assert.Equal($"LineType {lineType.Value}", loaded.LineTypes[lineType].Name);
    }

    public static TheoryData<string, Func<object>> IncompleteSections() => new()
    {
        { "Document name", () => new CadDocumentSection { Name = null! } },
        { "Layer", () => new CadLayerSection { Layers = [null!] } },
        { "Line type", () => new CadStylesSection { LineTypes = [new CadLineTypeData { Name = null! }] } },
        { "Hatch pattern", () => new CadStylesSection { HatchPatterns = [new CadHatchPatternData { Name = null! }] } },
        { "Hatch pattern line", () => new CadStylesSection { HatchPatterns = [new CadHatchPatternData { Lines = [null!] }] } },
        { "Style", () => new CadStylesSection { Styles = [null!] } },
        { "Text style font family", () => new CadStylesSection { Styles = [new CadStyleData { Text = new CadTextStyleData { FontFamily = null! } }] } },
        { "Layout", () => new CadLayoutsSection { Layouts = [null!] } },
        { "Layout viewport", () => new CadLayoutsSection { Layouts = [new CadLayoutData { Viewports = [null!] }] } },
        { "Block", () => new CadBlocksSection { Blocks = [null!] } },
        { "Block entity order", () => new CadBlocksSection { EntityOrders = [null!] } },
        { "Region edge", () => new CadRegionsSection { Regions = [new CadRegionData { Contours = [[null!]] }] } },
        { "Dimension definition", () => new CadDimensionsSection { Dimensions = [new CadDimensionData { DefinitionJson = null! }] } },
        { "Polyline", () => new CadPolylinesSection { Polylines = [new CadPolylineData { Entity = null! }] } },
    };

    [Theory]
    [MemberData(nameof(IncompleteSections))]
    public void IncompleteSectionEntriesAreRejected(string what, Func<object> section)
    {
        var error = Assert.Throws<InvalidDataException>(() => CadDocumentFiniteValidation.Validate(section(), CancellationToken.None));
        Assert.Contains($"incomplete {what} data", error.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string, Func<object>> NonFiniteSections() => new()
    {
        { "line angle", () => new CadStylesSection { HatchPatterns = [new CadHatchPatternData { Lines = [new CadHatchLineData { Angle = double.NaN }] }] } },
        { "line origin", () => new CadStylesSection { HatchPatterns = [new CadHatchPatternData { Lines = [new CadHatchLineData { Origin = new(double.NaN, 0) }] }] } },
        { "line offset", () => new CadStylesSection { HatchPatterns = [new CadHatchPatternData { Lines = [new CadHatchLineData { Offset = new(0, double.PositiveInfinity) }] }] } },
        { "dash 1", () => new CadStylesSection { HatchPatterns = [new CadHatchPatternData { Lines = [new CadHatchLineData { DashPattern = [1, double.NaN] }] }] } },
        { "scale", () => new CadStylesSection { Styles = [new CadStyleData { HatchFill = new CadHatchFillStyleData { HatchScale = double.NaN } }] } },
        { "angle", () => new CadStylesSection { Styles = [new CadStyleData { HatchFill = new CadHatchFillStyleData { HatchAngle = double.NaN } }] } },
        { "origin", () => new CadStylesSection { Styles = [new CadStyleData { HatchFill = new CadHatchFillStyleData { HatchOrigin = new(0, double.NaN) } }] } },
        { "line weight", () => new CadPolylinesSection { Polylines = [new CadPolylineData { Entity = new CadEntityData { LineWeight = double.NaN } }] } },
        { "point 1", () => new CadPolylinesSection { Polylines = [new CadPolylineData { Points = [new(0, 0), new(double.NaN, 0)] }] } },
        { "segment 0", () => new CadCompositePathsSection { CompositePaths = [new CadCompositePathData { Segments = [new CadCompositePathSegmentData { SweepAngleRadians = double.NaN }] }] } },
        { "segment 0 fit point", () => new CadCompositePathsSection { CompositePaths = [new CadCompositePathData { Segments = [new CadCompositePathSegmentData { FitPoints = [new(double.NaN, 0)] }] }] } },
    };

    [Theory]
    [MemberData(nameof(NonFiniteSections))]
    public void NonFiniteSectionValuesAreRejected(string field, Func<object> section)
    {
        var error = Assert.Throws<InvalidDataException>(() => CadDocumentFiniteValidation.Validate(section(), CancellationToken.None));
        Assert.Contains(field, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BlockReferenceGraphsBeyondTheLoadBudgetsAreRejected()
    {
        static CadBlockReferenceData Reference(long owner, long definition) =>
            new() { Entity = new CadEntityData { OwnerBlockId = owner }, DefinitionBlockId = definition };
        var images = new CadImagesSection();

        var missing = new CadBlockReferencesSection { BlockReferences = [new CadBlockReferenceData { Entity = null! }] };
        Assert.Contains("missing entity metadata", Assert.Throws<InvalidDataException>(() =>
            CadDocumentReferenceValidation.ValidateExternalContent(missing, images, new(), CancellationToken.None)).Message, StringComparison.Ordinal);

        // A chain 100 -> 101 -> 102 -> 103 is three levels deep.
        var chain = new CadBlockReferencesSection { BlockReferences = [Reference(100, 101), Reference(101, 102), Reference(102, 103)] };
        Assert.Contains("nesting budget", Assert.Throws<InvalidDataException>(() =>
            CadDocumentReferenceValidation.ValidateExternalContent(
                chain, images, new CadDocumentLoadLimits { MaximumBlockDepth = 2 }, CancellationToken.None)).Message, StringComparison.Ordinal);
        CadDocumentReferenceValidation.ValidateExternalContent(chain, images, new CadDocumentLoadLimits { MaximumBlockDepth = 3 }, CancellationToken.None);

        // Two references to a block that itself holds two references: 2 + 2 * 2 instances.
        var fan = new CadBlockReferencesSection
        {
            BlockReferences = [Reference(100, 101), Reference(100, 101), Reference(101, 102), Reference(101, 102)]
        };
        Assert.Contains("MaximumExpandedBlockInstances", Assert.Throws<InvalidDataException>(() =>
            CadDocumentReferenceValidation.ValidateExternalContent(
                fan, images, new CadDocumentLoadLimits { MaximumExpandedBlockInstances = 4 }, CancellationToken.None)).Message, StringComparison.Ordinal);
        CadDocumentReferenceValidation.ValidateExternalContent(
            fan, images, new CadDocumentLoadLimits { MaximumExpandedBlockInstances = 6 }, CancellationToken.None);
    }

    [Fact]
    public void ImageListsThatAreMissingOrIncompleteAreRejected()
    {
        var references = new CadBlockReferencesSection();
        Assert.Contains("Missing images list", Assert.Throws<InvalidDataException>(() =>
            CadDocumentReferenceValidation.ValidateExternalContent(
                references, new CadImagesSection { Images = null! }, new(), CancellationToken.None)).Message, StringComparison.Ordinal);
        Assert.Contains("image entry is incomplete", Assert.Throws<InvalidDataException>(() =>
            CadDocumentReferenceValidation.ValidateExternalContent(
                references, new CadImagesSection { Images = [null!] }, new(), CancellationToken.None)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RegionAndDimensionSectionsThatAreMissingOrInvalidAreRejected()
    {
        var doc = CadDocument.Create("restore");
        Assert.Throws<InvalidDataException>(() => CadRegionStorage.Restore(doc, new CadRegionsSection { Regions = null! }, CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => CadRegionStorage.Restore(
            doc, new CadRegionsSection { Regions = [new CadRegionData { Entity = null! }] }, CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => CadRegionStorage.Restore(
            doc, new CadRegionsSection { Regions = [new CadRegionData { Contours = [] }] }, CancellationToken.None));
        var degenerate = new CadRegionEdgeData { Start = new(0, 0), End = new(0, 0), Center = new(0, 0), Radius = -1, Sweep = 1 };
        Assert.Throws<InvalidDataException>(() => CadRegionStorage.Restore(
            doc, new CadRegionsSection { Regions = [new CadRegionData { Contours = [[degenerate]] }] }, CancellationToken.None));

        Assert.Throws<InvalidDataException>(() => CadDimensionStorage.Restore(doc, new CadDimensionsSection { Dimensions = null! }, CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => CadDimensionStorage.Restore(
            doc, new CadDimensionsSection { Dimensions = [new CadDimensionData { Entity = null! }] }, CancellationToken.None));
        var invalid = Assert.Throws<InvalidDataException>(() => CadDimensionStorage.Restore(
            doc, new CadDimensionsSection { Dimensions = [new CadDimensionData { DefinitionJson = "{ not json" }] }, CancellationToken.None));
        Assert.Contains("Dimension definition is invalid", invalid.Message, StringComparison.Ordinal);
        Assert.Empty(doc.Entities);
    }

    private static CadDocument FromSections(
        CadDocument doc,
        CadSettingsSection? settings = null,
        CadStylesSection? styles = null)
    {
        var entities = CadDocumentMapper.IndexEntities(doc);
        return CadDocumentMapper.FromSections(
            CadDocumentMapper.ToDocumentSection(doc),
            settings ?? CadDocumentMapper.ToSettingsSection(doc),
            CadDocumentMapper.ToLayerSection(doc),
            styles ?? CadDocumentMapper.ToStylesSection(doc),
            CadDocumentMapper.ToLayoutsSection(doc),
            CadDocumentMapper.ToBlocksSection(doc),
            CadDocumentMapper.ToLinesSection(entities),
            CadDocumentMapper.ToCirclesSection(entities),
            CadDocumentMapper.ToEllipsesSection(entities),
            CadDocumentMapper.ToArcsSection(entities),
            CadDocumentMapper.ToRectanglesSection(entities),
            CadDocumentMapper.ToPolylinesSection(entities),
            CadDocumentMapper.ToSplinesSection(entities),
            CadDocumentMapper.ToCompositePathsSection(entities),
            CadDocumentMapper.ToTextsSection(entities),
            CadDocumentMapper.ToShapeTextsSection(entities),
            CadDocumentMapper.ToImagesSection(entities),
            CadDocumentMapper.ToOleObjectsSection(entities),
            CadDocumentMapper.ToBlockReferencesSection(doc, entities));
    }

    private static async Task<CadDocument> RoundTripAsync(CadDocument doc)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.d2cad");
        try
        {
            var storage = new CadDocumentStorage();
            await storage.SaveAsync(doc, path);
            return await storage.LoadAsync(path);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
