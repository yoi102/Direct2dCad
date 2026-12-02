using System.Globalization;
using System.Text.Json;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor.Commands;

namespace Direct2dCad.Application.Tools;

public sealed partial class CadDocumentToolExecutor(ICadToolDocumentSession session, Guid batchId)
{
    private const int MaximumListedEntities = 200;

    public static IReadOnlyList<AiToolDefinition> ToolDefinitions { get; } =
    [
        Tool(
            "add_dimension",
            "Create an undoable dimension. Use an exact source entity for associative line/radius dimensions, or explicit detached anchors. Values use millimetres; annotation_scale sets paper lettering size.",
            DimensionSchema()),
        Tool(
            "set_dimension",
            "Update one explicit dimension's placement, preset, lettering, arrow, precision, unit, scale or text override. Preserves anchors and association. Shape fonts use registry IDs; values use millimetres. null text_override restores measured text.",
            SetDimensionSchema()),
        Tool(
            "detach_dimension",
            "Detach one explicit dimension from its source geometry, preserving its last accepted anchor points. Undo restores association. No automatic rebinding.",
            new
            {
                type = "object",
                properties = new { entity_id = new { type = "integer", minimum = 1 } },
                required = new[] { "entity_id" },
                additionalProperties = false
            }),
        Tool(
            "edit_curves",
            "Offset, trim, extend, fillet, chamfer, join or break exact line/circular paths. Corners support adjacent segments of one path, endpoints of different open paths, or all_corners on one path. Coordinates and distances use millimetres. Compatible surviving curves preserve IDs; type conversions and split/join return new IDs. Unsupported curves fail without edits.",
            CurveEditSchema()),
        Tool(
            "array_entities",
            "Create an undoable rectangular or polar array, preserving source appearance and block dependencies. At most 10000 total entities.",
            ArraySchema()),
        Tool("get_document_summary", "Get the active CAD document, layers, selection, and bounds summary.",
            new { type = "object", properties = new { }, additionalProperties = false }),
        Tool("get_view_settings", "Get the document unit and the drawing-view settings shown in the status bar.",
            new { type = "object", properties = new { }, additionalProperties = false }),
        Tool(
            "set_view_settings",
            "Set one or more document-view settings shown in the status bar. Geometry values remain in canonical CAD world units (millimetres).",
            ViewSettingsSchema()),
        Tool("manage_grid_presets", "List or modify named grid spacing presets. Changes are undoable document view settings.",
            GridPresetManagementSchema()),
        Tool("set_viewport", "Pan, zoom, center, or fit the active drawing viewport. Viewport coordinates use canonical millimetres.",
            ViewportSchema()),
        Tool(
            "get_entity_statistics",
            "Get complete unpaged entity counts with optional type, layer, owner, or selection filters, grouped by type, layer, and owner space. Use this for counts and inventories.",
            CadEntityQueryProtocol.CreateSchema(paged: false, MaximumListedEntities)),
        Tool(
            "list_entities",
            "Query a sorted page of entity details by type, layer, name, state, style, geometry, content, or spatial bounds. Results include total_matches and has_more.",
            CadEntityQueryProtocol.CreateSchema(paged: true, MaximumListedEntities)),
        Tool("add_line", "Add a line in CAD world coordinates.", CoordinateSchema(
            new[] { "x1", "y1", "x2", "y2" },
            new Dictionary<string, object>
            {
                ["x1"] = Number("Start X"), ["y1"] = Number("Start Y"),
                ["x2"] = Number("End X"), ["y2"] = Number("End Y")
            })),
        Tool("add_circle", "Add a circle in CAD world coordinates.", CoordinateSchema(
            new[] { "center_x", "center_y", "radius" },
            new Dictionary<string, object>
            {
                ["center_x"] = Number("Center X"), ["center_y"] = Number("Center Y"),
                ["radius"] = new { type = "number", exclusiveMinimum = 0.0 }
            })),
        Tool("add_rectangle", "Add an axis-aligned rectangle in CAD world coordinates.", CoordinateSchema(
            new[] { "min_x", "min_y", "max_x", "max_y" },
            new Dictionary<string, object>
            {
                ["min_x"] = Number("Minimum X"), ["min_y"] = Number("Minimum Y"),
                ["max_x"] = Number("Maximum X"), ["max_y"] = Number("Maximum Y"),
                ["corner_radius"] = new { type = "number", minimum = 0.0, description = "Shared X/Y corner radius" },
                ["corner_radius_x"] = new { type = "number", minimum = 0.0 },
                ["corner_radius_y"] = new { type = "number", minimum = 0.0 }
            })),
        Tool("add_text", "Add TrueType text in CAD world coordinates. Rotation is in degrees.", CoordinateSchema(
            new[] { "text", "x", "y", "height" },
            new Dictionary<string, object>
            {
                ["text"] = new { type = "string", minLength = 1 },
                ["x"] = Number("Insertion X"), ["y"] = Number("Insertion Y"),
                ["height"] = new { type = "number", exclusiveMinimum = 0.0 },
                ["rotation_degrees"] = Number("Counter-clockwise rotation in degrees")
            })),
        Tool("add_shape_text", "Add CAD stroke-based ShapeText. Rotation and oblique angle are in degrees.", CoordinateSchema(
            new[] { "text", "x", "y", "height" },
            new Dictionary<string, object>
            {
                ["text"] = new { type = "string", minLength = 1 },
                ["x"] = Number("Insertion X"), ["y"] = Number("Insertion Y"),
                ["height"] = new { type = "number", exclusiveMinimum = 0.0 },
                ["rotation_degrees"] = Number("Counter-clockwise rotation in degrees"),
                ["width_factor"] = new { type = "number", exclusiveMinimum = 0.0 },
                ["character_spacing_factor"] = new { type = "number", minimum = 0.0 },
                ["oblique_angle_degrees"] = CadObliqueAngle.Schema("ShapeText oblique angle in degrees")
            })),
        Tool("add_polyline", "Add a polyline from two or more CAD world-coordinate points.",
            new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["points"] = new
                    {
                        type = "array",
                        minItems = 2,
                        items = new
                        {
                            type = "object",
                            properties = new { x = Number("X"), y = Number("Y") },
                            required = new[] { "x", "y" },
                            additionalProperties = false
                        }
                    },
                    ["closed"] = new { type = "boolean" },
                    ["layer"] = String("Layer name; current drawing layer is used when omitted"),
                    ["name"] = String("Optional entity name")
                },
                required = new[] { "points" },
                additionalProperties = false
            }),
        Tool("add_arc", "Add a circular arc. Angles are counter-clockwise degrees; sweep may be negative.", CoordinateSchema(
            new[] { "center_x", "center_y", "radius", "start_angle_degrees", "sweep_angle_degrees" },
            new Dictionary<string, object>
            {
                ["center_x"] = Number("Center X"), ["center_y"] = Number("Center Y"),
                ["radius"] = new { type = "number", exclusiveMinimum = 0.0 },
                ["start_angle_degrees"] = Number("Start angle in degrees"),
                ["sweep_angle_degrees"] = Number("Non-zero sweep in degrees, between -360 and 360")
            })),
        Tool("add_ellipse", "Add an axis-aligned ellipse in CAD world coordinates.", CoordinateSchema(
            new[] { "center_x", "center_y", "radius_x", "radius_y" },
            new Dictionary<string, object>
            {
                ["center_x"] = Number("Center X"), ["center_y"] = Number("Center Y"),
                ["radius_x"] = new { type = "number", exclusiveMinimum = 0.0 },
                ["radius_y"] = new { type = "number", exclusiveMinimum = 0.0 }
            })),
        Tool("add_ellipse_arc", "Add an elliptical arc. Angles are counter-clockwise degrees; sweep may be negative.", CoordinateSchema(
            new[] { "center_x", "center_y", "radius_x", "radius_y", "start_angle_degrees", "sweep_angle_degrees" },
            new Dictionary<string, object>
            {
                ["center_x"] = Number("Center X"), ["center_y"] = Number("Center Y"),
                ["radius_x"] = new { type = "number", exclusiveMinimum = 0.0 },
                ["radius_y"] = new { type = "number", exclusiveMinimum = 0.0 },
                ["start_angle_degrees"] = Number("Start angle in degrees"),
                ["sweep_angle_degrees"] = Number("Non-zero sweep in degrees, between -360 and 360")
            })),
        Tool("add_polygon", "Add a closed polygon from three or more CAD world-coordinate vertices.", PointCollectionSchema(
            "points", minimumPoints: 3, includeClosed: false)),
        Tool(
            "add_spline",
            "Add a NURBS from fit_points, or from control_points with optional degree, knots and weights. Do not supply both point definitions.",
            PointCollectionSchema(
            "fit_points", minimumPoints: 2, includeClosed: true)),
        Tool("select_entities", "Replace the current selection with the supplied entity IDs.", EntityIdsSchema(required: true)),
        Tool("select_by_bounds", "Select entities intersecting or contained by a world-coordinate rectangle.",
            SelectionBoundsSchema()),
        Tool("select_by_polygon", "Select entities intersecting or contained by a world-coordinate polygon.",
            SelectionPolygonSchema()),
        Tool("select_by_filter", "Select entities in the active space by type, layer, name, visibility, or lock state.",
            SelectionFilterSchema()),
        Tool("clear_selection", "Clear the current entity selection. This is undoable in editor selection history.",
            new { type = "object", properties = new { }, additionalProperties = false }),
        Tool("set_drawing_layer", "Set the active drawing layer used when creation tools omit layer.",
            new
            {
                type = "object",
                properties = new { layer = String("Existing layer name or ID") },
                required = new[] { "layer" },
                additionalProperties = false
            }),
        Tool(
            "measure_geometry",
            "Measure points or supplied/currently selected entities. Lengths, coordinates, areas, and angles use canonical millimetres/degrees.",
            MeasurementSchema()),
        Tool("move_entities", "Move supplied entity IDs, or the current selection when IDs are omitted.",
            new
            {
                type = "object",
                properties = new
                {
                    entity_ids = EntityIdArray(),
                    delta_x = Number("World-coordinate X movement"),
                    delta_y = Number("World-coordinate Y movement")
                },
                required = new[] { "delta_x", "delta_y" },
                additionalProperties = false
            }),
        Tool(
            "delete_entities",
            "Delete supplied entity IDs, or the current selection when IDs are omitted. Requires explicit confirm=true and is undoable.",
            DeleteEntitiesSchema()),
        Tool("change_entity_layer", "Move supplied entities to an existing target layer.",
            new
            {
                type = "object",
                properties = new { entity_ids = EntityIdArray(), layer = String("Existing target layer name") },
                required = new[] { "entity_ids", "layer" },
                additionalProperties = false
            }),
        Tool("undo", "Undo the latest CAD document command or command batch.",
            new { type = "object", properties = new { }, additionalProperties = false }),
        Tool("redo", "Redo the latest CAD document command or command batch.",
            new { type = "object", properties = new { }, additionalProperties = false }),
        Tool("undo_view", "Undo the latest viewport or selection editor action.",
            new { type = "object", properties = new { }, additionalProperties = false }),
        Tool("redo_view", "Redo the latest viewport or selection editor action.",
            new { type = "object", properties = new { }, additionalProperties = false })
    ];

    internal ICadToolDocumentSession Session => session;

    internal void ExecuteCommand(ICadCommand command)
    {
        ObjectDisposedException.ThrowIf(session.IsDisposed, session);
        session.CadEditor.ExecuteInBatch(command, batchId);
    }

    internal T ExecuteAtomically<T>(Func<T> operation)
    {
        ObjectDisposedException.ThrowIf(session.IsDisposed, session);
        var selection = session.CadEditor.Selection.EntityIds.ToArray();
        try
        {
            return session.CadEditor.DocumentCommands.ExecuteAtomicBatch(batchId, operation);
        }
        catch
        {
            // The batch rolled back, so a selection the operation made (often of an entity it created and
            // has now removed again) must go too: a failed call leaves the document exactly as it was.
            if (!session.IsDisposed)
            {
                session.CadEditor.Selection.Replace(selection);
                session.RequestRender();
            }
            throw;
        }
    }

    internal void ExecuteCreationCommand(ICadCommand command)
    {
        ObjectDisposedException.ThrowIf(session.IsDisposed, session);
        session.CadEditor.ExecuteCreationInBatch(command, batchId);
    }

    internal EntityId[] ResolveEntityIdsForTool(JsonElement arguments, bool allowSelectionFallback) =>
        ResolveEntityIds(arguments, allowSelectionFallback);

    /// <summary>Explicit IDs from another array property than entity_ids, validated like entity_ids.</summary>
    internal EntityId[] ResolveEntityIdsForTool(JsonElement arguments, string propertyName) =>
        ResolveEntityIds(arguments, allowSelectionFallback: false, propertyName);

    internal LayerId ResolveLayerForTool(string name) => ResolveLayer(name);

    internal CadEntity GetEntityForTool(EntityId id)
    {
        var editor = session.CadEditor;
        if (!editor.Document.TryGetEntity(id, out var entity) || entity is null || entity.IsErased)
            throw new ArgumentException($"Entity not found: {id.Value}");
        if (entity.OwnerBlockId != editor.ActiveOwnerBlockId)
            throw new InvalidOperationException($"Entity {id.Value} is not in the current editing space.");
        return entity;
    }

    internal void ValidateCreationTool(string toolName, JsonElement arguments)
    {
        var layerId = ResolveLayer(arguments);
        CadEntityAccessPolicy.EnsureCanAddToLayer(session.CadEditor.Document, layerId);
        _ = (ICadCommand)(toolName switch
        {
            "add_line" => CreateLineCommand(arguments),
            "add_circle" => CreateCircleCommand(arguments),
            "add_rectangle" => CreateRectangleCommand(arguments),
            "add_text" => CreateTextCommand(arguments),
            "add_shape_text" => CreateShapeTextCommand(arguments),
            "add_polyline" => CreatePolylineCommand(arguments),
            "add_arc" => CreateArcCommand(arguments),
            "add_ellipse" => CreateEllipseCommand(arguments),
            "add_ellipse_arc" => CreateEllipseArcCommand(arguments),
            "add_polygon" => CreatePolygonCommand(arguments),
            "add_spline" => CreateSplineCommand(arguments),
            _ => throw new ArgumentException($"Unsupported creation tool: {toolName}")
        });
    }

    public string Execute(AiToolCall toolCall) => ExecuteCore(toolCall, validateSchema: true);

    // Workspace dispatch has already validated its expanded appearance/document schema.
    internal string ExecuteValidated(AiToolCall toolCall) => ExecuteCore(toolCall, validateSchema: false);

    private string ExecuteCore(AiToolCall toolCall, bool validateSchema)
    {
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            using var arguments = JsonDocument.Parse(string.IsNullOrWhiteSpace(toolCall.ArgumentsJson)
                ? "{}"
                : toolCall.ArgumentsJson);
            if (validateSchema)
            {
                var normalized = CadToolSchemaValidator.NormalizeAndValidate(toolCall.Name, arguments.RootElement, ToolDefinitions);
                return ExecuteCore(toolCall with { ArgumentsJson = normalized.GetRawText() }, validateSchema: false);
            }
            return toolCall.Name switch
            {
                "add_dimension" => AddDimension(arguments.RootElement),
                "set_dimension" => SetDimension(arguments.RootElement),
                "detach_dimension" => DetachDimension(arguments.RootElement),
                "edit_curves" => EditCurves(arguments.RootElement),
                "array_entities" => ArrayEntities(arguments.RootElement),
                "get_document_summary" => GetDocumentSummary(),
                "get_view_settings" => GetViewSettings(),
                "set_view_settings" => SetViewSettings(arguments.RootElement),
                "manage_grid_presets" => ManageGridPresets(arguments.RootElement),
                "set_viewport" => SetViewport(arguments.RootElement),
                "get_entity_statistics" => GetEntityStatistics(arguments.RootElement),
                "list_entities" => ListEntities(arguments.RootElement),
                "add_line" => AddLine(arguments.RootElement),
                "add_circle" => AddCircle(arguments.RootElement),
                "add_rectangle" => AddRectangle(arguments.RootElement),
                "add_text" => AddText(arguments.RootElement),
                "add_shape_text" => AddShapeText(arguments.RootElement),
                "add_polyline" => AddPolyline(arguments.RootElement),
                "add_arc" => AddArc(arguments.RootElement),
                "add_ellipse" => AddEllipse(arguments.RootElement),
                "add_ellipse_arc" => AddEllipseArc(arguments.RootElement),
                "add_polygon" => AddPolygon(arguments.RootElement),
                "add_spline" => AddSpline(arguments.RootElement),
                "select_entities" => SelectEntities(arguments.RootElement),
                "select_by_bounds" => SelectByBounds(arguments.RootElement),
                "select_by_polygon" => SelectByPolygon(arguments.RootElement),
                "select_by_filter" => SelectByFilter(arguments.RootElement),
                "clear_selection" => ClearSelection(),
                "set_drawing_layer" => SetDrawingLayer(arguments.RootElement),
                "measure_geometry" => MeasureGeometry(arguments.RootElement),
                "move_entities" => MoveEntities(arguments.RootElement),
                "delete_entities" => DeleteEntities(arguments.RootElement),
                "change_entity_layer" => ChangeEntityLayer(arguments.RootElement),
                "undo" => Undo(),
                "redo" => Redo(),
                "undo_view" => UndoView(),
                "redo_view" => RedoView(),
                _ => Error($"Unknown CAD tool: {toolCall.Name}")
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Error(exception.Message);
        }
    }

    public string CreateToolUsageInstructions()
    {
        var editor = session.CadEditor;
        var viewport = editor.Viewport.VisibleWorldBounds;
        return $$"""
            You are the CAD editing assistant inside Direct2dCad. Use the supplied tools whenever the user asks to inspect or modify the drawing. Never claim an edit succeeded until its tool result confirms it. CAD coordinates use +X to the right and +Y upward. Angles exposed by tools are counter-clockwise degrees. The current editable owner space is the active model space, paper space, layout viewport model space, or block-edit space reported by get_document_summary. Mutating tools can only edit entities in that active owner space; scope=document is for inspection across spaces and does not grant permission to modify another space. Do not create a new document unless the user explicitly asks for one; always use the document_id of the requested open document.

            For complete entity counts or type inventories, call get_entity_statistics without a type filter. For counts constrained by names, states, styles, geometry, content, or bounds, call list_entities and use total_matches. list_entities is paged detail data, so never treat its returned entities as the whole document. Use get_view_settings before changing grid, snap, origin, background, precision, or display-unit settings. Use manage_grid_presets for named grid preset lifecycle. Use set_viewport for fit, zoom, pan, center, or entity/bounds fitting. Use measure_geometry for distances, angles, lengths, areas, intersections, nearest points, projections, and chords; its coordinates and lengths are canonical millimetres, and sampled curve operations report approximate=true. Geometry tool coordinates remain canonical millimetres regardless of the display unit. Prefer inspecting entities before changing existing ones. Keep replies concise and summarize created or changed entity IDs. The active drawing layer is '{{ResolveLayerName(session.DrawingLayerId)}}'. The visible world bounds are {{FormatRect(viewport)}}. Each mutating tool call creates an independent undo step.

            Selection fallback is intentionally limited: move_entities, transform_entities, delete_entities, create_block, and duplicate_entities may use the current selection when entity_ids is omitted. Property, fill, stroke, layer-change, geometry, and specific-property tools require explicit entity_ids. delete_entities additionally requires confirm=true; delete_layer requires delete_entities=true and confirm=true because it removes the layer's entities. For common appearance, color and graphic_style are mutually exclusive. By-layer color and line weight are resolved from the entity layer; query results include resolved appearance when available. For fill mode style, supply style; solid and hatch may use their documented defaults. Hatch arguments left out keep an entity's current hatch values, and the pattern otherwise defaults to ANSI31. Read get_entity_geometry before changing unknown geometry and include entity_type when possible.
            """;
    }

    private string GetDocumentSummary()
    {
        var editor = session.CadEditor;
        var document = editor.Document;
        var entities = GetCurrentSpaceEntities().ToArray();
        var bounds = entities.Aggregate(CadRectD.Empty, (current, entity) => current.Union(entity.Bounds));
        return Success(new
        {
            document = document.Name,
            is_read_only = document.IsReadOnly,
            compatibility_notice = document.CompatibilityNotice,
            active_space = editor.ActiveOwnerBlockId.ToString(),
            active_space_details = ActiveSpaceDetails(),
            entity_count = entities.Length,
            selected_entity_ids = editor.Selection.EntityIds.Select(id => id.Value).ToArray(),
            drawing_layer = ResolveLayerName(session.DrawingLayerId),
            layers = document.Layers.Values.Select(layer => new
            {
                id = layer.Id.Value,
                layer.Name,
                layer.IsVisible,
                layer.IsLocked,
                layer.IsFrozen
            }).ToArray(),
            content_bounds = RectDto(bounds),
            visible_bounds = RectDto(editor.Viewport.VisibleWorldBounds),
            view_settings = CreateViewSettingsObject(),
            entity_statistics = CadEntityQuery.CreateStatistics(
                document,
                editor.ActiveOwnerBlockId,
                editor.Selection.EntityIds.ToHashSet(),
                new CadEntityQueryOptions(
                    CadEntityQuery.CurrentSpaceScope,
                    null,
                    null,
                    SelectedOnly: false))
        });
    }

    private string GetEntityStatistics(JsonElement arguments)
    {
        var editor = session.CadEditor;
        return Success(CadEntityQuery.CreateStatistics(
            editor.Document,
            editor.ActiveOwnerBlockId,
            editor.Selection.EntityIds.ToHashSet(),
            CadEntityQueryProtocol.Parse(arguments, paged: false, MaximumListedEntities)));
    }

    private string ListEntities(JsonElement arguments)
    {
        var editor = session.CadEditor;
        return Success(CadEntityQuery.CreatePage(
            editor.Document,
            editor.ActiveOwnerBlockId,
            editor.Selection.EntityIds.ToHashSet(),
            CadEntityQueryProtocol.Parse(arguments, paged: true, MaximumListedEntities)));
    }

    private string SelectEntities(JsonElement arguments)
    {
        var ids = ResolveEntityIds(arguments, allowSelectionFallback: false);
        session.CadEditor.Execute(new SetSelectionCommand(ids));
        session.RequestRender();
        return SelectionResult();
    }

    private string MoveEntities(JsonElement arguments)
    {
        var ids = ResolveEntityIds(arguments, allowSelectionFallback: true);
        var delta = new CadVectorD(RequiredDouble(arguments, "delta_x"), RequiredDouble(arguments, "delta_y"));
        CadTransformFiniteGuard.EnsureTranslation("move_entities", ids.Select(GetEntityForTool), delta);
        // A zero move changes nothing: no undo step, and the result says so.
        if (delta.X == 0 && delta.Y == 0)
        {
            session.SelectEntities(ids);
            return Success(new { moved_entity_ids = ids.Select(id => id.Value).ToArray(), changed = false });
        }
        var command = new MoveEntitiesCommand(ids, delta);
        session.CadEditor.ExecuteInBatch(command, batchId);
        session.SelectEntities(ids);
        return Success(new { moved_entity_ids = ids.Select(id => id.Value).ToArray() });
    }

    private string DeleteEntities(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("confirm", out var confirmation) ||
            confirmation.ValueKind != JsonValueKind.True ||
            !confirmation.GetBoolean())
        {
            throw new ArgumentException("delete_entities requires confirm=true.");
        }
        var ids = ResolveEntityIds(arguments, allowSelectionFallback: true);
        var command = new DeleteEntitiesCommand(ids);
        session.CadEditor.ExecuteInBatch(command, batchId);
        session.SelectEntities([]);
        return Success(new { deleted_entity_ids = ids.Select(id => id.Value).ToArray() });
    }

    private string ChangeEntityLayer(JsonElement arguments)
    {
        var ids = ResolveEntityIds(arguments, allowSelectionFallback: false);
        var layerName = RequiredString(arguments, "layer");
        var targetLayer = ResolveLayer(layerName);
        // Entities already on the target layer need no command; when none moves, no undo step is added.
        var moving = ids.Where(id => session.CadEditor.Document.GetEntity(id).LayerId != targetLayer).ToArray();
        if (moving.Length > 0)
            session.CadEditor.ExecuteInBatch(new ChangeLayerCommand(moving, targetLayer), batchId);
        session.SelectEntities(ids);
        return Success(new
        {
            entity_ids = ids.Select(id => id.Value).ToArray(),
            layer = ResolveLayerName(targetLayer),
            changed = moving.Length > 0,
            changed_count = moving.Length
        });
    }

    // An empty history is reported as a failure: claiming success would tell the caller a change was reverted.
    // An unhealthy history still goes through Undo/Redo, which explain why they cannot run.
    private string Undo()
    {
        var commands = session.CadEditor.DocumentCommands;
        if (!commands.CanUndo && commands.IsHistoryHealthy)
            return CodedError("nothing_to_undo", "Nothing to undo: the document has no command to undo. The drawing is unchanged.");
        session.CadEditor.UndoDocument();
        return Success(new { action = "undo" });
    }

    private string Redo()
    {
        var commands = session.CadEditor.DocumentCommands;
        if (!commands.CanRedo && commands.IsHistoryHealthy)
            return CodedError("nothing_to_redo", "Nothing to redo: no undone command can be redone. The drawing is unchanged.");
        session.CadEditor.RedoDocument();
        return Success(new { action = "redo" });
    }

    private static string CodedError(string code, string message) =>
        Direct2dCad.AI.Contracts.CadJson.Serialize(new { success = false, code, error = message });

    private string ClearSelection()
    {
        session.CadEditor.Execute(new ClearSelectionCommand());
        session.RequestRender();
        return SelectionResult();
    }

    // Like undo and redo, an empty view history is an error: reporting success would claim a change.
    private string UndoView()
    {
        if (!session.CadEditor.EditorCommands.CanUndo)
            return CodedError("nothing_to_undo_view", "Nothing to undo_view: there is no viewport or selection action to undo. The view is unchanged.");
        session.CadEditor.UndoEditor();
        session.RequestRender();
        return SelectionResult(action: "undo_view");
    }

    private string RedoView()
    {
        if (!session.CadEditor.EditorCommands.CanRedo)
            return CodedError("nothing_to_redo_view", "Nothing to redo_view: no undone viewport or selection action can be redone. The view is unchanged.");
        session.CadEditor.RedoEditor();
        session.RequestRender();
        return SelectionResult(action: "redo_view");
    }

    private string ExecuteCreate(ICadCommand command, Func<EntityId?> getCreatedEntityId)
    {
        ExecuteCreationCommand(command);
        var id = getCreatedEntityId() ?? throw new InvalidOperationException("The CAD command did not create an entity.");
        return Success(new { created_entity_id = id.Value });
    }

    private IEnumerable<CadEntity> GetCurrentSpaceEntities()
    {
        var editor = session.CadEditor;
        return editor.Document.GetEntitiesInBlock(editor.ActiveOwnerBlockId)
            .Where(entity => !entity.IsErased);
    }

    private LayerId ResolveLayer(JsonElement arguments)
    {
        var layer = OptionalString(arguments, "layer");
        return layer is null ? session.DrawingLayerId : ResolveLayer(layer);
    }

    private LayerId ResolveLayer(string name)
    {
        var layer = session.CadEditor.Document.Layers.Values.FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.Id.Value.ToString(CultureInfo.InvariantCulture), name, StringComparison.Ordinal));
        return layer?.Id ?? throw new ArgumentException($"Layer not found: {name}");
    }

    private string ResolveLayerName(LayerId layerId)
    {
        return session.CadEditor.Document.TryGetLayer(layerId, out var layer) && layer is not null
            ? layer.Name
            : layerId.Value.ToString(CultureInfo.InvariantCulture);
    }

    private EntityId[] ResolveEntityIds(JsonElement arguments, bool allowSelectionFallback, string propertyName = "entity_ids")
    {
        if (arguments.TryGetProperty(propertyName, out var idsElement) && idsElement.ValueKind == JsonValueKind.Array)
        {
            var ids = idsElement.EnumerateArray()
                .Select(item => item.TryGetInt64(out var value)
                    ? new EntityId(value)
                    : throw new ArgumentException($"{propertyName} must contain integer IDs."))
                .Distinct()
                .ToArray();
            if (ids.Length > 0)
                return ValidateEntityIds(ids);
        }

        if (allowSelectionFallback)
        {
            var selected = session.CadEditor.Selection.EntityIds.ToArray();
            if (selected.Length > 0)
                return ValidateEntityIds(selected);
        }

        throw new ArgumentException("At least one entity ID is required.");
    }

    private EntityId[] ValidateEntityIds(EntityId[] ids)
    {
        foreach (var id in ids)
            _ = GetEntityForTool(id);
        return ids;
    }

    private string ResolveName(JsonElement arguments, string prefix)
    {
        var supplied = OptionalString(arguments, "name");
        if (supplied is not null)
            return supplied;

        var maximum = 0;
        foreach (var entity in session.CadEditor.Document.Entities.Values)
        {
            if (!entity.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (int.TryParse(entity.Name.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var suffix))
                maximum = Math.Max(maximum, suffix);
        }
        return $"{prefix}{maximum + 1}";
    }

    private static object RectDto(CadRectD rect) => rect.IsEmpty
        ? new { empty = true }
        : new { min_x = rect.MinX, min_y = rect.MinY, max_x = rect.MaxX, max_y = rect.MaxY };

    private static string FormatColor(CadColor color) =>
        $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";

    private static string FormatRect(CadRectD rect) => rect.IsEmpty
        ? "empty"
        : FormattableString.Invariant($"[{rect.MinX:0.###}, {rect.MinY:0.###}] to [{rect.MaxX:0.###}, {rect.MaxY:0.###}]");

    private static string Success(object value) => CadWorkspaceToolExecutor.SerializeSuccess(value);
    private static string Error(string message) => Direct2dCad.AI.Contracts.CadJson.Serialize(new { success = false, error = message });
}
