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
    public bool IsEndpointSnapEnabled
    {
        get => (CadEditor.Document.ViewSettings.Snap.Modes & CadObjectSnapModes.Endpoint) != 0;
        set => SetSnapMode(CadObjectSnapModes.Endpoint, value);
    }
    public bool IsMidpointSnapEnabled
    {
        get => (CadEditor.Document.ViewSettings.Snap.Modes & CadObjectSnapModes.Midpoint) != 0;
        set => SetSnapMode(CadObjectSnapModes.Midpoint, value);
    }
    public bool IsCenterSnapEnabled
    {
        get => (CadEditor.Document.ViewSettings.Snap.Modes & CadObjectSnapModes.Center) != 0;
        set => SetSnapMode(CadObjectSnapModes.Center, value);
    }
    public bool IsIntersectionSnapEnabled
    {
        get => (CadEditor.Document.ViewSettings.Snap.Modes & CadObjectSnapModes.Intersection) != 0;
        set => SetSnapMode(CadObjectSnapModes.Intersection, value);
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
    public bool IsQuadrantSnapEnabled
    {
        get => (CadEditor.Document.ViewSettings.Snap.Modes & CadObjectSnapModes.Quadrant) != 0;
        set => SetSnapMode(CadObjectSnapModes.Quadrant, value);
    }
    public bool IsNearestSnapEnabled
    {
        get => (CadEditor.Document.ViewSettings.Snap.Modes & CadObjectSnapModes.Nearest) != 0;
        set => SetSnapMode(CadObjectSnapModes.Nearest, value);
    }
    public double ObjectSnapTolerance
    {
        get => CadEditor.Document.ViewSettings.Snap.ScreenTolerance;
        set
        {
            if (double.IsFinite(value) && value is >= 2 and <= 30)
                SetSnapping(CadEditor.Document.ViewSettings.Snap with { ScreenTolerance = value });
        }
    }
    public string SnapCandidateDisplay => _objectSnap.Current is { } candidate ? CadUiText.Get("Snap" + candidate.Kind) : "";
    public bool HasSnapCandidates => _objectSnap.Candidates.Count > 1;
    public string SnapCandidateStatusText
    {
        get
        {
            var label = SnapCandidateDisplay;
            if (string.IsNullOrEmpty(label))
                return string.Empty;
            if (!HasSnapCandidates)
                return label;
            var gesture = Services.Input.CadShortcuts.GetDisplayGesture("dynamic.NextSnapCandidate");
            return string.IsNullOrEmpty(gesture) ? label : $"{label} ({gesture})";
        }
    }
    public bool HasActiveDrawingTool => CadCanvasToolMode != CadCanvasToolMode.Select;
    public bool CanFinishCurrentStep => CanCompletePointSequence || CanAdvanceEdit || CanAdvanceTransform || CanFinishMeasure;
    public string CurrentToolNameDisplay => CadUiText.Get(IsGripEditing ? "GripEdit" : CadCanvasToolMode.ToString());
    public bool CanEditDocument => !CadEditor.Document.IsReadOnly;
    public string PropertyContext => CadEditor.Selection.EntityIds.Count switch
    {
        0 => CadUiText.Get(LangKeys.NewDrawingSettings),
        1 => CadUiText.Get(LangKeys.SelectedEntitySettings),
        _ => CadUiText.Get(LangKeys.MultipleEntitySettings)
    };

    public CadPointD? DrawingAnchor => _measurePoints.LastOrDefaultNullable() ?? _transformBasePoint ??
        _dimensionAnchors.LastOrDefault()?.Point ?? _drawingState.PendingPolylinePoints.LastOrDefaultNullable() ??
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
        if (IsTransformTool) return TransformPrompt;
        if (IsMeasureTool) return MeasurePrompt;
        if (IsMatchPropertiesTool) return MatchPropertiesPrompt;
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
    [RelayCommand] private void CycleSnapCandidate() { _objectSnap.Cycle(); OnPropertyChanged(nameof(SnapCandidateDisplay)); OnPropertyChanged(nameof(SnapCandidateStatusText)); RequestOverlayRender(); }

    private void SetSnapMode(CadObjectSnapModes mode, bool enabled) => SetSnapping(CadEditor.Document.ViewSettings.Snap with
    { Modes = enabled ? CadEditor.Document.ViewSettings.Snap.Modes | mode : CadEditor.Document.ViewSettings.Snap.Modes & ~mode });
    public void SetSnapping(CadSnapSettings settings)
    {
        if (!CanEditDocument || settings == CadEditor.Document.ViewSettings.Snap) return;
        CadEditor.DocumentCommands.Execute(new SetSnapSettingsCommand(settings));
        _objectSnap.Clear(); NotifyDrawingUx(); RequestOverlayRender();
    }
    internal void RefreshLocalizedText() => NotifyDrawingUx();

    private static readonly string[] DrawingUxEditPropertyNames =
    [
        nameof(IsCurveEditTool),
        nameof(IsTransformTool),
        nameof(IsMeasureTool),
        nameof(IsMatchPropertiesTool),
        nameof(CanExplodeSelection),
        nameof(HasLockedSelectedEntities),
        nameof(HasEditHudSurface),
        nameof(HasEditSelection),
        nameof(HasMirrorParameters),
        nameof(MeasureSummaryText),
        nameof(HasMeasureSummary),
        nameof(HasDistanceParameter),
        nameof(HasChamferParameter),
        nameof(HasRectArrayParameters),
        nameof(HasPolarArrayParameters),
        nameof(HasCornerParameters)
    ];

    private static readonly string[] DrawingUxPromptPropertyNames =
    [
        nameof(CurrentStepPrompt),
        nameof(CurrentToolNameDisplay),
        nameof(HasActiveDrawingTool),
        nameof(PropertyContext),
        nameof(CanEditDocument),
        nameof(SnapCandidateDisplay),
        nameof(HasSnapCandidates),
        nameof(SnapCandidateStatusText)
    ];

    private static readonly string[] DrawingUxSnapSettingPropertyNames =
    [
        nameof(IsGridSnapEnabled),
        nameof(IsObjectSnapEnabled),
        nameof(IsOrthoEnabled),
        nameof(IsPolarEnabled),
        nameof(PolarIncrementDegrees),
        nameof(IsEndpointSnapEnabled),
        nameof(IsMidpointSnapEnabled),
        nameof(IsCenterSnapEnabled),
        nameof(IsIntersectionSnapEnabled),
        nameof(IsPerpendicularSnapEnabled),
        nameof(IsTangentSnapEnabled),
        nameof(IsQuadrantSnapEnabled),
        nameof(IsNearestSnapEnabled),
        nameof(ObjectSnapTolerance)
    ];

    private void NotifyDrawingUx(bool includeSnapSettings = true)
    {
        OnPropertyChanged(nameof(CanUndoCurrentDrawingStep));
        OnPropertyChanged(nameof(CanCompletePointSequence));
        OnPropertyChanged(nameof(CanFinishCurrentStep));
        OnPropertyChanged(nameof(CanActivateDoubleClickObjectOrSpace));
        RefreshDynamicInput();
        RefreshDimensionContext();
        NotifyEditUx();
        UnlockSelectedEntitiesCommand.NotifyCanExecuteChanged();
        foreach (var name in DrawingUxEditPropertyNames)
            OnPropertyChanged(name);
        foreach (var name in DrawingUxPromptPropertyNames)
            OnPropertyChanged(name);
        if (includeSnapSettings)
        {
            foreach (var name in DrawingUxSnapSettingPropertyNames)
                OnPropertyChanged(name);
        }
        PublishCurrentStepPrompt();
    }
}

internal static class CadDrawingPointListExtensions
{
    public static CadPointD? LastOrDefaultNullable(this IReadOnlyList<CadPointD> points) => points.Count == 0 ? null : points[^1];
}
