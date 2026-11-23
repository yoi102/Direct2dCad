using Direct2dCad.Application.Tools;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Data.Text;

namespace Direct2dCad.Application.Tests.ToolFuzzing;

/// <summary>A named document resource the generator can refer to by name or ID.</summary>
internal sealed record FuzzNamed(long Id, string Name);

/// <summary>What one seeded document contains, so generated arguments can refer to real things.</summary>
internal sealed class DocumentFacts
{
    public required string DocumentId { get; init; }
    /// <summary>Entities in the active editing space, keyed by type name without the Cad prefix.</summary>
    public required Dictionary<string, List<long>> EntitiesByType { get; init; }
    public required List<long> ActiveSpaceEntityIds { get; init; }
    /// <summary>Entities that exist but belong to another space (block definitions, paper space).</summary>
    public required List<long> OtherSpaceEntityIds { get; init; }
    /// <summary>Entities that exist in the active space but cannot be edited (locked entity or layer).</summary>
    public required List<long> ProtectedEntityIds { get; init; }
    public required List<string> EntityNames { get; init; }
    public required List<FuzzNamed> Layers { get; init; }
    public required List<FuzzNamed> GraphicStyles { get; init; }
    public required List<FuzzNamed> TextStyles { get; init; }
    public required List<FuzzNamed> FillStyles { get; init; }
    public required List<FuzzNamed> HatchPatterns { get; init; }
    public required List<FuzzNamed> LineTypes { get; init; }
    public required List<FuzzNamed> Blocks { get; init; }
    public required List<FuzzNamed> Layouts { get; init; }
    public required Dictionary<long, List<long>> ViewportsByLayout { get; init; }
    public required List<Guid> GridPresets { get; init; }
    public required List<string> ShapeFonts { get; init; }

    public IEnumerable<FuzzNamed> AllStyles => GraphicStyles.Concat(TextStyles).Concat(FillStyles);
    public IEnumerable<string> AllNames => Layers.Concat(AllStyles).Concat(HatchPatterns).Concat(LineTypes).Concat(Blocks).Concat(Layouts)
        .Select(item => item.Name);
}

/// <summary>The seeded workspace as the generator sees it.</summary>
internal sealed class FuzzWorld
{
    public required string DefaultDocumentId { get; init; }
    public required List<string> DocumentIds { get; init; }
    public required Dictionary<string, DocumentFacts> Documents { get; init; }
    public required string WorkDirectory { get; init; }
    public required List<string> RecoveryIds { get; init; }

    public string WorkPath(string file) => Path.Combine(WorkDirectory, file);

    public static FuzzWorld Observe(FuzzWorkspace workspace)
    {
        var documents = workspace.GetDocuments();
        return new FuzzWorld
        {
            DefaultDocumentId = workspace.GetActiveDocument()!.DocumentId,
            DocumentIds = documents.Select(document => document.DocumentId).ToList(),
            Documents = documents.ToDictionary(document => document.DocumentId, document => Describe(document.DocumentId, document.Session)),
            WorkDirectory = workspace.WorkDirectory,
            RecoveryIds = workspace.ListRecoveryCopies().Select(entry => entry.RecoveryId).ToList()
        };
    }

    private static DocumentFacts Describe(string documentId, ICadToolDocumentSession session)
    {
        var document = session.CadEditor.Document;
        var owner = session.CadEditor.ActiveOwnerBlockId;
        var live = document.Entities.Values.Where(entity => !entity.IsErased).OrderBy(entity => entity.Id.Value).ToList();
        var active = live.Where(entity => entity.OwnerBlockId == owner).ToList();
        static string TypeName(object entity) => entity.GetType().Name.StartsWith("Cad", StringComparison.Ordinal)
            ? entity.GetType().Name[3..] : entity.GetType().Name;
        return new DocumentFacts
        {
            DocumentId = documentId,
            EntitiesByType = active.GroupBy(TypeName).ToDictionary(group => group.Key, group => group.Select(entity => entity.Id.Value).ToList()),
            ActiveSpaceEntityIds = active.Select(entity => entity.Id.Value).ToList(),
            OtherSpaceEntityIds = live.Where(entity => entity.OwnerBlockId != owner).Select(entity => entity.Id.Value).ToList(),
            ProtectedEntityIds = active.Where(entity => !CadEntityAccessPolicy.IsSelectable(document, entity) || entity.IsLocked)
                .Select(entity => entity.Id.Value).ToList(),
            EntityNames = active.Select(entity => entity.Name).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct().ToList(),
            Layers = document.Layers.Values.Select(layer => new FuzzNamed(layer.Id.Value, layer.Name)).ToList(),
            GraphicStyles = document.Styles.Values.OfType<CadGraphicStyle>().Select(style => new FuzzNamed(style.Id.Value, style.Name)).ToList(),
            TextStyles = document.Styles.Values.OfType<CadTextStyle>().Select(style => new FuzzNamed(style.Id.Value, style.Name)).ToList(),
            FillStyles = document.Styles.Values.OfType<CadFillStyle>().Select(style => new FuzzNamed(style.Id.Value, style.Name)).ToList(),
            HatchPatterns = document.HatchPatterns.Values.Select(pattern => new FuzzNamed(pattern.Id.Value, pattern.Name)).ToList(),
            LineTypes = document.LineTypes.Values.Select(lineType => new FuzzNamed(lineType.Id.Value, lineType.Name)).ToList(),
            Blocks = document.Blocks.Values.Where(block => block.Kind == CadBlockKind.User).Select(block => new FuzzNamed(block.Id.Value, block.Name)).ToList(),
            Layouts = document.Layouts.Values.Select(layout => new FuzzNamed(layout.Id.Value, layout.Name)).ToList(),
            ViewportsByLayout = document.Layouts.Values.ToDictionary(layout => layout.Id.Value, layout => layout.Viewports.Select(viewport => viewport.Id.Value).ToList()),
            GridPresets = document.ViewSettings.Grid.SpacingPresets.Select(preset => preset.Id).ToList(),
            ShapeFonts = CadShapeFontRegistry.Defaults.Select(font => font.Id.Value).ToList()
        };
    }
}
