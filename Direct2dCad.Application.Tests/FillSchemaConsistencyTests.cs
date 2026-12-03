using System.Text.Json;
using Direct2dCad.Application.Tools;

namespace Direct2dCad.Application.Tests;

/// <summary>Every tool's fill argument is the one shared schema, so no copy can drift from the others again.</summary>
public sealed class FillSchemaConsistencyTests
{
    private static readonly string[] FillTools =
    [
        "add_circle", "add_ellipse", "add_rectangle", "add_polygon", "add_polyline", "add_spline", "add_composite_path", "add_entities"
    ];

    [Fact]
    public void EveryFillArgumentHasTheSameFieldsDescriptionsAndRules()
    {
        // add_entities and add_composite_path kept copies without the gradient and hatch-origin descriptions and
        // without the per-mode rules the other creation tools state.
        var fills = new List<(string Tool, JsonElement Schema)>();
        foreach (var tool in CadWorkspaceToolExecutor.ToolDefinitions)
            CollectFillArguments(tool.Name, tool.Parameters, fills);
        Assert.Equal(FillTools.Order(), fills.Select(fill => fill.Tool).Distinct().Order());
        var (referenceTool, reference) = fills[0];
        foreach (var (tool, schema) in fills)
            Assert.True(JsonElement.DeepEquals(reference, schema), $"{tool}'s fill schema differs from {referenceTool}'s:\n{schema}");

        // set_entity_fill takes the same fields and rules at its top level, next to the entities they apply to.
        var setFill = CadWorkspaceToolExecutor.ToolDefinitions.Single(tool => tool.Name == "set_entity_fill").Parameters;
        var fields = reference.GetProperty("properties");
        var setFillFields = setFill.GetProperty("properties");
        Assert.Equal(Names(fields), Names(setFillFields).Except(["document_id", "entity_ids"]));
        foreach (var field in fields.EnumerateObject())
            Assert.True(JsonElement.DeepEquals(field.Value, setFillFields.GetProperty(field.Name)), $"set_entity_fill.{field.Name} differs");
        Assert.True(JsonElement.DeepEquals(reference.GetProperty("allOf"), setFill.GetProperty("allOf")));

        // Every field that places a hatch or a gradient on its shape says how.
        foreach (var name in new[]
                 {
                     "origin_x", "origin_y", "gradient_scale", "gradient_angle_degrees", "gradient_origin_x", "gradient_origin_y",
                     "gradient_centered"
                 })
        {
            Assert.True(fields.GetProperty(name).TryGetProperty("description", out var description) &&
                        !string.IsNullOrWhiteSpace(description.GetString()), $"{name} has no description");
        }
    }

    [Fact]
    public void AddCompositePathNamesEveryFillKindItAccepts()
    {
        // It said "solid or hatch fill" although its schema also accepts gradient.
        var tool = CadWorkspaceToolExecutor.ToolDefinitions.Single(tool => tool.Name == "add_composite_path");
        var modes = tool.Parameters.GetProperty("properties").GetProperty("fill").GetProperty("properties").GetProperty("mode")
            .GetProperty("enum").EnumerateArray().Select(mode => mode.GetString()!).ToArray();

        Assert.Contains("gradient", modes);
        foreach (var kind in new[] { "solid", "hatch", "gradient" })
            Assert.Contains(kind, tool.Description, StringComparison.Ordinal);
    }

    // A fill argument is an object-typed "fill" property of any object schema, at any depth (add_entities has one per item).
    private static void CollectFillArguments(string tool, JsonElement schema, List<(string Tool, JsonElement Schema)> fills)
    {
        if (schema.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in schema.EnumerateArray())
                CollectFillArguments(tool, item, fills);
            return;
        }
        if (schema.ValueKind != JsonValueKind.Object)
            return;
        foreach (var property in schema.EnumerateObject())
        {
            if (property.Name == "properties" && property.Value.ValueKind == JsonValueKind.Object &&
                property.Value.TryGetProperty("fill", out var fill) &&
                fill.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "object")
            {
                fills.Add((tool, fill));
            }
            CollectFillArguments(tool, property.Value, fills);
        }
    }

    private static IEnumerable<string> Names(JsonElement properties) =>
        properties.EnumerateObject().Select(property => property.Name).Order();
}
