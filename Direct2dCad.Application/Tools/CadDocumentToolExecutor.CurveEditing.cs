using System.Text.Json;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Application.Tools;

public sealed partial class CadDocumentToolExecutor
{
    // Entity ID lists are sets, as in every other tool: a repeated ID used to be copied or edited twice.
    private static object CurveEditSchema() => new
    {
        type = "object",
        properties = new Dictionary<string, object>
        {
            ["operation"] = new { type = "string", @enum = new[] { "offset", "trim", "extend", "fillet", "chamfer", "join", "break" } },
            ["entity_ids"] = new { type = "array", minItems = 1, uniqueItems = true, items = new { type = "integer" } },
            ["boundary_ids"] = new { type = "array", minItems = 1, uniqueItems = true, items = new { type = "integer" } },
            ["x"] = Number("Side or picked segment X; millimetres"),
            ["y"] = Number("Side or picked segment Y; millimetres"),
            ["x2"] = Number("Second corner/break pick X"),
            ["y2"] = Number("Second corner/break pick Y"),
            ["distance"] = Number("Offset distance, fillet radius or first chamfer distance; positive"),
            ["second_distance"] = Number("Second chamfer distance; positive"),
            ["trim"] = new { type = "boolean" },
            ["all_corners"] = new
            {
                type = "boolean",
                description = "Apply fillet/chamfer to all sharp corners of one open or closed path. Otherwise use two picks on adjacent segments of one path or two different curves."
            }
        },
        required = new[] { "operation", "entity_ids" },
        additionalProperties = false
    };
    private static object ArraySchema() => new
    {
        type = "object",
        properties = new Dictionary<string, object>
        {
            ["operation"] = new { type = "string", @enum = new[] { "rectangular", "polar" } },
            ["entity_ids"] = new { type = "array", minItems = 1, uniqueItems = true, items = new { type = "integer" } },
            ["rows"] = new { type = "integer", minimum = 1 },
            ["columns"] = new { type = "integer", minimum = 1 },
            ["spacing_x"] = Number("X spacing in millimetres"),
            ["spacing_y"] = Number("Y spacing in millimetres"),
            ["center_x"] = Number("Center X in millimetres"),
            ["center_y"] = Number("Center Y in millimetres"),
            ["count"] = new { type = "integer", minimum = 2 },
            ["sweep_degrees"] = Number("Total angle; full 360 excludes duplicate final placement"),
            ["rotate_copies"] = new { type = "boolean" }
        },
        required = new[] { "operation", "entity_ids" },
        additionalProperties = false,
        // Each layout needs its own counts and placement, so a missing one is a validation error, not a failed lookup.
        allOf = new object[]
        {
            new
            {
                @if=new {properties=new {operation=new {@const="rectangular"}},required=new[]{"operation"}},
                then=new {required=new[]{"rows","columns","spacing_x","spacing_y"}}
            },
            new {@if=new {properties=new {operation=new {@const="polar"}},required=new[]{"operation"}},then=new {required=new[]{"center_x","center_y","count"}}}
        }
    };
    private static double EditNumber(JsonElement args, string name, double? fallback = null)
    {
        if (args.TryGetProperty(name, out var e) && e.TryGetDouble(out var n) && double.IsFinite(n)) return n;
        return fallback ?? throw new ArgumentException($"{name} must be a finite number.");
    }
    private string EditCurves(JsonElement args)
    {
        var ids = ResolveEntityIds(args, false); var document = session.CadEditor.Document;
        var entities = ids.Select(document.GetEntity).ToArray();
        var operation = args.GetProperty("operation").GetString();
        var allCorners = args.TryGetProperty("all_corners", out var all) && all.GetBoolean();
        // The curve planner refuses a size that is not positive with only its own parameter name.
        foreach (var size in new[] { "distance", "second_distance" })
            if (args.TryGetProperty(size, out _) && !(EditNumber(args, size) > 0)) throw new ArgumentException($"{size} must be greater than zero.");
        if (allCorners && operation is not ("fillet" or "chamfer")) throw new ArgumentException("all_corners only applies to fillet/chamfer.");
        var point = operation == "join" || allCorners ? default : new CadPointD(EditNumber(args, "x"), EditNumber(args, "y"));
        var second = args.TryGetProperty("x2", out _) ? new CadPointD(EditNumber(args, "x2"), EditNumber(args, "y2")) : (CadPointD?)null;
        var boundaries = args.TryGetProperty("boundary_ids", out var b)
            ? ValidateEntityIds(b.EnumerateArray().Select(e => new EntityId(e.GetInt64())).ToArray()).Select(document.GetEntity).ToArray()
            : [];
        if (operation is not "join" && operation is not ("fillet" or "chamfer") && ids.Length != 1)
            throw new ArgumentException("This operation requires exactly one target.");
        var plan = operation switch
        {
            "offset" => CadCurveEditing.Offset(entities[0], EditNumber(args, "distance"), point),
            "trim" => CadCurveEditing.Trim(entities[0], boundaries, point),
            "extend" => CadCurveEditing.Extend(entities[0], boundaries, point),
            "join" => CadCurveEditing.Join(entities),
            "break" => CadCurveEditing.Break(entities[0], point, second),
            "fillet" or "chamfer" when allCorners && entities.Length == 1 => CadCurveEditing.AllCorners(
                entities[0], EditNumber(args, "distance"), EditNumber(args, "second_distance", EditNumber(args, "distance")), operation == "fillet"),
            "fillet" or "chamfer" when !allCorners && entities.Length is 1 or 2 => CadCurveEditing.Corner(
                entities[0],
                entities.Length == 1 ? entities[0] : entities[1],
                point,
                second ?? throw new ArgumentException("The second pick is required."),
                EditNumber(args, "distance"),
                EditNumber(args, "second_distance", EditNumber(args, "distance")),
                operation == "fillet",
                !args.TryGetProperty("trim", out var t) || t.GetBoolean()),
            _ => throw new ArgumentException("Unsupported operation or target count.")
        };
        var command = new EditCurvesCommand(operation!, plan); ExecuteCommand(command);
        return Success(
            new
            {
                operation,
                result_entity_ids = command.ResultEntityIds.Select(id => id.Value),
                replaced_entity_ids = plan.Replacements.Select(r => r.SourceId.Value),
                reference_rule = "preserve compatible surviving IDs; type conversions, splits and joins return new IDs without guessing reference rebinding"
            });
    }
    private string ArrayEntities(JsonElement args)
    {
        var ids = ResolveEntityIds(args, false);
        foreach (var id in ids) GetEntityForTool(id);
        var op = args.GetProperty("operation").GetString();
        ArrayEntitiesCommand command;
        if (op == "rectangular")
        {
            var rows = ArrayCount(args, "rows"); var columns = ArrayCount(args, "columns");
            var spacingX = EditNumber(args, "spacing_x"); var spacingY = EditNumber(args, "spacing_y");
            // Copies at zero spacing would sit on top of each other; the command refused that with an
            // internal parameter name, so the tool names its own argument.
            if (columns > 1 && Math.Abs(spacingX) <= CadGeometryTolerance.Absolute)
                throw new ArgumentException("spacing_x must not be zero when columns is more than 1.");
            if (rows > 1 && Math.Abs(spacingY) <= CadGeometryTolerance.Absolute)
                throw new ArgumentException("spacing_y must not be zero when rows is more than 1.");
            command = new ArrayEntitiesCommand(ids, rows, columns, spacingX, spacingY);
        }
        else if (op == "polar")
        {
            var center = new CadPointD(EditNumber(args, "center_x"), EditNumber(args, "center_y"));
            var count = ArrayCount(args, "count");
            var sweepDegrees = EditNumber(args, "sweep_degrees", 360);
            if (Math.Abs(sweepDegrees) <= 1e-8 || Math.Abs(sweepDegrees) > 360)
                throw new ArgumentException("sweep_degrees must be non-zero and at most 360 in magnitude.");
            var sweep = sweepDegrees * Math.PI / 180;
            var rotate = !args.TryGetProperty("rotate_copies", out var rotateCopies) || rotateCopies.GetBoolean();
            command = new ArrayEntitiesCommand(ids, center, count, sweep, rotate);
        }
        else throw new ArgumentException("Unknown array operation.");
        // The command checks every placement before it copies anything; the error names the tool.
        try { ExecuteCommand(command); }
        catch (CadTransformRangeException range) { throw new CadTransformRangeException("array_entities", range.EntityId); }
        return Success(new { operation = op, created_entity_ids = command.CreatedEntityIds.Select(id => id.Value) });
    }

    private static int ArrayCount(JsonElement args, string name) =>
        args.TryGetProperty(name, out var value) && value.TryGetInt32(out var count)
            ? count
            : throw new ArgumentException($"{name} must be an integer.");
}
