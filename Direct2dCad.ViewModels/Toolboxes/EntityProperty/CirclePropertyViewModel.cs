using CommunityToolkit.Mvvm.ComponentModel;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.ViewModels.Toolboxes.EntityProperty;

public partial class CirclePropertyViewModel : EntityPropertyViewModel,
    IEntityHeaderPropertySectionViewModel,
    IEntitySettingsPropertySectionViewModel,
    IFillPropertySectionViewModel,
    IStrokeAppearancePropertySectionViewModel
{
    private const double Epsilon = 1e-9;
    private readonly CadDocumentViewModel _documentViewModel;
    private bool _isRefreshing;

    public CirclePropertyViewModel(CadDocumentViewModel documentViewModel, EntityId entityId)
    {
        _documentViewModel = documentViewModel ?? throw new ArgumentNullException(nameof(documentViewModel));
        EntityId = entityId;
        RefreshFromEntity();
    }

    public EntityId EntityId { get; }
    public string EntityIdText => EntityId.ToString();
    public IReadOnlyList<FillStyleOption> FillStyleOptions { get; private set; } = [];
    public double Diameter => Radius * 2.0;

    [ObservableProperty]
    public partial double CenterX { get; set; }

    [ObservableProperty]
    public partial double CenterY { get; set; }

    [ObservableProperty]
    public partial double Radius { get; set; }

    [ObservableProperty]
    public partial FillStyleOption? SelectedFillStyleOption { get; set; }

    [ObservableProperty]
    public partial CadColor FillColor { get; set; }

    [ObservableProperty]
    public partial CadColor StrokeColor { get; set; }

    [ObservableProperty]
    public partial bool UseByLayerColor { get; set; }

    [ObservableProperty]
    public partial bool UseByLayerLineWeight { get; set; }

    [ObservableProperty]
    public partial double LineWeight { get; set; }

    [ObservableProperty]
    public partial int ZIndex { get; set; }

    [ObservableProperty]
    public partial bool IsVisible { get; set; }

    public bool ColorControlsEnabled => SupportsColorSourceSelection ? IsExplicitColorSource : !UseByLayerColor;

    public bool FillColorControlsEnabled => SupportsFillColor(SelectedFillStyleOption);

    public bool FillControlsEnabled => true;

    public bool LineWeightControlsEnabled => !UseByLayerLineWeight;

    public void RefreshFromEntity()
    {
        if (!TryGetCircle(out var circle))
            return;

        _isRefreshing = true;
        try
        {
            RefreshLayerOptions(_documentViewModel, circle);
            var displayCenter = ToDisplayPoint(circle.Center);
            CenterX = displayCenter.X;
            CenterY = displayCenter.Y;
            Radius = ToDisplayLength(circle.Radius);
            RefreshFillStyleOptions(circle.FillStyleId);
            FillColor = ResolveFillColor(_documentViewModel.CadEditor.Document, circle.FillStyleId);
            StrokeColor = ResolveStrokeColor(circle);
            UseByLayerColor = circle.UseLayerColor;
            UseByLayerLineWeight = circle.UseLayerLineWeight;
            LineWeight = ResolveLineWeight(circle).Value;
            ZIndex = circle.ZIndex;
            IsVisible = circle.IsVisible;
        }
        finally
        {
            _isRefreshing = false;
        }

        OnPropertyChanged(nameof(Diameter));
    }

    partial void OnCenterXChanged(double value) => CommitGeometry();

    partial void OnCenterYChanged(double value) => CommitGeometry();

    partial void OnRadiusChanged(double value)
    {
        OnPropertyChanged(nameof(Diameter));
        CommitGeometry();
    }

    partial void OnSelectedFillStyleOptionChanged(FillStyleOption? value)
    {
        OnPropertyChanged(nameof(FillColorControlsEnabled));

        if (_isRefreshing || value is null || !TryGetCircle(out var circle))
            return;

        CirclePropertyViewModel.ApplyFillStyle(_documentViewModel, EntityId, value, FillColor);
    }

    partial void OnFillColorChanged(CadColor value)
    {
        if (_isRefreshing || !SupportsFillColor(SelectedFillStyleOption) || !TryGetCircle(out var circle))
            return;

        CirclePropertyViewModel.ApplyFillStyle(_documentViewModel, EntityId, SelectedFillStyleOption, value);
    }

    partial void OnStrokeColorChanged(CadColor value)
    {
        if (_isRefreshing || UseByLayerColor || !TryGetCircle(out var circle) || ResolveStrokeColor(circle) == value)
            return;

        _documentViewModel.CadEditor.SetEntityColor(EntityId, value);
    }

    partial void OnUseByLayerColorChanged(bool value)
    {
        OnPropertyChanged(nameof(ColorControlsEnabled));

        if (_isRefreshing || !TryGetCircle(out _))
            return;

        _documentViewModel.CadEditor.SetEntityUseLayerColor(EntityId, value);
        RefreshFromEntity();
    }

    partial void OnUseByLayerLineWeightChanged(bool value)
    {
        OnPropertyChanged(nameof(LineWeightControlsEnabled));

        if (_isRefreshing || !TryGetCircle(out _))
            return;

        _documentViewModel.CadEditor.SetEntityLineWeight(
            EntityId,
            value ? CadLineWeight.ByLayer : new CadLineWeight(ResolveLineWeightValue(LineWeight)));
    }

    partial void OnLineWeightChanged(double value)
    {
        if (_isRefreshing || UseByLayerLineWeight || !TryGetCircle(out _))
            return;

        if (!IsFinitePositive(value))
        {
            RefreshFromEntity();
            return;
        }

        _documentViewModel.CadEditor.SetEntityLineWeight(EntityId, new CadLineWeight(value));
    }

    partial void OnZIndexChanged(int value)
    {
        if (_isRefreshing || !TryGetCircle(out var circle) || circle.ZIndex == value)
            return;

        _documentViewModel.CadEditor.SetEntityZIndex(EntityId, value);
    }

    partial void OnIsVisibleChanged(bool value)
    {
        if (_isRefreshing || !TryGetCircle(out var circle) || circle.IsVisible == value)
            return;

        _documentViewModel.CadEditor.SetEntityVisibility(EntityId, value);
    }

    private void CommitGeometry()
    {
        if (_isRefreshing || !TryGetCircle(out var circle))
            return;

        if (!TryCreateGeometry(out var center, out var radius))
        {
            RefreshFromEntity();
            return;
        }

        if (center.DistanceSquaredTo(circle.Center) <= Epsilon &&
            Math.Abs(radius - circle.Radius) <= Epsilon)
        {
            return;
        }

        _documentViewModel.CadEditor.SetCircleGeometry(EntityId, center, radius);
    }

    private bool TryCreateGeometry(out CadPointD center, out double radius)
    {
        center = ToModelPoint(new CadPointD(CenterX, CenterY));
        radius = ToModelLength(Radius);

        return IsFinite(CenterX) &&
               IsFinite(CenterY) &&
               IsFinitePositive(radius);
    }

    private bool TryGetCircle(out CadCircle circle)
    {
        if (_documentViewModel.CadEditor.Document.TryGetEntity(EntityId, out var entity) &&
            entity is CadCircle currentCircle &&
            !currentCircle.IsErased)
        {
            circle = currentCircle;
            return true;
        }

        circle = null!;
        return false;
    }

    private void RefreshFillStyleOptions(StyleId? selectedStyleId)
    {
        FillStyleOptions = BuildFillStyleOptions(_documentViewModel.CadEditor.Document, selectedStyleId);
        OnPropertyChanged(nameof(FillStyleOptions));
        SelectedFillStyleOption = FindFillStyleOption(_documentViewModel.CadEditor.Document, FillStyleOptions, selectedStyleId);
        OnPropertyChanged(nameof(FillColorControlsEnabled));
    }

    private CadColor ResolveStrokeColor(CadCircle circle)
    {
        return ResolveStrokeColor(_documentViewModel.CadEditor.Document, circle, circle.GraphicStyleId);
    }

    private CadLineWeight ResolveLineWeight(CadCircle circle)
    {
        return ResolveEntityLineWeight(_documentViewModel.CadEditor.Document, circle, circle.GraphicStyleId);
    }

    // The shown style's own hatch pattern is offered too when it is not a built-in one (a DXF pattern, for example).
    internal static IReadOnlyList<FillStyleOption> BuildFillStyleOptions(CadDocument document, StyleId? shownStyleId)
        => FillStyleCatalog.BuildFillStyleOptions(document, shownStyleId);

    internal static FillStyleOption? FindFillStyleOption(
        CadDocument document,
        IReadOnlyList<FillStyleOption> options,
        StyleId? styleId)
        => FillStyleCatalog.FindFillStyleOption(document, options, styleId);

    // For the drawing defaults: the options include the style a fill choice was made from, and its option is shown.
    internal static IReadOnlyList<FillStyleOption> BuildFillStyleOptions(CadDocument document, FillStyleChoice? fill)
        => FillStyleCatalog.BuildFillStyleOptions(document, fill?.Option.Id);

    internal static FillStyleOption? FindFillStyleOption(
        CadDocument document,
        IReadOnlyList<FillStyleOption> options,
        FillStyleChoice? fill)
        => FillStyleCatalog.FindFillStyleOption(document, options, fill);

    // A drawing default only describes its fill, so trying options and colours leaves the document alone; the
    // style is found or created when an entity is drawn with it, in that entity's undo step.
    internal static FillStyleChoice? ChooseFill(FillStyleOption? option, CadColor fillColor)
        => FillStyleCatalog.Choose(option, fillColor);

    internal static CadColor ResolveFillColor(FillStyleChoice? fill)
        => fill is not null && SupportsFillColor(fill.Option) ? fill.Color : FillStyleCatalog.DefaultFillColor;

    // Missing styles are created by commands in the assignment's undo batch; see FillStyleCatalog.ApplyFillStyle.
    // The drawing defaults keep their fill styles although no entity uses them yet.
    internal static void ApplyFillStyle(CadDocumentViewModel documentViewModel, EntityId entityId, FillStyleOption? option, CadColor fillColor)
        => FillStyleCatalog.ApplyFillStyle(documentViewModel.CadEditor, [entityId], option, fillColor, documentViewModel.DrawingDefaults.StyleIds);

    internal static CadColor ResolveFillColor(CadDocument document, StyleId? styleId)
        => FillStyleCatalog.ResolveFillColor(document, styleId, FillStyleCatalog.DefaultFillColor);

    internal static bool SupportsFillColor(FillStyleOption? option)
        => FillStyleCatalog.SupportsFillColor(option);

    private static double ResolveLineWeightValue(double value)
    {
        return IsFinitePositive(value) ? value : CadLineWeight.Default.Value;
    }

    private static bool IsFinitePositive(double value)
    {
        return value > 0 && IsFinite(value);
    }

    private static bool IsFinite(double value)
    {
        return !double.IsNaN(value) && !double.IsInfinity(value);
    }
}

