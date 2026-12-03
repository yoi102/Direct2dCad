using Direct2dCad.Db.Cad;

namespace Direct2dCad.ViewModels.Toolboxes.EntityProperty;

public interface IDrawingLayerPropertySectionViewModel
{
    string EntityName { get; set; }
    IReadOnlyList<EntityLayerOption> LayerOptions { get; }
    EntityLayerOption? SelectedLayerOption { get; set; }
}

public interface IEntityHeaderPropertySectionViewModel : IDrawingLayerPropertySectionViewModel
{
    string EntityIdText { get; }
}

public interface IEntitySettingsPropertySectionViewModel
{
    int ZIndex { get; set; }
    bool IsVisible { get; set; }
    /// <summary>False for a locked entity (or one on a locked or frozen layer): the section is read-only but its lock.</summary>
    bool IsEditable => true;
    bool SupportsEntityLock => false;
    /// <summary>Whether the lock may change, whatever <see cref="IsEditable"/> says: a locked entity can be unlocked.</summary>
    bool CanChangeEntityLock => false;
    bool IsLocked { get => false; set { } }
    bool SupportsGeometryOrientation => false;
    double GeometryRotationDegrees { get => 0; set { } }
    bool HasCurveMeasurement => false;
    string CurveMeasurementDisplay => "";
    string CurveMeasurementDetail => "";
}

public interface IFillPropertySectionViewModel
{
    IReadOnlyList<FillStyleOption> FillStyleOptions { get; }
    FillStyleOption? SelectedFillStyleOption { get; set; }
    bool FillControlsEnabled { get; }
    CadColor FillColor { get; set; }
    bool FillColorControlsEnabled { get; }
    bool HasHatchFill => false;
    double HatchScale { get => 1.0; set { } }
    double HatchAngleDegrees { get => 0.0; set { } }
}

public interface IStrokeAppearancePropertySectionViewModel
{
    CadColor StrokeColor { get; set; }
    bool UseByLayerColor { get; set; }
    bool ColorControlsEnabled { get; }
    bool SupportsColorSourceSelection { get; }
    bool IsExplicitColorSource { get; }
    IReadOnlyList<EntityColorSourceOption> ColorSourceOptions { get; }
    EntityColorSourceOption? SelectedColorSourceOption { get; set; }
    double LineWeight { get; set; }
    bool UseByLayerLineWeight { get; set; }
    bool LineWeightControlsEnabled { get; }
}

public sealed record EntityColorSourceOption(CadColorSource Value, string Name);

public interface IStrokeStylePropertySectionViewModel
{
    bool SupportsStartEndCaps { get; }
    bool SupportsLineJoin { get; }
    IReadOnlyList<StrokeCapOption> StrokeCapOptions { get; }
    IReadOnlyList<StrokeDashStyleOption> StrokeDashStyleOptions { get; }
    IReadOnlyList<StrokeLineJoinOption> StrokeLineJoinOptions { get; }
    StrokeCapOption? SelectedStartCapOption { get; set; }
    StrokeCapOption? SelectedEndCapOption { get; set; }
    StrokeCapOption? SelectedDashCapOption { get; set; }
    StrokeDashStyleOption? SelectedDashStyleOption { get; set; }
    StrokeLineJoinOption? SelectedLineJoinOption { get; set; }
}
