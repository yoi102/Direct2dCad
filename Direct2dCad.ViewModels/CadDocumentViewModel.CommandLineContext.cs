using Direct2dCad.CommandLine;
using Direct2dCad.Commands.Clipboard;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Enums;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel
{
    string ICadCommandLineContext.DocumentName => CadEditor.Document.Name;

    int ICadCommandLineContext.EntityCount => CadEditor.Document.Entities.Values.Count(entity => !entity.IsErased);

    int ICadCommandLineContext.SelectionCount => CadEditor.Selection.EntityIds.Count;

    CadCommandLineDrawingMode ICadCommandLineContext.ToolMode =>
        Enum.Parse<CadCommandLineDrawingMode>(CadCanvasToolMode.ToString());

    bool ICadCommandLineContext.CanUndo => CadEditor.DocumentCommands.CanUndo;

    bool ICadCommandLineContext.CanRedo => CadEditor.DocumentCommands.CanRedo;

    CadCommandLinePoint? ICadCommandLineContext.LastInputPoint => _lastCommandLineInputPoint;

    CadUnit ICadCommandLineContext.Unit => CadEditor.Document.DocumentSettings.Unit;

    void ICadCommandLineContext.SetToolMode(CadCommandLineDrawingMode mode)
    {
        if (mode == CadCommandLineDrawingMode.LayoutViewport)
        {
            BeginLayoutViewportCreation();
            return;
        }
        SetToolMode(Enum.Parse<CadCanvasToolMode>(mode.ToString()));
    }

    bool ICadCommandLineContext.TrySetToolMode(CadCommandLineDrawingMode mode)
    {
        if (!CanEditDocument && mode is not (CadCommandLineDrawingMode.Select or CadCommandLineDrawingMode.Measure))
        {
            StepInputError = CadUiText.Get(Direct2dCad.Lang.LangKeys.CompatibilityReadOnly);
            return false;
        }
        if (mode == CadCommandLineDrawingMode.LayoutViewport && ActiveLayoutId is null)
        {
            StepInputError = CadUiText.Get(LangKeys.MviewNeedsPaperLayout);
            return false;
        }
        ((ICadCommandLineContext)this).SetToolMode(mode);
        return ((ICadCommandLineContext)this).ToolMode == mode;
    }

    void ICadCommandLineContext.Cancel() => Escape();

    void ICadCommandLineContext.Undo() => Undo();

    bool ICadCommandLineContext.UndoCurrentDrawingStep() => UndoCurrentDrawingStep().Handled;

    void ICadCommandLineContext.Redo() => Redo();

    void ICadCommandLineContext.FitToWindow() => FitToWindow();

    // The view history, not the editor history: that one also holds clicks and box selections.
    bool ICadCommandLineContext.ZoomPrevious() => RestorePreviousView();

    bool ICadCommandLineContext.ZoomToSelection() => ZoomToSelection().Handled;

    bool ICadCommandLineContext.IsReadOnly => !CanEditDocument;

    // The command line shows the outcome in its own output, so these edits do not also raise a snackbar.
    CadCommandLineResult ICadCommandLineContext.ExplodeSelection()
    {
        var message = "";
        var (exploded, _) = ExplodeSelection((text, _) => message = text);
        return new(exploded > 0, message);
    }

    CadCommandLineResult ICadCommandLineContext.PurgeUnused()
    {
        var message = "";
        var command = PurgeUnused((text, _) => message = text);
        return new(command is { TotalPurgedCount: > 0 }, message);
    }

    CadCommandLineResult ICadCommandLineContext.SetSelectionLocked(bool isLocked)
    {
        var (succeeded, message) = SetSelectionLocked(isLocked);
        return new(succeeded, message);
    }

    bool ICadCommandLineContext.BeginBlockInsertionByName(string blockName) => TryBeginBlockInsertionByName(blockName);

    int ICadCommandLineContext.SelectAll()
    {
        var entityIds = GetSelectableEntityIds();
        SelectAllEntities();
        return entityIds.Length;
    }

    int ICadCommandLineContext.DeleteSelection()
    {
        var deletableCount = CadEditor.Selection.EntityIds.Count(entityId =>
            CadEditor.Document.TryGetEntity(entityId, out var entity) &&
            entity is not null &&
            CadEntityAccessPolicy.IsEditable(CadEditor.Document, entity));
        if (deletableCount == 0)
            return 0;
        return DeleteSelection().Handled ? deletableCount : 0;
    }

    CadCommandLineClipboardSummary? ICadCommandLineContext.CopySelection()
    {
        if (CadEditor.Selection.EntityIds.Count == 0)
            return null;

        return CreateClipboardSummary(CopySelection());
    }

    CadCommandLineClipboardSummary? ICadCommandLineContext.BeginPaste()
    {
        return BeginClipboardPastePreview().Handled
            ? CreateClipboardSummary(_paste.Snapshot)
            : null;
    }

    bool ICadCommandLineContext.SubmitDrawingPoint(CadCommandLinePoint point) =>
        HandleDrawingWorldPoint(new CadPointD(point.X, point.Y));

    string? ICadCommandLineContext.DrawingInputError => string.IsNullOrEmpty(StepInputError) ? null : StepInputError;

    // Once Fillet/Chamfer has its curves, typed input sets the size; a point there carries no
    // information and would just commit with the current size, so "12,5" is a mistyped 12.5.
    // Offset's side step is different: a typed point picks the side.
    bool ICadCommandLineContext.ExpectsScalarInput =>
        HasCornerParameters && !IsPastePreviewActive && EditPromptKey == "EditConfirmCorner";

    bool ICadCommandLineContext.CompleteCurrentDrawing() => CompleteCurrentDrawing().Handled && string.IsNullOrEmpty(StepInputError);

    CadCommandLineRenderStatistics? ICadCommandLineContext.GetRenderStatistics()
    {
        var statistics = RenderSession.RenderStatistics;
        return new CadCommandLineRenderStatistics(
            RenderSession.FramesPerSecond,
            RenderSession.AverageFrameRenderTimeMilliseconds,
            statistics.RenderDurationMilliseconds,
            statistics.IsFullFrame,
            statistics.DirtyRegionCount,
            statistics.ScenePassCount,
            statistics.VisibleEntityCount,
            statistics.EntitySubmissionCount,
            statistics.BlockReferenceCount,
            statistics.ExpandedBlockEntityCount,
            statistics.BlockDefinitionCommandListReplayCount,
            statistics.BlockDefinitionCommandListBuildCount,
            statistics.SelectionEntityCount,
            statistics.SelectionCommandListReplayCount,
            statistics.SelectionCommandListBuildCount,
            statistics.CommandListReplayCount,
            statistics.CommandListBuildCount,
            statistics.TileReplayCount,
            statistics.TileBuildCount,
            statistics.FallbackEntityCount,
            statistics.GeometryRealizationFillDrawCount,
            statistics.GeometryRealizationStrokeDrawCount,
            statistics.GeometryRealizationBuildCount,
            statistics.GeometryRealizationFallbackCount,
            statistics.GeometryRealizationCacheHitCount,
            statistics.GeometryRealizationCacheMissCount,
            statistics.GeometryRealizationBuildMilliseconds,
            statistics.HatchLineSubmissionCount,
            statistics.HatchSimplifiedLineFamilyCount,
            statistics.OleTileBuildCount,
            statistics.SceneTileCacheBytes,
            statistics.CommandListCacheBytes,
            statistics.SelectionCommandListCacheBytes,
            statistics.BlockDefinitionCacheBytes,
            statistics.GeometryRealizationCacheBytes,
            statistics.HatchTileCacheBytes,
            statistics.ImageBitmapCacheBytes,
            statistics.OleTileCacheBytes,
            statistics.GpuCacheBytes,
            statistics.GpuCachePeakBytes,
            statistics.GpuCacheBudgetBytes,
            statistics.GpuCacheEvictionCount,
            statistics.CachePreparationMilliseconds,
            statistics.BackgroundRenderMilliseconds,
            statistics.EntityRenderMilliseconds,
            statistics.TransientRenderMilliseconds,
            statistics.SelectionRenderMilliseconds,
            statistics.OlePreparationMilliseconds,
            statistics.SurfaceDrawMilliseconds,
            statistics.ParallelFrameCount,
            statistics.ParallelWorkerCount,
            statistics.ParallelEntityCount,
            statistics.ParallelRenderMilliseconds,
            statistics.ParallelGpuCacheBytes)
        {
            GridTileCacheBytes = statistics.GridTileCacheBytes,
            TransientGroupCacheBytes = statistics.TransientGroupCacheBytes,
            DocumentRetainedCacheBytes = RenderSession.ResourceStatistics.EstimatedRetainedCacheBytes,
            DocumentRetainedCacheLimitBytes = RenderSession.ResourceStatistics.RetainedCacheLimitBytes,
            ProcessRetainedCacheBytes = RenderSession.ProcessResourceStatistics.EstimatedRetainedCacheBytes,
            ProcessRetainedCacheLimitBytes = RenderSession.ProcessResourceStatistics.RetainedCacheLimitBytes,
            RenderSessionCount = RenderSession.ProcessResourceStatistics.DocumentCount,
            DocumentRendererCount = RenderSession.ResourceStatistics.RendererCount
        };
    }

    private static CadCommandLineClipboardSummary? CreateClipboardSummary(CadClipboardSnapshot? snapshot)
    {
        return snapshot is null
            ? null
            : new CadCommandLineClipboardSummary(
                snapshot.Items.Count,
                snapshot.Items.Count(item => item.Entity is CadBlockReferenceClipboardSnapshot),
                snapshot.BlockDefinitions.Count);
    }
}
