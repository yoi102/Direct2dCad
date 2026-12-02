using System.Text.Json;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Application.Tools;

internal static class CadGeometryTools
{
    private const double DegreesPerRadian = 180.0 / Math.PI;

    internal static IReadOnlyList<AiToolDefinition> ToolDefinitions { get; } =
    [
        Tool("get_entity_geometry", "Read the exact typed geometry of one entity before editing it.",
            ObjectSchema(new Dictionary<string, object>
            {
                ["document_id"] = DocumentIdSchema(),
                ["entity_id"] = EntityIdSchema()
            }, ["entity_id"])),
        Tool(
            "set_entity_geometry",
            "Replace one entity's exact geometry with an undoable command. Supply the geometry fields for its type; an omitted rectangle corner radius, spline closed flag or shape-text factor keeps its current value.",
            GeometryMutationSchema()),
        Tool("transform_entities", "Move, rotate, uniformly scale, or mirror entities as one undoable document batch. Mirror with keep_source=true keeps the originals and adds mirrored copies.",
            TransformSchema()),
        Tool("duplicate_entities", "Duplicate entities in the current editing space with a world-coordinate offset.",
            ObjectSchema(new Dictionary<string, object>
            {
                ["document_id"] = DocumentIdSchema(),
                ["entity_ids"] = EntityIdsSchema(),
                ["delta_x"] = Number("World-coordinate X offset"),
                ["delta_y"] = Number("World-coordinate Y offset")
            }, ["delta_x", "delta_y"]))
    ];

    internal static object Execute(CadDocumentToolExecutor executor, string toolName, JsonElement arguments) => toolName switch
    {
        "get_entity_geometry" => GetEntityGeometry(executor, arguments),
        "set_entity_geometry" => SetEntityGeometry(executor, arguments),
        "transform_entities" => TransformEntities(executor, arguments),
        "duplicate_entities" => DuplicateEntities(executor, arguments),
        _ => throw new ArgumentException($"Unknown geometry tool: {toolName}")
    };

    private static object GetEntityGeometry(CadDocumentToolExecutor executor, JsonElement arguments)
    {
        var entity = GetEntity(executor, RequiredEntityId(arguments));
        return new
        {
            entity_id = entity.Id.Value,
            type = EntityType(entity),
            bounds = RectDto(entity.Bounds),
            geometry = GeometryDto(executor, entity)
        };
    }

    private static object SetEntityGeometry(CadDocumentToolExecutor executor, JsonElement arguments)
    {
        var id = RequiredEntityId(arguments);
        var entity = GetEntity(executor, id);
        if (arguments.TryGetProperty("entity_type", out var entityType) &&
            entityType.ValueKind == JsonValueKind.String &&
            !string.Equals(entityType.GetString(), EntityType(entity), StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"entity_type does not match entity {id.Value}; expected {EntityType(entity)}.");
        }
        var commands = CreateGeometryCommands(entity, arguments).ToList();
        if (entity is CadEllipse or CadEllipseArc or CadRectangle && arguments.TryGetProperty("rotation_degrees", out _))
            commands.Add(new SetEntityOrientationCommand(id, RequiredDouble(arguments, "rotation_degrees") / DegreesPerRadian));
        foreach (var command in commands)
            executor.ExecuteCommand(command);
        return new
        {
            entity_id = id.Value,
            type = EntityType(entity),
            geometry = GeometryDto(executor, GetEntity(executor, id))
        };
    }

    private static object TransformEntities(CadDocumentToolExecutor executor, JsonElement arguments)
    {
        var ids = executor.ResolveEntityIdsForTool(arguments, allowSelectionFallback: true);
        var operation = RequiredString(arguments, "operation").ToLowerInvariant();
        var keepSource = arguments.TryGetProperty("keep_source", out var keep) && keep.ValueKind == JsonValueKind.True;
        if (keepSource && operation != "mirror")
            throw new ArgumentException("keep_source applies only to operation=mirror.");
        var entities = ids.Select(executor.Session.CadEditor.Document.GetEntity).ToArray();
        ICadCommand command = operation switch
        {
            "move" => CreateMoveCommand(ids, entities, arguments),
            "rotate" => CreateRotateCommand(ids, entities, arguments),
            "scale" => CreateScaleCommand(ids, entities, arguments),
            "mirror" => CreateMirrorCommand(ids, entities, arguments, keepSource, executor.Session.CadEditor.ActiveOwnerBlockId),
            _ => throw new ArgumentException($"Unsupported transform operation: {operation}")
        };

