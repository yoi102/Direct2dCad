using System.Globalization;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Lang;

namespace Direct2dCad.CommandLine;

public sealed class CadCommandLineService : ICadCommandLineService
{
    private const string ZoomSyntax = "ZOOM [EXTENTS|PREVIOUS|OBJECT]";
    private readonly CadCommandLineRegistry _registry = new();

    public CadCommandLineService(IEnumerable<ICadCommandLineHandler>? handlers = null)
    {
        RegisterBuiltInHandlers();
        if (handlers is null)
            return;

        foreach (var handler in handlers)
            _registry.Register(handler);
    }

    public IReadOnlyList<CadCommandLineDescriptor> Commands =>
        _registry.Handlers.Select(handler => handler.Descriptor).ToArray();

    public CadCommandLineResult Execute(string? commandLine, ICadCommandLineContext? context)
    {
        commandLine ??= string.Empty;
        // Numbers use the invariant culture (a period for decimals), the same as dynamic input.
        if (context is not null && double.TryParse(commandLine, NumberStyles.Float, CultureInfo.InvariantCulture, out var scalar) && double.IsFinite(scalar))
            return context.SubmitScalarInput(scalar)
                ? Success(CadUiText.Get(LangKeys.L10nTerminalValueAccepted))
                : Failure(context.DrawingInputError ?? CadUiText.Get(LangKeys.L10nTerminalValueRejected));
        if (context is not null && CadCommandLinePointParser.LooksLikePoint(commandLine))
        {
            // "12,5" is X,Y point syntax, not 12.5 with a decimal comma. When the step wants a
            // number, using it as a point would silently do something else, so say so instead.
            if (context.ExpectsScalarInput)
                return Failure(CadUiText.Format(LangKeys.L10nTerminalPointSyntaxForNumberFormat, commandLine.Trim()));
            return ExecutePoint(commandLine, context);
        }

        if (!CadCommandLineSyntax.TryTokenize(commandLine, out var tokens, out var syntaxError))
            return Failure(syntaxError!);
        if (tokens.Length == 0)
            return Failure(CadUiText.Get(LangKeys.L10nTerminalEnterCommand));

        if (!_registry.TryResolve(tokens[0], out var handler) || handler is null)
            return Failure(CadUiText.Format(LangKeys.L10nTerminalUnknownCommandFormat, tokens[0]));

        if (context is null && handler.Descriptor.Name is not ("HELP" or "CLEAR"))
            return Failure(CadUiText.Get(LangKeys.L10nTerminalNoActiveDocument));

        return handler.Execute(new CadCommandLineRequest(
            context ?? NullCadCommandLineContext.Instance,
            tokens.Skip(1).ToArray()));
    }

