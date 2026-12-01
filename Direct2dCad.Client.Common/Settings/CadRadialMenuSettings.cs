namespace Direct2dCad.Client.Common.Settings;

public enum CadRadialMenuGesture
{
    Middle,
    ShiftMiddle,
    ControlMiddle,
    AltMiddle
}

public enum CadRadialMenuAction
{
    None,
    Select,
    Line,
    CircleCenterRadius,
    CircleCenterDiameter,
    CircleTwoPoint,
    CircleThreePoint,
    EllipseCenter,
    EllipseAxisEnd,
    EllipseArc,
    ArcThreePoint = 10,
    // Reserve removed legacy arc action numeric IDs (11..14, 18..19) so persisted settings keep stable values.
    ArcStartEndDirection = 15,
    ArcStartEndRadius = 16,
    ArcCenterStartEnd = 17,
    ArcContinue = 20,
    Rectangle = 21,
    Polyline,
    Polygon,
    Spline,
    Text,
    SetOrigin,
    Undo,
    Redo,
    CopySelection,
    CutSelection,
    Paste,
    DeleteSelection,
    SelectAll,
    ClearSelection,
    CancelCurrentInteraction,
    FitToWindow,
    Save,
    SaveAs,
    CreateBlock,
    // Append new actions so existing numeric settings retain their meaning.
    SplineCv,
    Offset,
    Trim,
    Extend,
    Fillet,
    Chamfer,
    Join,
    Break,
    RectArray,
    PolarArray,
    DimLinearX,
    DimLinearY,
    DimAligned,
    DimRadius,
    DimDiameter,
    DimAngular,
    Leader,
    BooleanUnion,
    BooleanIntersection,
    BooleanDifference,
    Move,
    Copy,
    Rotate,
    Scale,
    Mirror,
    Measure,
    MatchProperties
}

public static class CadRadialMenuActionCatalog
{
    public static string GetResourceKey(CadRadialMenuAction action) => action switch
    {
        CadRadialMenuAction.Spline => "SplineFit",
        CadRadialMenuAction.FitToWindow => "Fit",
        _ => action.ToString()
    };
}

/// <summary>
/// User-owned radial-menu configuration. Each gesture exposes eight sectors,
/// beginning at twelve o'clock and continuing clockwise.
/// </summary>
public sealed class CadRadialMenuSettings
{
    public const int SectorCount = 8;

    public bool IsEnabled { get; set; } = true;

    public CadRadialMenuAction[] MiddleActions { get; set; } =
    [
        CadRadialMenuAction.Select, CadRadialMenuAction.Line,
        CadRadialMenuAction.CircleCenterRadius, CadRadialMenuAction.Rectangle,
        CadRadialMenuAction.Polyline, CadRadialMenuAction.ArcThreePoint,
        CadRadialMenuAction.Text, CadRadialMenuAction.EllipseCenter
    ];

    public CadRadialMenuAction[] ShiftMiddleActions { get; set; } =
    [
        CadRadialMenuAction.Undo, CadRadialMenuAction.Redo,
        CadRadialMenuAction.CopySelection, CadRadialMenuAction.Paste,
        CadRadialMenuAction.DeleteSelection, CadRadialMenuAction.SelectAll,
        CadRadialMenuAction.ClearSelection, CadRadialMenuAction.CancelCurrentInteraction
    ];

    public CadRadialMenuAction[] ControlMiddleActions { get; set; } =
    [
        CadRadialMenuAction.CircleCenterDiameter, CadRadialMenuAction.CircleTwoPoint,
        CadRadialMenuAction.CircleThreePoint, CadRadialMenuAction.ArcStartEndRadius,
        CadRadialMenuAction.ArcCenterStartEnd, CadRadialMenuAction.Polygon,
        CadRadialMenuAction.Spline, CadRadialMenuAction.SplineCv
    ];

    public CadRadialMenuAction[] AltMiddleActions { get; set; } =
    [
        CadRadialMenuAction.EllipseAxisEnd, CadRadialMenuAction.EllipseArc,
        CadRadialMenuAction.ArcStartEndDirection, CadRadialMenuAction.ArcContinue,
        CadRadialMenuAction.Offset, CadRadialMenuAction.SetOrigin,
        CadRadialMenuAction.FitToWindow, CadRadialMenuAction.Save
    ];