        // An identity transform changes nothing, so it adds no undo step and says so; a scale by 1 used to record one.
        var identity = operation switch
        {
            "move" => RequiredDouble(arguments, "delta_x") == 0 && RequiredDouble(arguments, "delta_y") == 0,
            "rotate" => RequiredDouble(arguments, "angle_degrees") == 0,
            "scale" => RequiredDouble(arguments, "factor") == 1,
            _ => false
        };
        if (identity)
        {
            executor.Session.SelectEntities(ids);
            return new { operation, entity_ids = ids.Select(id => id.Value).ToArray(), changed = false };
        }

        executor.ExecuteCommand(command);
        if (keepSource)
        {
            // Like Mirror with Keep Source in the UI: the originals stay and the mirrored copies are selected.
            var created = ((MirrorEntitiesCommand)command).CreatedEntityIds.ToArray();
            if (created.Length != ids.Length)
                throw new NotSupportedException("keep_source needs every entity to support copying; nothing was mirrored.");
            executor.Session.SelectEntities(created);
            return new
            {
                operation,
                keep_source = true,
                changed = true,
                entity_ids = ids.Select(id => id.Value).ToArray(),
                created_entity_ids = created.Select(id => id.Value).ToArray()
            };
        }
        executor.Session.SelectEntities(ids);
        return new
        {
            operation,
            entity_ids = ids.Select(id => id.Value).ToArray(),
            changed = true
        };
    }

    private static object DuplicateEntities(CadDocumentToolExecutor executor, JsonElement arguments)
    {
        var ids = executor.ResolveEntityIdsForTool(arguments, allowSelectionFallback: true);
        var delta = new CadVectorD(RequiredDouble(arguments, "delta_x"), RequiredDouble(arguments, "delta_y"));
        CadTransformFiniteGuard.EnsureTranslation("duplicate_entities", ids.Select(executor.GetEntityForTool), delta);
        var command = new DuplicateEntitiesCommand(ids, delta, executor.Session.CadEditor.ActiveOwnerBlockId);
        executor.ExecuteCommand(command);
        var createdIds = command.CreatedEntityIds.ToArray();
        executor.Session.SelectEntities(createdIds);
        return new
        {
            source_entity_ids = ids.Select(id => id.Value).ToArray(),
            created_entity_ids = createdIds.Select(id => id.Value).ToArray()
        };
    }

