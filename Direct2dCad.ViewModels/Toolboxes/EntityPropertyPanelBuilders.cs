using CommunityToolkit.Mvvm.ComponentModel;
using Direct2dCad.Db;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;

namespace Direct2dCad.ViewModels.Toolboxes;

/// <summary>What a properties panel builder sees when the properties toolbox refreshes.</summary>
/// <param name="Current">The panel shown now; a builder refreshes and returns it when it still fits.</param>
/// <param name="SelectedEntityIds">The selected, live entities of the active owner block.</param>
/// <param name="SelectedEntity">The one selected entity, or null unless exactly one is selected.</param>
/// <param name="PropertyChanges">The entity changes since the last refresh, when only entity properties changed.</param>
internal readonly record struct EntityPropertyPanelRequest(
    CadDocumentViewModel Document,
    ObservableObject? Current,
    IReadOnlyList<EntityId> SelectedEntityIds,
    CadEntity? SelectedEntity,
    BlockId? SelectedBlockDefinitionId,
    CadEntityChangeKind? PropertyChanges,
    ISystemFontCatalog Fonts,
    ISnackbarService Snackbar);

/// <summary>Builds the properties panel for one tool mode, selection mode or entity kind.</summary>
internal interface IEntityPropertyPanelBuilder
{
    /// <summary>
    /// Returns the panel to show: the current panel, refreshed in place, when it already shows this
    /// subject, otherwise a new one. Returns null when the request is not this builder's subject.
    /// </summary>
    ObservableObject? TryBuild(in EntityPropertyPanelRequest request);
}

/// <summary>A preview panel for a drawing tool, paste or block insertion; it follows the document's tool state.</summary>
internal sealed class ToolModePanelBuilder<TPanel>(
    Func<CadDocumentViewModel, bool> applies,
    Func<TPanel, CadDocumentViewModel> owner,
    Action<TPanel> refresh,
    Func<EntityPropertyPanelRequest, TPanel> create) : IEntityPropertyPanelBuilder
    where TPanel : ObservableObject
{
    public ObservableObject? TryBuild(in EntityPropertyPanelRequest request)
    {
        if (!applies(request.Document))
            return null;
        if (request.Current is TPanel panel && ReferenceEquals(owner(panel), request.Document))
        {
            refresh(panel);
            return panel;
        }
        return create(request);
    }
}

/// <summary>The panel for a single selected entity of type <typeparamref name="TEntity"/>.</summary>
internal sealed class SingleEntityPanelBuilder<TEntity, TPanel>(
    Func<TPanel, EntityId> entityId,
    Action<TPanel> refresh,
    Func<EntityPropertyPanelRequest, EntityId, TPanel> create) : IEntityPropertyPanelBuilder
    where TEntity : CadEntity
    where TPanel : ObservableObject
{
    public ObservableObject? TryBuild(in EntityPropertyPanelRequest request)
    {
        if (request.SelectedEntity is not TEntity { IsErased: false } entity)
            return null;
        if (request.Current is TPanel panel && entityId(panel).Equals(entity.Id))
        {
            refresh(panel);
            return panel;
        }
        return create(request, entity.Id);
    }
}

/// <summary>The shared panel for two or more selected entities.</summary>
internal sealed class MultiEntityPanelBuilder : IEntityPropertyPanelBuilder
{
    public ObservableObject? TryBuild(in EntityPropertyPanelRequest request)
    {
        if (request.SelectedEntityIds.Count <= 1)
            return null;
        if (request.Current is MultiEntityPropertyViewModel panel && panel.Matches(request.SelectedEntityIds))
        {
            panel.RefreshFromEntities(request.PropertyChanges);
            return panel;
        }
        return new MultiEntityPropertyViewModel(request.Document, request.SelectedEntityIds);
    }
}