    public IReadOnlyList<string> Complete(string commandPrefix, int maximumCount = 12)
    {
        if (maximumCount <= 0) return [];
        var text = commandPrefix.TrimStart();
        var separator = text.IndexOfAny([' ', '\t']);
        if (separator < 0) return _registry.Complete(text, maximumCount);
        if (!_registry.TryResolve(text[..separator], out var handler) || handler is null) return [];
        var prefix = text[(separator + 1)..].TrimStart();
        var options = handler.Descriptor.Name switch
        {
            "CIRCLE" => new[] { "RADIUS", "DIAMETER", "2P", "3P" },
            "ARC" => ["3P", "CSE", "SED", "SER", "CONTINUE"],
            "ELLIPSE" => ["CENTER", "AXIS", "ARC"],
            "ZOOM" => ["EXTENTS", "PREVIOUS", "OBJECT"],
            "HELP" => ListedCommands.Select(c => c.Name).ToArray(),
            _ => []
        };
        return options.Where(o => o.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Take(maximumCount).Select(o => $"{handler.Descriptor.Name} {o}").ToArray();
    }

    public string? GetInputHint(string commandText)
    {
        var head = commandText.TrimStart().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return head is not null && _registry.TryResolve(head, out var handler) && handler is not null && !handler.Descriptor.IsHidden
            ? handler.Descriptor.Syntax + " — " + LocalizedDescription(handler.Descriptor) : null;
    }

    private void RegisterBuiltInHandlers()
    {
        foreach (var mode in new[]
        {
            CadCommandLineDrawingMode.Offset,
            CadCommandLineDrawingMode.Trim,
            CadCommandLineDrawingMode.Extend,
            CadCommandLineDrawingMode.Fillet,
            CadCommandLineDrawingMode.Chamfer,
            CadCommandLineDrawingMode.Join,
            CadCommandLineDrawingMode.Break,
            CadCommandLineDrawingMode.RectArray,
            CadCommandLineDrawingMode.PolarArray
        })
            RegisterMode(
                mode.ToString().ToUpperInvariant(),
                "",
                mode.ToString().ToUpperInvariant(),
                "Use the current selection, then follow the step prompt; DONE finishes, Esc cancels the preview.",
                mode);
        Register("HELP", "?", "HELP [command]", "List commands or show command help.", ExecuteHelp);
        Register("CLEAR", "CLS", "CLEAR", "Clear terminal output.", _ => new(true, string.Empty, ClearOutput: true));
        Register("STATUS", "ST", "STATUS", "Show document and interaction status.", request => Success(CadUiText.Format(
            LangKeys.L10nTerminalStatusFormat, request.Context.DocumentName, request.Context.EntityCount,
            request.Context.SelectionCount, ModeName(request.Context.ToolMode))));
        Register(
            "RENDERSTATS",
            "RS",
            "RENDERSTATS",
            "Show renderer workload, retained-cache, and GPU-memory statistics.",
            ExecuteRenderStatistics,
            isHidden: true);
        Register("UNDO", "U", "UNDO", "Undo the last document command.", ExecuteUndo);
        Register("BACK", "UNDOPOINT", "BACK", "Undo the last uncommitted drawing point.", request =>
            request.Context.UndoCurrentDrawingStep()
                ? Success(Direct2dCad.Lang.CadUiText.Get("DrawingStepUndone"))
                : Failure(request.Context.DrawingInputError ?? Direct2dCad.Lang.CadUiText.Get("DrawingNoStepToUndo")));
        Register("REDO", "", "REDO", "Redo the last undone document command.", ExecuteRedo);
        Register("FIT", "ZE", "FIT", "Fit visible content to the viewport.", ExecuteFit);
        Register("ZOOM", "Z", ZoomSyntax,
            "EXTENTS (the default) zooms to the drawing extents, PREVIOUS returns to the previous view, OBJECT zooms to the selection.",
            ExecuteZoom);
        RegisterMode("SELECT", "S", "SELECT", "Enter selection mode.", CadCommandLineDrawingMode.Select);
        Register("SELECTALL", "ALL", "SELECTALL", "Select all selectable entities.", request =>
            Success(CadUiText.Format(LangKeys.L10nTerminalSelectedFormat, request.Context.SelectAll())));
        Register("ERASE", "DELETE, E", "ERASE", "Delete selected entities.", ExecuteErase);
        Register(
            "COPY",
            "CO",
            "COPY",
            "Copy selected entities and dependent block definitions.",
            request => request.Context.CopySelection() is { } summary
                ? Success(CadUiText.Format(LangKeys.L10nTerminalCopiedFormat, FormatClipboardSummary(summary)))
                : Failure(CadUiText.Get(LangKeys.L10nTerminalCopyUnavailable)));
        Register(
            "PASTE",
            "V",
            "PASTE",
            "Start a movable paste preview, including copied block definitions.",
            request => request.Context.BeginPaste() is { } summary
                ? Success(CadUiText.Format(LangKeys.L10nTerminalPastePreviewFormat, FormatClipboardSummary(summary)))
                : Failure(CadUiText.Get(LangKeys.L10nTerminalPasteUnavailable)));
        RegisterMode("LINE", "L", "LINE", "Enter line drawing mode.", CadCommandLineDrawingMode.Line);
        Register("CIRCLE", "C", "CIRCLE [RADIUS|DIAMETER|2P|3P]", "Enter a circle drawing mode.", request =>
            ActivateParsedMode(request, ParseCircleMode(request.Arguments), "CIRCLE [RADIUS|DIAMETER|2P|3P]"));
        Register("ARC", "A", "ARC [3P|CSE|SED|SER|CONTINUE]", "Enter an arc drawing mode.", request =>
            ActivateParsedMode(request, ParseArcMode(request.Arguments), "ARC [3P|CSE|SED|SER|CONTINUE]"));
        Register("ELLIPSE", "EL", "ELLIPSE [CENTER|AXIS|ARC]", "Enter an ellipse drawing mode.", request =>
            ActivateParsedMode(request, ParseEllipseMode(request.Arguments), "ELLIPSE [CENTER|AXIS|ARC]"));
        RegisterMode("RECTANGLE", "REC", "RECTANGLE", "Enter rectangle drawing mode.", CadCommandLineDrawingMode.Rectangle);
        RegisterMode("POLYLINE", "PL", "POLYLINE", "Enter polyline drawing mode.", CadCommandLineDrawingMode.Polyline);
        RegisterMode("POLYGON", "POL", "POLYGON", "Enter polygon drawing mode.", CadCommandLineDrawingMode.Polygon);
        RegisterMode("SPLINE", "SPL", "SPLINE", "Enter fit-point spline drawing mode.", CadCommandLineDrawingMode.Spline);
        RegisterMode("SPLINECV", "SPLCV", "SPLINECV", "Enter control-point spline drawing mode.", CadCommandLineDrawingMode.SplineCv);
        RegisterMode("TEXT", "T", "TEXT", "Enter text drawing mode.", CadCommandLineDrawingMode.Text);
        RegisterMode("ORIGIN", "OR", "ORIGIN", "Enter origin placement mode.", CadCommandLineDrawingMode.SetOrigin);
        RegisterMode("MVIEW", "MV", "MVIEW", "Create and adjust a paper-space model viewport.", CadCommandLineDrawingMode.LayoutViewport);
        RegisterMode("MOVE", "M", "MOVE", "Move selected objects by base point and displacement.", CadCommandLineDrawingMode.Move);
        RegisterMode("COPYOBJ", "CP, DUP, DUPLICATE", "COPYOBJ", "Copy selected objects interactively by base point.", CadCommandLineDrawingMode.Copy);
        RegisterMode("ROTATE", "RO", "ROTATE", "Rotate selected objects around a base point.", CadCommandLineDrawingMode.Rotate);
        RegisterMode("SCALE", "SC", "SCALE", "Scale selected objects about a base point.", CadCommandLineDrawingMode.Scale);
        RegisterMode("MIRROR", "MI", "MIRROR", "Mirror selected objects across a two-point axis.", CadCommandLineDrawingMode.Mirror);
        RegisterMode("MATCHPROP", "MA", "MATCHPROP", "Copy layer, stroke, and fill properties from one entity to others.", CadCommandLineDrawingMode.MatchProperties);
        RegisterMode("MEASURE", "DI, DIST", "MEASURE", "Measure distances, angles, and areas interactively.", CadCommandLineDrawingMode.Measure);
        Register("EXPLODE", "X", "EXPLODE", "Explode selected blocks, polylines, rectangles, paths, or regions.", ExecuteExplode);
        Register("PURGE", "PU", "PURGE", "Remove unused blocks, layers, styles, hatch patterns, and line types.", ExecutePurge);
        Register("INSERT", "I", "INSERT <block>", "Begin interactive insertion for a named block definition.", ExecuteInsert);
        Register("LOCK", "", "LOCK", "Lock the selected entities so they cannot be edited.", request => ExecuteLock(request, true));
        Register("UNLOCK", "", "UNLOCK", "Unlock the selected entities.", request => ExecuteLock(request, false));
        RegisterMode("DIMLINEAR", "DIM", "DIMLINEAR", "Create a horizontal dimension.", CadCommandLineDrawingMode.DimLinearX);
        RegisterMode("DIMVERTICAL", "", "DIMVERTICAL", "Create a vertical dimension.", CadCommandLineDrawingMode.DimLinearY);
        RegisterMode("DIMALIGNED", "", "DIMALIGNED", "Create an aligned dimension.", CadCommandLineDrawingMode.DimAligned);
        RegisterMode("DIMRADIUS", "", "DIMRADIUS", "Choose a circle or arc and place a radius dimension.", CadCommandLineDrawingMode.DimRadius);
        RegisterMode("DIMDIAMETER", "", "DIMDIAMETER", "Choose a circle or arc and place a diameter dimension.", CadCommandLineDrawingMode.DimDiameter);
        RegisterMode("DIMANGULAR", "", "DIMANGULAR", "Choose a vertex and two ray points, then place the angle.", CadCommandLineDrawingMode.DimAngular);
        RegisterMode("LEADER", "", "LEADER", "Create a leader with override text.", CadCommandLineDrawingMode.Leader);
        Register("DONE", "D", "DONE", "Finish or advance the current interaction step.", request =>
            request.Context.CompleteCurrentDrawing()
                ? Success(CadUiText.Get(LangKeys.L10nTerminalStepAccepted))
                : Failure(request.Context.DrawingInputError ?? CadUiText.Get(LangKeys.L10nTerminalStepIncomplete)));
        Register("CANCEL", "ESC", "CANCEL", "Cancel the current interaction and select.", request =>
        {
            request.Context.Cancel();
            return Success(CadUiText.Get(LangKeys.L10nTerminalInteractionCancelled));
        });
    }

    private void Register(
        string name,
        string aliases,
        string syntax,
        string description,
        Func<CadCommandLineRequest, CadCommandLineResult> execute,
        bool isHidden = false)
    {
        _registry.Register(new DelegateCommandLineHandler(
            new CadCommandLineDescriptor(name, aliases, syntax, description, isHidden),
            request => request.Arguments.Count > (name is "HELP" or "ZOOM" or "CIRCLE" or "ARC" or "ELLIPSE" or "INSERT" ? 1 : 0)
                ? Usage(syntax) : execute(request)));
    }

    private void RegisterMode(
        string name,
        string aliases,
        string syntax,
        string description,
        CadCommandLineDrawingMode mode)
    {
        Register(name, aliases, syntax, description, request => ActivateMode(request.Context, mode));
    }

    private CadCommandLineResult ExecuteHelp(CadCommandLineRequest request)
    {
        if (request.Arguments.Count > 0)
        {
            if (!_registry.TryResolve(request.Arguments[0], out var handler) || handler is null)
                return Failure(CadUiText.Format(LangKeys.L10nTerminalUnknownHelpFormat, request.Arguments[0]));

            return Success(FormatHelp(handler.Descriptor));
        }

        return Success(
            Direct2dCad.Lang.CadUiText.Get("HelpAvailableCommands") + Environment.NewLine +
            string.Join(Environment.NewLine, ListedCommands.Select(FormatHelp)) + Environment.NewLine +
            Direct2dCad.Lang.CadUiText.Get("HelpCoordinateExamples"));
    }

    private static CadCommandLineResult ExecuteUndo(CadCommandLineRequest request)
    {
        if (!request.Context.CanUndo)
            return Failure(CadUiText.Get(LangKeys.L10nTerminalNothingToUndo));

        request.Context.Undo();
        return Success(CadUiText.Get(LangKeys.L10nTerminalUndoCompleted));
    }

    private static CadCommandLineResult ExecuteRedo(CadCommandLineRequest request)
    {
        if (!request.Context.CanRedo)
            return Failure(CadUiText.Get(LangKeys.L10nTerminalNothingToRedo));

        request.Context.Redo();
        return Success(CadUiText.Get(LangKeys.L10nTerminalRedoCompleted));
    }

    private static CadCommandLineResult ExecuteFit(CadCommandLineRequest request)
    {
        request.Context.FitToWindow();
        return Success(CadUiText.Get(LangKeys.L10nTerminalViewFitted));
    }

    private static CadCommandLineResult ExecuteZoom(CadCommandLineRequest request)
    {
        if (request.Arguments.Count == 0 ||
            CadCommandLineSyntax.NormalizeCommandName(request.Arguments[0]) is "E" or "EXTENTS")
        {
            return ExecuteFit(request);
        }

        var option = CadCommandLineSyntax.NormalizeCommandName(request.Arguments[0]);
        if (option is "P" or "PREV" or "PREVIOUS")
        {
            return request.Context.ZoomPrevious()
                ? Success(CadUiText.Get(LangKeys.L10nTerminalViewRestored))
                : Failure(CadUiText.Get(LangKeys.L10nTerminalNoPreviousView));
        }
        if (option is "O" or "OBJ" or "OBJECT" or "S" or "SEL" or "SELECTION")
        {
            return request.Context.ZoomToSelection()
                ? Success(CadUiText.Get(LangKeys.L10nTerminalViewFitted))
                : Failure(CadUiText.Get(LangKeys.L10nTerminalNothingSelected));
        }

        return Usage(ZoomSyntax);
    }

    // Edits report in the command line only, like ERASE; the context says what happened or why nothing did.
    private static CadCommandLineResult ExecuteExplode(CadCommandLineRequest request) =>
        request.Context.IsReadOnly ? ReadOnly() : request.Context.ExplodeSelection();

    private static CadCommandLineResult ExecutePurge(CadCommandLineRequest request) =>
        request.Context.IsReadOnly ? ReadOnly() : request.Context.PurgeUnused();

    private static CadCommandLineResult ExecuteLock(CadCommandLineRequest request, bool isLocked) =>
        request.Context.IsReadOnly ? ReadOnly() : request.Context.SetSelectionLocked(isLocked);

    private static CadCommandLineResult ExecuteInsert(CadCommandLineRequest request)
    {
        if (request.Arguments.Count == 0 || string.IsNullOrWhiteSpace(request.Arguments[0]))
            return Usage("INSERT <block>");
        if (request.Context.IsReadOnly)
            return ReadOnly();
        return request.Context.BeginBlockInsertionByName(request.Arguments[0])
            ? Success(CadUiText.Format(LangKeys.L10nTerminalModeActiveFormat, ModeName(CadCommandLineDrawingMode.InsertBlock)))
            : Failure(CadUiText.Format(LangKeys.L10nTerminalBlockNotFoundFormat, request.Arguments[0]));
    }

    private static CadCommandLineResult ReadOnly() => Failure(CadUiText.Get(LangKeys.CompatibilityReadOnly));

    private static CadCommandLineResult ExecuteErase(CadCommandLineRequest request)
    {
        if (request.Context.IsReadOnly)
            return ReadOnly();
        var selectedCount = request.Context.SelectionCount;
        var count = request.Context.DeleteSelection();
        if (count > 0)
            return Success(CadUiText.Format(LangKeys.L10nTerminalDeletedFormat, count));
        return Failure(selectedCount > 0
            ? CadUiText.Get(LangKeys.L10nTerminalSelectionLocked)
            : CadUiText.Get(LangKeys.L10nTerminalNothingSelected));
    }

    private static CadCommandLineResult ExecuteRenderStatistics(CadCommandLineRequest request)
    {
        if (request.Context.GetRenderStatistics() is not { } statistics)
            return Failure(CadUiText.Get(LangKeys.L10nTerminalRenderStatisticsUnavailable));

        return Success(string.Join(Environment.NewLine,
            $"Frame: {statistics.FramesPerSecond:F1} FPS | avg {statistics.AverageFrameMilliseconds:F2} ms | " +
            $"last {statistics.LastRenderMilliseconds:F2} ms | " +
            $"{(statistics.IsFullFrame ? "full" : "partial")} ({statistics.DirtyRegionCount} dirty)",
            $"Scene: passes {statistics.ScenePassCount} | visible {statistics.VisibleEntityCount} | " +
            $"submissions {statistics.EntitySubmissionCount} | fallback {statistics.FallbackEntityCount}",
            $"Timing: cache {statistics.CachePreparationMilliseconds:F2} ms | " +
            $"background {statistics.BackgroundRenderMilliseconds:F2} ms | " +
            $"entities {statistics.EntityRenderMilliseconds:F2} ms | " +
            $"transient {statistics.TransientRenderMilliseconds:F2} ms | " +
            $"selection {statistics.SelectionRenderMilliseconds:F2} ms",
            $"Timing I/O: OLE prepare {statistics.OlePreparationMilliseconds:F2} ms | " +
            $"surface draw {statistics.SurfaceDrawMilliseconds:F2} ms",
            $"Parallel rendering: frames {statistics.ParallelFrameCount} | " +
            $"workers {statistics.ParallelWorkerCount} | " +
            $"entities {statistics.ParallelEntityCount} | " +
            $"render {statistics.ParallelRenderMilliseconds:F2} ms | " +
            $"worker GPU cache {FormatBytes(statistics.ParallelGpuCacheBytes)}",
            $"Blocks: refs {statistics.BlockReferenceCount} | expanded {statistics.ExpandedBlockEntityCount} | " +
            $"definition CL replay/build {statistics.BlockDefinitionCommandListReplayCount}/" +
            $"{statistics.BlockDefinitionCommandListBuildCount}",
            $"Retained: scene CL replay/build {statistics.CommandListReplayCount}/{statistics.CommandListBuildCount} | " +
            $"selection {statistics.SelectionCommandListReplayCount}/{statistics.SelectionCommandListBuildCount} | " +
            $"tiles {statistics.TileReplayCount}/{statistics.TileBuildCount}",
            $"Geometry realization: fill {statistics.GeometryRealizationFillDrawCount} | " +
            $"stroke {statistics.GeometryRealizationStrokeDrawCount} | " +
            $"hit/miss {statistics.GeometryRealizationCacheHitCount}/{statistics.GeometryRealizationCacheMissCount} | " +
            $"build/fallback {statistics.GeometryRealizationBuildCount}/{statistics.GeometryRealizationFallbackCount} | " +
            $"build {statistics.GeometryRealizationBuildMilliseconds:F2} ms",
            $"Hatch/OLE: lines {statistics.HatchLineSubmissionCount} | " +
            $"simplified families {statistics.HatchSimplifiedLineFamilyCount} | " +
            $"OLE tile builds {statistics.OleTileBuildCount}",
            $"GPU cache: {FormatBytes(statistics.GpuCacheBytes)} current | " +
            $"{FormatBytes(statistics.GpuCachePeakBytes)} peak | " +
            $"{FormatBytes(statistics.GpuCacheBudgetBytes)} budget | " +
            $"evictions {statistics.GpuCacheEvictionCount}",
            $"  scene tiles {FormatBytes(statistics.SceneTileCacheBytes)} | " +
            $"scene CL {FormatBytes(statistics.CommandListCacheBytes)} | " +
            $"selection CL {FormatBytes(statistics.SelectionCommandListCacheBytes)} | " +
            $"block CL {FormatBytes(statistics.BlockDefinitionCacheBytes)}",
            $"  realizations {FormatBytes(statistics.GeometryRealizationCacheBytes)} | " +
            $"hatch tiles {FormatBytes(statistics.HatchTileCacheBytes)} | " +
            $"images {FormatBytes(statistics.ImageBitmapCacheBytes)} | " +
            $"OLE tiles {FormatBytes(statistics.OleTileCacheBytes)} | " +
            $"grid tiles {FormatBytes(statistics.GridTileCacheBytes)} | " +
            $"transient CL {FormatBytes(statistics.TransientGroupCacheBytes)}",
            $"Retained estimates: document {FormatBytes(statistics.DocumentRetainedCacheBytes)}/" +
            $"{FormatBytes(statistics.DocumentRetainedCacheLimitBytes)} ({statistics.DocumentRendererCount} renderers) | " +
            $"process {FormatBytes(statistics.ProcessRetainedCacheBytes)}/" +
            $"{FormatBytes(statistics.ProcessRetainedCacheLimitBytes)} ({statistics.RenderSessionCount} documents) | " +
            "excludes active frame resources and presentation surfaces"));
    }

    private static string FormatBytes(long bytes)
    {
        const double kib = 1024.0;
        const double mib = kib * 1024.0;
        const double gib = mib * 1024.0;
        return bytes >= gib
            ? $"{bytes / gib:F2} GiB"
            : bytes >= mib
                ? $"{bytes / mib:F1} MiB"
                : bytes >= kib
                    ? $"{bytes / kib:F1} KiB"
                    : $"{bytes} B";
    }

    private static CadCommandLineResult ActivateMode(
        ICadCommandLineContext context,
        CadCommandLineDrawingMode mode)
    {
        return context.TrySetToolMode(mode)
            ? Success(CadUiText.Format(LangKeys.L10nTerminalModeActiveFormat, ModeName(mode)))
            : Failure(context.DrawingInputError ?? CadUiText.Format(LangKeys.L10nTerminalModeUnavailableFormat, ModeName(mode)));
    }

    private static CadCommandLineResult ActivateParsedMode(CadCommandLineRequest request,
        CadCommandLineDrawingMode? mode, string syntax) => mode is { } value
        ? ActivateMode(request.Context, value) : Usage(syntax);

    private static CadCommandLineResult ExecutePoint(string commandLine, ICadCommandLineContext context)
    {
        if (!CadCommandLinePointParser.TryParse(
                commandLine,
                context.LastInputPoint,
                context.Unit,
                out var point,
                out var error))
        {
            return Failure(error ?? CadUiText.Get(LangKeys.L10nTerminalInvalidPoint));
        }

        // Echo in the same invariant format the user types; a decimal comma would read as X,Y.
        return context.SubmitDrawingPoint(point)
            ? Success(CadUiText.Format(LangKeys.L10nTerminalPointAcceptedFormat, string.Create(CultureInfo.InvariantCulture,
                $"{CadUnitConversion.FromMillimeters(point.X, context.Unit):G10},{CadUnitConversion.FromMillimeters(point.Y, context.Unit):G10}")))
            : Failure(context.DrawingInputError ?? CadUiText.Get(LangKeys.L10nTerminalPointRejected));
    }

    private static CadCommandLineDrawingMode? ParseCircleMode(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0)
            return CadCommandLineDrawingMode.CircleCenterRadius;

        return CadCommandLineSyntax.NormalizeCommandName(arguments[0]) switch
        {
            "D" or "DIAMETER" => CadCommandLineDrawingMode.CircleCenterDiameter,
            "2P" or "TWOPOINT" => CadCommandLineDrawingMode.CircleTwoPoint,
            "3P" or "THREEPOINT" => CadCommandLineDrawingMode.CircleThreePoint,
            "R" or "RADIUS" => CadCommandLineDrawingMode.CircleCenterRadius,
            _ => null
        };
    }