    private static IReadOnlyList<ICadCommand> CreateGeometryCommands(CadEntity entity, JsonElement arguments) => entity switch
    {
        CadLine => [new SetLineGeometryCommand(entity.Id,
            RequiredPoint(arguments, "start"), RequiredPoint(arguments, "end"))],
        CadCircle => [new SetCircleGeometryCommand(entity.Id,
            RequiredPoint(arguments, "center"), RequiredPositive(arguments, "radius"))],
        CadArc => [new SetArcGeometryCommand(entity.Id,
            RequiredPoint(arguments, "center"),
            RequiredPositive(arguments, "radius"),
            RequiredDouble(arguments, "start_angle_degrees") / DegreesPerRadian,
            RequiredSweep(arguments, "sweep_angle_degrees") / DegreesPerRadian)],
        CadEllipse => [new SetEllipseGeometryCommand(entity.Id,
            RequiredPoint(arguments, "center"),
            RequiredPositive(arguments, "radius_x"),
            RequiredPositive(arguments, "radius_y"))],
        CadEllipseArc => [new SetEllipseArcGeometryCommand(entity.Id,
            RequiredPoint(arguments, "center"),
            RequiredPositive(arguments, "radius_x"),
            RequiredPositive(arguments, "radius_y"),
            RequiredDouble(arguments, "start_angle_degrees") / DegreesPerRadian,
            RequiredSweep(arguments, "sweep_angle_degrees") / DegreesPerRadian)],
        CadRectangle rectangle => CreateRectangleGeometryCommands(rectangle, arguments),
        CadPolyline => [new SetPolylineGeometryCommand(entity.Id,
            CadDocumentToolExecutor.RequiredPoints(arguments, "points", 2), RequiredBool(arguments, "closed"))],
        CadSpline spline => [new SetSplineGeometryCommand(entity.Id,
            CadSplineTools.Parse(arguments, closedWhenOmitted: spline.Closed))],
        CadCompositePath => CreateCompositePathGeometryCommands(entity.Id, arguments),
        CadText => [new SetTextGeometryCommand(entity.Id,
            RequiredPoint(arguments, "position"),
            RequiredPositive(arguments, "height"),
            RequiredDouble(arguments, "rotation_degrees") / DegreesPerRadian)],
        CadShapeText shapeText => [new SetShapeTextGeometryCommand(entity.Id,
            RequiredPoint(arguments, "position"),
            RequiredPositive(arguments, "height"),
            RequiredDouble(arguments, "rotation_degrees") / DegreesPerRadian,
            OptionalPositive(arguments, "width_factor", shapeText.WidthFactor),
            OptionalNonNegative(arguments, "character_spacing_factor", shapeText.CharacterSpacingFactor),
            arguments.TryGetProperty("oblique_angle_degrees", out _)
                ? CadObliqueAngle.ToRadians(RequiredDouble(arguments, "oblique_angle_degrees"))
                : shapeText.ObliqueAngleRadians)],
        CadImage =>
        [
            new SetImageBoundsCommand(entity.Id, RequiredRect(arguments, "frame_bounds")),
            new SetImageRotationCommand(entity.Id, RequiredDouble(arguments, "rotation_degrees") / DegreesPerRadian)
        ],
        CadOleObject => [new SetOleObjectBoundsCommand(entity.Id, RequiredRect(arguments, "bounds"))],
        CadBlockReference => [new SetBlockReferenceTransformCommand(entity.Id,
            RequiredPoint(arguments, "position"),
            RequiredDouble(arguments, "rotation_degrees") / DegreesPerRadian,
            RequiredNonZero(arguments, "scale_x"),
            RequiredNonZero(arguments, "scale_y"))],
        _ => throw new NotSupportedException($"Exact geometry editing is not supported for {entity.GetType().Name}.")
    };

    private static IReadOnlyList<ICadCommand> CreateRectangleGeometryCommands(CadRectangle rectangle, JsonElement arguments)
    {
        var bounds = RequiredRect(arguments, "bounds");
        // Omitted radii keep the current rounding. A lone corner_radius_x still sets both, as it always has.
        var hasRadiusX = arguments.TryGetProperty("corner_radius_x", out _);
        var radiusX = OptionalNonNegative(arguments, "corner_radius_x", rectangle.CornerRadiusX);
        var radiusY = OptionalNonNegative(arguments, "corner_radius_y", hasRadiusX ? radiusX : rectangle.CornerRadiusY);
        return [new SetRectangleGeometryCommand(rectangle.Id, bounds), new SetRectangleCornerRadiusCommand(rectangle.Id, radiusX, radiusY)];
    }

    private static IReadOnlyList<ICadCommand> CreateCompositePathGeometryCommands(EntityId id, JsonElement arguments)
    {
        var geometry = CadCompositePathTools.Parse(arguments);
        return [new SetCompositePathGeometryCommand(id, geometry.StartPoint, geometry.Segments, geometry.Closed)];
    }

