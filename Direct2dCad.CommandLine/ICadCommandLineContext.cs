using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Lang;

namespace Direct2dCad.CommandLine;

public interface ICadCommandLineContext
{
    string DocumentName { get; }
    int EntityCount { get; }
    int SelectionCount { get; }
    CadCommandLineDrawingMode ToolMode { get; }
    bool CanUndo { get; }
    bool CanRedo { get; }
    CadCommandLinePoint? LastInputPoint { get; }
    CadUnit Unit => CadUnit.Millimeter;
    string? DrawingInputError => null;
    /// <summary>
    /// True when the current step takes a number (a distance or radius) as its typed input.
    /// Typed "X,Y" text is then reported as an error instead of being used as a point.
    /// </summary>
    bool ExpectsScalarInput => false;

    void SetToolMode(CadCommandLineDrawingMode mode);
    bool TrySetToolMode(CadCommandLineDrawingMode mode)
    {
        SetToolMode(mode);
        return ToolMode == mode;
    }
    void Cancel();
    void Undo();
    bool UndoCurrentDrawingStep() => false;
    void Redo();
    void FitToWindow();
    bool ZoomPrevious() => false;
    bool ZoomToSelection() => false;
    int SelectAll();
    int DeleteSelection();
    /// <summary>True when the drawing cannot be edited; edit commands then say so instead of trying.</summary>
    bool IsReadOnly => false;
    /// <summary>Explodes the selection. The message says what was exploded, or why nothing was.</summary>
    CadCommandLineResult ExplodeSelection() => new(false, CadUiText.Get("NothingToExplode"));
    /// <summary>Removes unused items. The message says what was removed, or that nothing was unused.</summary>
    CadCommandLineResult PurgeUnused() => new(false, CadUiText.Get("NothingToPurge"));
    /// <summary>Locks or unlocks the selected entities in one undo step. The message says how many changed.</summary>
    CadCommandLineResult SetSelectionLocked(bool isLocked) => new(false, CadUiText.Get(LangKeys.L10nTerminalNothingSelected));
    bool BeginBlockInsertionByName(string blockName) => false;
    CadCommandLineClipboardSummary? CopySelection();
    CadCommandLineClipboardSummary? BeginPaste();
    bool SubmitDrawingPoint(CadCommandLinePoint point);
    bool SubmitScalarInput(double value) => false;
    bool CompleteCurrentDrawing();
    CadCommandLineRenderStatistics? GetRenderStatistics();
}

public sealed record CadCommandLineClipboardSummary(
    int EntityCount,
    int BlockReferenceCount,
    int BlockDefinitionCount);

public sealed record CadCommandLineRenderStatistics(
    double FramesPerSecond,
    double AverageFrameMilliseconds,
    double LastRenderMilliseconds,
    bool IsFullFrame,
    int DirtyRegionCount,
    int ScenePassCount,
    int VisibleEntityCount,
    int EntitySubmissionCount,
    int BlockReferenceCount,
    int ExpandedBlockEntityCount,
    int BlockDefinitionCommandListReplayCount,
    int BlockDefinitionCommandListBuildCount,
    int SelectionEntityCount,
    int SelectionCommandListReplayCount,
    int SelectionCommandListBuildCount,
    int CommandListReplayCount,
    int CommandListBuildCount,
    int TileReplayCount,
    int TileBuildCount,
    int FallbackEntityCount,
    int GeometryRealizationFillDrawCount,
    int GeometryRealizationStrokeDrawCount,
    int GeometryRealizationBuildCount,
    int GeometryRealizationFallbackCount,
    int GeometryRealizationCacheHitCount,
    int GeometryRealizationCacheMissCount,
    double GeometryRealizationBuildMilliseconds,
    long HatchLineSubmissionCount,
    int HatchSimplifiedLineFamilyCount,
    int OleTileBuildCount,
    long SceneTileCacheBytes,
    long CommandListCacheBytes,
    long SelectionCommandListCacheBytes,
    long BlockDefinitionCacheBytes,
    long GeometryRealizationCacheBytes,
    long HatchTileCacheBytes,
    long ImageBitmapCacheBytes,
    long OleTileCacheBytes,
    long GpuCacheBytes,
    long GpuCachePeakBytes,
    long GpuCacheBudgetBytes,
    int GpuCacheEvictionCount,
    double CachePreparationMilliseconds,
    double BackgroundRenderMilliseconds,
    double EntityRenderMilliseconds,
    double TransientRenderMilliseconds,
    double SelectionRenderMilliseconds,
    double OlePreparationMilliseconds,
    double SurfaceDrawMilliseconds,
    int ParallelFrameCount,
    int ParallelWorkerCount,
    int ParallelEntityCount,
    double ParallelRenderMilliseconds,
    long ParallelGpuCacheBytes)
{
    public long GridTileCacheBytes { get; init; }
    public long TransientGroupCacheBytes { get; init; }
    public long DocumentRetainedCacheBytes { get; init; }
    public long DocumentRetainedCacheLimitBytes { get; init; }
    public long ProcessRetainedCacheBytes { get; init; }
    public long ProcessRetainedCacheLimitBytes { get; init; }
    public int RenderSessionCount { get; init; }
    public int DocumentRendererCount { get; init; }
}
