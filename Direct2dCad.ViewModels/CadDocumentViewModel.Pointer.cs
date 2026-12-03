using Direct2dCad.CommandLine;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.Editor.Commands;
using Direct2dCad.Lang;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.ViewModels.Enums;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel
{
    public CadCanvasInteractionResult PointerDown(
        CadPointD screen,
        CadCanvasPointerButton button,
        bool forcePan,
        CadCanvasInputModifiers modifiers = CadCanvasInputModifiers.None)
    {
        LastInteractionAtUtc = DateTimeOffset.UtcNow;
        _currentMousePoint = screen;
        UpdatePointerWorldStatus(screen);
        _selectionCycle.Clear();
        EndViewHistoryZoomRun();

        if (forcePan || button is CadCanvasPointerButton.Middle or CadCanvasPointerButton.Right)
        {
            if (!BeginPan(screen))
                return CadCanvasInteractionResult.HandledOnly;
            _panButton = button;
            return new CadCanvasInteractionResult(true, CaptureMouse: true, Cursor: CadCanvasCursorKind.Hand);
        }

        if (button != CadCanvasPointerButton.Left)
            return CadCanvasInteractionResult.NotHandled;

        if (CadCanvasToolMode == CadCanvasToolMode.LayoutViewport)
        {
            if (_layoutViewportCreation.IsAdjustingView)
            {
                CompleteLayoutViewportCreation();
                return CadCanvasInteractionResult.HandledOnly;
            }

            HandleLayoutViewportCreationClick(screen);
            return CadCanvasInteractionResult.HandledOnly;
        }

        if (_gripDrag.IsActive)
            return CommitActiveGripDrag(screen);

        if (_paste.IsPreviewActive)
        {
            CommitPaste(screen);
            return CadCanvasInteractionResult.HandledOnly;
        }

        if (CadCanvasToolMode == CadCanvasToolMode.Select)
        {
            var toggleSelection = modifiers.HasFlag(CadCanvasInputModifiers.Shift);
            if (!toggleSelection && TryBeginGripDrag(screen))
            {
                // Remember the press so a press-drag-release commits on release; a plain click keeps
                // the click-move-click workflow (and its Tab dynamic input).
                _gripPressScreen = screen;
                return new CadCanvasInteractionResult(true, CaptureMouse: true, Cursor: CadCanvasCursorKind.Hand);
            }

            _selectionDrag.Begin(
                _screenToWorld(screen),
                toggleSelection ? CadSelectionMode.Toggle : CadSelectionMode.Replace);
            RequestOverlayRender();
            return new CadCanvasInteractionResult(true, CaptureMouse: true);
        }

        if (CadCanvasToolMode == CadCanvasToolMode.InsertBlock)
        {
            CommitBlockInsertion(screen);
            return CadCanvasInteractionResult.HandledOnly;
        }

        HandleDrawingClick(screen);
        return CadCanvasInteractionResult.HandledOnly;
    }

    public CadCanvasInteractionResult PointerMove(CadPointD screen)
    {
        LastInteractionAtUtc = DateTimeOffset.UtcNow;
        _currentMousePoint = screen;
        var requiresFullRender = false;

        if (_pan.IsPanning &&
            !RenderSession.IsViewportInteractionActive)
        {
            RenderSession.BeginViewportInteraction();
        }

        if (MovePan(screen))
            requiresFullRender = true;

        UpdatePointerWorldStatus(screen);

        if (_gripDrag.IsActive)
        {
            UpdateGripDynamicInputPointer(ScreenToWorld(screen));
            if (requiresFullRender)
            {
                if (!RenderPanInteractionPreview())
                    RequestRender(CadRenderInvalidation.Full, updateHandleScene: true);
            }
            else if (!RenderSession.IsViewportInteractionActive)
            {
                RequestOverlayRender(updateHandleScene: true);
            }
            return new CadCanvasInteractionResult(true, Cursor: CadCanvasCursorKind.Hand);
        }

        if (requiresFullRender)
        {
            if (!RenderPanInteractionPreview())
                RequestRender(CadRenderInvalidation.Full, updateHandleScene: false);
        }
        else if (!RenderSession.IsViewportInteractionActive)
        {
            RequestOverlayRender();
        }
        return CadCanvasInteractionResult.HandledOnly;
    }

    public void PointerLeave()
    {
        if (_currentMousePoint is null)
            return;

        _previewMouseWorld = IsCurveEditTool ? ScreenToWorld(_currentMousePoint.Value) : _screenToSnappedWorld(_currentMousePoint.Value);
        _currentMousePoint = null;
        RequestOverlayRender();
    }

    public CadCanvasInteractionResult PointerUp(CadPointD screen, CadCanvasPointerButton button)
    {
        _currentMousePoint = screen;
        UpdatePointerWorldStatus(screen);

        // Left button released while a right/middle-button pan is still held: finish the box, keep panning.
        if (IsPanning && button != _panButton &&
            CadCanvasToolMode == CadCanvasToolMode.Select &&
            button == CadCanvasPointerButton.Left &&
            _selectionDrag.IsDragging)
        {
            CompleteSelection(screen);
            return CadCanvasInteractionResult.HandledOnly;
        }

        if (IsPanning)
        {
            EndPan();
            // A selection box opened before the pan still needs the left-button release.
            return new CadCanvasInteractionResult(
                true,
                ReleaseMouseCapture: !_selectionDrag.IsDragging,
                Cursor: CanvasCursor);
        }

        if (button == CadCanvasPointerButton.Left && _gripDrag.IsActive)
        {
            var press = _gripPressScreen;
            _gripPressScreen = null;
            if (press is { } start &&
                Math.Abs(screen.X - start.X) + Math.Abs(screen.Y - start.Y) >= GripDragCommitThreshold &&
                !HasLockedDynamicInput)
            {
                return CommitActiveGripDrag(screen);
            }
            return KeepActiveGripDragAfterRelease(screen);
        }

        if (CadCanvasToolMode == CadCanvasToolMode.Select &&
            button == CadCanvasPointerButton.Left &&
            _selectionDrag.IsDragging)
        {
            CompleteSelection(screen);
            return new CadCanvasInteractionResult(true, ReleaseMouseCapture: true);
        }

        return CadCanvasInteractionResult.NotHandled;
    }

    public CadCanvasInteractionResult MouseWheel(CadPointD screen, int delta)
    {
        _selectionCycle.Clear();
        if (delta == 0)
            return CadCanvasInteractionResult.NotHandled;
        // 1.1x per standard notch (120). High-resolution wheels and touchpads send many small deltas; a
        // fixed step per event made them zoom far too fast.
        var factor = Math.Pow(1.1, Math.Clamp(delta, -1200, 1200) / 120.0);
        var before = CaptureViewHistoryState();
        if (TryGetActiveLayoutViewport(out var layout, out var layoutViewport))
        {
            if (layoutViewport.IsLocked || CadEditor.Document.IsReadOnly)
                return CadCanvasInteractionResult.HandledOnly;

            var paperPoint = CadEditor.Viewport.ScreenToWorld(screen);
            SetActiveLayoutViewportView(layout, layoutViewport,
                CadLayoutViewportFraming.ZoomAbout(layoutViewport, paperPoint, factor));
            RecordViewChange(before, zoomStep: true);
            UpdatePointerWorldStatus(screen);
            RequestRender();
            return CadCanvasInteractionResult.HandledOnly;
        }

        if (UserSettings.Rendering.IsZoomSnapshotPreviewEnabled)
            RenderSession.BeginViewportInteraction();
        _viewportInteractionRequiresHandleSceneUpdate = true;
        CadEditor.Execute(new ZoomViewportCommand(screen, factor));
        RecordViewChange(before, zoomStep: true);
        UpdatePointerWorldStatus(screen);
        if (!RenderZoomInteractionPreview())
        {
            RenderSession.EndViewportInteraction();
            _viewportInteractionRequiresHandleSceneUpdate = false;
            RequestRender(
                CadRenderInvalidation.Full,
                drawGripHandles: true,
                updateHandleScene:
                    CadEditor.Selection.EntityIds.Count <=
                    CadHandleSceneBuildOptions.DefaultMaximumIndividualGripEntityCount);
        }
        return CadCanvasInteractionResult.HandledOnly;
    }

    public void CompleteViewportInteractionPreview()
    {
        if (!RenderSession.IsViewportInteractionActive)
        {
            _viewportInteractionRequiresHandleSceneUpdate = false;
            return;
        }

        RenderSession.EndViewportInteraction();
        var updateHandleScene = _viewportInteractionRequiresHandleSceneUpdate;
        _viewportInteractionRequiresHandleSceneUpdate = false;
        RequestRender(
            CadRenderInvalidation.Full,
            drawGripHandles: true,
            updateHandleScene: updateHandleScene);
    }

    public void CancelViewportInteractionPreview()
    {
        RenderSession.EndViewportInteraction();
        _viewportInteractionRequiresHandleSceneUpdate = false;
    }

    public CadCanvasInteractionResult CycleSelection(bool backwards)
    {
        if (CadCanvasToolMode != CadCanvasToolMode.Select ||
            !_selectionCycle.Cycle(CadEditor, backwards, CanSelectEntity))
        {
            return CadCanvasInteractionResult.NotHandled;
        }

        RequestOverlayRender(updateHandleScene: true);
        return CadCanvasInteractionResult.HandledOnly;
    }

    private bool BeginPan(CadPointD screen)
    {
        _viewHistoryPanStart = CaptureViewHistoryState();
        if (TryGetActiveLayoutViewport(out var layout, out var viewport))
        {
            if (!_layoutPan.Begin(CadEditor, layout.Id, viewport, screen,
                    _layoutViewportCreation.IsAdjustingView ? _layoutViewportCreation.BatchId : null))
                return false;
        }
        else
        {
            _pan.Begin(screen);
            RenderSession.BeginViewportInteraction();
            _viewportInteractionRequiresHandleSceneUpdate = false;
        }
        OnPropertyChanged(nameof(IsPanning));
        return true;
    }

    private void EndPan()
    {
        var hadViewportPreview = RenderSession.IsViewportInteractionActive;
        var hasMoved = _pan.End();
        hasMoved |= _layoutPan.End();
        var panStart = _viewHistoryPanStart;
        _viewHistoryPanStart = null;
        RenderSession.EndViewportInteraction();
        _viewportInteractionRequiresHandleSceneUpdate = false;
        OnPropertyChanged(nameof(IsPanning));
        if (hasMoved)
        {
            RecordViewChange(panStart);
            PublishInteractionActivity(CadUiText.Get(LangKeys.InteractionPanView));
        }
        if (hadViewportPreview && hasMoved)
            RequestRender(CadRenderInvalidation.Full, updateHandleScene: false);
    }

    private bool RenderPanInteractionPreview()
    {
        return RenderViewportInteractionPreview();
    }

    private bool RenderZoomInteractionPreview()
    {
        return UserSettings.Rendering.IsZoomSnapshotPreviewEnabled &&
               RenderViewportInteractionPreview();
    }

    private bool RenderViewportInteractionPreview()
    {
        if (!RenderSession.RenderViewportInteractionPreview())
            return false;

        RenderFrameTimeMilliseconds =
            RenderSession.AverageFrameRenderTimeMilliseconds;
        var framesPerSecond = RenderSession.FramesPerSecond;
        if (!RenderFramesPerSecond.Equals(framesPerSecond))
            RenderFramesPerSecond = framesPerSecond;
        return true;
    }

    private bool MovePan(CadPointD screen)
    {
        if (!_layoutPan.IsPanning)
            return _pan.Move(CadEditor, screen);

        var moved = _layoutPan.Move(screen);
        if (!_layoutPan.IsPanning)
        {
            OnPropertyChanged(nameof(IsPanning));
            return true; // Cancellation restored the initial view; repaint that rollback.
        }
        return moved;
    }

    private void HandleDrawingClick(CadPointD screen)
    {
        // Entity picking uses the raw pointer, as does the edit preview. Only
        // geometric point steps opt into snapping inside the edit/transform workflow.
        var usesRawPick = IsCurveEditTool || IsBooleanTool || IsMatchPropertiesTool || IsTransformTool && !_transformReady;
        var world = ScreenToWorld(screen, snapToGrid: !usesRawPick);
        if (HasDynamicInput && HasLockedDynamicInput && !IsCurveEditTool && !IsMatchPropertiesTool && !(IsTransformTool && !_transformReady))
        {
            UpdateDynamicInputPointer(world);
            SubmitDynamicInput();
            return;
        }
        HandleDrawingWorldPoint(world, explicitInput: false);
    }

    private bool HandleDrawingWorldPoint(CadPointD world, bool explicitInput = true)
    {
        LastInteractionAtUtc = DateTimeOffset.UtcNow;
        StepInputError = "";
        if (IsPastePreviewActive)
        {
            if (!CommitPasteWorldPoint(world)) return false;
            _lastCommandLineInputPoint = new(world.X, world.Y);
            return true;
        }
        if (_layoutViewportCreation.IsActive)
        {
            if (!HandleLayoutViewportCreationPoint(world, explicitInput)) return false;
            _lastCommandLineInputPoint = new(world.X, world.Y);
            return true;
        }
        if (CadCanvasToolMode == CadCanvasToolMode.InsertBlock)
        {
            if (!CommitBlockInsertionAtWorld(world)) return false;
            _lastCommandLineInputPoint = new(world.X, world.Y);
            return true;
        }
        if (CadCanvasToolMode == CadCanvasToolMode.Select)
        {
            StepInputError = CadUiText.Get(LangKeys.DrawingStepNeedsCommand);
            return false;
        }
        if (IsBooleanTool) return HandleBooleanClick(world);
        if (IsDimensionTool)
        {
            if (!EnsureLayerAcceptsEntities(DrawingLayerId) || !HandleDimensionPoint(world, explicitInput)) return false;
            _lastCommandLineInputPoint = new CadCommandLinePoint(world.X, world.Y);
            ClearDynamicInputLocks();
            return true;
        }
        if (IsCurveEditTool)
        {
            if (!HandleEditClick(world, explicitInput)) return false;
            _lastCommandLineInputPoint = new CadCommandLinePoint(world.X, world.Y);
            return true;
        }
        if (IsTransformTool)
        {
            if (!HandleTransformPoint(world)) return false;
            if (_transformBasePoint is { } bp) _lastCommandLineInputPoint = new CadCommandLinePoint(bp.X, bp.Y);
            return true;
        }
        if (IsMeasureTool)
        {
            if (!HandleMeasurePoint(world)) return false;
            _lastCommandLineInputPoint = new CadCommandLinePoint(world.X, world.Y);
            return true;
        }
        if (IsMatchPropertiesTool)
        {
            // A detached canvas does not see document changes; an erased source is chosen again.
            if (PruneMatchPropertiesSource()) NotifyDrawingUx();
            return HandleMatchPropertiesPoint(world);
        }
        if (!EnsureLayerAcceptsEntities(DrawingLayerId))
            return false;

        if (!CreateDrawingClickHandler().HandleClick(world))
        {
            StepInputError = CadUiText.Get("InvalidDrawingGeometry");
            NotifyDrawingUx();
            return false;
        }

        _lastCommandLineInputPoint = new CadCommandLinePoint(world.X, world.Y);
        NotifyDrawingUx();
        ClearDynamicInputLocks();
        RequestOverlayRender();
        return true;
    }

    private void CompleteSelection(CadPointD endScreen)
    {
        if (_selectionDrag.Complete(
                CreateSelectionInteractionService(),
                WorldToScreen,
                endScreen,
                out var cycleSeed))
        {
            _selectionCycle.Begin(cycleSeed);
            RequestOverlayRender(updateHandleScene: true);
        }
    }
}