    private static object GeometryDto(CadDocumentToolExecutor executor, CadEntity entity) => entity switch
    {
        CadDimension d => new
        {
            kind = d.Definition.Kind.ToString(),
            anchors = d.Definition.Anchors.Select(a => PointDto(a.Point)).ToArray(),
            anchor_references = d.Definition.Anchors.Select(a => a.Reference).ToArray(),
            placement = PointDto(d.Definition.Placement),
            style = d.Definition.Style,
            annotation_scale = d.Definition.AnnotationScale,
            text_override = d.Definition.TextOverride,
            rotation_degrees = d.Definition.LinearRotationRadians * DegreesPerRadian,
            association = d.AssociationState.ToString(),
            measurement = d.Measurement,
            text = d.DisplayText
        },
        CadRegion region => new
        {
            closed = true,
            area = region.Area,
            perimeter = region.Length,
            perimeter_approximate = region.Contours.Any(c => c.Edges.Any(p => p.IsEllipse)),
            contours = region.Contours.Select(c => new
            {
                signed_area = c.SignedArea,
                edges = c.Edges.Select(p => new
                {
                    kind = p.IsLine ? "Line" : p.IsEllipse ? "EllipseArc" : "Arc",
                    start = PointDto(p.Start),
                    end = PointDto(p.End),
                    center = p.IsLine ? null : (object)PointDto(p.Center),
                    radius = p.IsLine || p.IsEllipse ? (double?)null : p.Radius,
                    radius_x = p.IsEllipse ? (double?)p.RadiusX : null,
                    radius_y = p.IsEllipse ? (double?)p.RadiusY : null,
                    rotation_degrees = p.IsEllipse ? (double?)(p.Rotation * DegreesPerRadian) : null,
                    start_angle_degrees = p.IsLine ? (double?)null : p.StartAngle * DegreesPerRadian,
                    sweep_angle_degrees = p.IsLine ? (double?)null : p.Sweep * DegreesPerRadian
                }).ToArray()
            }).ToArray()
        },
        CadLine line => new { start = PointDto(line.Start), end = PointDto(line.End) },
        CadCircle circle => new { center = PointDto(circle.Center), radius = circle.Radius },
        CadArc arc => new
        {
            center = PointDto(arc.Center),
            radius = arc.Radius,
            start_angle_degrees = arc.StartAngleRadians * DegreesPerRadian,
            sweep_angle_degrees = arc.SweepAngleRadians * DegreesPerRadian,
            start = PointDto(arc.StartPoint),
            end = PointDto(arc.EndPoint)
        },
        CadEllipse ellipse => new
        {
            center = PointDto(ellipse.Center),
            radius_x = ellipse.RadiusX,
            radius_y = ellipse.RadiusY,
            rotation_degrees = ellipse.RotationRadians * DegreesPerRadian
        },
        CadEllipseArc ellipseArc => new
        {
            center = PointDto(ellipseArc.Center),
            radius_x = ellipseArc.RadiusX,
            radius_y = ellipseArc.RadiusY,
            rotation_degrees = ellipseArc.RotationRadians * DegreesPerRadian,
            start_angle_degrees = ellipseArc.StartAngleRadians * DegreesPerRadian,
            sweep_angle_degrees = ellipseArc.SweepAngleRadians * DegreesPerRadian
        },
        CadRectangle rectangle => new
        {
            bounds = RectDto(rectangle.FrameBounds),
            rotation_degrees = rectangle.RotationRadians * DegreesPerRadian,
            corner_radius_x = rectangle.CornerRadiusX,
            corner_radius_y = rectangle.CornerRadiusY
        },
        CadPolyline polyline => new { points = polyline.Points.Select(PointDto).ToArray(), closed = polyline.Closed },
        CadSpline spline => new
        {
            definition = spline.Geometry.IsFitDefined ? "fit_points" : "control_points",
            degree = spline.Degree,
            control_points = spline.ControlPoints.Select(PointDto).ToArray(),
            knots = spline.Knots,
            weights = spline.Weights,
            periodic = spline.Nurbs.IsPeriodic,
            bezier_segments_are_display_approximation = true,
            fit_points = spline.FitPoints.Select(PointDto).ToArray(),
            closed = spline.Closed,
            bezier_segments = spline.GetBezierSegments().Select(segment => new
            {
                start = PointDto(segment.Start),
                control1 = PointDto(segment.Control1),
                control2 = PointDto(segment.Control2),
                end = PointDto(segment.End)
            }).ToArray()
        },
        CadCompositePath path => CadCompositePathTools.ToDto(path),
        CadText text => new
        {
            text.Text,
            position = PointDto(text.Position),
            height = text.Height,
            rotation_degrees = text.RotationRadians * DegreesPerRadian,
            text_style_id = text.TextStyleId?.Value,
            inverted = text.IsInverted,
            inverted_margin_factor = text.InvertedMarginFactor,
            local_bounds = RectDto(text.LocalBounds)
        },
        CadShapeText text => new
        {
            text.Text,
            position = PointDto(text.Position),
            height = text.Height,
            rotation_degrees = text.RotationRadians * DegreesPerRadian,
            width_factor = text.WidthFactor,
            character_spacing_factor = text.CharacterSpacingFactor,
            oblique_angle_degrees = text.ObliqueAngleRadians * DegreesPerRadian,
            shape_font = text.ShapeFontId.Value,
            inverted = text.IsInverted,
            inverted_margin_factor = text.InvertedMarginFactor
        },
        CadImage image => new
        {
            frame_bounds = RectDto(image.FrameBounds),
            rotation_degrees = image.RotationRadians * DegreesPerRadian,
            pixel_width = image.PixelWidth,
            pixel_height = image.PixelHeight,
            opacity = image.Opacity,
            source_name = image.SourceName,
            content_type = image.ContentType
        },
        CadOleObject ole => new
        {
            bounds = RectDto(ole.Bounds),
            opacity = ole.Opacity,
            source_name = ole.SourceName,
            content_type = ole.ContentType
        },
        CadBlockReference block => new
        {
            definition_block_id = block.DefinitionBlockId.Value,
            definition_name = executor.Session.CadEditor.Document.TryGetBlock(block.DefinitionBlockId, out var definition)
                ? definition?.Name
                : null,
            position = PointDto(block.Position),
            rotation_degrees = block.RotationRadians * DegreesPerRadian,
            scale_x = block.ScaleX,
            scale_y = block.ScaleY
        },
        _ => new { bounds = RectDto(entity.Bounds) }
    };