/// <summary>The panel for the block definition picked in the blocks toolbox; system blocks have none.</summary>
internal sealed class BlockDefinitionPanelBuilder : IEntityPropertyPanelBuilder
{
    public ObservableObject? TryBuild(in EntityPropertyPanelRequest request)
    {
        if (request.SelectedBlockDefinitionId is not { } blockId ||
            !request.Document.CadEditor.Document.TryGetBlock(blockId, out var block) ||
            block is not { IsSystem: false })
            return null;
        if (request.Current is BlockDefinitionPropertyViewModel panel && panel.BlockId.Equals(blockId))
        {
            panel.RefreshFromDefinition();
            return panel;
        }
        return new BlockDefinitionPropertyViewModel(request.Document, blockId, request.Snackbar);
    }
}

/// <summary>The panel builders, in the order the properties toolbox tries them.</summary>
internal static class EntityPropertyPanelBuilders
{
    /// <summary>Previews for the active tool. They win over the selection.</summary>
    public static IReadOnlyList<IEntityPropertyPanelBuilder> ToolModes { get; } =
    [
        Tool<TransientPastePropertyViewModel>(document => document.IsPastePreviewActive,
            panel => panel.DocumentViewModel, panel => panel.RefreshFromDocument(),
            request => new(request.Document)),
        Tool<TransientBlockInsertionPropertyViewModel>(document =>
                document.CadCanvasToolMode == CadCanvasToolMode.InsertBlock && document.BlockInsertionDefinitionId is not null,
            panel => panel.DocumentViewModel, panel => panel.RefreshFromDocument(),
            request => new(request.Document)),
        Tool<TransientArcPropertyViewModel>(document => IsArcDrawingMode(document.CadCanvasToolMode),
            panel => panel.DocumentViewModel, panel => panel.RefreshFromDocument(),
            request => new(request.Document)),
        Tool<TransientLinePropertyViewModel>(document => document.CadCanvasToolMode == CadCanvasToolMode.Line,
            panel => panel.DocumentViewModel, panel => panel.RefreshFromDocument(),
            request => new(request.Document)),
        Tool<TransientCirclePropertyViewModel>(document => IsCircleDrawingMode(document.CadCanvasToolMode),
            panel => panel.DocumentViewModel, panel => panel.RefreshFromDocument(),
            request => new(request.Document)),
        Tool<TransientEllipsePropertyViewModel>(document => IsEllipseDrawingMode(document.CadCanvasToolMode),
            panel => panel.DocumentViewModel, panel => panel.RefreshFromDocument(),
            request => new(request.Document)),
        Tool<TransientRectanglePropertyViewModel>(document => document.CadCanvasToolMode == CadCanvasToolMode.Rectangle,
            panel => panel.DocumentViewModel, panel => panel.RefreshFromDocument(),
            request => new(request.Document)),
        Tool<TransientPolylinePropertyViewModel>(document => document.CadCanvasToolMode == CadCanvasToolMode.Polyline,
            panel => panel.DocumentViewModel, panel => panel.RefreshFromDocument(),
            request => new(request.Document)),
        Tool<TransientPolygonPropertyViewModel>(document => document.CadCanvasToolMode == CadCanvasToolMode.Polygon,
            panel => panel.DocumentViewModel, panel => panel.RefreshFromDocument(),
            request => new(request.Document)),
        Tool<TransientSplinePropertyViewModel>(document =>
                document.CadCanvasToolMode is CadCanvasToolMode.Spline or CadCanvasToolMode.SplineCv,
            panel => panel.DocumentViewModel, panel => panel.RefreshFromDocument(),
            request => new(request.Document)),
        Tool<TransientTextPropertyViewModel>(document => document.CadCanvasToolMode == CadCanvasToolMode.Text,
            panel => panel.DocumentViewModel, panel => panel.RefreshFromDocument(),
            request => new(request.Document, request.Fonts)),
    ];

