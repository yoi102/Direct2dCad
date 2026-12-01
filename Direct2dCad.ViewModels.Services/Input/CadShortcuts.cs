using Direct2dCad.Client.Common.Settings;

namespace Direct2dCad.ViewModels.Services.Input;

public enum CadShortcutScope { Application, Canvas, Terminal, DynamicInput, AiPrompt }

public enum CadShortcutCategory
{
    FileAndWindow,
    Toolboxes,
    CanvasEditing,
    DraftingAndView,
    DrawingTools,
    EditingTools,
    AnnotationAndBlocks
}

public enum CadShortcutAction
{
    New, Open, Save, SaveAs, Print, CloseDocument, OpenSettings, ToggleToolbox,
    Cancel, Confirm, PreviousPoint, Reselect, Delete, NextSelection, PreviousSelection,
    SelectAll, ClearSelection, Undo, Redo, Copy, Cut, Paste,
    FitToWindow, ToggleObjectSnap, ToggleGridDisplay, ToggleOrtho, ToggleGridSnap, TogglePolar,
    CreateBlock, BooleanUnion, BooleanIntersection, BooleanDifference, ActivateToolMode,
    SuggestionUp, SuggestionDown, Complete,
    NextField, PreviousField, NextSnapCandidate, SendPrompt, PasteAttachment,
    /// <summary>Move keyboard focus between the main panes, in <see cref="CadPaneNavigation.Order"/>.</summary>
    NextPane, PreviousPane,
    ZoomIn, ZoomOut, ZoomSelection
}

/// <summary>The keys the shortcut catalog uses; each host maps its own key type onto these.</summary>
public enum CadKey
{
    None,
    A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    D0, D1, D2, D3, D4, D5, D6, D7, D8, D9,
    Escape, Enter, Back, Delete, Tab, Space, Insert, Home, End, PageUp, PageDown,
    Up, Down, Left, Right,
    F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
    /// <summary>The ` / ~ key (WPF and Avalonia <c>Key.Oem3</c>).</summary>
    Backtick,
    Minus, Plus, Comma, Period, Slash, Semicolon, OpenBracket, CloseBracket, Backslash
}

[Flags]
public enum CadKeyModifiers { None = 0, Control = 1, Shift = 2, Alt = 4 }

public sealed record CadShortcut(
    CadShortcutScope Scope,
    CadShortcutAction Action,
    CadKey Key,
    CadKeyModifiers Modifiers = CadKeyModifiers.None,
    string? ToolboxId = null,
    string? ToolMode = null,
    string? Id = null)
{
    public bool Matches(CadKey key, CadKeyModifiers modifiers) => Key == key && Modifiers == modifiers;

    /// <summary>Invariant gesture text, e.g. "Ctrl+Shift+S".</summary>
    public string DisplayGesture => CadShortcuts.FormatGesture(Key, Modifiers);
}

public sealed record CadShortcutDefinition(
    string Id,
    CadShortcutScope Scope,
    CadShortcutCategory Category,
    CadShortcutAction Action,
    string ResourceKey,
    CadKey DefaultKey = CadKey.None,
    CadKeyModifiers DefaultModifiers = CadKeyModifiers.None,
    string? ToolboxId = null,
    string? ToolMode = null,
    CadKey SecondaryKey = CadKey.None,
    CadKeyModifiers SecondaryModifiers = CadKeyModifiers.None);

