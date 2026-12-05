using CommunityToolkit.Mvvm.ComponentModel;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.ViewModels.Localization;

namespace Direct2dCad.ViewModels.Toolboxes.EntityProperty;

public abstract class EntityPropertyViewModel : ObservableObject,
    IDrawingLayerPropertySectionViewModel,
    IStrokeStylePropertySectionViewModel
{
    private bool _isRefreshingLayerOptions;
    private bool _isRefreshingEntityName;
    private bool _isRefreshingStrokeStyle;
    private bool _isRefreshingColorSource;
    private bool _isDrawingLayerSelection;
    private bool _isPasteLayerSelection;
    private CadDocumentViewModel? _layerDocumentViewModel;
    private EntityId? _layerEntityId;
    public bool SupportsEntityLock => OrientationEntity is not null;

    /// <summary>False in a read-only drawing, and for an unlocked entity on a locked or frozen layer, which the lock command refuses.</summary>
    public bool CanChangeEntityLock =>
        OrientationEntity is { } entity && _layerDocumentViewModel is { } vm && CanChangeLock(vm.CadEditor.Document, entity);

    public bool IsLocked
    {
        get => OrientationEntity?.IsLocked ?? false;
        set
        {
            if (OrientationEntity is not { } entity || entity.IsLocked == value || _layerDocumentViewModel is not { } vm)
                return;
            var document = vm.CadEditor.Document;
            if (document.IsReadOnly)
                vm.ReportPropertyError(Direct2dCad.Lang.CadUiText.Get(Direct2dCad.Lang.LangKeys.CompatibilityReadOnly));
            else if (!CanChangeLock(document, entity))
                vm.ReportPropertyError(Direct2dCad.Lang.CadUiText.Get(Direct2dCad.Lang.LangKeys.LockOnLockedLayer));
            else
            {
                try
                {
                    vm.CadEditor.SetEntityLocked(entity.Id, value);
                }
                catch (InvalidOperationException ex)
                {
                    vm.ReportPropertyError(ex.Message);
                }
            }
            // The binding already shows the requested value; a refused change must show the model's again.
            OnPropertyChanged();
        }
    }

    private static bool CanChangeLock(CadDocument document, CadEntity entity) =>
        CadDocumentViewModel.CanChangeEntityLock(document, entity);

    public bool HasHatchFill => GetCurrentHatchFillStyle() is not null;
    public double HatchScale
    {
        get => GetCurrentHatchFillStyle()?.HatchScale ?? 1.0;
        set
        {
            if (!double.IsFinite(value) || value <= 0 || !IsEditable || _layerEntityId is not { } id || _layerDocumentViewModel is not { } vm)
                return;
            var current = GetCurrentHatchFillStyle();
            if (current is null || Math.Abs(current.HatchScale - value) <= 1e-9)
                return;
            FillStyleCatalog.ApplyHatchParameters(vm.CadEditor, [id], value, current.HatchAngle, vm.DrawingDefaults.StyleIds);
            OnPropertyChanged();
        }
    }
    public double HatchAngleDegrees
    {
        get => (GetCurrentHatchFillStyle()?.HatchAngle ?? 0.0) * 180.0 / Math.PI;
        set
        {
            if (!double.IsFinite(value) || !IsEditable || _layerEntityId is not { } id || _layerDocumentViewModel is not { } vm)
                return;
            var current = GetCurrentHatchFillStyle();
            var radians = value * Math.PI / 180.0;
            if (current is null || Math.Abs(current.HatchAngle - radians) <= 1e-9)
                return;
            FillStyleCatalog.ApplyHatchParameters(vm.CadEditor, [id], current.HatchScale, radians, vm.DrawingDefaults.StyleIds);
            OnPropertyChanged();
        }
    }

    private Direct2dCad.Db.Data.Styles.FillStyles.CadHatchFillStyle? GetCurrentHatchFillStyle()
    {
        if (OrientationEntity is not { } entity ||
            entity.GetFillStyleId() is not { } fillStyleId ||
            _layerDocumentViewModel is not { } vm ||
            !vm.CadEditor.Document.Styles.TryGetValue(fillStyleId, out var style))
        {
            return null;
        }
        return style as Direct2dCad.Db.Data.Styles.FillStyles.CadHatchFillStyle;
    }

    public bool SupportsGeometryOrientation => OrientationEntity is CadEllipse or CadEllipseArc or CadRectangle;
    private CadEntity? OrientationEntity =>
        _layerEntityId is { } id && _layerDocumentViewModel?.CadEditor.Document.TryGetEntity(id, out var entity) == true ? entity : null;
    public bool HasCurveMeasurement => OrientationEntity is Curve;
    public string CurveMeasurementDisplay { get; private set; } = "";
    public string CurveMeasurementDetail { get; private set; } = "";
    private void RefreshMeasurement()
    {
        if (OrientationEntity is Curve curve)
        {
            var result = CadCurveMeasurements.Measure(curve);
            CurveMeasurementDisplay =
                $"{Direct2dCad.Lang.CadUiText.Get("MeasurementLength")}: {(result.Approximate ? "≈ " : "")}{ToDisplayLength(result.Length):G10} {CadUnitConversion.GetSymbol(DocumentUnit)}";
            CurveMeasurementDetail = result.Approximate
                ? $"{Direct2dCad.Lang.CadUiText.Get("MeasurementError")}: {ToDisplayLength(result.LengthErrorEstimate):G4} {CadUnitConversion.GetSymbol(DocumentUnit)}"
                : "";
            if (result.ReachedBudget) CurveMeasurementDetail += " · " + Direct2dCad.Lang.CadUiText.Get("CalculationBudgetReached");
        }
        else { CurveMeasurementDisplay = ""; CurveMeasurementDetail = ""; }
        OnPropertyChanged(nameof(HasCurveMeasurement)); OnPropertyChanged(nameof(CurveMeasurementDisplay)); OnPropertyChanged(nameof(CurveMeasurementDetail));
    }
    public double GeometryRotationDegrees
    {
        get => SupportsGeometryOrientation ? Direct2dCad.Commands.SetEntityOrientationCommand.Rotation(OrientationEntity!) * 180 / Math.PI : 0;
        set
        {
            if (!double.IsFinite(value) || !SupportsGeometryOrientation || !IsEditable || Math.Abs(value - GeometryRotationDegrees) < 1e-9) return;
            _layerDocumentViewModel!.CadEditor.DocumentCommands.Execute(
                new Direct2dCad.Commands.SetEntityOrientationCommand(_layerEntityId!.Value, value * Math.PI / 180));
            OnPropertyChanged();
        }
    }
    private EntityLayerOption? _selectedLayerOption;
    private StrokeCapOption? _selectedStartCapOption;
    private StrokeCapOption? _selectedEndCapOption;
    private StrokeCapOption? _selectedDashCapOption;
    private StrokeDashStyleOption? _selectedDashStyleOption;
    private StrokeLineJoinOption? _selectedLineJoinOption;
    private string _entityName = string.Empty;
    private EntityColorSourceOption? _selectedColorSourceOption;
    private bool _supportsStartEndCaps;
    private bool _supportsLineJoin;

    public bool IsEditable { get; private set; } = true;

    protected virtual CadStrokeStyle DrawingStrokeStyle
    {
        get => CadStrokeStyle.Default;
        set { }
    }

    protected virtual bool DrawingSupportsStartEndCaps => false;
    protected virtual bool DrawingSupportsLineJoin => false;

    protected void RefreshDrawingStrokeStyle()
    {
        SupportsStartEndCaps = DrawingSupportsStartEndCaps;
        SupportsLineJoin = DrawingSupportsLineJoin;
        RefreshStrokeStyle(DrawingStrokeStyle);
    }

    protected double ToDisplayLength(double millimeters) =>
        CadUnitConversion.FromMillimeters(millimeters, DocumentUnit);

    protected double ToModelLength(double value) =>
        CadUnitConversion.ToMillimeters(value, DocumentUnit);

    protected CadPointD ToDisplayPoint(CadPointD point) =>
        new(ToDisplayLength(point.X), ToDisplayLength(point.Y));

    protected CadPointD ToModelPoint(CadPointD point) =>
        new(ToModelLength(point.X), ToModelLength(point.Y));

    protected CadUnit DocumentUnit =>
        _layerDocumentViewModel?.CadEditor.Document.DocumentSettings.Unit ?? CadUnit.Millimeter;

    public double MinimumPositiveLength => ToDisplayLength(0.001);
    public bool SupportsStartEndCaps
    {
        get => _supportsStartEndCaps;
        private set => SetProperty(ref _supportsStartEndCaps, value);
    }

    public bool SupportsLineJoin
    {
        get => _supportsLineJoin;
        private set => SetProperty(ref _supportsLineJoin, value);
    }

    public IReadOnlyList<EntityLayerOption> LayerOptions { get; private set; } = [];
    public IReadOnlyList<EntityColorSourceOption> ColorSourceOptions { get; private set; } = [];
    public bool SupportsColorSourceSelection { get; private set; }
    public bool IsExplicitColorSource =>
        SelectedColorSourceOption?.Value == CadColorSource.Explicit;
    public IReadOnlyList<StrokeCapOption> StrokeCapOptions { get; private set; } = CreateStrokeCapOptions();
    public IReadOnlyList<StrokeDashStyleOption> StrokeDashStyleOptions { get; private set; } = CreateStrokeDashStyleOptions();
    public IReadOnlyList<StrokeLineJoinOption> StrokeLineJoinOptions { get; private set; } = CreateStrokeLineJoinOptions();

    private static StrokeCapOption[] CreateStrokeCapOptions() =>
        Enum.GetValues<CadStrokeCap>().Select(value => new StrokeCapOption(value, CadOptionText.Get(value))).ToArray();
    private static StrokeDashStyleOption[] CreateStrokeDashStyleOptions() =>
        Enum.GetValues<CadStrokeDashStyle>().Select(value => new StrokeDashStyleOption(value, CadOptionText.Get(value))).ToArray();
    private static StrokeLineJoinOption[] CreateStrokeLineJoinOptions() =>
        Enum.GetValues<CadStrokeLineJoin>().Select(value => new StrokeLineJoinOption(value, CadOptionText.Get(value))).ToArray();

    protected EntityPropertyViewModel() => Direct2dCad.Lang.CadUiText.Track(this, static model => model.OnLanguageChanged());

    /// <summary>Renames the options in the new UI language and keeps every selection.</summary>
    protected virtual void OnLanguageChanged()
    {
        var startCap = SelectedStartCapOption?.Value; var endCap = SelectedEndCapOption?.Value; var dashCap = SelectedDashCapOption?.Value;
        var dashStyle = SelectedDashStyleOption?.Value; var lineJoin = SelectedLineJoinOption?.Value;
        _isRefreshingStrokeStyle = true;
        try
        {
            StrokeCapOptions = CreateStrokeCapOptions();
            StrokeDashStyleOptions = CreateStrokeDashStyleOptions();
            StrokeLineJoinOptions = CreateStrokeLineJoinOptions();
            OnPropertyChanged(nameof(StrokeCapOptions));
            OnPropertyChanged(nameof(StrokeDashStyleOptions));
            OnPropertyChanged(nameof(StrokeLineJoinOptions));
            SelectedStartCapOption = startCap is { } a ? FindStrokeCapOption(a) : null;
            SelectedEndCapOption = endCap is { } b ? FindStrokeCapOption(b) : null;
            SelectedDashCapOption = dashCap is { } c ? FindStrokeCapOption(c) : null;
            SelectedDashStyleOption = dashStyle is { } d ? FindDashStyleOption(d) : null;
            SelectedLineJoinOption = lineJoin is { } e ? FindLineJoinOption(e) : null;
        }
        finally
        {
            _isRefreshingStrokeStyle = false;
        }
        if (SupportsColorSourceSelection && _layerDocumentViewModel is { } document && OrientationEntity is { } entity)
            RefreshColorSourceOptions(document, entity);
        RefreshMeasurement();
    }

    public string EntityName
    {
        get => _entityName;
        set
        {
            if (SetProperty(ref _entityName, value ?? string.Empty))
                OnEntityNameChanged(_entityName);
        }
    }

    public EntityLayerOption? SelectedLayerOption
    {
        get => _selectedLayerOption;
        set
        {
            if (SetProperty(ref _selectedLayerOption, value))
                OnSelectedLayerOptionChanged(value);
        }
    }

    public EntityColorSourceOption? SelectedColorSourceOption
    {
        get => _selectedColorSourceOption;
        set
        {
            if (!SetProperty(ref _selectedColorSourceOption, value))
                return;

            OnPropertyChanged(nameof(IsExplicitColorSource));
            if (this is IStrokeAppearancePropertySectionViewModel)
                OnPropertyChanged(nameof(IStrokeAppearancePropertySectionViewModel.ColorControlsEnabled));
            if (_isRefreshingColorSource ||
                value is null ||
                _layerDocumentViewModel is not { } documentViewModel ||
                _layerEntityId is not { } entityId ||
                !documentViewModel.CadEditor.Document.TryGetEntity(entityId, out var entity) ||
                entity is null ||
                entity.ColorSource == value.Value)
            {
                return;
            }

            documentViewModel.CadEditor.SetEntityColorSource(entityId, value.Value);
        }
    }

    public StrokeCapOption? SelectedStartCapOption
    {
        get => _selectedStartCapOption;
        set
        {
            if (SetProperty(ref _selectedStartCapOption, value))
                CommitStrokeStyleChange();
        }
    }

    public StrokeCapOption? SelectedEndCapOption
    {
        get => _selectedEndCapOption;
        set
        {
            if (SetProperty(ref _selectedEndCapOption, value))
                CommitStrokeStyleChange();
        }
    }

    public StrokeCapOption? SelectedDashCapOption
    {
        get => _selectedDashCapOption;
        set
        {
            if (SetProperty(ref _selectedDashCapOption, value))
                CommitStrokeStyleChange();
        }
    }

    public StrokeDashStyleOption? SelectedDashStyleOption
    {
        get => _selectedDashStyleOption;
        set
        {
            if (SetProperty(ref _selectedDashStyleOption, value))
                CommitStrokeStyleChange();
        }
    }

    public StrokeLineJoinOption? SelectedLineJoinOption
    {
        get => _selectedLineJoinOption;
        set
        {
            if (SetProperty(ref _selectedLineJoinOption, value))
                CommitStrokeStyleChange();
        }
    }

    protected void RefreshLayerOptions(CadDocumentViewModel documentViewModel, CadEntity entity)
    {
        ArgumentNullException.ThrowIfNull(documentViewModel);
        ArgumentNullException.ThrowIfNull(entity);

        _layerDocumentViewModel = documentViewModel;
        _layerEntityId = entity.Id;
        RefreshMeasurement();
        OnPropertyChanged(nameof(SupportsEntityLock));
        OnPropertyChanged(nameof(IsLocked));
        OnPropertyChanged(nameof(CanChangeEntityLock));
        OnPropertyChanged(nameof(HasHatchFill));
        OnPropertyChanged(nameof(HatchScale));
        OnPropertyChanged(nameof(HatchAngleDegrees));
        OnPropertyChanged(nameof(SupportsGeometryOrientation));
        OnPropertyChanged(nameof(GeometryRotationDegrees));
        _isDrawingLayerSelection = false;
        _isPasteLayerSelection = false;
        IsEditable = CadEntityAccessPolicy.IsEditable(documentViewModel.CadEditor.Document, entity);
        OnPropertyChanged(nameof(IsEditable));
        RefreshEntityName(entity.Name);
        RefreshStrokeStyleCapabilities(entity);
        RefreshStrokeStyle(entity.StrokeStyle);
        RefreshColorSourceOptions(documentViewModel, entity);
        OnPropertyChanged(nameof(MinimumPositiveLength));

        RefreshLayerOptionsCore(documentViewModel, entity.LayerId);
    }

    protected void RefreshDrawingLayerOptions(CadDocumentViewModel documentViewModel)
    {
        ArgumentNullException.ThrowIfNull(documentViewModel);

        _layerDocumentViewModel = documentViewModel;
        _layerEntityId = null;
        RefreshMeasurement();
        _isDrawingLayerSelection = true;
        _isPasteLayerSelection = false;
        ClearColorSourceSelection();
        RefreshEntityName(documentViewModel.DrawingDefaults.EntityName);
        RefreshDrawingStrokeStyle();
        OnPropertyChanged(nameof(MinimumPositiveLength));

        RefreshLayerOptionsCore(documentViewModel, documentViewModel.DrawingLayerId);
    }

    protected void RefreshPasteLayerOptions(CadDocumentViewModel documentViewModel)
    {
        ArgumentNullException.ThrowIfNull(documentViewModel);

        _layerDocumentViewModel = documentViewModel;
        _layerEntityId = null;
        _isDrawingLayerSelection = false;
        _isPasteLayerSelection = true;
        ClearColorSourceSelection();

        OnPropertyChanged(nameof(MinimumPositiveLength));
        RefreshLayerOptionsCore(documentViewModel, documentViewModel.PasteTargetLayerId);
    }

    private void RefreshColorSourceOptions(
        CadDocumentViewModel documentViewModel,
        CadEntity entity)
    {
        var document = documentViewModel.CadEditor.Document;
        var supportsByBlock =
            document.TryGetBlock(entity.OwnerBlockId, out var ownerBlock) &&
            ownerBlock is { IsSystem: false };
        var options = new List<EntityColorSourceOption>
        {
            new EntityColorSourceOption(
                CadColorSource.ByLayer,
                Direct2dCad.Lang.CadUiText.Get(Direct2dCad.Lang.LangKeys.ByLayer)),
            new EntityColorSourceOption(
                CadColorSource.Explicit,
                Direct2dCad.Lang.CadUiText.Get(Direct2dCad.Lang.LangKeys.Explicit))
        };
        if (supportsByBlock || entity.ColorSource == CadColorSource.ByBlock)
        {
            options.Add(new EntityColorSourceOption(
                CadColorSource.ByBlock,
                Direct2dCad.Lang.CadUiText.Get(Direct2dCad.Lang.LangKeys.ByBlock)));
        }

        _isRefreshingColorSource = true;
        try
        {
            // Keep option identities stable during command-driven refresh. Replacing
            // ItemsSource can synchronously write an old/default UI selection back.
            // Guard the collection notification as well as the selected value.
            if (!ColorSourceOptions.SequenceEqual(options))
            {
                ColorSourceOptions = options;
                OnPropertyChanged(nameof(ColorSourceOptions));
            }
            if (!SupportsColorSourceSelection)
            {
                SupportsColorSourceSelection = true;
                OnPropertyChanged(nameof(SupportsColorSourceSelection));
                if (this is IStrokeAppearancePropertySectionViewModel)
                    OnPropertyChanged(nameof(IStrokeAppearancePropertySectionViewModel.ColorControlsEnabled));
            }
            SelectedColorSourceOption = ColorSourceOptions.First(option =>
                option.Value == entity.ColorSource);
        }
        finally
        {
            _isRefreshingColorSource = false;
        }
    }

    private void ClearColorSourceSelection()
    {
        SupportsColorSourceSelection = false;
        ColorSourceOptions = [];
        _isRefreshingColorSource = true;
        try
        {
            SelectedColorSourceOption = null;
        }
        finally
        {
            _isRefreshingColorSource = false;
        }

        OnPropertyChanged(nameof(ColorSourceOptions));
        OnPropertyChanged(nameof(SupportsColorSourceSelection));
        if (this is IStrokeAppearancePropertySectionViewModel)
            OnPropertyChanged(nameof(IStrokeAppearancePropertySectionViewModel.ColorControlsEnabled));
    }

    private void RefreshLayerOptionsCore(CadDocumentViewModel documentViewModel, LayerId selectedLayerId)
    {
        var document = documentViewModel.CadEditor.Document;
        LayerOptions = document.Layers.Values
            .Where(layer => layer.Id.Equals(selectedLayerId) ||
                            CadEntityAccessPolicy.CanAddToLayer(document, layer.Id))
            .OrderBy(layer => document.DocumentSettings.LayerDrawingPriority.GetPriority(layer.Id))
            .ThenBy(layer => layer.Id.Value)
            .Select(layer => new EntityLayerOption(layer.Id, layer.Name, layer.Color))
            .ToArray();
        OnPropertyChanged(nameof(LayerOptions));

        _isRefreshingLayerOptions = true;
        try
        {
            SelectedLayerOption =
                LayerOptions.FirstOrDefault(option => option.LayerId.Equals(selectedLayerId)) ??
                LayerOptions.FirstOrDefault();
        }
        finally
        {
            _isRefreshingLayerOptions = false;
        }
    }

    protected static CadColor ResolveStrokeColor(
        CadDocument document,
        CadEntity entity,
        StyleId? graphicStyleId)
    {
        var layer = document.GetLayer(entity.LayerId);
        return entity.ColorSource == CadColorSource.Explicit
            ? ResolveGraphicStrokeColor(document, graphicStyleId ?? layer.DefaultGraphicStyleId) ??
              ResolveLayerStrokeColor(document, layer)
            : ResolveLayerStrokeColor(document, layer);
    }

    protected static CadLineWeight ResolveEntityLineWeight(
        CadDocument document,
        CadEntity entity,
        StyleId? graphicStyleId)
    {
        if (entity.LineWeight is { IsByLayer: false } explicitWeight)
            return NormalizeLineWeight(explicitWeight);

        var layer = document.GetLayer(entity.LayerId);
        var styleWeight = ResolveGraphicLineWeight(document, graphicStyleId ?? layer.DefaultGraphicStyleId);
        return styleWeight is { IsByLayer: false }
            ? NormalizeLineWeight(styleWeight.Value)
            : CadLineWeight.Default;
    }

    protected static CadColor ResolveLayerStrokeColor(CadDocument document, CadLayer layer)
    {
        return ResolveGraphicStrokeColor(document, layer.DefaultGraphicStyleId) ?? layer.Color;
    }

    private static CadColor? ResolveGraphicStrokeColor(CadDocument document, StyleId? styleId)
    {
        return styleId is { } graphicStyleId &&
               document.TryGetStyle(graphicStyleId, out var style) &&
               style is CadGraphicStyle graphic
            ? graphic.StrokeColor
            : null;
    }

    private static CadLineWeight? ResolveGraphicLineWeight(CadDocument document, StyleId? styleId)
    {
        return styleId is { } graphicStyleId &&
               document.TryGetStyle(graphicStyleId, out var style) &&
               style is CadGraphicStyle graphic
            ? graphic.LineWeight
            : null;
    }

    private static CadLineWeight NormalizeLineWeight(CadLineWeight lineWeight)
    {
        return lineWeight.IsByLayer || lineWeight.Value <= 0
            ? CadLineWeight.Default
            : lineWeight;
    }

    private void OnSelectedLayerOptionChanged(EntityLayerOption? option)
    {
        if (_isRefreshingLayerOptions ||
            option is null ||
            _layerDocumentViewModel is not { } documentViewModel ||
            (!_isDrawingLayerSelection && !_isPasteLayerSelection && _layerEntityId is null))
        {
            return;
        }

        if (_isDrawingLayerSelection)
        {
            if (!documentViewModel.DrawingLayerId.Equals(option.LayerId))
                documentViewModel.DrawingLayerId = option.LayerId;

            return;
        }

        if (_isPasteLayerSelection)
        {
            documentViewModel.PasteTargetLayerId = option.LayerId;
            return;
        }

        if (_layerEntityId is not { } entityId ||
            !documentViewModel.CadEditor.Document.TryGetEntity(entityId, out var entity) ||
            entity is null ||
            entity.IsErased ||
            entity.LayerId.Equals(option.LayerId))
        {
            return;
        }

        documentViewModel.CadEditor.ChangeEntityLayer(entityId, option.LayerId);
    }

    private void RefreshEntityName(string name)
    {
        _isRefreshingEntityName = true;
        try
        {
            EntityName = name;
        }
        finally
        {
            _isRefreshingEntityName = false;
        }
    }

    private void OnEntityNameChanged(string value)
    {
        if (_isRefreshingEntityName ||
            _layerDocumentViewModel is not { } documentViewModel)
        {
            return;
        }

        var normalizedName = value ?? string.Empty;
        if (_isDrawingLayerSelection)
        {
            if (!string.Equals(documentViewModel.DrawingDefaults.EntityName, normalizedName, StringComparison.Ordinal))
                documentViewModel.DrawingDefaults.EntityName = normalizedName;
            return;
        }

        if (
            _layerEntityId is not { } entityId ||
            !documentViewModel.CadEditor.Document.TryGetEntity(entityId, out var entity) ||
            entity is null ||
            entity.IsErased)
        {
            return;
        }

        if (string.Equals(entity.Name, normalizedName, StringComparison.Ordinal))
            return;

        documentViewModel.CadEditor.RenameEntity(entityId, normalizedName);
    }

    private void RefreshStrokeStyle(CadStrokeStyle strokeStyle)
    {
        _isRefreshingStrokeStyle = true;
        try
        {
            SelectedStartCapOption = FindStrokeCapOption(strokeStyle.StartCap);
            SelectedEndCapOption = FindStrokeCapOption(strokeStyle.EndCap);
            SelectedDashCapOption = FindStrokeCapOption(strokeStyle.DashCap);
            SelectedDashStyleOption = FindDashStyleOption(strokeStyle.DashStyle);
            SelectedLineJoinOption = FindLineJoinOption(strokeStyle.LineJoin);
        }
        finally
        {
            _isRefreshingStrokeStyle = false;
        }
    }

    private void RefreshStrokeStyleCapabilities(CadEntity entity)
    {
        SupportsStartEndCaps = entity switch
        {
            CadLine => true,
            CadArc arc => !arc.IsFullCircle,
            CadEllipseArc => true,
            CadPolyline polyline => !polyline.Closed,
            CadSpline spline => !spline.Closed,
            CadCompositePath path => !path.Closed,
            _ => false
        };
        SupportsLineJoin = entity is CadRectangle or CadPolyline or CadSpline or CadCompositePath or CadRegion;
    }

    private void CommitStrokeStyleChange()
    {
        if (_isRefreshingStrokeStyle ||
            SelectedStartCapOption is null ||
            SelectedEndCapOption is null ||
            SelectedDashCapOption is null ||
            SelectedDashStyleOption is null ||
            SelectedLineJoinOption is null)
            return;

        var strokeStyle = new CadStrokeStyle(
            SelectedStartCapOption.Value,
            SelectedEndCapOption.Value,
            SelectedDashCapOption.Value,
            SelectedDashStyleOption.Value,
            SelectedLineJoinOption.Value);

        if (_isDrawingLayerSelection)
        {
            DrawingStrokeStyle = strokeStyle;
            return;
        }

        if (_layerDocumentViewModel is not { } documentViewModel ||
            _layerEntityId is not { } entityId ||
            !documentViewModel.CadEditor.Document.TryGetEntity(entityId, out var entity) ||
            entity is null ||
            entity.IsErased)
        {
            return;
        }

        if (entity.StrokeStyle == strokeStyle)
            return;

        documentViewModel.CadEditor.SetEntityStrokeStyle(entityId, strokeStyle);
    }

    private StrokeCapOption FindStrokeCapOption(CadStrokeCap value)
    {
        return StrokeCapOptions.FirstOrDefault(option => option.Value == value) ??
               StrokeCapOptions.First(option => option.Value == CadStrokeStyle.Default.StartCap);
    }

    private StrokeDashStyleOption FindDashStyleOption(CadStrokeDashStyle value)
    {
        return StrokeDashStyleOptions.FirstOrDefault(option => option.Value == value) ??
               StrokeDashStyleOptions.First(option => option.Value == CadStrokeStyle.Default.DashStyle);
    }

    private StrokeLineJoinOption FindLineJoinOption(CadStrokeLineJoin value)
    {
        return StrokeLineJoinOptions.FirstOrDefault(option => option.Value == value) ??
               StrokeLineJoinOptions.First(option => option.Value == CadStrokeStyle.Default.LineJoin);
    }
}

public sealed record EntityLayerOption(LayerId LayerId, string Name, CadColor Color)
{
    public string LayerIdText => LayerId.Value.ToString();
}

public sealed record StrokeCapOption(CadStrokeCap Value, string Name);

public sealed record StrokeDashStyleOption(CadStrokeDashStyle Value, string Name);

public sealed record StrokeLineJoinOption(CadStrokeLineJoin Value, string Name);
