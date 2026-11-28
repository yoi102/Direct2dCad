namespace Direct2dCad.Db.Cad;

/// <summary>
/// Generates CAD object IDs.
/// Reserved by default:
/// LayerId.Default = 1, BlockId.ModelSpace = 1, BlockId.PaperSpace = 2, StyleId.DefaultGraphic = 1, LineTypeId.Continuous = 1.
/// </summary>
public sealed class CadIdGenerator
{
    private long _nextEntityId;
    private long _nextLayerId;
    private long _nextBlockId;
    private long _nextStyleId;
    private long _nextHatchPatternId;
    private long _nextLineTypeId;
    private long _nextLayoutId;
    private long _nextLayoutViewportId;

    public CadIdGenerator(
        long nextEntityId = 1,
        long nextLayerId = 2,
        long nextBlockId = 3,
        long nextStyleId = 2,
        long nextHatchPatternId = 1,
        long nextLayoutId = 2,
        long nextLayoutViewportId = 1,
        long nextLineTypeId = 2)
    {
        _nextEntityId = GuardNext(nextEntityId, nameof(nextEntityId));
        _nextLayerId = Math.Max(2, GuardNext(nextLayerId, nameof(nextLayerId)));
        _nextBlockId = Math.Max(3, GuardNext(nextBlockId, nameof(nextBlockId)));
        _nextStyleId = Math.Max(2, GuardNext(nextStyleId, nameof(nextStyleId)));
        _nextHatchPatternId = GuardNext(nextHatchPatternId, nameof(nextHatchPatternId));
        _nextLineTypeId = Math.Max(2, GuardNext(nextLineTypeId, nameof(nextLineTypeId)));
        _nextLayoutId = Math.Max(2, GuardNext(nextLayoutId, nameof(nextLayoutId)));
        _nextLayoutViewportId = GuardNext(nextLayoutViewportId, nameof(nextLayoutViewportId));
    }

    public DocumentId NewDocumentId() => new(Guid.NewGuid());
    public EntityId NewEntityId() => new(_nextEntityId++);
    public LayerId NewLayerId() => new(_nextLayerId++);
    public BlockId NewBlockId() => new(_nextBlockId++);
    public StyleId NewStyleId() => new(_nextStyleId++);
    public HatchPatternId NewHatchPatternId() => new(_nextHatchPatternId++);
    public LineTypeId NewLineTypeId() => new(_nextLineTypeId++);
    public LayoutId NewLayoutId() => new(_nextLayoutId++);
    public LayoutViewportId NewLayoutViewportId() => new(_nextLayoutViewportId++);

    internal void RegisterExisting(EntityId id) => _nextEntityId = Math.Max(_nextEntityId, id.Value + 1);
    internal void RegisterExisting(LayerId id) => _nextLayerId = Math.Max(_nextLayerId, id.Value + 1);
    internal void RegisterExisting(BlockId id) => _nextBlockId = Math.Max(_nextBlockId, id.Value + 1);
    internal void RegisterExisting(StyleId id) => _nextStyleId = Math.Max(_nextStyleId, id.Value + 1);
    internal void RegisterExisting(HatchPatternId id) => _nextHatchPatternId = Math.Max(_nextHatchPatternId, id.Value + 1);
    internal void RegisterExisting(LineTypeId id) => _nextLineTypeId = Math.Max(_nextLineTypeId, id.Value + 1);
    internal void RegisterExisting(LayoutId id) => _nextLayoutId = Math.Max(_nextLayoutId, id.Value + 1);
    internal void RegisterExisting(LayoutViewportId id) => _nextLayoutViewportId = Math.Max(_nextLayoutViewportId, id.Value + 1);

    private static long GuardNext(long value, string paramName)
    {
        if (value <= 0)
            throw new ArgumentOutOfRangeException(paramName, "Next id must be greater than 0.");

        return value;
    }
}
