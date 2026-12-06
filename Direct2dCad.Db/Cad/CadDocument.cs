using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Cad;

/// <summary>
/// The in-memory model of one drawing.
/// The Document is the aggregate root of the CAD DB: it creates the Layer / Block / Entity / Style / HatchPattern objects and keeps them consistent.
/// </summary>
public sealed partial class CadDocument : IEquatable<CadDocument>
{
    private readonly CadIdGenerator _ids;
    private readonly Dictionary<LayerId, CadLayer> _layers = [];
    private readonly Dictionary<BlockId, CadBlockDefinition> _blocks = [];
    private readonly Dictionary<EntityId, CadEntity> _entities = [];
    private readonly Dictionary<LayerId, HashSet<EntityId>> _entityIdsByLayer = [];
    private readonly Dictionary<LayerId, int> _liveEntityCountByLayer = [];
    private readonly HashSet<EntityId> _blockReferenceIds = [];
    private readonly Dictionary<BlockId, HashSet<EntityId>> _blockReferenceIdsByDefinition = [];
    private readonly Dictionary<BlockId, int> _liveBlockReferenceCountByDefinition = [];
    private readonly Dictionary<StyleId, CadStyle> _styles = [];
    private readonly Dictionary<HatchPatternId, CadHatchPatternDefinition> _hatchPatterns = [];
    private readonly Dictionary<LineTypeId, CadLineTypeDefinition> _lineTypes = [];
    private readonly Dictionary<LayoutId, CadLayout> _layouts = [];
    public CadDocumentSettings DocumentSettings { get; }
    public CadViewSettings ViewSettings { get; } = new();

    public DocumentId Id { get; private set; }
    public void AssignIndependentIdentity() => Id = _ids.NewDocumentId();
    /// <summary>The name of a drawing nobody has named yet.</summary>
    public const string DefaultName = "Untitled";

    public string Name { get; private set; }
    public string? CompatibilityNotice { get; private set; }
    public bool IsReadOnly => CompatibilityNotice is not null;
    public void SetCompatibilityReadOnly(string notice) => CompatibilityNotice = notice;

    public IReadOnlyDictionary<LayerId, CadLayer> Layers => _layers;
    public IReadOnlyDictionary<BlockId, CadBlockDefinition> Blocks => _blocks;
    public IReadOnlyDictionary<EntityId, CadEntity> Entities => _entities;
    public IReadOnlyDictionary<StyleId, CadStyle> Styles => _styles;
    public IReadOnlyDictionary<HatchPatternId, CadHatchPatternDefinition> HatchPatterns => _hatchPatterns;
    public IReadOnlyDictionary<LineTypeId, CadLineTypeDefinition> LineTypes => _lineTypes;
    public IReadOnlyDictionary<LayoutId, CadLayout> Layouts => _layouts;

    public static CadDocument Create(string name)
    {
        var ids = new CadIdGenerator();
        return new CadDocument(ids.NewDocumentId(), name, ids);
    }

    public CadDocument(DocumentId id, string name, CadIdGenerator? idGenerator = null)
    {
        Id = id;
        Name = NormalizeName(name);
        _ids = idGenerator ?? new CadIdGenerator();
        DocumentSettings = CadDocumentSettings.Default();
        InitializeDefaults();
    }

    private void InitializeDefaults()
    {
        AddLineTypeCore(new CadLineTypeDefinition(LineTypeId.Continuous, "Continuous"));
        var defaultGraphicStyle = new CadGraphicStyle(
            StyleId.DefaultGraphic,
            "Default Graphic",
            CadColor.Green,
            CadLineWeight.Default,
            LineTypeId.Continuous);

        AddStyleCore(defaultGraphicStyle);

        var defaultLayer = new CadLayer(
            LayerId.Default,
            "DefaultLayer",
            CadColor.Green,
            CadLineWeight.Default);

        AddLayerCore(defaultLayer);

        AddBlockCore(new CadBlockDefinition(
            BlockId.ModelSpace,
            "*ModelSpace",
            CadPointD.Origin,
            CadBlockKind.SystemSpace,
            isReadOnly: true));

        AddBlockCore(new CadBlockDefinition(
            BlockId.PaperSpace,
            "*PaperSpace",
            CadPointD.Origin,
            CadBlockKind.SystemSpace,
            isReadOnly: true));

        var defaultLayout = new CadLayout(
            LayoutId.Default,
            "Layout1",
            BlockId.PaperSpace,
            paperWidth: 420,
            paperHeight: 297);
        defaultLayout.AddViewport(new CadLayoutViewport(
            _ids.NewLayoutViewportId(),
            defaultLayout.PrintableBounds,
            CadPointD.Origin,
            scale: 1));
        AddLayoutCore(defaultLayout);
    }

    private static string NormalizeName(string name)
    {
        return string.IsNullOrWhiteSpace(name) ? DefaultName : name.Trim();
    }

    public void Rename(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Name cannot be empty.", nameof(name));

        Name = NormalizeName(name);
    }

    public bool Equals(CadDocument? other) => other is not null && Id.Equals(other.Id);

    public override bool Equals(object? obj) => obj is CadDocument other && Equals(other);

    public override int GetHashCode() => Id.GetHashCode();
}
