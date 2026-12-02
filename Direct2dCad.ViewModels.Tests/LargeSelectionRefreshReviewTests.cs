using System.Collections;
using System.ComponentModel;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.ViewModels.Toolboxes;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// With a million entities selected, an edit of one of them made the properties panel rebuild and compare the whole
/// selection and read every entity again (about 0.07-0.14 s), the lock and explode availability scanned the whole
/// selection each time they were asked (12-25 ms each), and a new layer name tried every candidate against every layer
/// (0.15-0.23 s at 10,000 layers). These tests check the work is not repeated, not how long it takes.
/// </summary>
public sealed class LargeSelectionRefreshReviewTests
{
    [Fact]
    public void ANewLayerNameReadsTheLayersOnce()
    {
        using var context = new CadToolboxTestContext();
        var document = context.Document.CadEditor.Document;
        for (var i = 1; i <= 20; i++)
            document.CreateLayer($"layer {i}", CadColor.Green, CadLineWeight.Default);
        var layers = new CountingEnumerable<CadLayer>(document.Layers.Values);

        Assert.Equal("Layer 21", LayersToolboxViewModel.CreateUniqueLayerName(layers));
        Assert.Equal(1, layers.Enumerations);
    }

    [Fact]
    public void LockAndExplodeAvailabilityIsWorkedOutOncePerDocumentAndSelectionChange()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var layer = vm.CadEditor.Document.CreateLayer("Parts", CadColor.Green, CadLineWeight.Default);
        var polyline = vm.CadEditor.AddPolyline([new(0, 0), new(10, 0), new(10, 5)], closed: false, layerId: layer);
        var line = vm.CadEditor.AddLine(new(0, 9), new(10, 9));
        vm.SelectEntities([polyline, line]);
        Assert.True(vm.CanExplodeSelection);
        Assert.False(vm.HasLockedSelectedEntities);

        // Changed behind the history's back, so no version moves: the answers are not worked out again.
        vm.CadEditor.Document.GetLayer(layer).SetLocked(true);
        Assert.True(vm.CanExplodeSelection);

        // A recolour adds a style and changes how an entity looks, not whether it is locked or can be exploded.
        vm.CadEditor.Document.GetLayer(layer).SetLocked(false);
        vm.CadEditor.SetEntityColor(line, CadColor.Red);
        Assert.True(vm.CanExplodeSelection);

        vm.CadEditor.SetEntityLocked(line, true);
        Assert.True(vm.HasLockedSelectedEntities);
        vm.CadEditor.SetLayerState(layer, isVisible: true, isLocked: true, isFrozen: false);
        Assert.False(vm.CanExplodeSelection);
        vm.Undo();
        Assert.True(vm.CanExplodeSelection);
        vm.SelectEntities([polyline]);
        Assert.False(vm.HasLockedSelectedEntities);
    }

    [Fact]
    public void AGeometryEditOfOneSelectedEntityLeavesTheMultiSelectionPanelAsItIs()
    {
        using var context = new CadToolboxTestContext();
        var (ids, panel) = SelectLines(context, 50);
        var changes = Track(panel);

        context.Document.CadEditor.SetLineGeometry(ids[7], new(0, 0), new(3, 4));
        context.Publish();

        Assert.Same(panel, context.Properties.Entity);
        Assert.Empty(changes); // the whole selection used to be read again, renewing the layer list and the counts
    }

    [Fact]
    public void AnEditOfOneSelectedEntityIsFollowedWithoutReadingTheWholeSelection()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var (ids, panel) = SelectLines(context, 50);
        var changes = Track(panel);
        Assert.False(panel.HasMixedStrokeColor);

        vm.CadEditor.SetEntityColor(ids[3], CadColor.Red);
        context.Publish();
        Assert.True(panel.HasMixedStrokeColor);
        Assert.DoesNotContain(nameof(panel.LayerOptions), changes);
        Assert.DoesNotContain(nameof(panel.SelectionCountText), changes);

        // Back to the colour the others have: shared again, still without reading them.
        vm.Undo();
        context.Publish();
        Assert.False(panel.HasMixedStrokeColor);
        Assert.DoesNotContain(nameof(panel.LayerOptions), changes);

        vm.CadEditor.SetEntityZIndex(ids[5], 9);
        context.Publish();
        Assert.Null(panel.ZIndex);
        Assert.True(panel.HasMixedZIndex);
        vm.CadEditor.SetEntityVisibility(ids[6], false);
        context.Publish();
        Assert.Null(panel.IsVisible);
        vm.CadEditor.SetEntityZIndex(ids[5], 0);
        context.Publish();
        vm.CadEditor.SetEntityVisibility(ids[6], true);
        context.Publish();
        Assert.Equal(0, panel.ZIndex);
        Assert.False(panel.HasMixedZIndex);
        Assert.True(panel.IsVisible);
        Assert.DoesNotContain(nameof(panel.SelectionCountText), changes);
    }

    [Fact]
    public void AFollowedPanelMatchesAFreshlyBuiltOne()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var (ids, panel) = SelectLines(context, 20);

        vm.CadEditor.SetEntityColor(ids[2], CadColor.Red);
        context.Publish();
        vm.CadEditor.SetEntityLineWeight(ids[4], new CadLineWeight(0.7));
        context.Publish();
        vm.CadEditor.SetEntityZIndex(ids[9], 3);
        context.Publish();
        vm.CadEditor.SetEntityColor(ids[2], CadColor.White);
        context.Publish();

        var fresh = new MultiEntityPropertyViewModel(vm, ids);
        Assert.Equal(fresh.HasMixedStrokeColor, panel.HasMixedStrokeColor);
        Assert.Equal(fresh.StrokeColor, panel.StrokeColor);
        Assert.Equal(fresh.LineWeight, panel.LineWeight);
        Assert.Equal(fresh.UseByLayerLineWeight, panel.UseByLayerLineWeight);
        Assert.Equal(fresh.SelectedColorSourceOption, panel.SelectedColorSourceOption);
        Assert.Equal(fresh.ZIndex, panel.ZIndex);
        Assert.Equal(fresh.HasMixedZIndex, panel.HasMixedZIndex);
        Assert.Equal(fresh.SelectedDashStyleOption, panel.SelectedDashStyleOption);
    }

    private static (EntityId[] Ids, MultiEntityPropertyViewModel Panel) SelectLines(CadToolboxTestContext context, int count)
    {
        var vm = context.Document;
        var ids = Enumerable.Range(0, count)
            .Select(i => vm.CadEditor.AddLine(new(i, 0), new(i, 10)))
            .ToArray();
        vm.SelectEntities(ids);
        context.Properties.Attach(vm);
        return (ids, Assert.IsType<MultiEntityPropertyViewModel>(context.Properties.Entity));
    }

    private static List<string?> Track(INotifyPropertyChanged model)
    {
        var names = new List<string?>();
        model.PropertyChanged += (_, e) => names.Add(e.PropertyName);
        return names;
    }

    private sealed class CountingEnumerable<T>(IEnumerable<T> items) : IEnumerable<T>
    {
        public int Enumerations { get; private set; }

        public IEnumerator<T> GetEnumerator()
        {
            Enumerations++;
            return items.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
