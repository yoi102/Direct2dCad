using Direct2dCad.Commands;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class ViewSettingsValidationTests
{
    private static CadViewSettingsSnapshot Valid() => CadViewSettingsSnapshot.From(new CadViewSettings()) with
    {
        GridSpacingX = 10,
        GridSpacingY = 10,
        GridMinorSpacingX = 1,
        GridMinorSpacingY = 1,
        GridSubdivision = 10
    };

    private static CadGridSpacingPreset Preset(string name, double spacing, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), name, spacing, spacing, true);

    public static TheoryData<string> InvalidCases => new()
    {
        "SnapTolerance", "MajorBelowMin", "MajorAboveMax", "MinorBelowMin", "MinorAboveMax", "MajorNaN", "MinorInfinite",
        "RatioBelowTwo", "RatioAboveHundred", "RatioNotInteger", "YRatioNotInteger", "OnePreset", "EmptyPresetId",
        "DuplicatePresetId", "PresetSpacingTooSmall", "PresetSpacingYTooLarge", "DuplicatePresetName",
        "SubdivisionOne", "SubdivisionTooLarge", "NegativeSnapSpacingX", "NaNSnapSpacingY", "ZeroScreenSpacing",
        "ZeroWorldSpacing", "ZeroMinorLineWidth", "InfiniteMajorLineWidth", "ZeroMarkerLength", "NegativeMarkerStroke",
        "NaNOriginX", "InfiniteOriginY", "ZeroOriginSize", "ZeroOriginStroke"
    };

    [Theory]
    [MemberData(nameof(InvalidCases))]
    public void ConstructorRejectsEachInvalidValue(string kind)
    {
        var valid = Valid();
        var invalid = kind switch
        {
            "SnapTolerance" => valid with { Snap = new CadSnapSettings { ScreenTolerance = 1 } },
            "MajorBelowMin" => valid with { GridSpacingX = 0.0005, GridMinorSpacingX = 0.0005 },
            "MajorAboveMax" => valid with { GridSpacingX = 200_000, GridMinorSpacingX = 20_000 },
            "MinorBelowMin" => valid with { GridSpacingX = 0.005, GridMinorSpacingX = 0.0005 },
            "MinorAboveMax" => valid with { GridSpacingY = 100_000, GridMinorSpacingY = 100_001 },
            "MajorNaN" => valid with { GridSpacingX = double.NaN },
            "MinorInfinite" => valid with { GridMinorSpacingY = double.PositiveInfinity },
            "RatioBelowTwo" => valid with { GridSpacingX = 10, GridMinorSpacingX = 10 },
            "RatioAboveHundred" => valid with { GridSpacingX = 101, GridMinorSpacingX = 1 },
            "RatioNotInteger" => valid with { GridSpacingX = 10, GridMinorSpacingX = 3 },
            "YRatioNotInteger" => valid with { GridSpacingY = 10, GridMinorSpacingY = 4 },
            "OnePreset" => valid with { GridSpacingPresets = [Preset("Only", 10)] },
            "EmptyPresetId" => valid with { GridSpacingPresets = [Preset("A", 10), Preset("B", 1, Guid.Empty)] },
            "DuplicatePresetId" => DuplicateIds(valid),
            "PresetSpacingTooSmall" => valid with { GridSpacingPresets = [Preset("A", 10), Preset("B", 0.0001)] },
            "PresetSpacingYTooLarge" => valid with
            {
                GridSpacingPresets = [Preset("A", 10), new CadGridSpacingPreset(Guid.NewGuid(), "B", 1, 100_001, false)]
            },
            "DuplicatePresetName" => valid with { GridSpacingPresets = [Preset("Same", 10), Preset(" same ", 1)] },
            "SubdivisionOne" => valid with { GridSubdivision = 1 },
            "SubdivisionTooLarge" => valid with { GridSubdivision = 101 },
            "NegativeSnapSpacingX" => valid with { GridSnapSpacingX = -0.5 },
            "NaNSnapSpacingY" => valid with { GridSnapSpacingY = double.NaN },
            "ZeroScreenSpacing" => valid with { GridMinimumScreenSpacing = 0 },
            "ZeroWorldSpacing" => valid with { GridMinimumWorldSpacing = 0 },
            "ZeroMinorLineWidth" => valid with { GridMinorLineWidth = 0 },
            "InfiniteMajorLineWidth" => valid with { GridMajorLineWidth = double.PositiveInfinity },
            "ZeroMarkerLength" => valid with { SnapMarkerLength = 0 },
            "NegativeMarkerStroke" => valid with { SnapMarkerStrokeWidth = -1 },
            "NaNOriginX" => valid with { OriginPosition = new CadPointD(double.NaN, 0) },
            "InfiniteOriginY" => valid with { OriginPosition = new CadPointD(0, double.NegativeInfinity) },
            "ZeroOriginSize" => valid with { OriginSize = 0 },
            "ZeroOriginStroke" => valid with { OriginStrokeWidth = 0 },
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => new SetViewSettingsCommand(invalid));
    }

    [Fact]
    public void ConstructorAcceptsInclusiveBoundaries()
    {
        var valid = Valid();
        CadViewSettingsSnapshot[] accepted =
        [
            valid,
            valid with { GridSpacingX = 2, GridMinorSpacingX = 1, GridSpacingY = 100, GridMinorSpacingY = 1 },
            valid with { GridSpacingX = 0.002, GridMinorSpacingX = 0.001 },
            valid with { GridSpacingX = 100_000, GridMinorSpacingX = 50_000 },
            valid with { GridSubdivision = 2 },
            valid with { GridSubdivision = 100 },
            valid with { GridSnapSpacingX = 0, GridSnapSpacingY = 0 },
            valid with { GridSpacingPresets = [Preset("A", 0.001), Preset("B", 100_000)] },
            valid with { GridSpacingPresets = [Preset("", 10), Preset("", 1)] },
            valid with { Snap = new CadSnapSettings { ScreenTolerance = 2 } }
        ];

        foreach (var snapshot in accepted)
            _ = new SetViewSettingsCommand(snapshot);
    }

    [Fact]
    public void ExecuteAppliesSnapOnlyWhenProvidedAndUndoRestoresEverything()
    {
        var document = CadDocument.Create("View");
        var originalSnap = document.ViewSettings.Snap;
        var originalBackground = document.ViewSettings.BackgroundColor;
        var command = new SetViewSettingsCommand(Valid() with { Snap = null, BackgroundColor = CadColor.Red, GridSubdivision = 5 });

        Assert.False(command.Undo(document).DocumentChanged);

        Assert.True(command.Execute(document).AffectsViewSettings);
        Assert.Same(originalSnap, document.ViewSettings.Snap);
        Assert.Equal(CadColor.Red, document.ViewSettings.BackgroundColor);
        Assert.Equal(5, document.ViewSettings.Grid.Subdivision);

        Assert.True(command.Undo(document).AffectsViewSettings);
        Assert.Equal(originalBackground, document.ViewSettings.BackgroundColor);
        Assert.Equal(10, document.ViewSettings.Grid.Subdivision);

        var snap = new CadSnapSettings { GridEnabled = true };
        new SetViewSettingsCommand(Valid() with { Snap = snap }).Execute(document);
        Assert.Same(snap, document.ViewSettings.Snap);
    }

    private static CadViewSettingsSnapshot DuplicateIds(CadViewSettingsSnapshot valid)
    {
        var id = Guid.NewGuid();
        return valid with { GridSpacingPresets = [Preset("A", 10, id), Preset("B", 1, id)] };
    }
}
