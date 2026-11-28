using Direct2dCad.IO.FileFormat.Container;
using Direct2dCad.IO.FileFormat.Sections;
using MessagePack;

namespace Direct2dCad.IO.Versioning;

internal static class CadSectionMigrationRegistry
{
    private static readonly IReadOnlyDictionary<CadSectionKind, CadSectionDescriptor> Descriptors =
        new[]
        {
            //Section<CadSettingsSection>(CadSectionKind.Settings, currentVersion: 2)
            //            .ReadsVersion<CadSettingsSectionV1>(1)
            //            .ReadsVersion<CadSettingsSection>(2)
            //            .Migrates<CadSettingsSectionV1, CadSettingsSection>(1, old => new CadSettingsSection
            //            {
            //                // v1 -> v2 mapping
            //            });

            Section<CadDocumentSection>(CadSectionKind.Document, currentVersion: 2)
                .ReadsVersion(1, CadDocumentSectionMigrations.ReadVersion1)
                .ReadsVersion<CadDocumentSection>(2)
                .Migrates<CadDocumentSection, CadDocumentSection>(1, static old => old),

            Section<CadSettingsSection>(CadSectionKind.Settings, currentVersion: 2)
                .ReadsVersion<CadSettingsSection>(1)
                .ReadsVersion<CadSettingsSection>(2)
                .Migrates<CadSettingsSection, CadSettingsSection>(1, static old => { old.GridSnapEnabled = true; return old; }),

            Section<CadLayerSection>(CadSectionKind.Layers, currentVersion: 1)
                .ReadsVersion<CadLayerSection>(1),

            Section<CadStylesSection>(CadSectionKind.Styles, currentVersion: 1)
                .ReadsVersion<CadStylesSection>(1),

            Section<CadLayoutsSection>(CadSectionKind.Layouts, currentVersion: 1)
                .ReadsVersion<CadLayoutsSection>(1),

            Section<CadBlocksSection>(CadSectionKind.Blocks, currentVersion: 1)
                .ReadsVersion<CadBlocksSection>(1),

            Section<CadLinesSection>(CadSectionKind.Lines, currentVersion: 1)
                .ReadsVersion<CadLinesSection>(1),

            Section<CadCirclesSection>(CadSectionKind.Circles, currentVersion: 1)
                .ReadsVersion<CadCirclesSection>(1),

            Section<CadEllipsesSection>(CadSectionKind.Ellipses, currentVersion: 2)
                .ReadsVersion<CadEllipsesSection>(1)
                .ReadsVersion<CadEllipsesSection>(2)
                .Migrates<CadEllipsesSection, CadEllipsesSection>(1, static old => old),

            Section<CadArcsSection>(CadSectionKind.Arcs, currentVersion: 1)
                .ReadsVersion<CadArcsSection>(1),

            Section<CadRectanglesSection>(CadSectionKind.Rectangles, currentVersion: 2)
                .ReadsVersion<CadRectanglesSection>(1)
                .ReadsVersion<CadRectanglesSection>(2)
                .Migrates<CadRectanglesSection, CadRectanglesSection>(1, static old => old),

            Section<CadPolylinesSection>(CadSectionKind.Polylines, currentVersion: 1)
                .ReadsVersion<CadPolylinesSection>(1),

            Section<CadSplinesSection>(CadSectionKind.Splines, currentVersion: 2)
                .ReadsVersion<CadSplinesSection>(1)
                .ReadsVersion<CadSplinesSection>(2)
                .Migrates<CadSplinesSection, CadSplinesSection>(1, static old => old),

            Section<CadDimensionsSection>(CadSectionKind.Dimensions, currentVersion: 1)
                .ReadsVersion<CadDimensionsSection>(1),

            Section<CadRegionsSection>(CadSectionKind.Regions, currentVersion: 2)
                .ReadsVersion<CadRegionsSection>(1)
                .ReadsVersion<CadRegionsSection>(2)
                .Migrates<CadRegionsSection, CadRegionsSection>(1, static old => old),
            Section<CadCompositePathsSection>(CadSectionKind.CompositePaths, currentVersion: 1)
                .ReadsVersion<CadCompositePathsSection>(1),

            Section<CadTextsSection>(CadSectionKind.Texts, currentVersion: 1)
                .ReadsVersion<CadTextsSection>(1),

            Section<CadShapeTextsSection>(CadSectionKind.ShapeTexts, currentVersion: 1)
                .ReadsVersion<CadShapeTextsSection>(1),

            Section<CadImagesSection>(CadSectionKind.Images, currentVersion: 1)
                .ReadsVersion<CadImagesSection>(1),

            Section<CadOleObjectsSection>(CadSectionKind.OleObjects, currentVersion: 1)
                .ReadsVersion<CadOleObjectsSection>(1),

            Section<CadBlockReferencesSection>(CadSectionKind.BlockReferences, currentVersion: 1)
                .ReadsVersion<CadBlockReferencesSection>(1)
        }
        .ToDictionary(x => x.Kind);

    internal static int GetCurrentVersion(CadSectionKind kind)
    {
        return GetDescriptor(kind).CurrentVersion;
    }

    internal static bool IsNewerThanSupported(CadSectionKind kind, int storedVersion)
    {
        return Descriptors.TryGetValue(kind, out var descriptor) && storedVersion > descriptor.CurrentVersion;
    }

    internal static IReadOnlyList<CadSectionVersionInfo> GetVersionInfo()
    {
        return Descriptors.Values
            .OrderBy(x => (ushort)x.Kind)
            .Select(x => new CadSectionVersionInfo(
                x.Kind,
                x.CurrentVersion,
                x.CurrentModelType.Name))
            .ToArray();
    }

    internal static TSection ReadCurrent<TSection>(
        CadSectionKind kind,
        int storedVersion,
        byte[] payload,
        MessagePackSerializerOptions options)
    {
        var current = GetDescriptor(kind).ReadCurrent(storedVersion, payload, options);

        if (current is not TSection typed)
        {
            throw new InvalidDataException(
                $"Section {kind} migrated to {current.GetType().Name}, not {typeof(TSection).Name}.");
        }

        return typed;
    }

    private static CadSectionDescriptor GetDescriptor(CadSectionKind kind)
    {
        return Descriptors.TryGetValue(kind, out var descriptor)
            ? descriptor
            : throw new NotSupportedException($"Unsupported section kind: {kind}");
    }

    private static CadSectionDescriptor Section<TCurrent>(
        CadSectionKind kind,
        int currentVersion)
    {
        return new CadSectionDescriptor(kind, currentVersion, typeof(TCurrent));
    }
}
