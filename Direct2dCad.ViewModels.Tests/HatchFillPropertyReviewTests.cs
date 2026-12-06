using Direct2dCad.Application.Tools;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.IO.Dxf;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// The fill dropdown offers the generic hatch patterns, and choosing a colour or pattern used to resolve the generic
/// style: a hatch with its own scale, angle or origin went back to 1x, 0° and the drawing origin. A hatch pattern
/// imported from DXF showed as No Fill. Stepping the scale or angle created one style per value and left them all.
/// </summary>
public sealed class HatchFillPropertyReviewTests
{
    private static readonly CadPointD Origin = new(5, 7);

    [Fact]
    public void ChangingTheHatchColourKeepsItsScaleAngleAndOrigin()
    {
        using var context = new CadToolboxTestContext();
        var (circle, pattern, panel) = HatchedCircle(context);
        Assert.Equal("ANSI31", panel.SelectedFillStyleOption?.StyleName);

        panel.FillColor = CadColor.Red;

        var hatch = FillOf(context, circle);
        Assert.Equal(CadColor.Red, hatch.ForegroundColor);
        Assert.Equal(pattern, hatch.PatternId);
        Assert.Equal(2.5, hatch.HatchScale, 9);
        Assert.Equal(Math.PI / 4, hatch.HatchAngle, 9);
        Assert.Equal(Origin, hatch.HatchOrigin);
    }

    [Fact]
    public void ChangingTheHatchPatternKeepsItsScaleAngleAndOrigin()
    {
        using var context = new CadToolboxTestContext();
        var (circle, _, panel) = HatchedCircle(context);

        panel.SelectedFillStyleOption = panel.FillStyleOptions.Single(option => option.StyleName == "Grid");

        var hatch = FillOf(context, circle);
        Assert.Equal("Grid", context.Document.CadEditor.Document.HatchPatterns[hatch.PatternId].Name);
        Assert.Equal(CadColor.White, hatch.ForegroundColor);
        Assert.Equal(2.5, hatch.HatchScale, 9);
        Assert.Equal(Math.PI / 4, hatch.HatchAngle, 9);
        Assert.Equal(Origin, hatch.HatchOrigin);
    }

    [Fact]
    public void RecolouringSeveralHatchesKeepsEachOnesOwnScale()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var document = vm.CadEditor.Document;
        var pattern = document.CreateHatchPattern("ANSI31", CadHatchPatternLines.Diagonal45(10));
        var small = document.AddCircle(new(0, 0), 10, LayerId.Default,
            fillStyleId: document.CreateHatchFillStyle("Small", pattern, CadColor.White, hatchScale: 0.5));
        var large = document.AddCircle(new(30, 0), 10, LayerId.Default,
            fillStyleId: document.CreateHatchFillStyle("Large", pattern, CadColor.White, hatchScale: 4));
        vm.SelectEntities([small.Id, large.Id]);
        context.Properties.Attach(vm);
        var panel = Assert.IsType<MultiEntityPropertyViewModel>(context.Properties.Entity);
        Assert.Equal("ANSI31", panel.SelectedFillStyleOption?.StyleName);

        panel.FillColor = CadColor.Red;