    private static CadEntity GetEntity(CadDocumentToolExecutor executor, EntityId id)
    {
        return executor.GetEntityForTool(id);
    }

    private static string EntityType(CadEntity entity) => entity switch
    {
        CadLine => "Line",
        CadCircle => "Circle",
        CadArc => "Arc",
        CadEllipse => "Ellipse",
        CadEllipseArc => "EllipseArc",
        CadRectangle => "Rectangle",
        CadPolyline => "Polyline",
        CadSpline => "Spline",
        CadCompositePath => "CompositePath",
        CadDimension => "Dimension",
        CadRegion => "Region",
        CadText => "Text",
        CadShapeText => "ShapeText",
        CadImage => "Image",
        CadOleObject => "OleObject",
        CadBlockReference => "BlockReference",
        _ => entity.GetType().Name
    };

    private static object GeometryMutationSchema()
    {
        var properties = GeometryProperties();
        foreach (var pair in CadSplineTools.Properties()) properties[pair.Key] = pair.Value;
        properties["document_id"] = DocumentIdSchema();
        properties["entity_id"] = EntityIdSchema();
        properties["entity_type"] = new
        {
            type = "string",
            @enum = new[]
            {
                "Line", "Circle", "Arc", "Ellipse", "EllipseArc", "Rectangle", "Polyline",
                "Spline", "CompositePath", "Text", "ShapeText", "Image", "OleObject", "BlockReference"
            },
            description = "Optional type assertion. Read get_entity_geometry first when unsure."
        };

        return new
        {
            type = "object",
            properties,
            required = new[] { "entity_id" },
            additionalProperties = false,
            anyOf = new[]
            {
                new { required = new[] { "start" } },
                new { required = new[] { "end" } },
                new { required = new[] { "center" } },
                new { required = new[] { "radius" } },
                new { required = new[] { "radius_x" } },
                new { required = new[] { "radius_y" } },
                new { required = new[] { "start_angle_degrees" } },
                new { required = new[] { "sweep_angle_degrees" } },
                new { required = new[] { "bounds" } },
                new { required = new[] { "frame_bounds" } },
                new { required = new[] { "corner_radius_x" } },
                new { required = new[] { "corner_radius_y" } },
                new { required = new[] { "points" } },
                new { required = new[] { "fit_points" } },
                new { required = new[] { "control_points" } },
                new { required = new[] { "segments" } },
                new { required = new[] { "closed" } },
                new { required = new[] { "position" } },
                new { required = new[] { "height" } },
                new { required = new[] { "rotation_degrees" } },
                new { required = new[] { "width_factor" } },
                new { required = new[] { "character_spacing_factor" } },
                new { required = new[] { "oblique_angle_degrees" } },
                new { required = new[] { "scale_x" } },
                new { required = new[] { "scale_y" } }
            },
            allOf = GeometryRequirements()
        };
    }

    private static MoveEntitiesCommand CreateMoveCommand(
        EntityId[] ids,
        IReadOnlyList<CadEntity> entities,
        JsonElement arguments)
    {
        var delta = new CadVectorD(RequiredDouble(arguments, "delta_x"), RequiredDouble(arguments, "delta_y"));
        CadTransformFiniteGuard.EnsureTranslation("transform_entities", entities, delta);
        return new MoveEntitiesCommand(ids, delta);
    }

