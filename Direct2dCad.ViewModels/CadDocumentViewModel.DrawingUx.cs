using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Direct2dCad.CommandLine;
using Direct2dCad.Commands;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.ViewModels.Services.Snapping;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel
{
    private string? _lastPublishedStepPrompt;
    private bool _suppressStepPrompt;

    private void PublishCurrentStepPrompt()
    {
        if (_suppressStepPrompt) return;
        if (!HasActiveDrawingTool && !IsGripEditing && !IsPastePreviewActive) { _lastPublishedStepPrompt = null; return; }
        var prompt = CurrentStepPrompt;
        if (prompt == _lastPublishedStepPrompt) return;
        _lastPublishedStepPrompt = prompt;
        PublishInteractionActivity(prompt);
    }

    private readonly CadObjectSnapController _objectSnap = new();
    public bool IsGridSnapEnabled
    {
        get => CadEditor.Document.ViewSettings.Snap.GridEnabled;
        set => SetSnapping(CadEditor.Document.ViewSettings.Snap with { GridEnabled = value });
    }
    public bool IsObjectSnapEnabled
    {
        get => CadEditor.Document.ViewSettings.Snap.ObjectsEnabled;
        set => SetSnapping(CadEditor.Document.ViewSettings.Snap with { ObjectsEnabled = value });
    }
    public bool IsOrthoEnabled
    {
        get => CadEditor.Document.ViewSettings.Snap.OrthoEnabled;
        set => SetSnapping(CadEditor.Document.ViewSettings.Snap with { OrthoEnabled = value, PolarEnabled = value ? false : IsPolarEnabled });
    }
    public bool IsPolarEnabled
    {
        get => CadEditor.Document.ViewSettings.Snap.PolarEnabled;
        set => SetSnapping(CadEditor.Document.ViewSettings.Snap with { PolarEnabled = value, OrthoEnabled = value ? false : IsOrthoEnabled });
    }
    public double PolarIncrementDegrees
    {
        get => CadEditor.Document.ViewSettings.Snap.PolarIncrementDegrees; set
        {
            if (double.IsFinite(value) && value is > 0 and <= 180) SetSnapping(CadEditor.Document.ViewSettings.Snap with { PolarIncrementDegrees = value });
        }
    }
    public bool IsPerpendicularSnapEnabled
    {
        get => (CadEditor.Document.ViewSettings.Snap.Modes & CadObjectSnapModes.Perpendicular) != 0;
        set => SetSnapMode(CadObjectSnapModes.Perpendicular, value);
    }
    public bool IsTangentSnapEnabled
    {
        get => (CadEditor.Document.ViewSettings.Snap.Modes & CadObjectSnapModes.Tangent) != 0;
        set => SetSnapMode(CadObjectSnapModes.Tangent, value);
    }
    public string SnapCandidateDisplay => _objectSnap.Current is { } candidate ? CadUiText.Get("Snap" + candidate.Kind) : "";
    public bool HasSnapCandidates => _objectSnap.Candidates.Count > 1;
    public bool HasActiveDrawingTool => CadCanvasToolMode != CadCanvasToolMode.Select;
    public string CurrentToolNameDisplay => CadUiText.Get(IsGripEditing ? "GripEdit" : CadCanvasToolMode.ToString());
    public bool CanEditDocument => !CadEditor.Document.IsReadOnly;
    public string PropertyContext => CadEditor.Selection.EntityIds.Count switch
    {
        0 => CadUiText.Get(LangKeys.NewDrawingSettings),
        1 => CadUiText.Get(LangKeys.SelectedEntitySettings),
        _ => CadUiText.Get(LangKeys.MultipleEntitySettings)
    };

    public CadPointD? DrawingAnchor => _dimensionAnchors.LastOrDefault()?.Point ?? _drawingState.PendingPolylinePoints.LastOrDefaultNullable() ??
        _drawingState.PendingPolygonPoints.LastOrDefaultNullable() ?? _drawingState.PendingSplinePoints.LastOrDefaultNullable() ??
        _drawingState.PendingEllipsePoints.LastOrDefaultNullable() ?? _drawingState.PendingCircleSecondPoint ??
        _drawingState.PendingArcStartPoint ?? _drawingState.PendingWorldPoint;

    public string CurrentStepPrompt => CreateCurrentStepPrompt() +
        (CanUndoCurrentDrawingStep ? " · " + CadUiText.Get("DrawingUndoStepHint") : "");

    private string CreateCurrentStepPrompt()
    {
        if (IsPastePreviewActive) return CadUiText.Get("PastePlacementPrompt");
        if (IsGripEditing) return CadUiText.Get("GripEditPrompt");
        if (IsBooleanTool) return BooleanPrompt;
        if (IsDimensionTool) return DimensionPrompt;
        if (IsCurveEditTool) return EditPrompt;
        if (CadCanvasToolMode == CadCanvasToolMode.Select) return CadUiText.Get(LangKeys.SelectPrompt);
        var detailed = DetailedDrawingStep();
        if (detailed is not null)
            return CadUiText.Get(CadCanvasToolMode.ToString()) + ": " + CadUiText.Get(detailed);
        var step = DrawingAnchor is null ? LangKeys.SpecifyFirstPoint : LangKeys.SpecifyNextPoint;
        if (CadCanvasToolMode is CadCanvasToolMode.CircleCenterRadius or CadCanvasToolMode.CircleCenterDiameter && DrawingAnchor is not null)
            step = LangKeys.SpecifyRadiusPoint;
        if (CanCompletePointSequence)
            step = LangKeys.SpecifyNextOrFinish;
        return CadUiText.Get(CadCanvasToolMode.ToString()) + ": " + CadUiText.Get(step);
    }

    private string? DetailedDrawingStep()
    {
        var count = _drawingState.PendingEllipsePoints.Count;
        if (CadCanvasToolMode is CadCanvasToolMode.EllipseCenter or CadCanvasToolMode.EllipseAxisEnd or CadCanvasToolMode.EllipseArc)
            return count switch
            {
                0 => CadCanvasToolMode == CadCanvasToolMode.EllipseCenter ? "PromptCenter" : "PromptAxisStart",
                1 => "PromptAxisEnd",
                2 => "PromptSecondAxis",
                3 => "PromptArcStart",
                _ => "PromptArcEnd"
            };
        if (CadCanvasToolMode == CadCanvasToolMode.ArcContinue) return "PromptArcEnd";
        if (CadCanvasToolMode is >= CadCanvasToolMode.ArcThreePoint and <= CadCanvasToolMode.ArcCenterStartEnd)
        {
            var centerFirst = CadCanvasToolMode == CadCanvasToolMode.ArcCenterStartEnd;
            if (_drawingState.PendingWorldPoint is null) return centerFirst ? "PromptCenter" : "PromptArcStart";
            if (_drawingState.PendingArcStartPoint is null) return CadCanvasToolMode switch
            {
                CadCanvasToolMode.ArcThreePoint => "PromptArcThrough",
                _ => centerFirst ? "PromptArcStart" : "PromptArcEnd"
            };
            return CadCanvasToolMode == CadCanvasToolMode.ArcStartEndRadius ? "PromptArcRadius" : "PromptArcEnd";
        }
        return null;
    }

    [ObservableProperty] public partial string StepInput { get; set; } = "";
    [ObservableProperty] public partial string StepInputError { get; private set; } = "";

    // The error appears in the status bar while focus stays on the canvas or command line,
    // so a screen reader only learns of it through an announcement.
    partial void OnStepInputErrorChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value)) _accessibilityAnnouncer.Announce(value, AccessibilityAnnouncementPriority.Assertive);
    }

    [RelayCommand]
    private void SubmitStepInput()
    {
        var input = StepInput.Trim();
        StepInputError = "";
        if (input.Length == 0)
        {
            if (!CompleteCurrentDrawing().Handled && string.IsNullOrEmpty(StepInputError))
                StepInputError = CadUiText.Get("DrawingCannotComplete");
            return;
        }
        var result = new CadCommandLineService().Execute(input, this);
        if (result.Success) StepInputError = "";
        else if (string.IsNullOrEmpty(StepInputError)) StepInputError = CadUiText.Get(LangKeys.InvalidStepInput);
        if (result.Success) StepInput = "";
        NotifyDrawingUx();
    }

    [RelayCommand] private void FinishStep() => CompleteCurrentDrawing();
    [RelayCommand] private void CancelStep() => Escape();
    [RelayCommand] private void CycleSnapCandidate() { _objectSnap.Cycle(); OnPropertyChanged(nameof(SnapCandidateDisplay)); RequestOverlayRender(); }

    private void SetSnapMode(CadObjectSnapModes mode, bool enabled) => SetSnapping(CadEditor.Document.ViewSettings.Snap with
    { Modes = enabled ? CadEditor.Document.ViewSettings.Snap.Modes | mode : CadEditor.Document.ViewSettings.Snap.Modes & ~mode });
    public void SetSnapping(CadSnapSettings settings)
    {
        if (!CanEditDocument || settings == CadEditor.Document.ViewSettings.Snap) return;
        CadEditor.DocumentCommands.Execute(new SetSnapSettingsCommand(settings));
        _objectSnap.Clear(); NotifyDrawingUx(); RequestOverlayRender();
    }
    internal void RefreshLocalizedText() => NotifyDrawingUx();

    private void NotifyDrawingUx()
    {
        OnPropertyChanged(nameof(CanUndoCurrentDrawingStep));
        OnPropertyChanged(nameof(CanCompletePointSequence));
        OnPropertyChanged(nameof(CanActivateDoubleClickObjectOrSpace));
        RefreshDynamicInput();
        RefreshDimensionContext();
        NotifyEditUx();
        foreach (var name in new[]
        {
            nameof(IsCurveEditTool),
            nameof(HasDistanceParameter),
            nameof(HasChamferParameter),
            nameof(HasRectArrayParameters),
            nameof(HasPolarArrayParameters),
            nameof(HasCornerParameters)
        }) OnPropertyChanged(name);
        foreach (var name in new[]
        {
            nameof(CurrentStepPrompt),
            nameof(CurrentToolNameDisplay),
            nameof(HasActiveDrawingTool),
            nameof(PropertyContext),
            nameof(CanEditDocument),
            nameof(IsGridSnapEnabled),
            nameof(IsObjectSnapEnabled),
            nameof(IsOrthoEnabled),
            nameof(IsPolarEnabled),
            nameof(PolarIncrementDegrees),
            nameof(IsPerpendicularSnapEnabled),
            nameof(IsTangentSnapEnabled),
            nameof(SnapCandidateDisplay),
            nameof(HasSnapCandidates)
        }) OnPropertyChanged(name);
        PublishCurrentStepPrompt();
    }
}

internal static class CadDrawingPointListExtensions
{
    public static CadPointD? LastOrDefaultNullable(this IReadOnlyList<CadPointD> points) => points.Count == 0 ? null : points[^1];
}