        Assert.Equal(0.5, FillOf(context, small).HatchScale, 9);
        Assert.Equal(4, FillOf(context, large).HatchScale, 9);
        Assert.Equal(CadColor.Red, FillOf(context, small).ForegroundColor);
        Assert.Equal(CadColor.Red, FillOf(context, large).ForegroundColor);
        vm.Undo();
        Assert.Equal("Small", FillOf(context, small).Name);
        Assert.Equal("Large", FillOf(context, large).Name);
    }

    [Fact]
    public async Task AHatchImportedFromDxfShowsItsPatternAndKeepsItsScaleWhenRecoloured()
    {
        var dxf =
            "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1018\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n0\nSECTION\n2\nENTITIES\n" +
            "0\nHATCH\n8\n0\n62\n3\n10\n0\n20\n0\n30\n0\n210\n0\n220\n0\n230\n1\n" +
            "2\nANSI37\n70\n0\n71\n0\n91\n1\n92\n0\n93\n4\n" +
            "72\n1\n10\n20\n20\n0\n11\n30\n21\n0\n" +
            "72\n1\n10\n30\n20\n0\n11\n30\n21\n10\n" +
            "72\n1\n10\n30\n20\n10\n11\n20\n21\n10\n" +
            "72\n1\n10\n20\n20\n10\n11\n20\n21\n0\n" +
            "97\n0\n75\n0\n76\n1\n52\n30\n41\n2.5\n98\n0\n0\nENDSEC\n0\nEOF\n";
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        await File.WriteAllTextAsync(path, dxf);
        CadDxfResult imported;
        try { imported = await new CadDxfStorage().ImportAsync(path); }
        finally { File.Delete(path); }

        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        vm.ReplaceEditor(new CadEditor(imported.Document));
        var region = Assert.Single(imported.Document.Entities.Values.OfType<CadRegion>());
        var importedHatch = FillOf(context, region);
        vm.SelectEntities([region.Id]);
        context.Properties.Attach(vm);
        var panel = Assert.IsType<CommonEntityPropertyViewModel>(context.Properties.Entity);
        Assert.Equal("DXF-ANSI37", panel.SelectedFillStyleOption?.Name);
        Assert.True(panel.FillColorControlsEnabled);
        Assert.Equal(2.5, panel.HatchScale, 9);

        panel.FillColor = CadColor.Red;

        var hatch = FillOf(context, region);
        Assert.Equal(CadColor.Red, hatch.ForegroundColor);
        Assert.Equal(importedHatch.PatternId, hatch.PatternId);
        Assert.Equal(2.5, hatch.HatchScale, 9);
        Assert.Equal(Math.PI / 6, hatch.HatchAngle, 9);
    }

    [Fact]
    public void SteppingTheHatchScaleOrAngleLeavesNoUnusedStylesAndReusesAnEqualOne()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var document = vm.CadEditor.Document;
        var circle = document.AddCircle(new(0, 0), 10);
        vm.SelectEntities([circle.Id]);
        context.Properties.Attach(vm);
        var panel = Assert.IsType<CirclePropertyViewModel>(context.Properties.Entity);
        panel.SelectedFillStyleOption = panel.FillStyleOptions.Single(option => option.StyleName == "ANSI31");
        context.Publish();

        foreach (var scale in new[] { 1.25, 1.5, 1.75, 2.0 })
        {
            panel.HatchScale = scale;
            context.Publish();
        }
        panel.HatchAngleDegrees = 15;
        context.Publish();
        panel.HatchAngleDegrees = 30;
        context.Publish();

        var hatch = Assert.Single(document.Styles.Values.OfType<CadHatchFillStyle>());
        Assert.Equal(circle.FillStyleId, hatch.Id);
        Assert.Equal(2.0, hatch.HatchScale, 9);
        Assert.Equal(Math.PI / 6, hatch.HatchAngle, 9);

        // A style another entity already uses at the new value is reused, not duplicated.
        var other = document.AddCircle(new(30, 0), 10, LayerId.Default, fillStyleId: hatch.Id);
        panel.HatchScale = 3;
        context.Publish();
        var stepped = circle.FillStyleId;
        Assert.Equal(2, document.Styles.Values.OfType<CadHatchFillStyle>().Count());
        panel.HatchScale = 2;
        context.Publish();
        Assert.Equal(other.FillStyleId, circle.FillStyleId);
        Assert.False(document.Styles.ContainsKey(stepped!.Value));
        Assert.Single(document.Styles.Values.OfType<CadHatchFillStyle>());
    }

    [Fact]
    public void UndoingAHatchStepRestoresThePreviousStyleAndRemovesTheNewOne()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var document = vm.CadEditor.Document;
        var circle = document.AddCircle(new(0, 0), 10);
        vm.SelectEntities([circle.Id]);
        context.Properties.Attach(vm);
        var panel = Assert.IsType<CirclePropertyViewModel>(context.Properties.Entity);
        panel.SelectedFillStyleOption = panel.FillStyleOptions.Single(option => option.StyleName == "ANSI31");
        panel.HatchScale = 1.5;
        context.Publish();
        var before = circle.FillStyleId;
        var styles = document.Styles.Keys.ToHashSet();

        panel.HatchScale = 1.75;
        context.Publish();
        var after = circle.FillStyleId;
        Assert.False(document.Styles.ContainsKey(before!.Value));
        Assert.Equal("Set Entity Fill Style", vm.CadEditor.DocumentCommands.NextUndoName);

        vm.Undo();
        Assert.Equal(before, circle.FillStyleId);
        Assert.Equal(styles, document.Styles.Keys.ToHashSet());

        vm.Redo();
        Assert.Equal(after, circle.FillStyleId);
        Assert.False(document.Styles.ContainsKey(before.Value));
        Assert.Equal(1.75, FillOf(context, circle).HatchScale, 9);
    }

    [Fact]
    public void AHatchStepKeepsNamedStylesAndTheDrawingDefaults()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var document = vm.CadEditor.Document;
        var (named, _, namedPanel) = HatchedCircle(context);
        var namedStyle = named.FillStyleId!.Value;

        namedPanel.HatchScale = 3;
        context.Publish();
        Assert.True(document.Styles.ContainsKey(namedStyle)); // made on purpose: only PURGE removes it

        var circle = document.AddCircle(new(50, 0), 10);
        vm.SelectEntities([circle.Id]);
        context.Publish();
        var panel = Assert.IsType<CirclePropertyViewModel>(context.Properties.Entity);
        panel.SelectedFillStyleOption = panel.FillStyleOptions.Single(option => option.StyleName == "Grid");
        context.Publish();
        var grid = circle.FillStyleId!.Value;
        vm.DrawingDefaults.CircleFill = new FillStyleChoice(
            new FillStyleOption(grid, "Grid", FillStyleOptionKind.Hatch, "Grid"), FillOf(context, circle).ForegroundColor);

        panel.HatchScale = 2;
        context.Publish();
        Assert.True(document.Styles.ContainsKey(grid)); // the next circle is drawn with it
    }

    private static (CadCircle Circle, HatchPatternId Pattern, CirclePropertyViewModel Panel) HatchedCircle(
        CadToolboxTestContext context)
    {
        var vm = context.Document;
        var document = vm.CadEditor.Document;
        var pattern = document.CreateHatchPattern("ANSI31", CadHatchPatternLines.Diagonal45(10));
        var style = document.CreateHatchFillStyle(
            "Site hatch", pattern, CadColor.White, hatchScale: 2.5, hatchAngle: Math.PI / 4, hatchOrigin: Origin);
        var circle = document.AddCircle(new(0, 0), 10, LayerId.Default, fillStyleId: style);
        vm.SelectEntities([circle.Id]);
        context.Properties.Attach(vm);
        return (circle, pattern, Assert.IsType<CirclePropertyViewModel>(context.Properties.Entity));
    }

    private static CadHatchFillStyle FillOf(CadToolboxTestContext context, CadEntity entity) =>
        Assert.IsType<CadHatchFillStyle>(context.Document.CadEditor.Document.Styles[entity.GetFillStyleId()!.Value]);
}