    /// <summary>Panels for the selection. The first entity kind that matches wins, so the order matters.</summary>
    public static IReadOnlyList<IEntityPropertyPanelBuilder> Selection { get; } =
    [
        new MultiEntityPanelBuilder(),
        Entity<CadArc, ArcPropertyViewModel>(panel => panel.EntityId, panel => panel.RefreshFromEntity(),
            (request, id) => new(request.Document, id)),
        Entity<CadLine, LinePropertyViewModel>(panel => panel.EntityId, panel => panel.RefreshFromEntity(),
            (request, id) => new(request.Document, id)),
        Entity<CadCircle, CirclePropertyViewModel>(panel => panel.EntityId, panel => panel.RefreshFromEntity(),
            (request, id) => new(request.Document, id)),
        Entity<CadEllipse, EllipsePropertyViewModel>(panel => panel.EntityId, panel => panel.RefreshFromEntity(),
            (request, id) => new(request.Document, id)),
        Entity<CadRectangle, RectanglePropertyViewModel>(panel => panel.EntityId, panel => panel.RefreshFromEntity(),
            (request, id) => new(request.Document, id)),
        Entity<CadPolyline, PolylinePropertyViewModel>(panel => panel.EntityId, panel => panel.RefreshFromEntity(),
            (request, id) => new(request.Document, id)),
        Entity<CadSpline, SplinePropertyViewModel>(panel => panel.EntityId, panel => panel.RefreshFromEntity(),
            (request, id) => new(request.Document, id)),
        Entity<CadText, TextPropertyViewModel>(panel => panel.EntityId, panel => panel.RefreshFromEntity(),
            (request, id) => new(request.Document, id, request.Fonts)),
        Entity<CadImage, ImagePropertyViewModel>(panel => panel.EntityId, panel => panel.RefreshFromEntity(),
            (request, id) => new(request.Document, id)),
        Entity<CadOleObject, OleObjectPropertyViewModel>(panel => panel.EntityId, panel => panel.RefreshFromEntity(),
            (request, id) => new(request.Document, id)),
        Entity<CadBlockReference, BlockReferencePropertyViewModel>(panel => panel.EntityId,
            panel => panel.RefreshFromEntity(), (request, id) => new(request.Document, id)),
        // Every other entity kind gets the common panel.
        Entity<CadEntity, CommonEntityPropertyViewModel>(panel => panel.EntityId, panel => panel.RefreshFromEntity(),
            (request, id) => new(request.Document, id)),
        new BlockDefinitionPanelBuilder(),
    ];

    /// <summary>The panel from the first builder that applies, or null when none does.</summary>
    public static ObservableObject? Build(IReadOnlyList<IEntityPropertyPanelBuilder> builders,
        in EntityPropertyPanelRequest request)
    {
        foreach (var builder in builders)
        {
            if (builder.TryBuild(request) is { } panel)
                return panel;
        }
        return null;
    }

    public static bool IsArcDrawingMode(CadCanvasToolMode toolMode) => toolMode is
        CadCanvasToolMode.ArcThreePoint or
        CadCanvasToolMode.ArcStartEndDirection or
        CadCanvasToolMode.ArcStartEndRadius or
        CadCanvasToolMode.ArcCenterStartEnd or
        CadCanvasToolMode.ArcContinue;

    public static bool IsCircleDrawingMode(CadCanvasToolMode toolMode) => toolMode is
        CadCanvasToolMode.CircleCenterRadius or
        CadCanvasToolMode.CircleCenterDiameter or
        CadCanvasToolMode.CircleTwoPoint or
        CadCanvasToolMode.CircleThreePoint;

    public static bool IsEllipseDrawingMode(CadCanvasToolMode toolMode) => toolMode is
        CadCanvasToolMode.EllipseCenter or
        CadCanvasToolMode.EllipseAxisEnd or
        CadCanvasToolMode.EllipseArc;

    private static ToolModePanelBuilder<TPanel> Tool<TPanel>(Func<CadDocumentViewModel, bool> applies,
        Func<TPanel, CadDocumentViewModel> owner, Action<TPanel> refresh, Func<EntityPropertyPanelRequest, TPanel> create)
        where TPanel : ObservableObject => new(applies, owner, refresh, create);

    private static SingleEntityPanelBuilder<TEntity, TPanel> Entity<TEntity, TPanel>(Func<TPanel, EntityId> entityId,
        Action<TPanel> refresh, Func<EntityPropertyPanelRequest, EntityId, TPanel> create)
        where TEntity : CadEntity where TPanel : ObservableObject => new(entityId, refresh, create);
}
