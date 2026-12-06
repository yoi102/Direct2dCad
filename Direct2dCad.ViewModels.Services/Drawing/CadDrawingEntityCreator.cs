using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.ViewModels.Services.Geometry;
using Direct2dCad.ViewModels.Services.Text;
using static Direct2dCad.ViewModels.Services.Geometry.CadDrawingGeometryFactory;

namespace Direct2dCad.ViewModels.Services.Drawing;

internal sealed class CadDrawingEntityCreator(
    CadEditor editor,
    LayerId layerId,
    ICadDrawingDefaults defaults,
    CadDrawingStyleResolver styleResolver,
    CadTextMeasurementService textMeasurementService,
    Action entityCreated)
{
    public void AddLine(CadPointD start, CadPointD end)
    {
        AddEntity(styleResolver.ResolveLineGraphicStyle(), graphicStyleId => new AddLineCommand(
            start,
            end,
            layerId: layerId,
            graphicStyleId: graphicStyleId,
            name: defaults.EntityName,
            lineWeight: styleResolver.ResolveLineLineWeight(),
            zIndex: defaults.LineZIndex,
            isVisible: defaults.LineIsVisible,
            strokeStyle: defaults.LineStrokeStyle));
    }

    public void AddRectangleIfValid(CadRectD bounds)
    {
        if (!IsValidRectangleBounds(bounds))
            return;

        AddEntity(styleResolver.ResolveRectangleGraphicStyle(), styleResolver.ResolveRectangleFill(), (graphicStyleId, fillStyleId) => new AddRectangleCommand(
            bounds,
            layerId: layerId,
            cornerRadiusX: styleResolver.ResolveRectangleCornerRadiusX(bounds),
            cornerRadiusY: styleResolver.ResolveRectangleCornerRadiusY(bounds),
            graphicStyleId: graphicStyleId,
            fillStyleId: fillStyleId,
            name: defaults.EntityName,
            lineWeight: styleResolver.ResolveRectangleLineWeight(),
            zIndex: defaults.RectangleZIndex,
            isVisible: defaults.RectangleIsVisible,
            strokeStyle: defaults.RectangleStrokeStyle));
    }

    public void AddCircleIfValid(CadPointD center, double radius)
    {
        if (!IsValidCircleGeometry(radius))
            return;

        AddEntity(styleResolver.ResolveCircleGraphicStyle(), styleResolver.ResolveCircleFill(), (graphicStyleId, fillStyleId) => new AddCircleCommand(
            center,
            radius,
            layerId: layerId,
            graphicStyleId: graphicStyleId,
            fillStyleId: fillStyleId,
            name: defaults.EntityName,
            lineWeight: styleResolver.ResolveCircleLineWeight(),
            zIndex: defaults.CircleZIndex,
            isVisible: defaults.CircleIsVisible,
            strokeStyle: defaults.CircleStrokeStyle));
    }

    public void AddArcIfValid(ArcDrawingGeometry geometry)
    {
        if (!IsValidArcGeometry(geometry.Radius, geometry.SweepAngleRadians))
            return;

        AddEntity(styleResolver.ResolveArcGraphicStyle(), graphicStyleId => new AddArcCommand(
            geometry.Center,
            geometry.Radius,
            geometry.StartAngleRadians,
            geometry.SweepAngleRadians,
            layerId: layerId,
            graphicStyleId: graphicStyleId,
            name: defaults.EntityName,
            lineWeight: styleResolver.ResolveArcLineWeight(),
            zIndex: defaults.ArcZIndex,
            isVisible: defaults.ArcIsVisible,
            strokeStyle: defaults.ArcStrokeStyle));
    }

    public void AddEllipseIfValid(CadPointD center, double radiusX, double radiusY, double rotationRadians = 0)
    {
        if (!IsValidEllipseGeometry(radiusX, radiusY))
            return;

        AddEntity(styleResolver.ResolveEllipseGraphicStyle(), styleResolver.ResolveEllipseFill(), (graphicStyleId, fillStyleId) => new AddEllipseCommand(
            center,
            radiusX,
            radiusY,
            layerId: layerId,
            graphicStyleId: graphicStyleId,
            fillStyleId: fillStyleId,
            name: defaults.EntityName,
            lineWeight: styleResolver.ResolveEllipseLineWeight(),
            zIndex: defaults.EllipseZIndex,
            isVisible: defaults.EllipseIsVisible,
            strokeStyle: defaults.EllipseStrokeStyle,
            rotationRadians: rotationRadians));
    }

    public void AddEllipseArcIfValid(EllipseArcDrawingGeometry geometry)
    {
        if (!IsValidEllipseGeometry(geometry.RadiusX, geometry.RadiusY) ||
            !IsValidArcGeometry(1.0, geometry.SweepAngleRadians))
        {
            return;
        }

        AddEntity(styleResolver.ResolveEllipseGraphicStyle(), graphicStyleId => new AddEllipseArcCommand(
            geometry.Center,
            geometry.RadiusX,
            geometry.RadiusY,
            geometry.StartAngleRadians,
            geometry.SweepAngleRadians,
            layerId: layerId,
            graphicStyleId: graphicStyleId,
            name: defaults.EntityName,
            lineWeight: styleResolver.ResolveEllipseLineWeight(),
            zIndex: defaults.EllipseZIndex,
            isVisible: defaults.EllipseIsVisible,
            strokeStyle: defaults.EllipseStrokeStyle,
            rotationRadians: geometry.RotationRadians));
    }

    public void AddPolyline(IReadOnlyList<CadPointD> points)
    {
        if (points.Count < 2)
            return;

        var closed = styleResolver.ResolvePolylineClosed(points.Count);
        AddEntity(styleResolver.ResolvePolylineGraphicStyle(), closed ? styleResolver.ResolvePolylineFill() : null, (graphicStyleId, fillStyleId) => new AddPolylineCommand(
            points,
            closed,
            layerId: layerId,
            graphicStyleId: graphicStyleId,
            fillStyleId: fillStyleId,
            name: defaults.EntityName,
            lineWeight: styleResolver.ResolvePolylineLineWeight(),
            zIndex: defaults.PolylineZIndex,
            isVisible: defaults.PolylineIsVisible,
            strokeStyle: defaults.PolylineStrokeStyle));
    }

    public void AddSpline(IReadOnlyList<CadPointD> fitPoints, bool useControlPoints = false)
    {
        if (fitPoints.Count < 2)
            return;

        var closed = styleResolver.ResolveSplineClosed(fitPoints.Count);
        AddEntity(styleResolver.ResolveSplineGraphicStyle(), closed ? styleResolver.ResolveSplineFill() : null, (graphicStyleId, fillStyleId) => new AddSplineCommand(
            styleResolver.CreateSplineGeometry(fitPoints, useControlPoints),
            layerId: layerId,
            graphicStyleId: graphicStyleId,
            fillStyleId: fillStyleId,
            name: defaults.EntityName,
            lineWeight: styleResolver.ResolveSplineLineWeight(),
            zIndex: defaults.SplineZIndex,
            isVisible: defaults.SplineIsVisible,
            strokeStyle: defaults.SplineStrokeStyle));
    }

    public void AddPolygon(IReadOnlyList<CadPointD> points)
    {
        if (points.Count < 3)
            return;

        AddEntity(styleResolver.ResolvePolygonGraphicStyle(), styleResolver.ResolvePolygonFill(), (graphicStyleId, fillStyleId) => new AddPolygonCommand(
            points,
            layerId: layerId,
            graphicStyleId: graphicStyleId,
            fillStyleId: fillStyleId,
            name: defaults.EntityName,
            lineWeight: styleResolver.ResolvePolygonLineWeight(),
            zIndex: defaults.PolygonZIndex,
            isVisible: defaults.PolygonIsVisible,
            strokeStyle: defaults.PolygonStrokeStyle));
    }

    public void AddText(
        CadPointD position,
        string text,
        StyleId? textStyleId,
        double invertedMarginFactor,
        double rotationRadians)
    {
        AddEntity(styleResolver.ResolveTextGraphicStyle(), graphicStyleId => new AddTextCommand(
            text,
            position,
            textMeasurementService.ResolveTextBoxHeight(text, textStyleId),
            rotationRadians,
            layerId: layerId,
            graphicStyleId: graphicStyleId,
            textStyleId: textStyleId,
            name: defaults.EntityName,
            isInverted: defaults.TextInverted,
            invertedMarginFactor: invertedMarginFactor,
            lineWeight: styleResolver.ResolveTextLineWeight(),
            zIndex: defaults.TextZIndex,
            isVisible: defaults.TextIsVisible));
    }

    public void SetOriginPosition(CadPointD position)
    {
        editor.SetOriginPosition(position);
    }

    public static bool IsValidRectangleBounds(CadRectD bounds)
    {
        return !bounds.IsEmpty &&
               bounds.Width > 0 &&
               bounds.Height > 0 &&
               !double.IsNaN(bounds.Width) &&
               !double.IsNaN(bounds.Height) &&
               !double.IsInfinity(bounds.Width) &&
               !double.IsInfinity(bounds.Height);
    }

    private void AddEntity(CadDrawingGraphicStyle? graphicStyle, Func<StyleId?, ICadCommand> createEntity) =>
        AddEntity(graphicStyle, null, (graphicStyleId, _) => createEntity(graphicStyleId));

    /// <summary>
    /// Adds the entity in the active owner the way <see cref="CadEditor.AddLine"/> does. A drawing colour needs a
    /// graphic style and a fill default a fill style (and perhaps its hatch pattern): an equal one is reused,
    /// otherwise commands create it in the entity's undo batch, so undo removes the style with the entity and redo
    /// restores the same id (as <c>TextPropertyViewModel</c> does for a missing font style).
    /// </summary>
    private void AddEntity(
        CadDrawingGraphicStyle? graphicStyle,
        FillStyleChoice? fill,
        Func<StyleId?, StyleId?, ICadCommand> createEntity)
    {
        var existingGraphicStyleId = graphicStyle is { } wanted ? styleResolver.FindGraphicStyleId(wanted) : null;
        if (fill is null && (graphicStyle is null || existingGraphicStyleId is not null))
        {
            ExecuteCreation(createEntity(existingGraphicStyleId, null));
        }
        else
        {
            var batchId = Guid.NewGuid();
            editor.DocumentCommands.ExecuteAtomicBatch(batchId, () =>
            {
                var graphicStyleId = existingGraphicStyleId;
                if (graphicStyle is { } style && graphicStyleId is null)
                {
                    var createStyle = new CreateGraphicStyleCommand(
                        style.Name,
                        style.StrokeColor,
                        CadLineWeight.ByLayer,
                        LineTypeId.Continuous);
                    editor.ExecuteInBatch(createStyle, batchId);
                    graphicStyleId = createStyle.CreatedStyleId;
                }
                var fillStyleId = FillStyleCatalog.FindOrCreateFillStyle(editor, batchId, fill);
                return editor.ExecuteCreationInBatch(createEntity(graphicStyleId, fillStyleId), batchId);
            });
        }

        entityCreated();
    }

    private void ExecuteCreation(ICadCommand command) =>
        editor.Execute(new CreateEntitiesInOwnerCommand(command, editor.ActiveOwnerBlockId));
}