    private static RotateEntitiesCommand CreateRotateCommand(
        EntityId[] ids,
        IReadOnlyList<CadEntity> entities,
        JsonElement arguments)
    {
        var angle = RequiredDouble(arguments, "angle_degrees") / DegreesPerRadian;
        foreach (var entity in entities)
            CadEntityTransformRules.EnsureRotationSupported(entity, angle);
        var pivot = RequiredCoordinatePair(arguments, "pivot");
        CadTransformFiniteGuard.EnsureRotation("transform_entities", entities, pivot, angle);
        return new RotateEntitiesCommand(ids, pivot, angle);
    }

    private static ScaleEntitiesCommand CreateScaleCommand(
        EntityId[] ids,
        IReadOnlyList<CadEntity> entities,
        JsonElement arguments)
    {
        var factor = RequiredPositive(arguments, "factor");
        foreach (var entity in entities)
            CadEntityTransformRules.EnsureScaleSupported(entity, factor);
        var pivot = RequiredCoordinatePair(arguments, "pivot");
        CadTransformFiniteGuard.EnsureScale("transform_entities", entities, pivot, factor);
        return new ScaleEntitiesCommand(ids, pivot, factor);
    }

    private static MirrorEntitiesCommand CreateMirrorCommand(
        EntityId[] ids,
        IReadOnlyList<CadEntity> entities,
        JsonElement arguments,
        bool keepSource,
        BlockId ownerBlockId)
    {
        var angle = RequiredDouble(arguments, "axis_angle_degrees") / DegreesPerRadian;
        foreach (var entity in entities)
            CadEntityTransformRules.EnsureMirrorSupported(entity, angle);
        var axis = RequiredCoordinatePair(arguments, "axis");
        CadTransformFiniteGuard.EnsureMirror("transform_entities", entities, axis, angle);
        return new MirrorEntitiesCommand(ids, axis, angle, keepSource, ownerBlockId);
    }

    private static object TransformSchema()
    {
        var properties = new Dictionary<string, object>
        {
            ["document_id"] = DocumentIdSchema(),
            ["entity_ids"] = EntityIdsSchema(),
            ["operation"] = new
            {
                type = "string",
                @enum = new[] { "move", "rotate", "scale", "mirror" },
                description = "move supports all editable entities; rotate supports arbitrary angles including oriented Ellipse/EllipseArc/Rectangle, except OleObject; scale requires a positive factor; mirror supports arbitrary axes except OleObject requires horizontal/vertical axes. All operands are validated before modification."
            },
            ["delta_x"] = Number("Required for move"),
            ["delta_y"] = Number("Required for move"),
            ["pivot_x"] = Number("Required for rotate and scale"),
            ["pivot_y"] = Number("Required for rotate and scale"),
            ["angle_degrees"] = Number("Counter-clockwise angle required for rotate"),
            ["factor"] = new { type = "number", exclusiveMinimum = 0.0 },
            ["axis_x"] = Number("A point on the mirror axis"),
            ["axis_y"] = Number("A point on the mirror axis"),
            ["axis_angle_degrees"] = Number("Counter-clockwise mirror-axis direction"),
            ["keep_source"] = new
            {
                type = "boolean",
                description = "mirror only: keep the originals and add mirrored copies, which are returned as created_entity_ids. Defaults to false."
            }
        };

        return new
        {
            type = "object",
            properties,
            required = new[] { "operation" },
            additionalProperties = false,
            allOf = new[]
            {
                ConditionalRequired("move", "delta_x", "delta_y"),
                ConditionalRequired("rotate", "pivot_x", "pivot_y", "angle_degrees"),
                ConditionalRequired("scale", "pivot_x", "pivot_y", "factor"),
                ConditionalRequired("mirror", "axis_x", "axis_y", "axis_angle_degrees")
            }
        };
    }

