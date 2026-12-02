using System.Text.Json.Nodes;
using Direct2dCad.AI.Contracts;

namespace Direct2dCad.Application.Tests.ToolFuzzing;

internal sealed partial class ToolArgumentGenerator
{
    /// <summary>
    /// Hand-written valid calls for tools whose schema alone rarely yields a call that gets past the
    /// executor (shared bulk schemas, geometry that must fit an entity type, conditional operations).
    /// They seed the mutations as well, so these tools are fuzzed around a call that really works.
    /// </summary>
    private IEnumerable<JsonObject> Examples()
    {
        ChooseDocument(_world.DefaultDocumentId);
        long? Id(string type) => _document.EntitiesByType.TryGetValue(type, out var ids) && ids.Count > 0 ? ids[0] : null;
        JsonObject Json(object value) => CadJson.SerializeToNode(value)!.AsObject();
        var line = Id("Line");
        var circle = Id("Circle");
        var rectangle = Id("Rectangle");
        var text = Id("Text");
        var polyline = Id("Polyline");
        var examples = new List<JsonObject>();
        switch (Tool)
        {
            case "add_entities":
                examples.Add(Json(new
                {
                    entities = new object[]
                    {
                        new { type = "line", x1 = 0, y1 = 0, x2 = 10, y2 = 0, color = "#FF0000" },
                        new { type = "circle", center_x = 5, center_y = 5, radius = 2, fill = new { mode = "solid", color = "blue" } },
                        new { type = "text", text = "Label", x = 0, y = 10, height = 2.5 }
                    }
                }));
                break;
            case "transform_entities" when line is not null && circle is not null:
                examples.Add(Json(new { entity_ids = new[] { line, circle }, operation = "move", delta_x = 5, delta_y = -3 }));
                examples.Add(Json(new { entity_ids = new[] { circle }, operation = "scale", pivot_x = 0, pivot_y = 0, factor = 2 }));
                examples.Add(Json(new { entity_ids = new[] { line }, operation = "rotate", pivot_x = 0, pivot_y = 0, angle_degrees = 30 }));
                examples.Add(Json(new { entity_ids = new[] { line, circle }, operation = "mirror", axis_x = 0, axis_y = 0, axis_angle_degrees = 90, keep_source = true }));
                break;
            case "set_entity_geometry" when line is not null && circle is not null:
                examples.Add(Json(new { entity_id = line, start = new { x = 1, y = 1 }, end = new { x = 20, y = 5 } }));
                examples.Add(Json(new { entity_id = circle, center = new { x = 40, y = 40 }, radius = 6 }));
                break;
            case "edit_curves" when line is not null:
                examples.Add(Json(new { operation = "offset", entity_ids = new[] { line }, distance = 5, x = 50, y = 10 }));
                break;
            case "array_entities" when circle is not null:
                examples.Add(Json(new { operation = "rectangular", entity_ids = new[] { circle }, rows = 2, columns = 3, spacing_x = 30, spacing_y = 30 }));
                examples.Add(Json(new { operation = "polar", entity_ids = new[] { circle }, center_x = 0, center_y = 0, count = 4 }));
                break;
            case "measure_geometry" when line is not null && circle is not null:
                examples.Add(Json(new { operation = "measure", entity_ids = new[] { line } }));
                examples.Add(Json(new { operation = "intersections", entity_ids = new[] { line, circle } }));
                examples.Add(Json(new { operation = "nearest_point", entity_ids = new[] { circle }, point = new { x = 0, y = 0 } }));
                break;
            case "select_by_polygon":
                examples.Add(Json(new { points = new[] { new { x = -10, y = -10 }, new { x = 120, y = -10 }, new { x = 120, y = 120 } }, mode = "Replace" }));
                break;
            case "set_entity_specific_properties" when text is not null:
                examples.Add(Json(new { entity_ids = new[] { text }, text = "Changed" }));
                break;
            case "transfer_entities" when line is not null:
                examples.Add(Json(new { source_document_id = _world.DefaultDocumentId, target_document_id = _world.DocumentIds[^1], operation = "copy", entity_ids = new[] { line } }));
                break;
            case "boolean_regions" when circle is not null && rectangle is not null:
                examples.Add(Json(new { operation = "union", entity_ids = new[] { circle, rectangle } }));
                break;
            case "add_dimension":
                examples.Add(Json(new { kind = "Aligned", anchors = new[] { new { x = 0, y = 0 }, new { x = 30, y = 40 } }, x = 10, y = 30 }));
                break;
            case "set_entity_fill" when circle is not null:
                examples.Add(Json(new { entity_ids = new[] { circle }, mode = "hatch", pattern = "Grid", color = "#000000" }));
                // Omitted hatch arguments keep each entity's current values.
                if (rectangle is not null)
                    examples.Add(Json(new { entity_ids = new[] { circle, rectangle }, mode = "hatch", scale = 2 }));
                break;
            case "edit_block":
                examples.Add(Json(new { block = "Bolt" }));
                break;
            case "set_entity_common_properties" when polyline is not null:
                examples.Add(Json(new { entity_ids = new[] { polyline }, z_index = 3, color = "#112233" }));
                break;
            case "delete_entities" when line is not null:
                examples.Add(Json(new { entity_ids = new[] { line }, confirm = true }));
                break;
            case "set_view_settings":
                examples.Add(Json(new { grid_snap_enabled = true }));
                break;
            case "explode_entities" when polyline is not null && rectangle is not null:
                examples.Add(Json(new { entity_ids = new[] { polyline, rectangle } }));
                if (Id("BlockReference") is { } reference)
                    examples.Add(Json(new { entity_ids = new[] { reference, line ?? reference } }));
                break;
            case "match_properties" when line is not null && polyline is not null && circle is not null:
                examples.Add(Json(new { source_entity_id = polyline, target_entity_ids = new[] { line, circle } }));
                break;
            case "purge_unused":
                examples.Add(Json(new { confirm = true }));
                break;
        }
        return examples.Where(example => IsSchemaValid(example));
    }
}