public partial class TransientCirclePropertyViewModel : EntityPropertyViewModel,
    IEntitySettingsPropertySectionViewModel,
    IFillPropertySectionViewModel,
    IStrokeAppearancePropertySectionViewModel
{
    private readonly CadDocumentViewModel _documentViewModel;
    private bool _isRefreshing;

    public TransientCirclePropertyViewModel(CadDocumentViewModel documentViewModel)
    {
        _documentViewModel = documentViewModel ?? throw new ArgumentNullException(nameof(documentViewModel));
        RefreshFromDocument();
    }

    public CadDocumentViewModel DocumentViewModel => _documentViewModel;

    protected override CadStrokeStyle DrawingStrokeStyle
    {
        get => _documentViewModel.DrawingDefaults.CircleStrokeStyle;
        set => _documentViewModel.DrawingDefaults.CircleStrokeStyle = value;
    }
    public IReadOnlyList<FillStyleOption> FillStyleOptions { get; private set; } = [];

    [ObservableProperty]
    public partial FillStyleOption? SelectedFillStyleOption { get; set; }

    [ObservableProperty]
    public partial CadColor FillColor { get; set; }

    [ObservableProperty]
    public partial CadColor StrokeColor { get; set; }

    [ObservableProperty]
    public partial bool UseByLayerColor { get; set; }

    [ObservableProperty]
    public partial double LineWeight { get; set; }

    [ObservableProperty]
    public partial bool UseByLayerLineWeight { get; set; }

    [ObservableProperty]
    public partial int ZIndex { get; set; }

    [ObservableProperty]
    public partial bool IsVisible { get; set; }

    public bool FillColorControlsEnabled => CirclePropertyViewModel.SupportsFillColor(SelectedFillStyleOption);
    public bool FillControlsEnabled => true;
    public bool ColorControlsEnabled => SupportsColorSourceSelection ? IsExplicitColorSource : !UseByLayerColor;
    public bool LineWeightControlsEnabled => !UseByLayerLineWeight;

    public void RefreshFromDocument()
    {
        _isRefreshing = true;
        try
        {
            RefreshDrawingLayerOptions(_documentViewModel);
            RefreshFillStyleOptions(_documentViewModel.DrawingDefaults.CircleFill);
            FillColor = CirclePropertyViewModel.ResolveFillColor(_documentViewModel.DrawingDefaults.CircleFill);
            StrokeColor = _documentViewModel.DrawingDefaults.CircleStrokeColor;
            UseByLayerColor = _documentViewModel.DrawingDefaults.CircleUseLayerColor;
            LineWeight = _documentViewModel.DrawingDefaults.CircleLineWeight;
            UseByLayerLineWeight = _documentViewModel.DrawingDefaults.CircleUseLayerLineWeight;
            ZIndex = _documentViewModel.DrawingDefaults.CircleZIndex;
            IsVisible = _documentViewModel.DrawingDefaults.CircleIsVisible;
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    partial void OnSelectedFillStyleOptionChanged(FillStyleOption? value)
    {
        OnPropertyChanged(nameof(FillColorControlsEnabled));

        if (_isRefreshing || value is null)
            return;

        _documentViewModel.DrawingDefaults.CircleFill = CirclePropertyViewModel.ChooseFill(value, FillColor);
    }

    partial void OnFillColorChanged(CadColor value)
    {
        if (_isRefreshing || !CirclePropertyViewModel.SupportsFillColor(SelectedFillStyleOption))
            return;

        _documentViewModel.DrawingDefaults.CircleFill = CirclePropertyViewModel.ChooseFill(SelectedFillStyleOption, value);
    }

    partial void OnStrokeColorChanged(CadColor value)
    {
        if (_isRefreshing || UseByLayerColor)
            return;

        _documentViewModel.DrawingDefaults.CircleStrokeColor = value;
    }

    partial void OnLineWeightChanged(double value)
    {
        if (_isRefreshing || UseByLayerLineWeight)
            return;

        _documentViewModel.DrawingDefaults.CircleLineWeight = IsFinitePositive(value)
            ? value
            : CadLineWeight.Default.Value;
    }

    partial void OnUseByLayerColorChanged(bool value)
    {
        OnPropertyChanged(nameof(ColorControlsEnabled));
        if (_isRefreshing)
            return;

        _documentViewModel.DrawingDefaults.CircleUseLayerColor = value;
    }

    partial void OnUseByLayerLineWeightChanged(bool value)
    {
        OnPropertyChanged(nameof(LineWeightControlsEnabled));
        if (_isRefreshing)
            return;

        _documentViewModel.DrawingDefaults.CircleUseLayerLineWeight = value;
    }

    partial void OnZIndexChanged(int value)
    {
        if (_isRefreshing)
            return;

        _documentViewModel.DrawingDefaults.CircleZIndex = value;
    }

    partial void OnIsVisibleChanged(bool value)
    {
        if (_isRefreshing)
            return;

        _documentViewModel.DrawingDefaults.CircleIsVisible = value;
    }

    private void RefreshFillStyleOptions(FillStyleChoice? fill)
    {
        FillStyleOptions = CirclePropertyViewModel.BuildFillStyleOptions(_documentViewModel.CadEditor.Document, fill);
        OnPropertyChanged(nameof(FillStyleOptions));
        SelectedFillStyleOption = CirclePropertyViewModel.FindFillStyleOption(_documentViewModel.CadEditor.Document, FillStyleOptions, fill);
        OnPropertyChanged(nameof(FillColorControlsEnabled));
    }

    private static bool IsFinitePositive(double value)
    {
        return value > 0 && !double.IsNaN(value) && !double.IsInfinity(value);
    }
}
