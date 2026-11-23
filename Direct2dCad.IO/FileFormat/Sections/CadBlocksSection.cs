using Direct2dCad.Db.Cad;
using Direct2dCad.IO.FileFormat.Common;
using MessagePack;

namespace Direct2dCad.IO.FileFormat.Sections;

[MessagePackObject]
public sealed class CadBlocksSection
{
    [Key(0)] public List<CadBlockDefinitionData> Blocks { get; set; } = [];

    // Draw order inside each block, model and paper space included. Entities are stored
    // per type, so without this the order would be lost. Older files have none.
    [Key(1)] public List<CadBlockEntityOrderData>? EntityOrders { get; set; }
}

[MessagePackObject]
public sealed class CadBlockEntityOrderData
{
    [Key(0)] public long BlockId { get; set; }
    [Key(1)] public long[] EntityIds { get; set; } = [];
}

[MessagePackObject]
public sealed class CadBlockDefinitionData
{
    [Key(0)] public long Id { get; set; }
    [Key(1)] public string Name { get; set; } = string.Empty;
    [Key(2)] public CadPointData BasePoint { get; set; }
    [Key(3)] public CadBlockKind Kind { get; set; } = CadBlockKind.User;
    [Key(4)] public bool IsReadOnly { get; set; }
}