    private static object[] GeometryRequirements() =>
    [
        ConditionalRequiredForProperty("Line", "entity_type", "start", "end"),
        ConditionalRequiredForProperty("Circle", "entity_type", "center", "radius"),
        ConditionalRequiredForProperty("Arc", "entity_type", "center", "radius", "start_angle_degrees", "sweep_angle_degrees"),
        ConditionalRequiredForProperty("Ellipse", "entity_type", "center", "radius_x", "radius_y"),
        ConditionalRequiredForProperty("EllipseArc", "entity_type", "center", "radius_x", "radius_y", "start_angle_degrees", "sweep_angle_degrees"),
        ConditionalRequiredForProperty("Rectangle", "entity_type", "bounds"),
        ConditionalRequiredForProperty("Polyline", "entity_type", "points", "closed"),
        // closed may be omitted for a spline: the current closure is kept.
        ConditionalRequiredForProperty("Spline", "entity_type"),
        ConditionalRequiredForProperty("CompositePath", "entity_type", "start", "segments", "closed"),
        ConditionalRequiredForProperty("Text", "entity_type", "position", "height", "rotation_degrees"),
        ConditionalRequiredForProperty("ShapeText", "entity_type", "position", "height", "rotation_degrees"),
        ConditionalRequiredForProperty("Image", "entity_type", "frame_bounds", "rotation_degrees"),
        ConditionalRequiredForProperty("OleObject", "entity_type", "bounds"),
        ConditionalRequiredForProperty("BlockReference", "entity_type", "position", "rotation_degrees", "scale_x", "scale_y")
    ];

    private static object ConditionalRequired(
        string constant,
        params string[] required) =>
        ConditionalRequiredForProperty(constant, "operation", required);

    private static object ConditionalRequiredForProperty(
        string constant,
        string propertyName,
        params string[] required) => new Dictionary<string, object>
        {
            ["if"] = new Dictionary<string, object>
            {
                ["properties"] = new Dictionary<string, object>
                {
                    [propertyName] = new Dictionary<string, object> { ["const"] = constant }
                },
                ["required"] = new[] { propertyName }
            },
            ["then"] = new Dictionary<string, object> { ["required"] = required }
        };

    private static Dictionary<string, object> GeometryProperties() => new()
    {
        ["start"] = PointSchema("Line start"),
        ["end"] = PointSchema("Line end"),
        ["center"] = PointSchema("Circle, arc, or ellipse center"),
        ["position"] = PointSchema("Text or block insertion position"),
        ["radius"] = new { type = "number", exclusiveMinimum = 0.0 },
        ["radius_x"] = new { type = "number", exclusiveMinimum = 0.0 },
        ["radius_y"] = new { type = "number", exclusiveMinimum = 0.0 },
        ["start_angle_degrees"] = Number("Arc start angle"),
        ["sweep_angle_degrees"] = Number("Arc sweep angle"),
        ["bounds"] = RectSchema("Rectangle or OLE bounds"),
        ["frame_bounds"] = RectSchema("Unrotated image frame bounds"),
        ["corner_radius_x"] = new { type = "number", minimum = 0.0 },
        ["corner_radius_y"] = new { type = "number", minimum = 0.0 },
        ["points"] = PointArraySchema(2),
        ["fit_points"] = PointArraySchema(2),
        ["segments"] = CadCompositePathTools.ToolDefinition.Parameters.GetProperty("properties").GetProperty("segments"),
        ["closed"] = new { type = "boolean" },
        ["height"] = new { type = "number", exclusiveMinimum = 0.0 },
        ["rotation_degrees"] = Number("Counter-clockwise rotation"),
        ["width_factor"] = new { type = "number", exclusiveMinimum = 0.0 },
        ["character_spacing_factor"] = new { type = "number", minimum = 0.0 },
        ["oblique_angle_degrees"] = CadObliqueAngle.Schema("Shape-text oblique angle"),
        ["scale_x"] = Number("Non-zero block X scale"),
        ["scale_y"] = Number("Non-zero block Y scale")
    };