    private static CadCommandLineDrawingMode? ParseEllipseMode(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0)
            return CadCommandLineDrawingMode.EllipseCenter;

        return CadCommandLineSyntax.NormalizeCommandName(arguments[0]) switch
        {
            "AXIS" or "END" => CadCommandLineDrawingMode.EllipseAxisEnd,
            "ARC" => CadCommandLineDrawingMode.EllipseArc,
            "CENTER" => CadCommandLineDrawingMode.EllipseCenter,
            _ => null
        };
    }

    private static CadCommandLineDrawingMode? ParseArcMode(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0)
            return CadCommandLineDrawingMode.ArcThreePoint;

        return CadCommandLineSyntax.NormalizeCommandName(arguments[0]) switch
        {
            "SED" => CadCommandLineDrawingMode.ArcStartEndDirection,
            "SER" or "SEA" => CadCommandLineDrawingMode.ArcStartEndRadius,
            "CSE" or "CSA" or "CSL" or "SCE" or "SCA" or "SCL" => CadCommandLineDrawingMode.ArcCenterStartEnd,
            "CONTINUE" or "CON" => CadCommandLineDrawingMode.ArcContinue,
            "3P" => CadCommandLineDrawingMode.ArcThreePoint,
            _ => null
        };
    }

    private static string FormatHelp(CadCommandLineDescriptor command)
    {
        var aliases = string.IsNullOrWhiteSpace(command.Aliases)
            ? string.Empty
            : $" ({command.Aliases})";
        return $"  {command.Syntax}{aliases} - {LocalizedDescription(command)}";
    }

    private static string LocalizedDescription(CadCommandLineDescriptor command) =>
        CadUiText.GetOrDefault("Help" + command.Name, CadUiText.GetOrDefault("L10nHelp" + command.Name, command.Description));

    private static string FormatClipboardSummary(CadCommandLineClipboardSummary summary)
    {
        static string Count(int count, string one, string many) =>
            count == 1 ? CadUiText.Get(one) : CadUiText.Format(many, count);
        var parts = new List<string>
        {
            Count(summary.EntityCount, LangKeys.L10nTerminalEntityOne, LangKeys.L10nTerminalEntitiesFormat)
        };
        if (summary.BlockReferenceCount > 0)
            parts.Add(Count(summary.BlockReferenceCount, LangKeys.L10nTerminalBlockReferenceOne, LangKeys.L10nTerminalBlockReferencesFormat));
        if (summary.BlockDefinitionCount > 0)
            parts.Add(Count(summary.BlockDefinitionCount, LangKeys.L10nTerminalBlockDefinitionOne, LangKeys.L10nTerminalBlockDefinitionsFormat));

        return string.Join(CadUiText.Get(LangKeys.L10nTerminalListSeparator), parts);
    }

    private static CadCommandLineResult Success(string message) => new(true, message);

    private static CadCommandLineResult Usage(string syntax) => Failure(CadUiText.Format(LangKeys.L10nTerminalUsageFormat, syntax));

    // A tool mode reads as its full mode label when a dedicated key exists, otherwise its resource name.
    private static string ModeName(CadCommandLineDrawingMode mode) =>
        CadUiText.GetOrDefault("L10nMode" + mode, CadUiText.GetOrDefault(mode.ToString(), mode.ToString()));

    // Developer commands (RENDERSTATS) still run, but HELP and completion do not offer them.
    private IEnumerable<CadCommandLineDescriptor> ListedCommands => Commands.Where(command => !command.IsHidden);

    private static CadCommandLineResult Failure(string message) => new(false, message);

    private sealed class DelegateCommandLineHandler(
        CadCommandLineDescriptor descriptor,
        Func<CadCommandLineRequest, CadCommandLineResult> execute) : ICadCommandLineHandler
    {
        public CadCommandLineDescriptor Descriptor { get; } = descriptor;

        public CadCommandLineResult Execute(CadCommandLineRequest request) => execute(request);
    }

    private sealed class NullCadCommandLineContext : ICadCommandLineContext
    {
        public static NullCadCommandLineContext Instance { get; } = new();
        public string DocumentName => string.Empty;
        public int EntityCount => 0;
        public int SelectionCount => 0;
        public CadCommandLineDrawingMode ToolMode => CadCommandLineDrawingMode.Select;
        public bool CanUndo => false;
        public bool CanRedo => false;
        public CadCommandLinePoint? LastInputPoint => null;
        public CadUnit Unit => CadUnit.Millimeter;
        public void SetToolMode(CadCommandLineDrawingMode mode) { }
        public void Cancel() { }
        public void Undo() { }
        public void Redo() { }
        public void FitToWindow() { }
        public int SelectAll() => 0;
        public int DeleteSelection() => 0;
        public CadCommandLineClipboardSummary? CopySelection() => null;
        public CadCommandLineClipboardSummary? BeginPaste() => null;
        public bool SubmitDrawingPoint(CadCommandLinePoint point) => false;
        public bool CompleteCurrentDrawing() => false;
        public CadCommandLineRenderStatistics? GetRenderStatistics() => null;
    }
}