    public IReadOnlyList<CadRadialMenuAction> GetActions(CadRadialMenuGesture gesture) => gesture switch
    {
        CadRadialMenuGesture.ShiftMiddle => ShiftMiddleActions,
        CadRadialMenuGesture.ControlMiddle => ControlMiddleActions,
        CadRadialMenuGesture.AltMiddle => AltMiddleActions,
        _ => MiddleActions
    };

    public void SetActions(CadRadialMenuGesture gesture, IEnumerable<CadRadialMenuAction> actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        var normalized = NormalizeActions(actions.ToArray(), GetDefaultActions(gesture));
        switch (gesture)
        {
            case CadRadialMenuGesture.ShiftMiddle:
                ShiftMiddleActions = normalized;
                break;
            case CadRadialMenuGesture.ControlMiddle:
                ControlMiddleActions = normalized;
                break;
            case CadRadialMenuGesture.AltMiddle:
                AltMiddleActions = normalized;
                break;
            default:
                MiddleActions = normalized;
                break;
        }
    }

    public void Normalize()
    {
        MiddleActions = NormalizeActions(MiddleActions, GetDefaultActions(CadRadialMenuGesture.Middle));
        ShiftMiddleActions = NormalizeActions(ShiftMiddleActions, GetDefaultActions(CadRadialMenuGesture.ShiftMiddle));
        ControlMiddleActions = NormalizeActions(ControlMiddleActions, GetDefaultActions(CadRadialMenuGesture.ControlMiddle));
        AltMiddleActions = NormalizeActions(AltMiddleActions, GetDefaultActions(CadRadialMenuGesture.AltMiddle));
    }

    private static CadRadialMenuAction[] NormalizeActions(
        IReadOnlyList<CadRadialMenuAction>? actions,
        IReadOnlyList<CadRadialMenuAction> defaults)
    {
        var normalized = new CadRadialMenuAction[SectorCount];
        for (var index = 0; index < normalized.Length; index++)
        {
            var action = actions is not null && index < actions.Count
                ? actions[index]
                : defaults[index];
            normalized[index] = NormalizeAction(action, defaults[index]);
        }

        return normalized;
    }

    private static CadRadialMenuAction NormalizeAction(CadRadialMenuAction action, CadRadialMenuAction fallback)
    {
        var migrated = (int)action switch
        {
            11 or 12 or 13 or 18 or 19 => CadRadialMenuAction.ArcCenterStartEnd,
            14 => CadRadialMenuAction.ArcStartEndRadius,
            _ => action
        };
        return Enum.IsDefined(migrated) ? migrated : fallback;
    }

    private static CadRadialMenuAction[] GetDefaultActions(CadRadialMenuGesture gesture) => gesture switch
    {
        CadRadialMenuGesture.ShiftMiddle =>
        [
            CadRadialMenuAction.Undo, CadRadialMenuAction.Redo,
            CadRadialMenuAction.CopySelection, CadRadialMenuAction.Paste,
            CadRadialMenuAction.DeleteSelection, CadRadialMenuAction.SelectAll,
            CadRadialMenuAction.ClearSelection, CadRadialMenuAction.CancelCurrentInteraction
        ],
        CadRadialMenuGesture.ControlMiddle =>
        [
            CadRadialMenuAction.CircleCenterDiameter, CadRadialMenuAction.CircleTwoPoint,
            CadRadialMenuAction.CircleThreePoint, CadRadialMenuAction.ArcStartEndRadius,
            CadRadialMenuAction.ArcCenterStartEnd, CadRadialMenuAction.Polygon,
            CadRadialMenuAction.Spline, CadRadialMenuAction.SplineCv
        ],
        CadRadialMenuGesture.AltMiddle =>
        [
            CadRadialMenuAction.EllipseAxisEnd, CadRadialMenuAction.EllipseArc,
            CadRadialMenuAction.ArcStartEndDirection, CadRadialMenuAction.ArcContinue,
            CadRadialMenuAction.Offset, CadRadialMenuAction.SetOrigin,
            CadRadialMenuAction.FitToWindow, CadRadialMenuAction.Save
        ],
        _ =>
        [
            CadRadialMenuAction.Select, CadRadialMenuAction.Line,
            CadRadialMenuAction.CircleCenterRadius, CadRadialMenuAction.Rectangle,
            CadRadialMenuAction.Polyline, CadRadialMenuAction.ArcThreePoint,
            CadRadialMenuAction.Text, CadRadialMenuAction.EllipseCenter
        ]
    };
}
