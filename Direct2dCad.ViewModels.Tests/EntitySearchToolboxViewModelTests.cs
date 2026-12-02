using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor.Commands;
using Direct2dCad.ViewModels.Toolboxes;

namespace Direct2dCad.ViewModels.Tests;

public sealed class EntitySearchToolboxViewModelTests
{
    [Fact]
    public void InteractionMessagesAndRepeatedAttachDoNotRebuildUnchangedResults()
    {
        using var fixture = new CadToolboxTestContext();
        var editor = fixture.Document.CadEditor;
        editor.Execute(new AddLineCommand(CadPointD.Origin, new CadPointD(10, 0)));
        fixture.Search.IsOpen = true;
        fixture.Search.Attach(fixture.Document);
        var original = Assert.Single(fixture.Search.Results);
        var notifications = 0;
        fixture.Search.Results.CollectionChanged += (_, _) => notifications++;

        editor.Execute(new PanViewportCommand(new CadVectorD(20, 10)));
        for (var i = 0; i < 100; i++)
            fixture.Publish();
        fixture.Search.Attach(fixture.Document);
        fixture.Search.SelectedResult = original;

        Assert.Same(original, Assert.Single(fixture.Search.Results));
        Assert.Equal(0, notifications);
    }

    [Fact]
    public void DetachedEditorChangesAndUndoRedoRefreshOncePerVersion()
    {
        using var fixture = new CadToolboxTestContext();
        fixture.Search.IsOpen = true;
        fixture.Search.Attach(fixture.Document);
        var notifications = 0;
        fixture.Search.Results.CollectionChanged += (_, _) => notifications++;
        var editor = fixture.Document.CadEditor;

        editor.Execute(new AddLineCommand(CadPointD.Origin, new CadPointD(10, 0)));
        fixture.Publish();
        fixture.Publish();
        Assert.Single(fixture.Search.Results);
        Assert.Equal(1, notifications);

        editor.Undo();
        fixture.Publish();
        Assert.Empty(fixture.Search.Results);
        editor.Redo();
        fixture.Search.Attach(fixture.Document);
        Assert.Single(fixture.Search.Results);
        Assert.Equal(3, notifications);
    }

    [Fact]
    public void OwnerChangesRefreshCurrentSpaceButNotEntireDocument()
    {
        using var fixture = new CadToolboxTestContext();
        var editor = fixture.Document.CadEditor;
        editor.Execute(new AddLineCommand(CadPointD.Origin, new CadPointD(10, 0)));
        fixture.Search.IsOpen = true;
        fixture.Search.Attach(fixture.Document);
        editor.ActiveOwnerBlockId = BlockId.PaperSpace;
        fixture.Publish();
        Assert.Empty(fixture.Search.Results);

        fixture.Search.SearchScope = CadEntitySearchScope.EntireDocument;
        var original = Assert.Single(fixture.Search.Results);
        editor.ActiveOwnerBlockId = BlockId.ModelSpace;
        fixture.Publish();
        Assert.Same(original, Assert.Single(fixture.Search.Results));
    }

    [Fact]
    public void MetadataAndLayerRenamesRefreshDisplayedValuesAndPreserveFilters()
    {
        using var fixture = new CadToolboxTestContext();
        var editor = fixture.Document.CadEditor;
        var add = new AddLineCommand(CadPointD.Origin, new CadPointD(10, 0));
        editor.Execute(add);
        fixture.Search.IsOpen = true;
        fixture.Search.Attach(fixture.Document);
        fixture.Search.SelectedLayerFilter = fixture.Search.LayerFilters.Single(x => x.LayerId == LayerId.Default);
        fixture.Search.SelectedTypeFilter = fixture.Search.TypeFilters.Single(x => x.TypeKey == "Line");

        editor.Execute(new RenameEntityCommand(add.CreatedEntityId!.Value, "Renamed"));
        editor.Execute(new RenameLayerCommand(LayerId.Default, "New layer name"));
        fixture.Publish();

        var result = Assert.Single(fixture.Search.Results);
        Assert.Equal("Renamed", result.Name);
        Assert.Equal("New layer name", result.LayerName);
        Assert.Equal(LayerId.Default, fixture.Search.SelectedLayerFilter?.LayerId);
        Assert.Equal("Line", fixture.Search.SelectedTypeFilter?.TypeKey);
    }