/// <summary>
/// The exact gestures both desktop hosts route, combining fixed focus/navigation contracts with
/// user-customizable bindings. An additional modifier never falls back to another action.
/// </summary>
public static class CadShortcuts
{
    private static readonly CadShortcut[] FixedShortcuts =
    [
        new(CadShortcutScope.Application, CadShortcutAction.Cancel, CadKey.Escape),
        new(CadShortcutScope.Application, CadShortcutAction.Confirm, CadKey.Enter),
        new(CadShortcutScope.Canvas, CadShortcutAction.Cancel, CadKey.Escape),
        new(CadShortcutScope.Canvas, CadShortcutAction.Confirm, CadKey.Enter),
        new(CadShortcutScope.Canvas, CadShortcutAction.NextSelection, CadKey.Tab),
        new(CadShortcutScope.Canvas, CadShortcutAction.PreviousSelection, CadKey.Tab, CadKeyModifiers.Shift),
        new(CadShortcutScope.Terminal, CadShortcutAction.Confirm, CadKey.Enter),
        new(CadShortcutScope.Terminal, CadShortcutAction.SuggestionUp, CadKey.Up),
        new(CadShortcutScope.Terminal, CadShortcutAction.SuggestionDown, CadKey.Down),
        new(CadShortcutScope.Terminal, CadShortcutAction.Complete, CadKey.Tab),
        new(CadShortcutScope.Terminal, CadShortcutAction.Cancel, CadKey.Escape),
        new(CadShortcutScope.DynamicInput, CadShortcutAction.NextField, CadKey.Tab),
        new(CadShortcutScope.DynamicInput, CadShortcutAction.PreviousField, CadKey.Tab, CadKeyModifiers.Shift),
        new(CadShortcutScope.DynamicInput, CadShortcutAction.Confirm, CadKey.Enter),
        new(CadShortcutScope.DynamicInput, CadShortcutAction.Cancel, CadKey.Escape),
        new(CadShortcutScope.AiPrompt, CadShortcutAction.SendPrompt, CadKey.Enter),
        new(CadShortcutScope.AiPrompt, CadShortcutAction.SendPrompt, CadKey.Enter, CadKeyModifiers.Control),
        new(CadShortcutScope.AiPrompt, CadShortcutAction.PasteAttachment, CadKey.V, CadKeyModifiers.Control),
        new(CadShortcutScope.AiPrompt, CadShortcutAction.Cancel, CadKey.Escape)
    ];

