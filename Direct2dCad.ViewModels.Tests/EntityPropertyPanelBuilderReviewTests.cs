using CommunityToolkit.Mvvm.ComponentModel;
using Direct2dCad.Db;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Toolboxes;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;

namespace Direct2dCad.ViewModels.Tests;

// The panel builders behind EntityPropertiesToolboxViewModel.Refresh, exercised on their own.
public sealed class EntityPropertyPanelBuilderReviewTests
{
    [Fact]
    public void EachDrawingToolModeHasAtMostOneToolPanelBuilder()
    {
        using var context = new CadToolboxTestContext();
        foreach (var mode in Enum.GetValues<CadCanvasToolMode>())
        {
            context.Document.CadCanvasToolMode = mode;
            var request = Request(context.Document, null);
            var matches = EntityPropertyPanelBuilders.ToolModes.Count(builder => builder.TryBuild(request) is not null);
            // Block insertion needs a definition, so no builder applies to InsertBlock here.
            Assert.True(matches <= 1, $"{mode} has {matches} tool panel builders");
        }
    }

    [Fact]
    public void AnEntityBuilderIgnoresOtherKindsAndReusesItsPanelOnlyForTheSameEntity()
    {
        using var context = new CadToolboxTestContext();
        var document = context.Document.CadEditor.Document;
        var line = document.AddLine(new(0, 0), new(10, 0));
        var otherLine = document.AddLine(new(0, 5), new(10, 5));
        var circle = document.AddCircle(new(0, 0), 3);
        var builder = new SingleEntityPanelBuilder<CadLine, LinePropertyViewModel>(panel => panel.EntityId,
            panel => panel.RefreshFromEntity(), (request, id) => new(request.Document, id));

        Assert.Null(builder.TryBuild(Request(context.Document, null, circle)));
        var first = Assert.IsType<LinePropertyViewModel>(builder.TryBuild(Request(context.Document, null, line)));
        Assert.Same(first, builder.TryBuild(Request(context.Document, first, line)));
        var second = Assert.IsType<LinePropertyViewModel>(builder.TryBuild(Request(context.Document, first, otherLine)));
        Assert.NotSame(first, second);
        Assert.Equal(otherLine.Id, second.EntityId);
    }

    [Fact]
    public void TheMultiSelectionBuilderNeedsTwoEntitiesAndMatchesTheSetInAnyOrder()
    {
        using var context = new CadToolboxTestContext();
        var document = context.Document.CadEditor.Document;
        var a = document.AddLine(new(0, 0), new(10, 0));
        var b = document.AddCircle(new(0, 0), 3);
        var builder = new MultiEntityPanelBuilder();

        Assert.Null(builder.TryBuild(Request(context.Document, null, a) with { SelectedEntityIds = [a.Id] }));
        var panel = builder.TryBuild(Request(context.Document, null) with { SelectedEntityIds = [a.Id, b.Id] });
        Assert.IsType<MultiEntityPropertyViewModel>(panel);
        Assert.Same(panel, builder.TryBuild(Request(context.Document, panel) with { SelectedEntityIds = [b.Id, a.Id] }));
    }

    [Fact]
    public void TheBlockDefinitionBuilderSkipsSystemAndMissingBlocks()
    {
        using var context = new CadToolboxTestContext();
        var definition = context.Document.CadEditor.Document.CreateBlockDefinition("Fixture", new(0, 0));
        var builder = new BlockDefinitionPanelBuilder();

        Assert.Null(builder.TryBuild(Request(context.Document, null) with { SelectedBlockDefinitionId = BlockId.ModelSpace }));
        Assert.Null(builder.TryBuild(Request(context.Document, null) with { SelectedBlockDefinitionId = new BlockId(9999) }));
        var panel = Assert.IsType<BlockDefinitionPropertyViewModel>(
            builder.TryBuild(Request(context.Document, null) with { SelectedBlockDefinitionId = definition }));
        Assert.Same(panel, builder.TryBuild(Request(context.Document, panel) with { SelectedBlockDefinitionId = definition }));
    }

    [Fact]
    public void BuildReturnsTheFirstMatchingBuilderOrNull()
    {
        using var context = new CadToolboxTestContext();
        var line = context.Document.CadEditor.Document.AddLine(new(0, 0), new(10, 0));

        Assert.Null(EntityPropertyPanelBuilders.Build(EntityPropertyPanelBuilders.Selection, Request(context.Document, null)));
        Assert.IsType<LinePropertyViewModel>(EntityPropertyPanelBuilders.Build(EntityPropertyPanelBuilders.Selection,
            Request(context.Document, null, line) with { SelectedEntityIds = [line.Id] }));
    }

    private static EntityPropertyPanelRequest Request(CadDocumentViewModel document, ObservableObject? current,
        CadEntity? entity = null) =>
        new(document, current, entity is null ? [] : [entity.Id], entity, null, null, new CadTestPlatform(), new CadTestPlatform());
}