    private static CadPointD RequiredPoint(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var point) || point.ValueKind != JsonValueKind.Object)
            throw new ArgumentException($"{name} must be a point object.");
        return new CadPointD(RequiredDouble(point, "x"), RequiredDouble(point, "y"));
    }

    private static CadPointD RequiredCoordinatePair(JsonElement arguments, string prefix) => new(
        RequiredDouble(arguments, $"{prefix}_x"),
        RequiredDouble(arguments, $"{prefix}_y"));

    private static CadRectD RequiredRect(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var bounds) || bounds.ValueKind != JsonValueKind.Object)
            throw new ArgumentException($"{name} must be a bounds object.");
        var minX = RequiredDouble(bounds, "min_x");
        var minY = RequiredDouble(bounds, "min_y");
        var maxX = RequiredDouble(bounds, "max_x");
        var maxY = RequiredDouble(bounds, "max_y");
        if (maxX <= minX || maxY <= minY)
            throw new ArgumentException("max_x and max_y must be greater than min_x and min_y.");
        return CadRectD.FromLTRB(minX, minY, maxX, maxY);
    }

    private static EntityId RequiredEntityId(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("entity_id", out var value) || !value.TryGetInt64(out var id))
            throw new ArgumentException("entity_id must be an integer.");
        return new EntityId(id);
    }

    private static string RequiredString(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new ArgumentException($"{name} is required.");
        return value.GetString()!.Trim();
    }

    private static double RequiredDouble(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var value) || !value.TryGetDouble(out var result) || !double.IsFinite(result))
            throw new ArgumentException($"{name} must be a finite number.");
        return result;
    }

    private static double RequiredPositive(JsonElement arguments, string name)
    {
        var value = RequiredDouble(arguments, name);
        return value > 0 ? value : throw new ArgumentOutOfRangeException(name, "Value must be greater than zero.");
    }

    private static double RequiredNonZero(JsonElement arguments, string name)
    {
        var value = RequiredDouble(arguments, name);
        return Math.Abs(value) > 1e-9 ? value : throw new ArgumentOutOfRangeException(name, "Value must be non-zero.");
    }

    private static double RequiredSweep(JsonElement arguments, string name)
    {
        var value = RequiredDouble(arguments, name);
        return Math.Abs(value) > 1e-9 && Math.Abs(value) <= 360
            ? value
            : throw new ArgumentOutOfRangeException(name, "Sweep must be non-zero and no greater than 360 degrees.");
    }

    private static bool RequiredBool(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException($"{name} must be a boolean.");
        return value.GetBoolean();
    }

    private static double OptionalDouble(JsonElement arguments, string name, double fallback)
    {
        if (!arguments.TryGetProperty(name, out var value))
            return fallback;
        if (!value.TryGetDouble(out var result) || !double.IsFinite(result))
            throw new ArgumentException($"{name} must be a finite number.");
        return result;
    }

    private static double OptionalPositive(JsonElement arguments, string name, double fallback)
    {
        var value = OptionalDouble(arguments, name, fallback);
        return value > 0 ? value : throw new ArgumentOutOfRangeException(name, "Value must be greater than zero.");
    }

    private static double OptionalNonNegative(JsonElement arguments, string name, double fallback)
    {
        var value = OptionalDouble(arguments, name, fallback);
        return value >= 0 ? value : throw new ArgumentOutOfRangeException(name, "Value must not be negative.");
    }

    private static object PointDto(CadPointD point) => new { x = point.X, y = point.Y };
    private static object RectDto(CadRectD rect) => rect.IsEmpty
        ? new { empty = true }
        : new { min_x = rect.MinX, min_y = rect.MinY, max_x = rect.MaxX, max_y = rect.MaxY };

    private static object PointSchema(string description) => new
    {
        description,
        type = "object",
        properties = new { x = Number("X"), y = Number("Y") },
        required = new[] { "x", "y" },
        additionalProperties = false
    };

    private static object PointArraySchema(int minimum) => new
    {
        type = "array",
        minItems = minimum,
        items = PointSchema("CAD world-coordinate point")
    };

    private static object RectSchema(string description) => new
    {
        description,
        type = "object",
        properties = new
        {
            min_x = Number("Minimum X"),
            min_y = Number("Minimum Y"),
            max_x = Number("Maximum X"),
            max_y = Number("Maximum Y")
        },
        required = new[] { "min_x", "min_y", "max_x", "max_y" },
        additionalProperties = false
    };

    private static object ObjectSchema(IReadOnlyDictionary<string, object> properties, IReadOnlyList<string>? required = null) => new
    {
        type = "object",
        properties,
        required = required ?? [],
        additionalProperties = false
    };

    private static object EntityIdSchema() => new { type = "integer" };
    private static object DocumentIdSchema() => new { type = "string", description = "Stable open-document ID" };
    private static object EntityIdsSchema() => new
    {
        type = "array",
        minItems = 1,
        uniqueItems = true,
        items = EntityIdSchema()
    };
    private static object Number(string description) => new { type = "number", description };
    private static AiToolDefinition Tool(string name, string description, object schema) =>
        new(name, description, Direct2dCad.AI.Contracts.CadJson.SerializeToElement(schema));
}
