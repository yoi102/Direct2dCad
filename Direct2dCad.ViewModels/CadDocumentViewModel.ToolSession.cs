using Direct2dCad.ViewModels.Enums;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel : ICadToolDocumentSession
{
    string ICadToolDocumentSession.ToolMode => CadCanvasToolMode.ToString();

    // The same protection as PurgeUnused, so purge_unused and the Purge command keep the same things.
    CadToolPurgeProtection ICadToolDocumentSession.PurgeProtection => new(
        EditingBlockId ?? (CadCanvasToolMode == CadCanvasToolMode.InsertBlock ? _insertBlockDefinitionId : null),
        DrawingLayerId,
        DrawingDefaults.StyleIds.ToArray());
}