    public static IReadOnlyList<CadShortcutDefinition> Definitions { get; } = Array.AsReadOnly<CadShortcutDefinition>([
        // File & Window
        new("app.New", CadShortcutScope.Application, CadShortcutCategory.FileAndWindow, CadShortcutAction.New, "New", CadKey.N, CadKeyModifiers.Control),
        new("app.Open", CadShortcutScope.Application, CadShortcutCategory.FileAndWindow, CadShortcutAction.Open, "OpenFile", CadKey.O, CadKeyModifiers.Control),
        new("app.Save", CadShortcutScope.Application, CadShortcutCategory.FileAndWindow, CadShortcutAction.Save, "Save", CadKey.S, CadKeyModifiers.Control),
        new("app.SaveAs", CadShortcutScope.Application, CadShortcutCategory.FileAndWindow, CadShortcutAction.SaveAs, "SaveAs", CadKey.S, CadKeyModifiers.Control | CadKeyModifiers.Shift),
        new("app.Print", CadShortcutScope.Application, CadShortcutCategory.FileAndWindow, CadShortcutAction.Print, "Print", CadKey.P, CadKeyModifiers.Control),
        new("app.CloseDocument", CadShortcutScope.Application, CadShortcutCategory.FileAndWindow, CadShortcutAction.CloseDocument, "ShortcutCloseDocument", CadKey.W, CadKeyModifiers.Control),
        new("app.OpenSettings", CadShortcutScope.Application, CadShortcutCategory.FileAndWindow, CadShortcutAction.OpenSettings, "ApplicationSettings", CadKey.Comma, CadKeyModifiers.Control),
        new("app.NextPane", CadShortcutScope.Application, CadShortcutCategory.FileAndWindow, CadShortcutAction.NextPane, "ShortcutNextPane", CadKey.F6),
        new("app.PreviousPane", CadShortcutScope.Application, CadShortcutCategory.FileAndWindow, CadShortcutAction.PreviousPane, "ShortcutPreviousPane", CadKey.F6, CadKeyModifiers.Shift),

        // Toolboxes
        new("toolbox.command-line", CadShortcutScope.Application, CadShortcutCategory.Toolboxes, CadShortcutAction.ToggleToolbox, "Terminal", CadKey.J, CadKeyModifiers.Control, ToolboxId: "toolbox.command-line", SecondaryKey: CadKey.Backtick, SecondaryModifiers: CadKeyModifiers.Control),
        new("toolbox.documents", CadShortcutScope.Application, CadShortcutCategory.Toolboxes, CadShortcutAction.ToggleToolbox, "Documents", CadKey.E, CadKeyModifiers.Control | CadKeyModifiers.Shift, ToolboxId: "toolbox.documents"),
        new("toolbox.layers", CadShortcutScope.Application, CadShortcutCategory.Toolboxes, CadShortcutAction.ToggleToolbox, "Layers", CadKey.L, CadKeyModifiers.Control | CadKeyModifiers.Shift, ToolboxId: "toolbox.layers"),
        new("toolbox.blocks", CadShortcutScope.Application, CadShortcutCategory.Toolboxes, CadShortcutAction.ToggleToolbox, "Blocks", CadKey.B, CadKeyModifiers.Control | CadKeyModifiers.Shift, ToolboxId: "toolbox.blocks"),
        new("toolbox.entity-properties", CadShortcutScope.Application, CadShortcutCategory.Toolboxes, CadShortcutAction.ToggleToolbox, "Property", CadKey.G, CadKeyModifiers.Control | CadKeyModifiers.Shift, ToolboxId: "toolbox.entity-properties"),
        new("toolbox.drawing-assistant", CadShortcutScope.Application, CadShortcutCategory.Toolboxes, CadShortcutAction.ToggleToolbox, "DrawingRecovery", CadKey.D, CadKeyModifiers.Control | CadKeyModifiers.Shift, ToolboxId: "toolbox.drawing-assistant"),
        new("toolbox.entity-search", CadShortcutScope.Application, CadShortcutCategory.Toolboxes, CadShortcutAction.ToggleToolbox, "EntitySearch", CadKey.T, CadKeyModifiers.Control | CadKeyModifiers.Shift, ToolboxId: "toolbox.entity-search"),
        new("toolbox.selection-filter", CadShortcutScope.Application, CadShortcutCategory.Toolboxes, CadShortcutAction.ToggleToolbox, "SelectionFilter", CadKey.F, CadKeyModifiers.Control | CadKeyModifiers.Shift, ToolboxId: "toolbox.selection-filter"),
        new("toolbox.messages", CadShortcutScope.Application, CadShortcutCategory.Toolboxes, CadShortcutAction.ToggleToolbox, "Messages", CadKey.M, CadKeyModifiers.Control | CadKeyModifiers.Shift, ToolboxId: "toolbox.messages"),
        new("toolbox.ai-assistant", CadShortcutScope.Application, CadShortcutCategory.Toolboxes, CadShortcutAction.ToggleToolbox, "AiAssistant", CadKey.A, CadKeyModifiers.Control | CadKeyModifiers.Shift, ToolboxId: "toolbox.ai-assistant"),

        // Canvas Editing
        new("canvas.Undo", CadShortcutScope.Canvas, CadShortcutCategory.CanvasEditing, CadShortcutAction.Undo, "Undo", CadKey.Z, CadKeyModifiers.Control),
        new("canvas.Redo", CadShortcutScope.Canvas, CadShortcutCategory.CanvasEditing, CadShortcutAction.Redo, "Redo", CadKey.Y, CadKeyModifiers.Control, SecondaryKey: CadKey.Z, SecondaryModifiers: CadKeyModifiers.Control | CadKeyModifiers.Shift),
        new("canvas.Copy", CadShortcutScope.Canvas, CadShortcutCategory.CanvasEditing, CadShortcutAction.Copy, "CopySelection", CadKey.C, CadKeyModifiers.Control),
        new("canvas.Cut", CadShortcutScope.Canvas, CadShortcutCategory.CanvasEditing, CadShortcutAction.Cut, "CutSelection", CadKey.X, CadKeyModifiers.Control),
        new("canvas.Paste", CadShortcutScope.Canvas, CadShortcutCategory.CanvasEditing, CadShortcutAction.Paste, "Paste", CadKey.V, CadKeyModifiers.Control),
        new("canvas.Delete", CadShortcutScope.Canvas, CadShortcutCategory.CanvasEditing, CadShortcutAction.Delete, "DeleteSelection", CadKey.Delete),
        new("canvas.SelectAll", CadShortcutScope.Canvas, CadShortcutCategory.CanvasEditing, CadShortcutAction.SelectAll, "SelectAll", CadKey.A, CadKeyModifiers.Control),
        new("canvas.ClearSelection", CadShortcutScope.Canvas, CadShortcutCategory.CanvasEditing, CadShortcutAction.ClearSelection, "ClearSelection"),
        new("canvas.PreviousPoint", CadShortcutScope.Canvas, CadShortcutCategory.CanvasEditing, CadShortcutAction.PreviousPoint, "ShortcutPreviousPoint", CadKey.Back),
        new("canvas.Reselect", CadShortcutScope.Canvas, CadShortcutCategory.CanvasEditing, CadShortcutAction.Reselect, "ShortcutReselect", CadKey.R),

        // Drafting Aids & View
        new("canvas.FitToWindow", CadShortcutScope.Canvas, CadShortcutCategory.DraftingAndView, CadShortcutAction.FitToWindow, "Fit", CadKey.D0, CadKeyModifiers.Control),
        new("canvas.ZoomIn", CadShortcutScope.Canvas, CadShortcutCategory.DraftingAndView, CadShortcutAction.ZoomIn, "ZoomIn", CadKey.Plus, CadKeyModifiers.Control),
        new("canvas.ZoomOut", CadShortcutScope.Canvas, CadShortcutCategory.DraftingAndView, CadShortcutAction.ZoomOut, "ZoomOut", CadKey.Minus, CadKeyModifiers.Control),
        new("canvas.ZoomSelection", CadShortcutScope.Canvas, CadShortcutCategory.DraftingAndView, CadShortcutAction.ZoomSelection, "ZoomSelection"),
        new("canvas.ToggleObjectSnap", CadShortcutScope.Canvas, CadShortcutCategory.DraftingAndView, CadShortcutAction.ToggleObjectSnap, "ObjectSnap", CadKey.F3),
        new("dynamic.NextSnapCandidate", CadShortcutScope.DynamicInput, CadShortcutCategory.DraftingAndView, CadShortcutAction.NextSnapCandidate, "ShortcutNextSnapCandidate", CadKey.F4),
        new("canvas.ToggleGridDisplay", CadShortcutScope.Canvas, CadShortcutCategory.DraftingAndView, CadShortcutAction.ToggleGridDisplay, "ShortcutToggleGrid", CadKey.F7),
        new("canvas.ToggleOrtho", CadShortcutScope.Canvas, CadShortcutCategory.DraftingAndView, CadShortcutAction.ToggleOrtho, "Ortho", CadKey.F8),
        new("canvas.ToggleGridSnap", CadShortcutScope.Canvas, CadShortcutCategory.DraftingAndView, CadShortcutAction.ToggleGridSnap, "GridSnap", CadKey.F9),
        new("canvas.TogglePolar", CadShortcutScope.Canvas, CadShortcutCategory.DraftingAndView, CadShortcutAction.TogglePolar, "Polar", CadKey.F10),

        // Drawing Tools (10 highest-frequency tools carry clean single-key defaults)
        new("tool.Select", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "Select", CadKey.V, ToolMode: "Select"),
        new("tool.Line", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "Line", CadKey.L, ToolMode: "Line"),
        new("tool.Polyline", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "Polyline", CadKey.P, ToolMode: "Polyline"),
        new("tool.Rectangle", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "Rectangle", CadKey.B, ToolMode: "Rectangle"),
        new("tool.Polygon", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "Polygon", ToolMode: "Polygon"),
        new("tool.CircleCenterRadius", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "CircleCenterRadius", CadKey.C, ToolMode: "CircleCenterRadius"),
        new("tool.CircleCenterDiameter", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "CircleCenterDiameter", ToolMode: "CircleCenterDiameter"),
        new("tool.CircleTwoPoint", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "CircleTwoPoint", ToolMode: "CircleTwoPoint"),
        new("tool.CircleThreePoint", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "CircleThreePoint", ToolMode: "CircleThreePoint"),
        new("tool.ArcThreePoint", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "ArcThreePoint", CadKey.A, ToolMode: "ArcThreePoint"),
        new("tool.ArcCenterStartEnd", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "ArcCenterStartEnd", ToolMode: "ArcCenterStartEnd"),
        new("tool.ArcStartEndRadius", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "ArcStartEndRadius", ToolMode: "ArcStartEndRadius"),
        new("tool.ArcStartEndDirection", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "ArcStartEndDirection", ToolMode: "ArcStartEndDirection"),
        new("tool.ArcContinue", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "ArcContinue", ToolMode: "ArcContinue"),
        new("tool.EllipseCenter", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "EllipseCenter", ToolMode: "EllipseCenter"),
        new("tool.EllipseAxisEnd", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "EllipseAxisEnd", ToolMode: "EllipseAxisEnd"),
        new("tool.EllipseArc", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "EllipseArc", ToolMode: "EllipseArc"),
        new("tool.Spline", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "SplineFit", ToolMode: "Spline"),
        new("tool.SplineCv", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "SplineCv", ToolMode: "SplineCv"),
        new("tool.Text", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "Text", ToolMode: "Text"),
        new("tool.SetOrigin", CadShortcutScope.Canvas, CadShortcutCategory.DrawingTools, CadShortcutAction.ActivateToolMode, "SetOrigin", ToolMode: "SetOrigin"),

        // Editing Tools
        new("tool.Move", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.ActivateToolMode, "Move", CadKey.M, ToolMode: "Move"),
        new("tool.Copy", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.ActivateToolMode, "Copy", ToolMode: "Copy"),
        new("tool.Rotate", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.ActivateToolMode, "Rotate", ToolMode: "Rotate"),
        new("tool.Scale", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.ActivateToolMode, "Scale", ToolMode: "Scale"),
        new("tool.Mirror", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.ActivateToolMode, "Mirror", ToolMode: "Mirror"),
        new("tool.MatchProperties", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.ActivateToolMode, "MatchProperties", ToolMode: "MatchProperties"),
        new("tool.Measure", CadShortcutScope.Canvas, CadShortcutCategory.DraftingAndView, CadShortcutAction.ActivateToolMode, "Measure", ToolMode: "Measure"),
        new("tool.Offset", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.ActivateToolMode, "Offset", CadKey.O, ToolMode: "Offset"),
        new("tool.Trim", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.ActivateToolMode, "Trim", CadKey.T, ToolMode: "Trim"),
        new("tool.Extend", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.ActivateToolMode, "Extend", CadKey.E, ToolMode: "Extend"),
        new("tool.Fillet", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.ActivateToolMode, "Fillet", CadKey.F, ToolMode: "Fillet"),
        new("tool.Chamfer", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.ActivateToolMode, "Chamfer", ToolMode: "Chamfer"),
        new("tool.Join", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.ActivateToolMode, "Join", ToolMode: "Join"),
        new("tool.Break", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.ActivateToolMode, "Break", ToolMode: "Break"),
        new("tool.RectArray", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.ActivateToolMode, "RectArray", ToolMode: "RectArray"),
        new("tool.PolarArray", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.ActivateToolMode, "PolarArray", ToolMode: "PolarArray"),
        new("canvas.BooleanUnion", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.BooleanUnion, "BooleanUnion"),
        new("canvas.BooleanIntersection", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.BooleanIntersection, "BooleanIntersection"),
        new("canvas.BooleanDifference", CadShortcutScope.Canvas, CadShortcutCategory.EditingTools, CadShortcutAction.BooleanDifference, "BooleanDifference"),

        // Annotations & Blocks
        new("tool.DimLinearX", CadShortcutScope.Canvas, CadShortcutCategory.AnnotationAndBlocks, CadShortcutAction.ActivateToolMode, "DimLinearX", ToolMode: "DimLinearX"),
        new("tool.DimLinearY", CadShortcutScope.Canvas, CadShortcutCategory.AnnotationAndBlocks, CadShortcutAction.ActivateToolMode, "DimLinearY", ToolMode: "DimLinearY"),
        new("tool.DimAligned", CadShortcutScope.Canvas, CadShortcutCategory.AnnotationAndBlocks, CadShortcutAction.ActivateToolMode, "DimAligned", ToolMode: "DimAligned"),
        new("tool.DimRadius", CadShortcutScope.Canvas, CadShortcutCategory.AnnotationAndBlocks, CadShortcutAction.ActivateToolMode, "DimRadius", ToolMode: "DimRadius"),
        new("tool.DimDiameter", CadShortcutScope.Canvas, CadShortcutCategory.AnnotationAndBlocks, CadShortcutAction.ActivateToolMode, "DimDiameter", ToolMode: "DimDiameter"),
        new("tool.DimAngular", CadShortcutScope.Canvas, CadShortcutCategory.AnnotationAndBlocks, CadShortcutAction.ActivateToolMode, "DimAngular", ToolMode: "DimAngular"),
        new("tool.Leader", CadShortcutScope.Canvas, CadShortcutCategory.AnnotationAndBlocks, CadShortcutAction.ActivateToolMode, "Leader", ToolMode: "Leader"),
        new("canvas.CreateBlock", CadShortcutScope.Canvas, CadShortcutCategory.AnnotationAndBlocks, CadShortcutAction.CreateBlock, "CreateBlock")
    ]);