    [Fact]
    public void SwitchingDocumentsWithEqualVersionsStillRefreshes()
    {
        using var first = new CadToolboxTestContext();
        using var second = new CadToolboxTestContext();
        first.Document.CadEditor.Execute(new AddLineCommand(CadPointD.Origin, new CadPointD(10, 0)));
        second.Document.CadEditor.Execute(new AddCircleCommand(CadPointD.Origin, 5));
        Assert.Equal(first.Document.CadEditor.DocumentChangeVersion, second.Document.CadEditor.DocumentChangeVersion);
        first.Search.IsOpen = true;
        first.Search.Attach(first.Document);
        Assert.Equal("Line", Assert.Single(first.Search.Results).EntityType);
        first.Search.Attach(second.Document);
        Assert.Equal("Circle", Assert.Single(first.Search.Results).EntityType);
    }

    [Fact]
    public void LeavingLayoutDuringPanEndsGestureAndRefreshesSearchScope()
    {
        using var fixture = new CadToolboxTestContext();
        var document = fixture.Document;
        var editor = document.CadEditor;
        editor.Execute(new AddLineCommand(CadPointD.Origin, new CadPointD(10, 0)));
        var viewport = editor.Document.GetLayout(LayoutId.Default).Viewports[0];
        document.ActivateLayout(LayoutId.Default);
        fixture.Search.IsOpen = true;
        fixture.Search.Attach(document);
        Assert.Empty(fixture.Search.Results);
        document.ActivateLayoutViewport(viewport.Id);
        Assert.Single(fixture.Search.Results);
        var originalCenter = viewport.ModelCenter;
        document.PointerDown(new CadPointD(50, 50), CadCanvasPointerButton.Right, forcePan: false);
        document.PointerMove(new CadPointD(70, 60));
        Assert.True(document.IsPanning);
        var movedCenter = viewport.ModelCenter;
        Assert.NotEqual(originalCenter, movedCenter);

        document.ActivateModelSpace();

        Assert.False(document.IsPanning);
        Assert.Single(fixture.Search.Results);
        Assert.Equal(movedCenter, viewport.ModelCenter);
        document.PointerMove(new CadPointD(90, 80));
        Assert.Equal(movedCenter, viewport.ModelCenter);
        editor.Undo();
        Assert.Equal(originalCenter, viewport.ModelCenter);
    }

    [Fact]
    public void ManualRefreshReusesUnchangedRowsButReadsCurrentValuesAndDetachClearsResults()
    {
        using var fixture = new CadToolboxTestContext();
        var editor = fixture.Document.CadEditor;
        editor.Execute(new AddLineCommand(CadPointD.Origin, new CadPointD(10, 0)));
        fixture.Search.IsOpen = true;
        fixture.Search.Attach(fixture.Document);
        var original = Assert.Single(fixture.Search.Results);
        fixture.Search.RefreshCommand.Execute(null);
        Assert.Same(original, Assert.Single(fixture.Search.Results));
        editor.Document.GetEntity(original.EntityId).Rename("Updated Line");
        fixture.Search.RefreshCommand.Execute(null);
        Assert.Equal("Updated Line", Assert.Single(fixture.Search.Results).Name);
        fixture.Search.SearchText = "No matching entity";
        Assert.Empty(fixture.Search.Results);
        fixture.Search.SearchText = "Line";
        Assert.Single(fixture.Search.Results);
        fixture.Search.Attach(null);
        fixture.Publish();
        Assert.Empty(fixture.Search.Results);
        Assert.False(fixture.Search.HasDocument);
    }

