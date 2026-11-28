using Direct2dCad.Client.Common.Settings;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Interactions;
using Direct2dCad.ViewModels.Settings.UserSettings;

namespace Direct2dCad.ViewModels.Tests;

public sealed class RadialMenuSettingsTests
{
    [Fact]
    public void Normalize_RepairsMissingAndInvalidSectorsUsingGestureDefaults()
    {
        var settings = new CadRadialMenuSettings
        {
            MiddleActions =
            [
                CadRadialMenuAction.Line,
                (CadRadialMenuAction)999
            ],
            ShiftMiddleActions = []
        };

        settings.Normalize();

        Assert.Equal(CadRadialMenuSettings.SectorCount, settings.MiddleActions.Length);
        Assert.Equal(CadRadialMenuAction.Line, settings.MiddleActions[0]);
        Assert.Equal(CadRadialMenuAction.Line, settings.MiddleActions[1]);
        Assert.Equal(CadRadialMenuSettings.SectorCount, settings.ShiftMiddleActions.Length);
        Assert.Equal(CadRadialMenuAction.Undo, settings.ShiftMiddleActions[0]);
    }

    [Fact]
    public void UserSettingsClone_PreservesIndependentRadialMenuConfiguration()
    {
        var settings = CadUserSettings.CreateDefault();
        settings.Interaction.RadialMenu.IsEnabled = false;
        settings.Interaction.RadialMenu.MiddleActions[0] = CadRadialMenuAction.Spline;

        var clone = settings.Clone();
        clone.Interaction.RadialMenu.MiddleActions[0] = CadRadialMenuAction.Line;

        Assert.False(clone.Interaction.RadialMenu.IsEnabled);
        Assert.Equal(CadRadialMenuAction.Spline, settings.Interaction.RadialMenu.MiddleActions[0]);
        Assert.Equal(CadRadialMenuAction.Line, clone.Interaction.RadialMenu.MiddleActions[0]);
    }

    [Fact]
    public void SettingsViewModel_AppliesEachEditedProfileBackToSettings()
    {
        var viewModel = new RadialMenuSettingsViewModel(new CadRadialMenuSettings());
        viewModel.IsEnabled = false;
        viewModel.Profiles.Single(profile => profile.Gesture == CadRadialMenuGesture.AltMiddle)
            .Slots[3].SelectedAction = viewModel.ActionOptions.Single(option =>
                option.Action == CadRadialMenuAction.DeleteSelection);
        var target = new CadRadialMenuSettings();

        viewModel.ApplyTo(target);

        Assert.False(target.IsEnabled);
        Assert.Equal(CadRadialMenuAction.DeleteSelection, target.AltMiddleActions[3]);
    }

    [Theory]
    [InlineData(CadRadialMenuAction.Select, CadCanvasToolMode.Select)]
    [InlineData(CadRadialMenuAction.Line, CadCanvasToolMode.Line)]
    [InlineData(CadRadialMenuAction.CircleCenterRadius, CadCanvasToolMode.CircleCenterRadius)]
    [InlineData(CadRadialMenuAction.EllipseArc, CadCanvasToolMode.EllipseArc)]
    [InlineData(CadRadialMenuAction.ArcCenterStartEnd, CadCanvasToolMode.ArcCenterStartEnd)]
    [InlineData(CadRadialMenuAction.Rectangle, CadCanvasToolMode.Rectangle)]
    [InlineData(CadRadialMenuAction.Polyline, CadCanvasToolMode.Polyline)]
    [InlineData(CadRadialMenuAction.Polygon, CadCanvasToolMode.Polygon)]
    [InlineData(CadRadialMenuAction.Spline, CadCanvasToolMode.Spline)]
    [InlineData(CadRadialMenuAction.SplineCv, CadCanvasToolMode.SplineCv)]
    [InlineData(CadRadialMenuAction.Text, CadCanvasToolMode.Text)]
    [InlineData(CadRadialMenuAction.SetOrigin, CadCanvasToolMode.SetOrigin)]
    public void ActionMapper_MapsEveryRepresentativeDrawingAction(
        CadRadialMenuAction action,
        CadCanvasToolMode expectedMode)
    {
        var mapped = CadRadialMenuActionMapper.TryGetToolMode(action, out var actualMode);

        Assert.True(mapped);
        Assert.Equal(expectedMode, actualMode);
    }

    [Fact]
    public void ActionMapper_DoesNotTreatEditingActionAsDrawingMode()
    {
        Assert.False(CadRadialMenuActionMapper.TryGetToolMode(
            CadRadialMenuAction.Undo,
            out _));
    }

    [Fact]
    public void SettingsViewModel_CvSplineIsAdjacentToFitAndSurvivesSaveReload()
    {
        var settings = CadUserSettings.CreateDefault();
        var original = settings.Interaction.RadialMenu.ControlMiddleActions.ToArray();
        var viewModel = new RadialMenuSettingsViewModel(settings.Interaction.RadialMenu);
        var options = viewModel.ActionOptions.ToArray();
        var fitIndex = Array.FindIndex(options, option => option.Action == CadRadialMenuAction.Spline);
        Assert.Equal(CadRadialMenuAction.SplineCv, options[fitIndex + 1].Action);
        Assert.NotEqual(options[fitIndex].DisplayName, options[fitIndex + 1].DisplayName);
        viewModel.Profiles[0].Slots[0].SelectedAction = options[fitIndex + 1];
        viewModel.ApplyTo(settings.Interaction.RadialMenu);

        var reloaded = settings.Clone();
        var restored = new RadialMenuSettingsViewModel(reloaded.Interaction.RadialMenu);
        Assert.Equal(CadRadialMenuAction.SplineCv, restored.Profiles[0].Slots[0].SelectedAction.Action);
        Assert.Equal(original, reloaded.Interaction.RadialMenu.ControlMiddleActions);
        // Stored numeric identifiers from configurations predating these additions.
        Assert.Equal(21, (int)CadRadialMenuAction.Rectangle);
        Assert.Equal(24, (int)CadRadialMenuAction.Spline);
        Assert.Equal(39, (int)CadRadialMenuAction.CreateBlock);
    }

    [Fact]
    public void Normalize_MigratesLegacyRemovedArcActionIds()
    {
        var settings = new CadRadialMenuSettings
        {
            ControlMiddleActions =
            [
                (CadRadialMenuAction)11,
                (CadRadialMenuAction)12,
                (CadRadialMenuAction)13,
                (CadRadialMenuAction)14,
                (CadRadialMenuAction)18,
                (CadRadialMenuAction)19,
                CadRadialMenuAction.ArcThreePoint,
                CadRadialMenuAction.ArcContinue
            ]
        };

        settings.Normalize();

        Assert.Equal(
        [
            CadRadialMenuAction.ArcCenterStartEnd,
            CadRadialMenuAction.ArcCenterStartEnd,
            CadRadialMenuAction.ArcCenterStartEnd,
            CadRadialMenuAction.ArcStartEndRadius,
            CadRadialMenuAction.ArcCenterStartEnd,
            CadRadialMenuAction.ArcCenterStartEnd,
            CadRadialMenuAction.ArcThreePoint,
            CadRadialMenuAction.ArcContinue
        ], settings.ControlMiddleActions);
    }
}
