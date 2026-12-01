using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.HitTesting;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Drawing;
using Direct2dCad.ViewModels.Services.Interactions;
using Direct2dCad.ViewModels.Services.Rendering;
using Direct2dCad.ViewModels.Services.Styling;
using Direct2dCad.ViewModels.Services.Text;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel
{
    internal IReadOnlyList<CadTransientItem> CreateTransientItems()
    {
        _transientItemBuffer.Clear();
        var items = _transientItemBuffer;

        if (_currentMousePoint is { } || _previewMouseWorld is not null &&
            (HasActiveDrawingTool || _gripDrag.IsActive || _paste.IsPreviewActive) ||
            HasDynamicInput && (HasLockedDynamicInput || _isDynamicInputInteracting))
        {
            var fallbackWorld = _previewMouseWorld ?? _dynamicInputPointer;
            var mousePoint = _currentMousePoint ?? WorldToScreen(fallbackWorld);
            var rawMouseWorld = _currentMousePoint is not null ? ScreenToWorld(mousePoint) : fallbackWorld;
            var snappedMouseWorld = _currentMousePoint is not null ? SnapWorld(rawMouseWorld) : rawMouseWorld;
            if (_gripDrag.IsActive) UpdateGripDynamicInputPointer(rawMouseWorld);
            else UpdateDynamicInputPointer(IsCurveEditTool ? rawMouseWorld : snappedMouseWorld);
            var inputWorld = ResolveDynamicInputPreview(IsCurveEditTool ? rawMouseWorld : snappedMouseWorld);
            AddPastePreview(items, snappedMouseWorld);
            AddSelectionWindowPreview(items, mousePoint);
            AddGripDragPreview(items);
            AddBlockInsertionPreview(items, snappedMouseWorld);
            AddDrawingPreview(items, inputWorld);
            AddDimensionPreview(items, inputWorld);
            AddTransformPreview(items, inputWorld);
            AddMeasurePreview(items, inputWorld);
            if (_currentMousePoint is not null) AddSnapMarker(items, snappedMouseWorld);
            AddLayoutViewportCreationPreview(items, mousePoint);
        }
        AddEditPreview(items, _dynamicInputPointer);
        if (_currentMousePoint is null && IsTransformTool)
            AddTransformPreview(items, _dynamicInputPointer);
        if (_currentMousePoint is null && IsMeasureTool)
            AddMeasurePreview(items, _dynamicInputPointer);
        AddMatchPropertiesPreview(items);
        AddBooleanPreview(items);
        AddDimensionAnchorMarkers(items);
        return items;
    }

    private CadRenderInvalidationCalculator CreateRenderInvalidationCalculator()
    {
        // Transient markers and handles are rendered through the active model
        // viewport while editing inside a layout viewport. Using the paper
        // viewport here produces a dirty rectangle at the wrong screen position
        // (and sometimes the wrong size), which can leave the previous marker
        // behind during fast pointer movement.
        var viewport = IsLayoutViewportActive
            ? InteractionViewport
            : CadEditor.Viewport;
        return new CadRenderInvalidationCalculator(
            CadEditor.Document,
            viewport,
            RenderSession.TargetWidth,
            RenderSession.TargetHeight,
            _createEntityPreviewStyle);
    }

    private void AddSelectionWindowPreview(List<CadTransientItem> items, CadPointD mousePoint)
    {
        if (!_selectionDrag.IsDragging)
            return;

        _selectionDrag.AddPreview(CreateSelectionInteractionService(), WorldToScreen, items, mousePoint);
    }

    private CadSelectionInteractionService CreateSelectionInteractionService()
    {
        return new CadSelectionInteractionService(
            CadEditor,
            _screenToWorld,
            CreateHitTestOptions(),
            CreatePreviewStyleService(),
            _canSelectEntity);
    }

    private CadHitTestOptions CreateHitTestOptions()
    {
        var worldScale = CadInteractionViewportMapper.EntityLineWeightWorldScale(InteractionLayoutViewport);
        return new CadHitTestOptions(InteractionZoom)
        {
            KeepStrokeWidthScreenConstant = ActiveLayoutId is null,
            EntityLineWeightWorldScale = worldScale
        };
    }

    private CadHandleSceneBuildOptions CreateHandleSceneBuildOptions()
    {
        return CreatePreviewStyleService().CreateHandleSceneBuildOptions();
    }

    private CadTransientStyle CreateEntityPreviewStyle(CadEntity entity)
    {
        return CreatePreviewStyleService().CreateEntityPreviewStyle(entity);
    }

    private CadColor ResolveLayerStrokeColor(CadLayer layer)
    {
        return CreatePreviewStyleService().ResolveLayerStrokeColor(layer);
    }

    private CadPreviewStyleService CreatePreviewStyleService()
    {
        var worldScale = CadInteractionViewportMapper.EntityLineWeightWorldScale(InteractionLayoutViewport);
        return new CadPreviewStyleService(
            CadEditor.Document,
            UserSettings,
            keepEntityStrokeWidthScreenConstant: ActiveLayoutId is null,
            entityLineWeightWorldScale: worldScale);
    }

    private static double ResolveDrawingLineWeightDisplayValue(CadLineWeight lineWeight)
    {
        return CadDrawingStyleResolver.ResolveLineWeightDisplayValue(lineWeight);
    }

    private CadDrawingStyleResolver CreateDrawingStyleResolver()
    {
        return new CadDrawingStyleResolver(
            CadEditor.Document,
            ResolveDrawingLayer(),
            DrawingDefaults,
            CreatePreviewStyleService());
    }

    private CadDrawingEntityCreator CreateDrawingEntityCreator()
    {
        return new CadDrawingEntityCreator(
            CadEditor,
            ResolveDrawingLayerId(),
            DrawingDefaults,
            CreateDrawingStyleResolver(),
            CreateTextMeasurementService(),
            OnDrawingEntityCreated);
    }

    private void OnDrawingEntityCreated()
    {
        RefreshDrawingEntityName();
    }

    private void RefreshDrawingEntityName()
    {
        DrawingDefaults.EntityName = CadDrawingEntityNameGenerator.CreateNext(
            CadEditor.Document,
            CadCanvasToolMode);
    }

    private CadDrawingClickHandler CreateDrawingClickHandler()
    {
        return new CadDrawingClickHandler(
            CadCanvasToolMode,
            _drawingState,
            CreateDrawingEntityCreator(),
            CreateMultiPointDrawingPreviewBuilder(),
            _resolveContinueArcBase,
            _createDrawingTextRequest);
    }

    private CadContinueArcBase ResolveContinueArcBase()
    {
        return new CadContinueArcResolver(CadEditor.Document).Resolve();
    }

    private CadDrawingTextRequest CreateDrawingTextRequest()
    {
        return new CadDrawingTextRequest(
            ResolveDrawingText(),
            ResolveDrawingTextStyleId(),
            ResolveDrawingTextInvertedMarginFactor(),
            CadArc.DegreesToRadians(DrawingDefaults.TextRotationDegrees));
    }

    private void AddDrawingPreview(List<CadTransientItem> items, CadPointD mouseWorld)
    {
        if (CadCanvasToolMode is
            CadCanvasToolMode.Select or
            CadCanvasToolMode.InsertBlock or
            CadCanvasToolMode.LayoutViewport)
        {
            return;
        }

        CreateDrawingPreviewDispatcher().AddPreview(items, mouseWorld);
    }

    private CadDrawingPreviewDispatcher CreateDrawingPreviewDispatcher()
    {
        return new CadDrawingPreviewDispatcher(
            CadCanvasToolMode,
            _dynamicInputResolvedState ?? _drawingState,
            DrawingDefaults,
            CreateDrawingStyleResolver(),
            CreatePreviewStyleService(),
            CreateMeasurementBuilder(),
            CreateMultiPointDrawingPreviewBuilder(),
            CreateTextMeasurementService(),
            CadEditor.Document,
            InteractionViewport,
            _resolveContinueArcBase,
            _createDrawingTextRequest);
    }

    private CadTransientMeasurementBuilder CreateMeasurementBuilder()
    {
        return new CadTransientMeasurementBuilder(CadEditor.Document, InteractionViewport,
            showLabels: !HasDynamicInput);
    }

    private CadMultiPointDrawingPreviewBuilder CreateMultiPointDrawingPreviewBuilder()
    {
        return new CadMultiPointDrawingPreviewBuilder(
            CadEditor.Document,
            InteractionViewport,
            CreateDrawingStyleResolver(),
            CreateMeasurementBuilder());
    }

    private void AddSnapMarker(List<CadTransientItem> items, CadPointD snappedWorld)
    {
        if (_objectSnap.Current is { } candidate && (CadCanvasToolMode != CadCanvasToolMode.Select || _gripDrag.IsActive))
        {
            CadObjectSnapMarker.Add(items, candidate.Point, candidate.Kind, InteractionZoom,
                CadEditor.Document.ViewSettings.Grid.SnapMarkerColor);
            return;
        }
        CreateSnapInteractionService().AddSnapMarker(items, snappedWorld);
    }

    private string ResolveDrawingText()
    {
        return string.IsNullOrWhiteSpace(DrawingDefaults.Text) ? "Text" : DrawingDefaults.Text;
    }

    private StyleId? ResolveDrawingTextStyleId()
    {
        return DrawingDefaults.TextStyleId is { } styleId &&
               CadEditor.Document.TryGetStyle(styleId, out var style) &&
               style is CadTextStyle
            ? styleId
            : null;
    }

    private double ResolveDrawingTextInvertedMarginFactor()
    {
        return DrawingDefaults.TextInvertedMarginFactor >= 0 &&
               !double.IsNaN(DrawingDefaults.TextInvertedMarginFactor) &&
               !double.IsInfinity(DrawingDefaults.TextInvertedMarginFactor)
            ? DrawingDefaults.TextInvertedMarginFactor
            : CadText.DefaultInvertedMarginFactor;
    }

    private static bool IsFinitePositive(double value)
    {
        return value > 0 && !double.IsNaN(value) && !double.IsInfinity(value);
    }

    private CadTextMeasurementService CreateTextMeasurementService()
    {
        return new CadTextMeasurementService(
            CadEditor.Document,
            RenderSession,
            InteractionViewport);
    }
}