    [Fact]
    public void ContentEditsAddAndRemoveMatchesOfTheCurrentQuery()
    {
        using var fixture = new CadToolboxTestContext();
        var editor = fixture.Document.CadEditor;
        var text = editor.AddText("alpha", CadPointD.Origin, 2.5);
        var dimension = editor.Document.AddDimension(new CadDimensionDefinition(
            CadDimensionKind.LinearX,
            [new CadDimensionAnchor(CadPointD.Origin), new CadDimensionAnchor(new CadPointD(10, 0))],
            new CadPointD(5, 5),
            new CadDimensionStyle()));
        editor.Execute(new AddLineCommand(CadPointD.Origin, new CadPointD(10, 0)));
        fixture.Search.IsOpen = true;
        fixture.Search.Attach(fixture.Document);
        fixture.Search.SearchText = "beta";
        Assert.Empty(fixture.Search.Results);

        editor.Execute(new SetTextContentCommand(text, "beta"));
        fixture.Publish();
        Assert.Equal(text, Assert.Single(fixture.Search.Results).EntityId);

        editor.Execute(new SetDimensionCommand(dimension.Id, dimension.Definition with { TextOverride = "<> beta" }));
        fixture.Publish();
        Assert.Equal([text, dimension.Id], fixture.Search.Results.Select(row => row.EntityId).OrderBy(id => id.Value));

        editor.Execute(new SetTextContentCommand(text, "gamma"));
        fixture.Publish();
        Assert.Equal(dimension.Id, Assert.Single(fixture.Search.Results).EntityId);
    }

    [Fact]
    public void SingleCreatesAndDeletesUpdateRowsAndCountsInPlace()
    {
        using var fixture = new CadToolboxTestContext();
        var editor = fixture.Document.CadEditor;
        var first = editor.AddLine(CadPointD.Origin, new CadPointD(10, 0), zIndex: 1);
        var last = editor.AddLine(CadPointD.Origin, new CadPointD(10, 0), zIndex: 3);
        fixture.Search.IsOpen = true;
        fixture.Search.Attach(fixture.Document);
        var rows = fixture.Search.Results.ToArray();
        var actions = new List<System.Collections.Specialized.NotifyCollectionChangedEventArgs>();
        fixture.Search.Results.CollectionChanged += (_, e) => actions.Add(e);

        var middle = editor.AddCircle(CadPointD.Origin, 5, zIndex: 2);
        fixture.Publish();

        var added = Assert.Single(actions);
        Assert.Equal(System.Collections.Specialized.NotifyCollectionChangedAction.Add, added.Action);
        Assert.Equal(1, added.NewStartingIndex);
        Assert.Equal([first, middle, last], fixture.Search.Results.Select(row => row.EntityId));
        Assert.Same(rows[0], fixture.Search.Results[0]);
        Assert.Same(rows[1], fixture.Search.Results[2]);
        Assert.Equal(3, fixture.Search.LayerFilters.Single(filter => filter.LayerId == LayerId.Default).EntityCount);
        Assert.Contains(fixture.Search.TypeFilters, filter => filter.TypeKey == "Circle");

        actions.Clear();
        editor.DeleteEntities([first]);
        fixture.Publish();
        var removed = Assert.Single(actions);
        Assert.Equal(System.Collections.Specialized.NotifyCollectionChangedAction.Remove, removed.Action);
        Assert.Equal([middle, last], fixture.Search.Results.Select(row => row.EntityId));
        Assert.Equal(2, fixture.Search.LayerFilters.Single(filter => filter.LayerId == LayerId.Default).EntityCount);

        var walls = editor.Document.CreateLayer("Walls", CadColor.Blue, CadLineWeight.Default);
        editor.Execute(new ChangeLayerCommand([last], walls));
        fixture.Publish();
        editor.DeleteEntities([middle]);
        fixture.Publish();
        Assert.Equal(1, fixture.Search.LayerFilters.Single(filter => filter.LayerId == walls).EntityCount);
        Assert.DoesNotContain(fixture.Search.TypeFilters, filter => filter.TypeKey == "Circle");

        // The panel ends in the state a full rebuild produces.
        var incremental = fixture.Search.Results.ToArray();
        var layerFilters = fixture.Search.LayerFilters.ToArray();
        var typeFilters = fixture.Search.TypeFilters.ToArray();
        fixture.Search.RefreshCommand.Execute(null);
        Assert.Equal(incremental, fixture.Search.Results);
        Assert.Equal(layerFilters, fixture.Search.LayerFilters);
        Assert.Equal(typeFilters, fixture.Search.TypeFilters);
    }