    public static IReadOnlyList<CadShortcut> Defaults { get; } = BuildCatalog(null);

    private static volatile IReadOnlyList<CadShortcut> _all = Defaults;

    public static IReadOnlyList<CadShortcut> All => _all;

    public static event EventHandler? Changed;

    public static void Apply(CadShortcutSettings? settings)
    {
        _all = BuildCatalog(settings);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void ResetToDefaults() => Apply(null);

    public static CadShortcut? Find(CadShortcutScope scope, CadKey key, CadKeyModifiers modifiers) =>
        key == CadKey.None ? null : _all.FirstOrDefault(shortcut => shortcut.Scope == scope && shortcut.Matches(key, modifiers));

    public static CadShortcut? FindById(string id) =>
        string.IsNullOrWhiteSpace(id) ? null : _all.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));

    /// <summary>The first active gesture that toggles <paramref name="toolboxId"/> (shown on its tab/menu), if any.</summary>
    public static CadShortcut? ForToolbox(string toolboxId) => _all.FirstOrDefault(s => s.ToolboxId == toolboxId);

    /// <summary>The active gesture that activates <paramref name="toolMode"/>, if any.</summary>
    public static CadShortcut? ForToolMode(string toolMode) => _all.FirstOrDefault(s => s.ToolMode == toolMode);

    public static string GetDisplayGesture(string id) => FindById(id)?.DisplayGesture ?? string.Empty;

    public static string NewGesture => GetDisplayGesture("app.New");
    public static string OpenGesture => GetDisplayGesture("app.Open");
    public static string SaveGesture => GetDisplayGesture("app.Save");
    public static string SaveAsGesture => GetDisplayGesture("app.SaveAs");
    public static string PrintGesture => GetDisplayGesture("app.Print");
    public static string CloseDocumentGesture => GetDisplayGesture("app.CloseDocument");
    public static string OpenSettingsGesture => GetDisplayGesture("app.OpenSettings");

    /// <summary>Whether two scopes compete for the same keyboard input surface.</summary>
    public static bool ScopesConflict(CadShortcutScope first, CadShortcutScope second) =>
        first == second ||
        first is CadShortcutScope.Canvas or CadShortcutScope.DynamicInput &&
        second is CadShortcutScope.Canvas or CadShortcutScope.DynamicInput;

    public static bool IsGestureAllowed(
        CadShortcutScope scope,
        CadKey key,
        CadKeyModifiers modifiers,
        out string? errorResourceKey)
    {
        errorResourceKey = null;
        if (key == CadKey.None)
            return true;
        if ((int)modifiers < 0 || (modifiers & ~(CadKeyModifiers.Control | CadKeyModifiers.Shift | CadKeyModifiers.Alt)) != 0)
        {
            errorResourceKey = "ShortcutReservedKey";
            return false;
        }
        if (key is CadKey.Escape or CadKey.Enter && modifiers == CadKeyModifiers.None)
        {
            errorResourceKey = "ShortcutReservedKey";
            return false;
        }
        if (key == CadKey.Tab &&
            modifiers is CadKeyModifiers.None or CadKeyModifiers.Shift or CadKeyModifiers.Control or (CadKeyModifiers.Control | CadKeyModifiers.Shift))
        {
            errorResourceKey = "ShortcutReservedKey";
            return false;
        }
        if (key == CadKey.F4 && modifiers == CadKeyModifiers.Alt)
        {
            errorResourceKey = "ShortcutReservedKey";
            return false;
        }

        if (scope == CadShortcutScope.Application)
        {
            var isFunctionKey = key is >= CadKey.F1 and <= CadKey.F12;
            var hasCommandModifier = modifiers.HasFlag(CadKeyModifiers.Control) || modifiers.HasFlag(CadKeyModifiers.Alt);
            if (!isFunctionKey && !hasCommandModifier)
            {
                errorResourceKey = "ShortcutApplicationRequiresModifier";
                return false;
            }
            if (IsReservedTextEditingCombo(key, modifiers))
            {
                errorResourceKey = "ShortcutReservedTextEditing";
                return false;
            }
        }

        return true;
    }

    public static (CadKey Key, CadKeyModifiers Modifiers) ResolveBinding(
        CadShortcutDefinition definition,
        CadShortcutSettings? settings)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (settings?.Bindings is { } bindings && bindings.TryGetValue(definition.Id, out var raw))
        {
            if (string.IsNullOrWhiteSpace(raw))
                return (CadKey.None, CadKeyModifiers.None);
            if (TryParseGesture(raw, out var key, out var modifiers) &&
                IsGestureAllowed(definition.Scope, key, modifiers, out _))
            {
                return (key, modifiers);
            }
        }

        return (definition.DefaultKey, definition.DefaultModifiers);
    }

    /// <summary>
    /// Validates user-supplied shortcut overrides (unknown IDs, malformed gestures, disallowed scope keys,
    /// or same-scope conflicts). Returns <see langword="null"/> when valid, or an error message.
    /// </summary>
    public static string? Validate(CadShortcutSettings? settings)
    {
        if (settings?.Bindings is null || settings.Bindings.Count == 0)
            return null;

        var definitionsById = Definitions.ToDictionary(d => d.Id, StringComparer.Ordinal);
        foreach (var (id, raw) in settings.Bindings)
        {
            if (!definitionsById.TryGetValue(id, out var definition))
                return $"Unknown shortcut id '{id}'.";
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            if (!TryParseGesture(raw, out var key, out var modifiers))
                return $"Invalid shortcut gesture '{raw}' for '{id}'.";
            if (!IsGestureAllowed(definition.Scope, key, modifiers, out var errorKey))
                return $"Shortcut gesture '{raw}' is not allowed for '{id}' ({errorKey}).";
        }

        var used = new Dictionary<(CadShortcutScope Scope, CadKey Key, CadKeyModifiers Modifiers), string>();
        foreach (var fixedShortcut in FixedShortcuts)
            used[(fixedShortcut.Scope, fixedShortcut.Key, fixedShortcut.Modifiers)] = fixedShortcut.Action.ToString();

        foreach (var definition in Definitions)
        {
            var (key, modifiers) = ResolveBinding(definition, settings);
            if (key == CadKey.None)
                continue;

            var conflict = FindConflictOwner(used, definition.Scope, key, modifiers);
            if (conflict is not null)
                return $"Shortcut gesture '{FormatGesture(key, modifiers)}' conflicts between '{definition.Id}' and '{conflict}'.";

            used[(definition.Scope, key, modifiers)] = definition.Id;
        }

        return null;
    }

    private static string? FindConflictOwner(
        Dictionary<(CadShortcutScope Scope, CadKey Key, CadKeyModifiers Modifiers), string> used,
        CadShortcutScope scope,
        CadKey key,
        CadKeyModifiers modifiers)
    {
        if (used.TryGetValue((scope, key, modifiers), out var direct))
            return direct;
        if (scope == CadShortcutScope.Canvas &&
            used.TryGetValue((CadShortcutScope.DynamicInput, key, modifiers), out var dynamicOwner))
            return dynamicOwner;
        if (scope == CadShortcutScope.DynamicInput &&
            used.TryGetValue((CadShortcutScope.Canvas, key, modifiers), out var canvasOwner))
            return canvasOwner;
        return null;
    }

    public static string FormatGesture(CadKey key, CadKeyModifiers modifiers)
    {
        if (key == CadKey.None)
            return string.Empty;

        var parts = new List<string>(4);
        if (modifiers.HasFlag(CadKeyModifiers.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(CadKeyModifiers.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(CadKeyModifiers.Shift)) parts.Add("Shift");
        parts.Add(FormatKey(key));
        return string.Join("+", parts);
    }

    public static bool TryParseGesture(string? text, out CadKey key, out CadKeyModifiers modifiers)
    {
        key = CadKey.None;
        modifiers = CadKeyModifiers.None;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var raw = text.Trim();
        var tokens = new List<string>(4);
        var start = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '+' && i > start)
            {
                tokens.Add(raw[start..i].Trim());
                start = i + 1;
            }
        }
        tokens.Add(raw[start..].Trim());
        if (tokens.Count == 0 || tokens.Any(string.IsNullOrEmpty))
            return false;

        for (var i = 0; i < tokens.Count - 1; i++)
        {
            var token = tokens[i];
            if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Control", StringComparison.OrdinalIgnoreCase))
                modifiers |= CadKeyModifiers.Control;
            else if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                modifiers |= CadKeyModifiers.Shift;
            else if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase))
                modifiers |= CadKeyModifiers.Alt;
            else
                return false;
        }

        return TryParseKey(tokens[^1], out key) && key != CadKey.None;
    }

    private static bool IsReservedTextEditingCombo(CadKey key, CadKeyModifiers modifiers) =>
        modifiers == CadKeyModifiers.Control && key is CadKey.A or CadKey.C or CadKey.X or CadKey.V or CadKey.Z or CadKey.Y ||
        modifiers == (CadKeyModifiers.Control | CadKeyModifiers.Shift) && key == CadKey.Z;

    private static IReadOnlyList<CadShortcut> BuildCatalog(CadShortcutSettings? settings)
    {
        var result = new List<CadShortcut>(FixedShortcuts.Length + Definitions.Count + 4);
        result.AddRange(FixedShortcuts);
        var used = new HashSet<(CadShortcutScope Scope, CadKey Key, CadKeyModifiers Modifiers)>();
        foreach (var fixedShortcut in FixedShortcuts)
            used.Add((fixedShortcut.Scope, fixedShortcut.Key, fixedShortcut.Modifiers));

        var pendingSecondaries = new List<CadShortcut>(2);
        foreach (var definition in Definitions)
        {
            var hasOverride = settings?.Bindings is { } bindings && bindings.ContainsKey(definition.Id);
            var (key, modifiers) = ResolveBinding(definition, settings);
            if (key == CadKey.None)
                continue;

            if (HasConflict(used, definition.Scope, key, modifiers))
                continue;

            used.Add((definition.Scope, key, modifiers));
            result.Add(new CadShortcut(definition.Scope, definition.Action, key, modifiers, definition.ToolboxId, definition.ToolMode, definition.Id));

            if (!hasOverride && definition.SecondaryKey != CadKey.None)
                pendingSecondaries.Add(new CadShortcut(definition.Scope, definition.Action, definition.SecondaryKey, definition.SecondaryModifiers, definition.ToolboxId, definition.ToolMode, definition.Id));
        }

        foreach (var secondary in pendingSecondaries)
        {
            if (HasConflict(used, secondary.Scope, secondary.Key, secondary.Modifiers))
                continue;
            used.Add((secondary.Scope, secondary.Key, secondary.Modifiers));
            result.Add(secondary);
        }

        return Array.AsReadOnly(result.ToArray());
    }

    private static bool HasConflict(
        HashSet<(CadShortcutScope Scope, CadKey Key, CadKeyModifiers Modifiers)> used,
        CadShortcutScope scope,
        CadKey key,
        CadKeyModifiers modifiers)
    {
        if (used.Contains((scope, key, modifiers)))
            return true;
        if (scope == CadShortcutScope.Canvas && used.Contains((CadShortcutScope.DynamicInput, key, modifiers)))
            return true;
        if (scope == CadShortcutScope.DynamicInput && used.Contains((CadShortcutScope.Canvas, key, modifiers)))
            return true;
        return false;
    }

    private static string FormatKey(CadKey key) => key switch
    {
        >= CadKey.D0 and <= CadKey.D9 => ((char)('0' + (key - CadKey.D0))).ToString(),
        CadKey.Back => "Backspace",
        CadKey.Escape => "Esc",
        CadKey.Delete => "Del",
        CadKey.Backtick => "`",
        CadKey.Minus => "-",
        CadKey.Plus => "=",
        CadKey.Comma => ",",
        CadKey.Period => ".",
        CadKey.Slash => "/",
        CadKey.Semicolon => ";",
        CadKey.OpenBracket => "[",
        CadKey.CloseBracket => "]",
        CadKey.Backslash => "\\",
        _ => key.ToString(),
    };

    private static bool TryParseKey(string token, out CadKey key)
    {
        if (token.Length == 1)
        {
            var ch = token[0];
            if (ch is >= '0' and <= '9')
            {
                key = CadKey.D0 + (ch - '0');
                return true;
            }
            if (ch is >= 'a' and <= 'z')
            {
                key = CadKey.A + (ch - 'a');
                return true;
            }
            if (ch is >= 'A' and <= 'Z')
            {
                key = CadKey.A + (ch - 'A');
                return true;
            }
        }

        switch (token.ToUpperInvariant())
        {
            case "ESC" or "ESCAPE": key = CadKey.Escape; return true;
            case "ENTER" or "RETURN": key = CadKey.Enter; return true;
            case "BACK" or "BACKSPACE": key = CadKey.Back; return true;
            case "DEL" or "DELETE": key = CadKey.Delete; return true;
            case "`" or "BACKTICK" or "OEM3": key = CadKey.Backtick; return true;
            case "-" or "MINUS" or "OEMMINUS": key = CadKey.Minus; return true;
            case "=" or "+" or "PLUS" or "OEMPLUS": key = CadKey.Plus; return true;
            case "," or "COMMA" or "OEMCOMMA": key = CadKey.Comma; return true;
            case "." or "PERIOD" or "OEMPERIOD": key = CadKey.Period; return true;
            case "/" or "SLASH" or "OEMQUESTION": key = CadKey.Slash; return true;
            case ";" or "SEMICOLON" or "OEM1": key = CadKey.Semicolon; return true;
            case "[" or "OPENBRACKET" or "OEMOPENBRACKETS": key = CadKey.OpenBracket; return true;
            case "]" or "CLOSEBRACKET" or "OEMCLOSEBRACKETS": key = CadKey.CloseBracket; return true;
            case "\\" or "BACKSLASH" or "OEMPIPE": key = CadKey.Backslash; return true;
        }

        return Enum.TryParse(token, ignoreCase: true, out key) && Enum.IsDefined(key) && key != CadKey.None;
    }
}
