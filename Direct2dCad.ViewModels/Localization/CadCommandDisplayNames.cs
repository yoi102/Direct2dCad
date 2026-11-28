using Direct2dCad.Lang;

namespace Direct2dCad.ViewModels.Localization;

/// <summary>
/// Localized names for document commands, keyed by the command's <c>Name</c>. The command classes keep their
/// English names (the terminal log and tools use them); a name not listed here is shown as it is.
/// </summary>
public static class CadCommandDisplayNames
{
    private static readonly IReadOnlyDictionary<string, string> Keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Add Arc"] = LangKeys.L10nCommandAddArc,
        ["Add Circle"] = LangKeys.L10nCommandAddCircle,
        ["Add Composite Path"] = LangKeys.L10nCommandAddCompositePath,
        ["Add Dimension"] = LangKeys.L10nCommandAddDimension,
        ["Add Ellipse Arc"] = LangKeys.L10nCommandAddEllipseArc,
        ["Add Ellipse"] = LangKeys.L10nCommandAddEllipse,
        ["Add Image"] = LangKeys.L10nCommandAddImage,
        ["Add Layout Viewport"] = LangKeys.L10nCommandAddLayoutViewport,
        ["Add Line"] = LangKeys.L10nCommandAddLine,
        ["Add OLE Object"] = LangKeys.L10nCommandAddOLEObject,
        ["Add Polygon"] = LangKeys.L10nCommandAddPolygon,
        ["Add Polyline"] = LangKeys.L10nCommandAddPolyline,
        ["Add Rectangle"] = LangKeys.L10nCommandAddRectangle,
        ["Add Shape Text"] = LangKeys.L10nCommandAddShapeText,
        ["Add Spline"] = LangKeys.L10nCommandAddSpline,
        ["Add Text"] = LangKeys.L10nCommandAddText,
        ["Change Layer"] = LangKeys.L10nCommandChangeLayer,
        ["Create Block"] = LangKeys.L10nCommandCreateBlock,
        ["Create Fill Style"] = LangKeys.L10nCommandCreateFillStyle,
        ["Create Graphic Style"] = LangKeys.L10nCommandCreateGraphicStyle,
        ["Create Hatch Pattern"] = LangKeys.L10nCommandCreateHatchPattern,
        ["Create Layer"] = LangKeys.L10nCommandCreateLayer,
        ["Create Layout"] = LangKeys.L10nCommandCreateLayout,
        ["Create Line Type"] = LangKeys.L10nCommandCreateLineType,
        ["Create Text Style"] = LangKeys.L10nCommandCreateTextStyle,
        ["Delete Block"] = LangKeys.L10nCommandDeleteBlock,
        ["Delete Entities"] = LangKeys.L10nCommandDeleteEntities,
        ["Delete Hatch Pattern"] = LangKeys.L10nCommandDeleteHatchPattern,
        ["Delete Layer"] = LangKeys.L10nCommandDeleteLayer,
        ["Delete Layout"] = LangKeys.L10nCommandDeleteLayout,
        ["Delete Line Type"] = LangKeys.L10nCommandDeleteLineType,
        ["Delete Style"] = LangKeys.L10nCommandDeleteStyle,
        ["Duplicate Entities"] = LangKeys.L10nCommandDuplicateEntities,
        ["Insert Block"] = LangKeys.L10nCommandInsertBlock,
        ["Mirror Entities"] = LangKeys.L10nCommandMirrorEntities,
        ["Move Entities"] = LangKeys.L10nCommandMoveEntities,
        ["Paste Entities"] = LangKeys.L10nCommandPasteEntities,
        ["Remove Layout Viewport"] = LangKeys.L10nCommandRemoveLayoutViewport,
        ["Rename Block"] = LangKeys.L10nCommandRenameBlock,
        ["Rename Entity"] = LangKeys.L10nCommandRenameEntity,
        ["Rename Layer"] = LangKeys.L10nCommandRenameLayer,
        ["Rename Layout"] = LangKeys.L10nCommandRenameLayout,
        ["Rename Line Type"] = LangKeys.L10nCommandRenameLineType,
        ["Rename Style"] = LangKeys.L10nCommandRenameStyle,
        ["Rotate Entities"] = LangKeys.L10nCommandRotateEntities,
        ["Scale Entities"] = LangKeys.L10nCommandScaleEntities,
        ["Set Arc Geometry"] = LangKeys.L10nCommandSetArcGeometry,
        ["Set Background Color"] = LangKeys.L10nCommandSetBackgroundColor,
        ["Set Block Base Point"] = LangKeys.L10nCommandSetBlockBasePoint,
        ["Set Block Definition"] = LangKeys.L10nCommandSetBlockDefinition,
        ["Set Block Transform"] = LangKeys.L10nCommandSetBlockTransform,
        ["Set Circle Geometry"] = LangKeys.L10nCommandSetCircleGeometry,
        ["Set Composite Path Geometry"] = LangKeys.L10nCommandSetCompositePathGeometry,
        ["Set Dimension"] = LangKeys.L10nCommandSetDimension,
        ["Set Document Settings"] = LangKeys.L10nCommandSetDocumentSettings,
        ["Set Document View Settings"] = LangKeys.L10nCommandSetDocumentViewSettings,
        ["Set Ellipse Arc Geometry"] = LangKeys.L10nCommandSetEllipseArcGeometry,
        ["Set Ellipse Geometry"] = LangKeys.L10nCommandSetEllipseGeometry,
        ["Set Entity Color Source"] = LangKeys.L10nCommandSetEntityColorSource,
        ["Set Entity Color"] = LangKeys.L10nCommandSetEntityColor,
        ["Set Entity Fill Style"] = LangKeys.L10nCommandSetEntityFillStyle,
        ["Set Entity Graphic Style"] = LangKeys.L10nCommandSetEntityGraphicStyle,
        ["Set Entity Line Weight"] = LangKeys.L10nCommandSetEntityLineWeight,
        ["Set Entity Locked"] = LangKeys.L10nCommandSetEntityLocked,
        ["Set Entity Opacity"] = LangKeys.L10nCommandSetEntityOpacity,
        ["Set Entity Orientation"] = LangKeys.L10nCommandSetEntityOrientation,
        ["Set Entity Stroke Style"] = LangKeys.L10nCommandSetEntityStrokeStyle,
        ["Set Entity Visibility"] = LangKeys.L10nCommandSetEntityVisibility,
        ["Set Entity ZIndex"] = LangKeys.L10nCommandSetEntityZIndex,
        ["Set Graphic Style Properties"] = LangKeys.L10nCommandSetGraphicStyleProperties,
        ["Set Grid Type"] = LangKeys.L10nCommandSetGridType,
        ["Set Image Bounds"] = LangKeys.L10nCommandSetImageBounds,
        ["Set Image Rotation"] = LangKeys.L10nCommandSetImageRotation,
        ["Set Layer Appearance"] = LangKeys.L10nCommandSetLayerAppearance,
        ["Set Layer Drawing Priorities"] = LangKeys.L10nCommandSetLayerDrawingPriorities,
        ["Set Layer State"] = LangKeys.L10nCommandSetLayerState,
        ["Set Layout Paper Color"] = LangKeys.L10nCommandSetLayoutPaperColor,
        ["Set Layout Paper"] = LangKeys.L10nCommandSetLayoutPaper,
        ["Set Layout Viewport"] = LangKeys.L10nCommandSetLayoutViewport,
        ["Set Line Geometry"] = LangKeys.L10nCommandSetLineGeometry,
        ["Set OLE Object Bounds"] = LangKeys.L10nCommandSetOLEObjectBounds,
        ["Set Origin Position"] = LangKeys.L10nCommandSetOriginPosition,
        ["Set Origin Settings"] = LangKeys.L10nCommandSetOriginSettings,
        ["Set Polyline Geometry"] = LangKeys.L10nCommandSetPolylineGeometry,
        ["Set Rectangle Corner Radius"] = LangKeys.L10nCommandSetRectangleCornerRadius,
        ["Set Rectangle Geometry"] = LangKeys.L10nCommandSetRectangleGeometry,
        ["Set Shape Text Content"] = LangKeys.L10nCommandSetShapeTextContent,
        ["Set Shape Text Font"] = LangKeys.L10nCommandSetShapeTextFont,
        ["Set Shape Text Geometry"] = LangKeys.L10nCommandSetShapeTextGeometry,
        ["Set Snap Marker Type"] = LangKeys.L10nCommandSetSnapMarkerType,
        ["Set Snap Settings"] = LangKeys.L10nCommandSetSnapSettings,
        ["Set Spline Geometry"] = LangKeys.L10nCommandSetSplineGeometry,
        ["Set Text Content"] = LangKeys.L10nCommandSetTextContent,
        ["Set Text Geometry"] = LangKeys.L10nCommandSetTextGeometry,
        ["Set Text Inverted Margin"] = LangKeys.L10nCommandSetTextInvertedMargin,
        ["Set Text Inverted"] = LangKeys.L10nCommandSetTextInverted,
        ["Set Text Style Properties"] = LangKeys.L10nCommandSetTextStyleProperties,
        ["Set Text Style"] = LangKeys.L10nCommandSetTextStyle,
        ["Update OLE Object"] = LangKeys.L10nCommandUpdateOLEObject,
        ["Rectangular Array"] = LangKeys.L10nCommandRectangularArray,
        ["Polar Array"] = LangKeys.L10nCommandPolarArray,
        ["Union"] = LangKeys.L10nCommandUnion,
        ["Intersection"] = LangKeys.L10nCommandIntersection,
        ["Difference"] = LangKeys.L10nCommandDifference,
        ["Offset"] = LangKeys.L10nCommandOffset,
        ["Trim"] = LangKeys.L10nCommandTrim,
        ["Extend"] = LangKeys.L10nCommandExtend,
        ["Fillet"] = LangKeys.L10nCommandFillet,
        ["Chamfer"] = LangKeys.L10nCommandChamfer,
        ["Join"] = LangKeys.L10nCommandJoin,
        ["Break"] = LangKeys.L10nCommandBreak,
        ["Command Batch"] = LangKeys.L10nCommandCommandBatch,
    };

    public static string Get(string? commandName) =>
        string.IsNullOrWhiteSpace(commandName) ? string.Empty
            : Keys.TryGetValue(commandName.Trim(), out var key) ? CadUiText.GetOrDefault(key, commandName) : commandName;

    /// <summary>"Undo Add Arc", or "Nothing to undo" when <paramref name="commandName"/> is null.</summary>
    public static string Undo(string? commandName) =>
        commandName is null ? CadUiText.Get(LangKeys.L10nUndoNothing) : CadUiText.Format(LangKeys.L10nUndoFormat, Get(commandName));

    public static string Redo(string? commandName) =>
        commandName is null ? CadUiText.Get(LangKeys.L10nRedoNothing) : CadUiText.Format(LangKeys.L10nRedoFormat, Get(commandName));

    internal static IEnumerable<string> KnownNames => Keys.Keys;
}