    [Fact]
    public void BatchEditsAreMergedIntoTheListLikeAFullRebuild()
    {
        using var fixture = new CadToolboxTestContext();
        var editor = fixture.Document.CadEditor;
        var ids = Enumerable.Range(0, 12)
            .Select(i => editor.AddLine(new CadPointD(i, 0), new CadPointD(i, 10), name: i % 3 == 0 ? $"Bolt {i}" : $"Nut {i}", zIndex: i % 5))
            .ToArray();
        fixture.Search.IsOpen = true;
        fixture.Search.Attach(fixture.Document);
        fixture.Search.SearchText = "bolt";
        var resets = 0;
        fixture.Search.Results.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
                resets++;
        };

        void AssertMatchesFullRebuild()
        {
            var incremental = fixture.Search.Results.ToArray();
            var layerFilters = fixture.Search.LayerFilters.ToArray();
            fixture.Search.RefreshCommand.Execute(null);
            Assert.Equal(fixture.Search.Results, incremental);
            Assert.Equal(fixture.Search.LayerFilters, layerFilters);
        }

        editor.Execute(new SetEntityZIndexCommand(ids.Take(8), 7));
        fixture.Publish();
        AssertMatchesFullRebuild();
        editor.ExecuteRange(ids.Skip(1).Take(6).Select(id => (ICadCommand)new RenameEntityCommand(id, $"Bolt renamed {id.Value}")), "Rename");
        fixture.Publish();
        AssertMatchesFullRebuild();
        editor.DeleteEntities(ids.Where((_, index) => index % 2 == 0));
        fixture.Publish();
        AssertMatchesFullRebuild();
        // The z-order and rename batches change more rows than are applied one by one: one reset each.
        Assert.Equal(2, resets);
    }

    [Fact]
    public void LongerAndShorterQueriesMatchAFullSearch()
    {
        using var fixture = new CadToolboxTestContext();
        var editor = fixture.Document.CadEditor;
        for (var i = 0; i < 30; i++)
            editor.AddLine(new CadPointD(i, 0), new CadPointD(i, 10), name: $"Part {i % 7} {(i % 2 == 0 ? "Bolt" : "Nut")}", zIndex: i % 4);
        editor.AddText("Bolt list", CadPointD.Origin, 2.5);
        fixture.Search.IsOpen = true;
        fixture.Search.Attach(fixture.Document);

        foreach (var query in new[] { "b", "bo", "bOl", "bolt", "bolt l", "bo", "", "1", "12", "1", "nut", "part 3 n" })
        {
            fixture.Search.SearchText = query;
            var incremental = fixture.Search.Results.Select(row => row.EntityId).ToArray();
            fixture.Search.RefreshCommand.Execute(null);
            Assert.Equal(fixture.Search.Results.Select(row => row.EntityId), incremental);
        }
    }

    [Fact]
    public void ClosedSearchToolboxDefersRefreshUntilOpened()
    {
        using var fixture = new CadToolboxTestContext();
        Assert.False(fixture.Search.IsOpen);
        var editor = fixture.Document.CadEditor;
        editor.Execute(new AddLineCommand(CadPointD.Origin, new CadPointD(10, 0)));
        fixture.Search.Attach(fixture.Document);
        Assert.Empty(fixture.Search.Results);

        var notifications = 0;
        fixture.Search.Results.CollectionChanged += (_, _) => notifications++;
        editor.Execute(new AddCircleCommand(CadPointD.Origin, 5));
        fixture.Publish();
        Assert.Empty(fixture.Search.Results);
        Assert.Equal(0, notifications);

        fixture.Search.IsOpen = true;
        Assert.Equal(2, fixture.Search.Results.Count);
        Assert.Equal(1, notifications);
    }

}
