using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Application.Tools;

namespace Direct2dCad.Application.Tests.ToolFuzzing;

/// <summary>What a fuzz case must lead to.</summary>
internal enum FuzzExpectation
{
    /// <summary>Success or a structured error are both acceptable; only the invariants apply.</summary>
    Any,
    /// <summary>The input is invalid: the call must fail and leave everything unchanged.</summary>
    Rejected,
    /// <summary>An alternative spelling of a valid case: it must behave exactly like that case.</summary>
    SameAsBase
}

/// <summary>One generated tool call.</summary>
internal sealed record FuzzCase(
    string Tool,
    string Kind,
    string Arguments,
    FuzzExpectation Expectation,
    string? Offending = null,
    int? BaseIndex = null)
{
    public int Index { get; init; }
    public override string ToString() => $"{Tool}#{Index} [{Kind}] {Clip(Arguments)}";
    private static string Clip(string text) => text.Length <= 400 ? text : text[..400] + "…";
}

/// <summary>How many cases of each family to draw per tool.</summary>
internal sealed record FuzzBudget(int Valid, int Boundary, int Invalid, int Equivalent)
{
    public static FuzzBudget Default { get; } = new(5, 12, 18, 3);
    public FuzzBudget Times(int factor) => new(Valid * factor, Boundary * factor, Invalid * factor, Equivalent * factor);
}

/// <summary>
/// Reads a tool's JSON schema and produces argument sets: valid ones that respect required fields,
/// enums, ranges and conditional rules; boundary values; invalid ones; and alternative spellings of
/// valid ones. References to entities, layers, styles, blocks, layouts and files point at the seeded
/// workspace. The same seed always produces the same cases.
/// </summary>
internal sealed partial class ToolArgumentGenerator
{
    private const string RawMarker = "\u0001raw:";
    private const long MissingId = 987_654_321;

    private readonly AiToolDefinition _tool;
    private readonly FuzzWorld _world;
    private readonly Random _random;
    private int _names;
    private DocumentFacts _document = null!;

    public ToolArgumentGenerator(AiToolDefinition tool, FuzzWorld world, int seed)
    {
        _tool = tool;
        _world = world;
        _random = new Random(seed);
    }

    private string Tool => _tool.Name;
    private JsonElement Schema => _tool.Parameters;

    public static int SeedFor(string tool, int runSeed)
    {
        // FNV-1a keeps the per-tool seed stable across processes, unlike string.GetHashCode.
        var hash = 2166136261u;
        foreach (var character in tool) hash = (hash ^ character) * 16777619u;
        return (int)(hash ^ (uint)runSeed);
    }

    public List<FuzzCase> Generate(FuzzBudget budget)
    {
        var cases = new List<FuzzCase>();
        void Add(FuzzCase item) => cases.Add(item with { Index = cases.Count });

        var bases = new List<(JsonObject Arguments, int Index)>();
        foreach (var example in Examples())
        {
            Add(new(Tool, "example", Serialize(example), FuzzExpectation.Any));
            bases.Add((example, cases.Count - 1));
        }
        var minimal = GenerateValid(optionalProbability: 0);
        if (minimal is not null)
        {
            Add(new(Tool, "valid-minimal", Serialize(minimal), FuzzExpectation.Any));
            bases.Add((minimal, cases.Count - 1));
        }
        for (var index = 0; index < budget.Valid; index++)
        {
            var arguments = GenerateValid(optionalProbability: 0.45);
            if (arguments is null) break;
            Add(new(Tool, "valid", Serialize(arguments), FuzzExpectation.Any));
            bases.Add((arguments, cases.Count - 1));
        }
        if (bases.Count == 0)
        {
            Add(new(Tool, "empty", "{}", FuzzExpectation.Any));
            return cases;
        }

        var boundary = new List<FuzzCase>();
        var invalid = new List<FuzzCase>();
        var equivalent = new List<FuzzCase>();
        foreach (var (arguments, baseIndex) in bases)
        {
            // Mutations refer to the document the base call targets.
            var documentId = (arguments["source_document_id"] ?? arguments["document_id"])?.GetValue<string>();
            ChooseDocument(documentId is not null && _world.Documents.ContainsKey(documentId) ? documentId : _world.DefaultDocumentId);
            Mutate(arguments, baseIndex, boundary, invalid, equivalent);
        }
        foreach (var item in Sample(boundary, budget.Boundary)) Add(item);
        foreach (var item in Sample(invalid, budget.Invalid)) Add(item);
        // Equivalent spellings are compared against their base, so only the first bases get them.
        foreach (var item in Sample(equivalent.Where(item => item.BaseIndex <= bases[Math.Min(1, bases.Count - 1)].Index).ToList(), budget.Equivalent)) Add(item);

        // Whole-document shapes that are not property mutations.
        Add(new(Tool, "invalid-not-object", "[]", FuzzExpectation.Rejected, "$"));
        Add(new(Tool, "invalid-unknown-property", Serialize(With(bases[0].Arguments, ["unexpected_field"], JsonValue.Create(1))),
            FuzzExpectation.Rejected, "unexpected_field"));
        if (bases[0].Arguments.Count > 0)
        {
            var (name, value) = bases[0].Arguments.First();
            var text = Serialize(bases[0].Arguments);
            var duplicate = "{" + JsonSerializer.Serialize(name) + ":" + Serialize(value) + "," + text[1..];
            Add(new(Tool, "invalid-duplicate-key", duplicate, FuzzExpectation.Rejected, name));
        }
        return cases;
    }

    /// <summary>Picks a deterministic, varied subset: round-robin across mutation kinds.</summary>
    private List<FuzzCase> Sample(List<FuzzCase> candidates, int count)
    {
        var groups = candidates.GroupBy(item => item.Kind).Select(group => new Queue<FuzzCase>(Shuffle(group.ToList()))).ToList();
        groups = Shuffle(groups);
        var result = new List<FuzzCase>();
        while (result.Count < count && groups.Any(group => group.Count > 0))
            foreach (var group in groups)
                if (group.Count > 0 && result.Count < count) result.Add(group.Dequeue());
        return result;
    }

    private List<T> Shuffle<T>(List<T> items)
    {
        for (var index = items.Count - 1; index > 0; index--)
        {
            var other = _random.Next(index + 1);
            (items[index], items[other]) = (items[other], items[index]);
        }
        return items;
    }

    // ---------------------------------------------------------------- valid generation

    private JsonObject? GenerateValid(double optionalProbability)
    {
        JsonObject? fallback = null;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            ChooseDocument();
            var arguments = GenerateObject(Schema, "", optionalProbability);
            Repair(arguments);
            if (IsSchemaValid(arguments)) return arguments;
            fallback ??= arguments;
            // Repair once more using the validator's own complaint, then give up on this attempt.
            for (var fix = 0; fix < 6 && TrySchemaError(arguments) is { } error; fix++)
                if (!FixFromError(arguments, error)) break;
            if (IsSchemaValid(arguments)) return arguments;
        }
        return null;
    }

    private void ChooseDocument(string? documentId = null)
    {
        documentId ??= _random.NextDouble() < 0.75 ? _world.DefaultDocumentId : Pick(_world.DocumentIds);
        _document = _world.Documents[documentId];
        _chosenDocument = documentId;
    }

    private string _chosenDocument = "";

    private JsonObject GenerateObject(JsonElement schema, string name, double optionalProbability)
    {
        var result = new JsonObject();
        if (!schema.TryGetProperty("properties", out var properties)) return result;
        var required = Required(schema);
        foreach (var property in properties.EnumerateObject())
        {
            var include = required.Contains(property.Name) || _random.NextDouble() < OptionalWeight(property.Name, optionalProbability);
            if (!include) continue;
            result[property.Name] = GenerateValue(property.Value, property.Name);
        }
        return result;
    }

    private double OptionalWeight(string property, double probability) => property switch
    {
        // Pointing at another document is interesting but makes most other references wrong.
        "document_id" => _chosenDocument == _world.DefaultDocumentId ? probability * 0.3 : 1,
        "confirm" or "allow_loss" => 0.9,
        "unexpected_field" => 0,
        _ => probability
    };

    private JsonNode? GenerateValue(JsonElement schema, string name)
    {
        if (schema.ValueKind != JsonValueKind.Object) return JsonValue.Create(1);
        if (schema.TryGetProperty("const", out var constant)) return JsonNode.Parse(constant.GetRawText());
        if (schema.TryGetProperty("enum", out var choices))
            return JsonNode.Parse(Pick(choices.EnumerateArray().ToList()).GetRawText());
        foreach (var keyword in new[] { "oneOf", "anyOf" })
            if (schema.TryGetProperty(keyword, out var branches) && !schema.TryGetProperty("type", out _))
            {
                var typed = branches.EnumerateArray().Where(branch => branch.TryGetProperty("type", out _) || branch.TryGetProperty("enum", out _)).ToList();
                if (typed.Count > 0) return GenerateValue(Pick(typed), name);
            }
        var types = Types(schema);
        if (types.Count == 0) return Semantic(name, "string") is { } loose ? loose : JsonValue.Create("value");
        var type = types.Contains("null") && types.Count > 1 && _random.NextDouble() < 0.8 ? Pick(types.Where(item => item != "null").ToList()) : Pick(types);
        return type switch
        {
            "object" => GenerateObject(schema, name, 0.5),
            "array" => GenerateArray(schema, name),
            "string" => Semantic(name, "string") ?? JsonValue.Create(Text(schema, name)),
            "integer" => Semantic(name, "integer") ?? JsonValue.Create(Integer(schema, name)),
            "number" => Semantic(name, "number") ?? JsonValue.Create(Number(schema, name)),
            "boolean" => JsonValue.Create(name is "confirm" or "allow_loss" || _random.NextDouble() < 0.5),
            "null" => null,
            _ => JsonValue.Create("value")
        };
    }

    private JsonArray GenerateArray(JsonElement schema, string name)
    {
        var minimum = schema.TryGetProperty("minItems", out var min) ? min.GetInt32() : 0;
        var maximum = schema.TryGetProperty("maxItems", out var max) ? max.GetInt32() : int.MaxValue;
        var unique = schema.TryGetProperty("uniqueItems", out var flag) && flag.ValueKind == JsonValueKind.True;
        if (IsEntityIdName(name))
        {
            var pool = PreferredEntities(name);
            // Too few preferred entities for minItems: fall back to every entity in the space.
            if (pool.Count < minimum) pool = _document.ActiveSpaceEntityIds;
            var low = Math.Max(1, minimum);
            var count = Math.Clamp(_random.Next(1, 4), low, Math.Max(low, Math.Min(maximum, pool.Count)));
            return new JsonArray(Shuffle(pool.ToList()).Take(Math.Max(count, minimum)).Select(id => (JsonNode)JsonValue.Create(id)).ToArray());
        }
        if (name == "preset_ids")
            return new JsonArray(Shuffle(_document.GridPresets.ToList()).Select(id => (JsonNode)JsonValue.Create(id.ToString())).ToArray());
        if (name == "layer_order" || name == "layers")
            return new JsonArray(Shuffle(_document.Layers.ToList()).Select(layer => (JsonNode)JsonValue.Create(layer.Name)).ToArray());
        if (name.EndsWith("_actions", StringComparison.Ordinal))
            return new JsonArray(Enumerable.Range(0, 8).Select(_ => (JsonNode)JsonValue.Create(Pick(FuzzWorkspace.RadialActions))).ToArray());
        var length = Math.Clamp(minimum + _random.Next(0, 3), minimum, Math.Min(maximum, minimum + 4));
        if (name is "points" or "fit_points" or "control_points" or "anchors") length = Math.Max(length, minimum);
        var items = schema.TryGetProperty("items", out var itemSchema) ? itemSchema : default;
        var array = new JsonArray();
        for (var index = 0; index < length; index++)
            array.Add(items.ValueKind == JsonValueKind.Object ? GenerateValue(items, Singular(name)) : JsonValue.Create(index));
        if (name == "stops" && array.Count >= 2)
        {
            // Gradients need offsets 0 and 1 at the ends.
            for (var index = 0; index < array.Count; index++)
                if (array[index] is JsonObject stop) stop["offset"] = array.Count == 1 ? 0 : (double)index / (array.Count - 1);
        }
        if (name == "dash_pattern" && array.Count > 0)
            for (var index = 0; index < array.Count; index++) array[index] = index % 2 == 0 ? 4.0 : -1.5;
        return array;
    }

    private static string Singular(string name) => name switch
    {
        "points" or "fit_points" or "control_points" or "anchors" => "point",
        "stops" => "stop",
        _ => name.TrimEnd('s')
    };

    // ---------------------------------------------------------------- semantic values

    private static bool IsEntityIdName(string name) =>
        name is "entity_id" or "entity_ids" or "subject_entity_id" or "source_entity_id" or "boundary_ids" or "target_entity_id" or "target_entity_ids";

    private IReadOnlyList<long> PreferredEntities(string name)
    {
        string[] types = (Tool, name) switch
        {
            ("set_dimension" or "detach_dimension" or "reassociate_dimension", _) => ["Dimension"],
            ("set_ole_object_data", _) => ["OleObject"],
            ("boolean_regions", _) => ["Circle", "Rectangle", "Ellipse", "Region", "Polyline"],
            ("edit_curves", _) => ["Line", "Arc", "Polyline", "CompositePath", "Circle"],
            ("set_entity_fill", _) => ["Circle", "Rectangle", "Ellipse", "Polyline", "Spline", "CompositePath"],
            ("set_entity_specific_properties", _) => ["Text", "ShapeText", "Image", "OleObject", "BlockReference"],
            ("add_dimension", "source_entity_id") => ["Line", "Circle", "Arc"],
            ("set_entity_stroke_style", _) => ["Line", "Arc", "Polyline", "Spline", "Circle"],
            ("explode_entities", _) => ["BlockReference", "Polyline", "Rectangle", "CompositePath", "Region"],
            _ => []
        };
        var preferred = types.SelectMany(type => _document.EntitiesByType.GetValueOrDefault(type) ?? []).ToList();
        if (preferred.Count > 0 && _random.NextDouble() < 0.8) return preferred;
        var all = _document.ActiveSpaceEntityIds.Except(_document.ProtectedEntityIds).ToList();
        return all.Count > 0 ? all : _document.ActiveSpaceEntityIds;
    }

    private JsonNode? Semantic(string name, string type)
    {
        if (type == "string")
        {
            switch (name)
            {
                case "document_id": return _chosenDocument;
                case "source_document_id": return _chosenDocument;
                case "target_document_id": return Pick(_world.DocumentIds);
                case "layer" or "reference_layer" or "target_layer" or "drawing_layer" or "layer_name":
                    return RandomReference(_document.Layers);
                case "graphic_style": return _random.NextDouble() < 0.15 ? "none" : RandomReference(_document.GraphicStyles);
                case "text_style": return RandomReference(_document.TextStyles);
                case "fill_style": return RandomReference(_document.FillStyles);
                case "pattern": return RandomReference(_document.HatchPatterns);
                case "line_type": return RandomReference(_document.LineTypes);
                case "block": return RandomReference(_document.Blocks);
                case "layout": return RandomReference(_document.Layouts);
                case "style" when Tool is "rename_style" or "delete_style": return RandomReference(_document.AllStyles.ToList());
                case "style": return RandomReference(_document.FillStyles);
                case "line_type_name": return RandomReference(_document.LineTypes);
                case "preset_id": return _document.GridPresets.Count > 0 ? Pick(_document.GridPresets).ToString() : Guid.Empty.ToString();
                case "recovery_id": return Pick(_world.RecoveryIds.DefaultIfEmpty("recovery-1").ToList());
                case "file_path": return FilePath();
                case "expected_sha256": return Convert.ToHexString(BitConverter.GetBytes(_random.NextInt64())).PadRight(64, '0');
                case "ole_base64": return Convert.ToBase64String([.. Enumerable.Range(0, 12).Select(_ => (byte)_random.Next(256))]);
                case "font_family": return Pick(["Arial", "Segoe UI", "Times New Roman"]);
                case "shape_font": return Pick(_document.ShapeFonts);
                case "color" or "stroke_color" or "foreground_color" or "background_color": return Color();
                case "name" or "new_name" or "reference_name": return FreshName();
                case "text": return Pick(["Fuzz text", "A", "Ünïcødé 漢字", "Line one\nLine two"]);
                case "text_override": return "≈ 12.5";
            }
            if (name.EndsWith("_color", StringComparison.Ordinal)) return Color();
            return null;
        }
        if (type == "integer")
        {
            switch (name)
            {
                case "entity_id" or "subject_entity_id" or "source_entity_id" or "target_entity_id":
                    return Pick(PreferredEntities(name));
                case "layout_id": return _document.Layouts.Count > 0 ? Pick(_document.Layouts).Id : 1;
                case "viewport_id":
                    var viewports = _document.ViewportsByLayout.Values.SelectMany(list => list).ToList();
                    return viewports.Count > 0 ? Pick(viewports) : 1;
                case "line_type_id": return Pick(_document.LineTypes).Id;
                case "layer_id": return Pick(_document.Layers).Id;
                case "style_id": return _document.AllStyles.Any() ? Pick(_document.AllStyles.ToList()).Id : 1;
                case "block_id": return _document.Blocks.Count > 0 ? Pick(_document.Blocks).Id : 1;
            }
        }
        return null;
    }

    private string FilePath()
    {
        string[] options = Tool switch
        {
            "open_document" => ["existing.d2cad", "alpha.d2cad", "missing.d2cad", "notes.txt"],
            "open_dxf" => ["existing.dxf", "existing.dxf", "broken.dxf", "missing.dxf"],
            "insert_image_from_file" => ["image.png", "image.png", "missing.png"],
            "export_dxf" => ["export-new.dxf", "existing.dxf", "nested/folder/export.dxf"],
            "export_svg" => ["export-new.svg", "notes.txt", "alpha.d2cad", "nested/folder/export.svg"],
            "export_pdf" => ["export-new.pdf", "notes.txt", "alpha.d2cad"],
            "export_png" => ["export-new.png", "image.png", "alpha.d2cad"],
            "save_compatible_copy" => ["copy-new.d2cad", "existing.d2cad"],
            "save_document" or "close_document" => ["saved-new.d2cad", "existing.d2cad", "alpha.d2cad"],
            _ => ["existing.d2cad", "image.png", "missing.bin"]
        };
        return _world.WorkPath(Pick(options));
    }

    private string RandomReference(IReadOnlyList<FuzzNamed> items)
    {
        if (items.Count == 0) return "0";
        var item = Pick(items);
        return _random.NextDouble() < 0.3 ? item.Id.ToString(CultureInfo.InvariantCulture) : item.Name;
    }

    private string FreshName() => $"Fuzz {Tool} {++_names}";

    private string Color() => Pick(["#336699", "#80FF0000", "red", "black", "#00000000", "transparent"]);

    private string Text(JsonElement schema, string name)
    {
        var minimum = schema.TryGetProperty("minLength", out var min) ? min.GetInt32() : 0;
        var text = Pick(["fuzz", "Fuzz value", "x"]);
        return text.Length >= minimum ? text : text.PadRight(minimum, 'x');
    }

    private long Integer(JsonElement schema, string name)
    {
        var (low, high) = Range(schema, name, integer: true);
        return (long)Math.Round(low + _random.NextDouble() * (high - low));
    }

    private double Number(JsonElement schema, string name)
    {
        var (low, high) = Range(schema, name, integer: false);
        // Two decimals keep generated geometry readable in failure messages.
        return Math.Round(low + _random.NextDouble() * (high - low), 2);
    }

    private static (double Low, double High) Range(JsonElement schema, string name, bool integer)
    {
        double low, high;
        if (name.Contains("degrees", StringComparison.Ordinal) || name.Contains("angle", StringComparison.Ordinal)) (low, high) = (-360, 360);
        else if (name is "rows" or "columns" or "count" or "degree") (low, high) = (1, 4);
        else if (name is "limit" or "max_results" or "maximum_size" or "max_size") (low, high) = (1, 100);
        else if (name is "offset" or "cursor" or "start_index") (low, high) = (0, 5);
        else if (name is "z_index" or "drawing_priority" or "priority") (low, high) = (-5, 5);
        else if (name is "precision" or "length_precision" or "angle_precision") (low, high) = (0, 6);
        else if (name.Contains("scale", StringComparison.Ordinal) || name.Contains("factor", StringComparison.Ordinal) ||
                 name is "opacity" or "weight") (low, high) = (0.25, 2);
        else if (name.Contains("radius", StringComparison.Ordinal) || name is "width" or "height" or "distance" or "second_distance" or
                 "size" or "padding" or "spacing" or "line_weight" || name.Contains("spacing", StringComparison.Ordinal) ||
                 name.Contains("size", StringComparison.Ordinal) || name.Contains("height", StringComparison.Ordinal) ||
                 name.Contains("width", StringComparison.Ordinal) || name.Contains("gap", StringComparison.Ordinal) ||
                 name.Contains("beyond", StringComparison.Ordinal) || name.Contains("length", StringComparison.Ordinal) ||
                 name.Contains("tolerance", StringComparison.Ordinal)) (low, high) = (0.5, 40);
        else (low, high) = (-150, 250);
        if (schema.TryGetProperty("minimum", out var minimum)) low = Math.Max(low, minimum.GetDouble());
        if (schema.TryGetProperty("exclusiveMinimum", out var exclusiveMinimum)) low = Math.Max(low, exclusiveMinimum.GetDouble() + (integer ? 1 : 0.01));
        if (schema.TryGetProperty("maximum", out var maximum)) high = Math.Min(high, maximum.GetDouble());
        if (schema.TryGetProperty("exclusiveMaximum", out var exclusiveMaximum)) high = Math.Min(high, exclusiveMaximum.GetDouble() - (integer ? 1 : 0.01));
        if (high < low)
        {
            // The name heuristic disagreed with the schema; the schema wins.
            low = schema.TryGetProperty("minimum", out minimum) ? minimum.GetDouble() : low;
            high = schema.TryGetProperty("maximum", out maximum) ? maximum.GetDouble() : low + 10;
        }
        if (integer) { low = Math.Ceiling(low); high = Math.Floor(high); }
        return (low, high);
    }

    // ---------------------------------------------------------------- schema repair

    /// <summary>Applies the object-level combinators the per-property generation cannot see.</summary>
    private void Repair(JsonObject arguments)
    {
        PruneOtherOperations(arguments);
        RepairObject(arguments, Schema);
        // Correlate a viewport with its layout so space switching and viewport tools can succeed.
        if (arguments["layout_id"] is JsonValue layoutValue && layoutValue.TryGetValue<long>(out var layoutId) &&
            arguments.ContainsKey("viewport_id") && _document.ViewportsByLayout.TryGetValue(layoutId, out var viewports) && viewports.Count > 0)
            arguments["viewport_id"] = Pick(viewports);
        if (arguments.ContainsKey("viewport_id") && !arguments.ContainsKey("layout_id") && Schema.GetProperty("properties").TryGetProperty("layout_id", out _))
        {
            var owner = _document.ViewportsByLayout.FirstOrDefault(pair => pair.Value.Count > 0);
            if (owner.Value is not null) { arguments["layout_id"] = owner.Key; arguments["viewport_id"] = Pick(owner.Value); }
        }
        if (arguments["min_x"] is JsonValue && arguments["max_x"] is JsonValue) OrderPair(arguments, "min_x", "max_x");
        if (arguments["min_y"] is JsonValue && arguments["max_y"] is JsonValue) OrderPair(arguments, "min_y", "max_y");
        foreach (var node in Descendants(arguments).OfType<JsonObject>())
        {
            if (node["min_x"] is JsonValue && node["max_x"] is JsonValue) OrderPair(node, "min_x", "max_x");
            if (node["min_y"] is JsonValue && node["max_y"] is JsonValue) OrderPair(node, "min_y", "max_y");
        }
    }

    /// <summary>
    /// Drops optional fields that the schema ties to another value of a discriminator (operation=rename
    /// requires preset_id, so preset_id has no meaning for reorder). Mutating an argument the chosen
    /// operation never reads would only test that it is ignored.
    /// </summary>
    private void PruneOtherOperations(JsonObject arguments)
    {
        if (!Schema.TryGetProperty("allOf", out var all)) return;
        var owners = new Dictionary<string, List<(string Discriminator, string Value)>>(StringComparer.Ordinal);
        foreach (var branch in all.EnumerateArray())
        {
            if (!branch.TryGetProperty("if", out var condition) || !branch.TryGetProperty("then", out var then) ||
                !condition.TryGetProperty("properties", out var conditionProperties) || !then.TryGetProperty("required", out var fields))
                continue;
            foreach (var discriminator in conditionProperties.EnumerateObject())
                if (discriminator.Value.TryGetProperty("const", out var value) && value.ValueKind == JsonValueKind.String)
                    foreach (var field in fields.EnumerateArray())
                    {
                        if (!owners.TryGetValue(field.GetString()!, out var list)) owners[field.GetString()!] = list = [];
                        list.Add((discriminator.Name, value.GetString()!));
                    }
        }
        var required = Required(Schema);
        foreach (var (field, list) in owners)
        {
            if (required.Contains(field) || !arguments.ContainsKey(field)) continue;
            var discriminator = list[0].Discriminator;
            if (arguments[discriminator] is JsonValue current && current.TryGetValue<string>(out var chosen) &&
                list.All(owner => owner.Discriminator != discriminator || owner.Value != chosen))
                arguments.Remove(field);
        }
    }

    private static void OrderPair(JsonObject node, string low, string high)
    {
        if (node[low]!.GetValueKind() != JsonValueKind.Number || node[high]!.GetValueKind() != JsonValueKind.Number) return;
        var a = node[low]!.GetValue<double>();
        var b = node[high]!.GetValue<double>();
        if (a >= b) { node[low] = Math.Min(a, b) - 1; node[high] = Math.Max(a, b) + 1; }
    }

    private void RepairObject(JsonObject value, JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object) return;
        if (schema.TryGetProperty("properties", out var properties))
            foreach (var property in properties.EnumerateObject())
                if (value[property.Name] is JsonObject child) RepairObject(child, property.Value);
        if (schema.TryGetProperty("anyOf", out var any) && !any.EnumerateArray().Any(branch => Matches(value, branch)))
            Satisfy(value, Pick(any.EnumerateArray().ToList()), schema);
        if (schema.TryGetProperty("oneOf", out var one) && one.EnumerateArray().Count(branch => Matches(value, branch)) != 1)
        {
            var branch = Pick(one.EnumerateArray().ToList());
            foreach (var other in one.EnumerateArray())
                if (other.TryGetProperty("required", out var names) && !JsonElement.DeepEquals(other, branch))
                    foreach (var item in names.EnumerateArray()) value.Remove(item.GetString()!);
            Satisfy(value, branch, schema);
        }
        if (schema.TryGetProperty("not", out var not) && Matches(value, not)) Break(value, not, schema);
        if (schema.TryGetProperty("allOf", out var all))
            foreach (var branch in all.EnumerateArray())
            {
                if (branch.TryGetProperty("if", out var condition))
                {
                    var then = Matches(value, condition) ? "then" : "else";
                    if (branch.TryGetProperty(then, out var consequence) && !Matches(value, consequence))
                    {
                        if (consequence.TryGetProperty("not", out var forbidden)) Break(value, forbidden, schema);
                        Satisfy(value, consequence, schema);
                    }
                }
                else if (!Matches(value, branch))
                {
                    if (branch.TryGetProperty("not", out var forbidden)) Break(value, forbidden, schema);
                    Satisfy(value, branch, schema);
                }
            }
        if (schema.TryGetProperty("dependentRequired", out var dependencies))
            foreach (var dependency in dependencies.EnumerateObject())
                if (value.ContainsKey(dependency.Name))
                    foreach (var required in dependency.Value.EnumerateArray())
                        if (!value.ContainsKey(required.GetString()!)) AddProperty(value, required.GetString()!, schema);
    }

    private void Satisfy(JsonObject value, JsonElement branch, JsonElement schema)
    {
        if (branch.TryGetProperty("required", out var names))
            foreach (var item in names.EnumerateArray())
                if (!value.ContainsKey(item.GetString()!)) AddProperty(value, item.GetString()!, schema);
        if (branch.TryGetProperty("properties", out var properties))
            foreach (var property in properties.EnumerateObject())
                if (value.ContainsKey(property.Name) && property.Value.TryGetProperty("const", out var constant))
                    value[property.Name] = JsonNode.Parse(constant.GetRawText());
        if (branch.TryGetProperty("anyOf", out var any) && !any.EnumerateArray().Any(option => Matches(value, option)))
            Satisfy(value, Pick(any.EnumerateArray().ToList()), schema);
        if (branch.TryGetProperty("not", out var not) && Matches(value, not)) Break(value, not, schema);
    }

    private void Break(JsonObject value, JsonElement forbidden, JsonElement schema)
    {
        var required = Required(schema);
        if (forbidden.TryGetProperty("required", out var names))
        {
            var candidates = names.EnumerateArray().Select(item => item.GetString()!).Where(name => !required.Contains(name)).ToList();
            if (candidates.Count > 0) value.Remove(Pick(candidates));
        }
        if (forbidden.TryGetProperty("anyOf", out var any))
            foreach (var option in any.EnumerateArray())
                if (option.TryGetProperty("required", out var optionNames))
                    foreach (var item in optionNames.EnumerateArray())
                        if (!required.Contains(item.GetString()!)) value.Remove(item.GetString()!);
    }

    private void AddProperty(JsonObject value, string name, JsonElement schema)
    {
        if (schema.TryGetProperty("properties", out var properties) && properties.TryGetProperty(name, out var propertySchema))
            value[name] = GenerateValue(propertySchema, name);
    }

    private static bool Matches(JsonNode? value, JsonElement schema)
    {
        try
        {
            CadToolSchemaValidator.Validate(CadJson.SerializeToElement(value), schema);
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    private bool FixFromError(JsonObject arguments, string error)
    {
        var match = PathPattern().Match(error);
        if (!match.Success) return false;
        var segments = match.Groups[1].Value.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;
        var name = segments[^1];
        var required = Required(Schema);
        if (segments.Length == 1 && error.Contains("required property is missing", StringComparison.Ordinal))
        {
            AddProperty(arguments, name, Schema);
            return true;
        }
        if (segments.Length == 1 && !required.Contains(name) && arguments.ContainsKey(name))
        {
            arguments.Remove(name);
            return true;
        }
        if (segments.Length == 1 && Schema.GetProperty("properties").TryGetProperty(name, out var propertySchema))
        {
            arguments[name] = GenerateValue(propertySchema, name);
            return true;
        }
        return false;
    }

    [GeneratedRegex(@"^\$((?:\.[A-Za-z_0-9]+)*)")]
    private static partial Regex PathPattern();

    // ---------------------------------------------------------------- mutations

    private void Mutate(JsonObject arguments, int baseIndex, List<FuzzCase> boundary, List<FuzzCase> invalid, List<FuzzCase> equivalent)
    {
        _currentBase = baseIndex;
        var properties = Schema.TryGetProperty("properties", out var list) ? list : default;
        var required = Required(Schema);
        foreach (var name in required)
            if (arguments.ContainsKey(name))
                invalid.Add(Invalid("invalid-missing-required", Without(arguments, name), name));

        foreach (var (path, schema) in Paths(arguments, Schema, []))
        {
            var name = path.Last() is string leaf ? leaf : path.Count > 1 && path[^2] is string parent ? parent : "$";
            var current = Get(arguments, path);
            var types = Types(schema);
            var isEnum = schema.TryGetProperty("enum", out var enumValues);
            var isInteger = types.Contains("integer") && !types.Contains("number");
            var isNumber = types.Contains("number") || types.Contains("integer");

            if (isNumber && current?.GetValueKind() == JsonValueKind.Number)
            {
                foreach (var literal in new[] { "NaN", "Infinity", "-Infinity" })
                    invalid.Add(Invalid("invalid-nonfinite-string", With(arguments, path, JsonValue.Create(literal)), name));
                invalid.Add(Invalid("invalid-wrong-type", With(arguments, path, JsonValue.Create("twelve")), name));
                invalid.Add(Invalid("invalid-wrong-type", With(arguments, path, JsonValue.Create(true)), name));
                if (schema.TryGetProperty("minimum", out var minimum))
                    invalid.Add(Invalid("invalid-below-minimum", With(arguments, path, Raw(Below(minimum.GetDouble(), isInteger))), name));
                if (schema.TryGetProperty("exclusiveMinimum", out var exclusive))
                    invalid.Add(Invalid("invalid-at-exclusive-minimum", With(arguments, path, Raw(Literal(exclusive.GetDouble()))), name));
                if (schema.TryGetProperty("maximum", out var maximum))
                    invalid.Add(Invalid("invalid-above-maximum", With(arguments, path, Raw(Above(maximum.GetDouble(), isInteger))), name));
                if (isInteger)
                {
                    invalid.Add(Invalid("invalid-fractional-integer", With(arguments, path, Raw("2.5")), name));
                    invalid.Add(Invalid("invalid-huge-integer", With(arguments, path, Raw("1e30")), name));
                    var whole = current.GetValue<long>();
                    equivalent.Add(Equivalent("equivalent-integer-as-decimal", With(arguments, path, Raw(whole + ".0")), baseIndex, name));
                    equivalent.Add(Equivalent("equivalent-integer-exponent", With(arguments, path, Raw(whole == 0 ? "0e0" : whole + "e0")), baseIndex, name));
                }
                else
                {
                    var number = current.GetValue<double>();
                    equivalent.Add(Equivalent("equivalent-quoted-number", With(arguments, path, JsonValue.Create(Literal(number))), baseIndex, name));
                }
                foreach (var candidate in BoundaryNumbers(schema, isInteger))
                    boundary.Add(new(Tool, "boundary-number", Serialize(With(arguments, path, Raw(candidate))), FuzzExpectation.Any, name, baseIndex));
                if (IsReference(name, isInteger))
                {
                    invalid.Add(Invalid("invalid-missing-reference", With(arguments, path, JsonValue.Create(MissingId)), name, MissingId.ToString(CultureInfo.InvariantCulture)));
                    if (IsEntityIdName(name) && _document.OtherSpaceEntityIds.Count > 0)
                        boundary.Add(new(Tool, "boundary-other-space-entity", Serialize(With(arguments, path, JsonValue.Create(Pick(_document.OtherSpaceEntityIds)))), FuzzExpectation.Any, name, baseIndex));
                    if (IsEntityIdName(name) && _document.ProtectedEntityIds.Count > 0)
                        boundary.Add(new(Tool, "boundary-protected-entity", Serialize(With(arguments, path, JsonValue.Create(Pick(_document.ProtectedEntityIds)))), FuzzExpectation.Any, name, baseIndex));
                }
            }
            else if (types.Contains("string") && current?.GetValueKind() == JsonValueKind.String)
            {
                var text = current.GetValue<string>();
                if (!types.Contains("number") && !types.Contains("integer"))
                    invalid.Add(Invalid("invalid-wrong-type", With(arguments, path, JsonValue.Create(12345)), name));
                invalid.Add(Invalid("invalid-wrong-type", With(arguments, path, new JsonObject()), name));
                if (isEnum)
                {
                    invalid.Add(Invalid("invalid-enum-value", With(arguments, path, JsonValue.Create("definitely_not_an_option")), name));
                    var variant = EnumVariant(text);
                    if (variant != text && EnumVariantIsUnambiguous(enumValues, variant))
                        equivalent.Add(Equivalent("equivalent-enum-spelling", With(arguments, path, JsonValue.Create(variant)), baseIndex, name));
                }
                else if (schema.TryGetProperty("const", out _)) { }
                else
                {
                    if (StringReference(name) is { } missing)
                        invalid.Add(Invalid("invalid-missing-reference", With(arguments, path, JsonValue.Create(missing)), name, missing));
                    if (name is "name" or "new_name" && OwnName(arguments) is { } own)
                        boundary.Add(new(Tool, "boundary-rename-to-own-name", Serialize(With(arguments, path, JsonValue.Create(own))), FuzzExpectation.Any, name, baseIndex));
                    if (name is "name" or "new_name" && CreatesNamedResource(arguments) is { } existing)
                    {
                        invalid.Add(Invalid("invalid-duplicate-name", With(arguments, path, JsonValue.Create(existing)), name, existing));
                        invalid.Add(Invalid("invalid-duplicate-name-case", With(arguments, path, JsonValue.Create(existing.ToUpperInvariant())), name, existing.ToUpperInvariant()));
                    }
                    if (name == "file_path")
                    {
                        // Only sandbox paths, and relative ones the tools must refuse before touching the disk.
                        boundary.Add(new(Tool, "boundary-path", Serialize(With(arguments, path, JsonValue.Create(_world.WorkPath("Ünïcødé 漢字 " + new string('p', 80) + ".d2cad")))), FuzzExpectation.Any, name, baseIndex));
                        boundary.Add(new(Tool, "boundary-path", Serialize(With(arguments, path, JsonValue.Create(_world.WorkPath("bad<name>.dxf")))), FuzzExpectation.Any, name, baseIndex));
                        invalid.Add(Invalid("invalid-relative-path", With(arguments, path, JsonValue.Create("relative-only.d2cad")), name));
                        boundary.Add(new(Tool, "boundary-empty-string", Serialize(With(arguments, path, JsonValue.Create(""))), FuzzExpectation.Any, name, baseIndex));
                    }
                    else
                    {
                        foreach (var candidate in BoundaryStrings())
                            boundary.Add(new(Tool, candidate.Length == 0 ? "boundary-empty-string" : "boundary-string", Serialize(With(arguments, path, JsonValue.Create(candidate))), FuzzExpectation.Any, name, baseIndex));
                    }
                }
            }
            else if (types.Contains("boolean") && current?.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
            {
                invalid.Add(Invalid("invalid-wrong-type", With(arguments, path, JsonValue.Create("yes")), name));
                invalid.Add(Invalid("invalid-wrong-type", With(arguments, path, JsonValue.Create(1)), name));
                if (!schema.TryGetProperty("const", out _))
                    boundary.Add(new(Tool, "boundary-flip", Serialize(With(arguments, path, JsonValue.Create(!current.GetValue<bool>()))), FuzzExpectation.Any, name, baseIndex));
            }
            else if (types.Contains("array") && current is JsonArray array)
            {
                invalid.Add(Invalid("invalid-wrong-type", With(arguments, path, JsonValue.Create("1,2")), name));
                var minItems = schema.TryGetProperty("minItems", out var minimumItems) ? minimumItems.GetInt32() : 0;
                if (minItems > 0)
                    invalid.Add(Invalid("invalid-too-few-items", With(arguments, path, new JsonArray(array.Take(minItems - 1).Select(item => item?.DeepClone()).ToArray())), name));
                else
                    boundary.Add(new(Tool, "boundary-empty-array", Serialize(With(arguments, path, new JsonArray())), FuzzExpectation.Any, name, baseIndex));
                if (schema.TryGetProperty("maxItems", out var maximumItems) && maximumItems.GetInt32() <= 16 && array.Count > 0)
                    invalid.Add(Invalid("invalid-too-many-items", With(arguments, path, new JsonArray(Enumerable.Range(0, maximumItems.GetInt32() + 1).Select(_ => array[0]?.DeepClone()).ToArray())), name));
                if (array.Count > 0)
                {
                    var duplicated = new JsonArray(array.Select(item => item?.DeepClone()).Append(array[0]?.DeepClone()).ToArray());
                    var unique = schema.TryGetProperty("uniqueItems", out var flag) && flag.ValueKind == JsonValueKind.True;
                    if (unique || IsEntityIdName(name))
                        invalid.Add(Invalid("invalid-duplicate-ids", With(arguments, path, duplicated), name));
                    else
                        boundary.Add(new(Tool, "boundary-duplicate-item", Serialize(With(arguments, path, duplicated)), FuzzExpectation.Any, name, baseIndex));
                }
                if (IsEntityIdName(name))
                {
                    invalid.Add(Invalid("invalid-missing-reference", With(arguments, path, new JsonArray(JsonValue.Create(MissingId))), name, MissingId.ToString(CultureInfo.InvariantCulture)));
                    var everything = _document.ActiveSpaceEntityIds.Concat(_document.OtherSpaceEntityIds).Distinct().Select(id => (JsonNode)JsonValue.Create(id)).ToArray();
                    if (everything.Length > 1)
                        boundary.Add(new(Tool, "boundary-all-entities", Serialize(With(arguments, path, new JsonArray(everything))), FuzzExpectation.Any, name, baseIndex));
                }
                else if (array.Count > 0 && array[0] is not JsonArray)
                {
                    var many = new JsonArray(Enumerable.Range(0, 300).Select(_ => array[0]?.DeepClone()).ToArray());
                    boundary.Add(new(Tool, "boundary-many-items", Serialize(With(arguments, path, many)), FuzzExpectation.Any, name, baseIndex));
                }
            }
            else if (types.Contains("object") && current is JsonObject)
            {
                invalid.Add(Invalid("invalid-wrong-type", With(arguments, path, JsonValue.Create("object")), name));
                if (schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.False)
                    invalid.Add(Invalid("invalid-unknown-nested-property", With(arguments, [.. path, "typo_field"], JsonValue.Create(1)), "typo_field"));
                foreach (var nested in Required(schema))
                    if (current is JsonObject obj && obj.ContainsKey(nested))
                        invalid.Add(Invalid("invalid-missing-nested-required", Without(arguments, [.. path, nested]), nested));
            }

            if (path.Count == 1 && !required.Contains(name))
            {
                boundary.Add(new(Tool, "boundary-null-optional", Serialize(With(arguments, path, null)), FuzzExpectation.Any, name, baseIndex));
                boundary.Add(new(Tool, "boundary-omit-optional", Serialize(Without(arguments, name)), FuzzExpectation.Any, name, baseIndex));
            }
        }
        if (properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty("document_id", out _))
            invalid.Add(Invalid("invalid-missing-document", With(arguments, ["document_id"], JsonValue.Create("doc-missing")), "document_id", "doc-missing"));
    }

    private int _currentBase;

    private static readonly HashSet<string> SemanticInvalidKinds =
        ["invalid-missing-reference", "invalid-duplicate-name", "invalid-duplicate-name-case", "invalid-missing-document", "invalid-relative-path", "invalid-duplicate-ids"];

    private FuzzCase Invalid(string kind, JsonObject arguments, string offending, string? value = null)
    {
        // A schema-level mutation the schema still accepts (a number for a number-or-"by_layer" field,
        // say) is not invalid; it is still run, as a boundary case.
        var expectation = SemanticInvalidKinds.Contains(kind) || !IsSchemaValid(arguments) ? FuzzExpectation.Rejected : FuzzExpectation.Any;
        // Query filters may name things that do not exist; they then match nothing.
        if (kind == "invalid-missing-reference" && Tool is "list_entities" or "get_entity_statistics") expectation = FuzzExpectation.Any;
        return new(Tool, kind, Serialize(arguments), expectation, value is null ? offending : offending + "|" + value, _currentBase);
    }

    private FuzzCase Equivalent(string kind, JsonObject arguments, int baseIndex, string name) =>
        new(Tool, kind, Serialize(arguments), FuzzExpectation.SameAsBase, name, baseIndex);

    private static bool IsReference(string name, bool integer) =>
        integer && (IsEntityIdName(name) || name is "layout_id" or "viewport_id" or "line_type_id" or "layer_id" or "style_id" or "block_id");

    private string? StringReference(string name) => name switch
    {
        // Query filters select nothing for an unknown layer rather than failing; recovery sources are
        // closed documents, so an unknown one simply has no copies.
        "layer" or "layers" when Tool is "list_entities" or "get_entity_statistics" => null,
        "source_document_id" when Tool == "clear_recovery_copies" => null,
        "layer" or "reference_layer" or "target_layer" or "drawing_layer" => "No such layer",
        "graphic_style" => "No such graphic style",
        "text_style" => "No such text style",
        "pattern" => "No such pattern",
        "block" => "No such block",
        "style" when Tool is "rename_style" or "delete_style" or "set_text_style_properties" or "set_graphic_style_properties" => "No such style",
        "style" => "No such fill style",
        "document_id" or "source_document_id" or "target_document_id" => "doc-missing",
        "recovery_id" => "recovery-missing",
        "preset_id" => "00000000-0000-0000-0000-000000000001",
        "line_type" => "No such line type",
        _ => null
    };

    /// <summary>For rename tools, the current name of the item being renamed: a rename that changes nothing.</summary>
    private string? OwnName(JsonObject arguments)
    {
        var (pool, target) = Tool switch
        {
            "rename_layer" => (_document.Layers, "layer"),
            "rename_style" => (_document.AllStyles.ToList(), "style"),
            "rename_line_type" => (_document.LineTypes, "line_type"),
            "rename_block" => (_document.Blocks, "block"),
            "rename_layout" => (_document.Layouts, "layout_id"),
            _ => ((List<FuzzNamed>?)null, "")
        };
        var reference = pool is null ? null : arguments[target]?.ToString();
        return reference is null ? null : pool!.FirstOrDefault(item => item.Name.Equals(reference, StringComparison.OrdinalIgnoreCase) ||
            item.Id.ToString(CultureInfo.InvariantCulture) == reference)?.Name;
    }

    /// <summary>
    /// For tools that create or rename a named resource, the name of another existing item of that kind.
    /// A rename never takes the renamed item's own name: giving an item its own name (in another case)
    /// is not a duplicate.
    /// </summary>
    private string? CreatesNamedResource(JsonObject arguments)
    {
        var (pool, target) = Tool switch
        {
            "create_layer" => (_document.Layers, null),
            "rename_layer" => (_document.Layers, "layer"),
            "create_graphic_style" or "create_text_style" or "create_fill_style" => (_document.AllStyles.ToList(), null),
            "rename_style" => (_document.AllStyles.ToList(), "style"),
            "create_hatch_pattern" => (_document.HatchPatterns, null),
            "create_line_type" => (_document.LineTypes, null),
            "rename_line_type" => (_document.LineTypes, "line_type"),
            "create_block" => (_document.Blocks, null),
            "rename_block" => (_document.Blocks, "block"),
            "create_layout" => (_document.Layouts, null),
            "rename_layout" => (_document.Layouts, "layout_id"),
            _ => ((List<FuzzNamed>?)null, (string?)null)
        };
        if (pool is null) return null;
        var reference = target is null ? null : arguments[target]?.ToString();
        var others = pool.Where(item => reference is null || !(item.Name.Equals(reference, StringComparison.OrdinalIgnoreCase) ||
            item.Id.ToString(CultureInfo.InvariantCulture) == reference)).ToList();
        // The default items have reserved names; a seeded one is a fairer duplicate.
        return others.Count > 0 ? others[^1].Name : null;
    }

    private static string EnumVariant(string text) =>
        text.Contains('_') ? text.Replace('_', '-').ToUpperInvariant() :
        text.Any(char.IsLower) ? text.ToUpperInvariant() : text.ToLowerInvariant();

    private static bool EnumVariantIsUnambiguous(JsonElement choices, string variant)
    {
        static string Key(string text) => text.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        return choices.EnumerateArray().Count(choice => choice.ValueKind == JsonValueKind.String &&
            string.Equals(Key(choice.GetString()!), Key(variant), StringComparison.OrdinalIgnoreCase)) == 1;
    }

    private static IEnumerable<string> BoundaryNumbers(JsonElement schema, bool integer)
    {
        var values = new List<string>();
        if (schema.TryGetProperty("minimum", out var minimum)) values.Add(Literal(minimum.GetDouble()));
        if (schema.TryGetProperty("maximum", out var maximum)) values.Add(Literal(maximum.GetDouble()));
        if (schema.TryGetProperty("exclusiveMinimum", out var exclusive))
            values.Add(integer ? Literal(exclusive.GetDouble() + 1) : Literal(exclusive.GetDouble() + 1e-9));
        values.AddRange(integer
            ? ["0", "-1", "2147483647", "2147483648", "-2147483649", "9007199254740993", "9223372036854775807"]
            : ["0", "-0.0", "1e300", "-1e300", "1e-300", "5e-324", "1e15", "-1e15", "1.7976931348623157e308"]);
        return values.Distinct();
    }

    private static IEnumerable<string> BoundaryStrings() =>
        ["", "   ", new string('x', 10_000), "Ünïcødé 漢字 🎉 ‮evil", "line\nbreak\ttab", "\u0000nul", "' OR 1=1 --", "<script>"];

    private static string Below(double minimum, bool integer) => integer ? Literal(minimum - 1) : Literal(minimum - Math.Max(1e-6, Math.Abs(minimum) * 1e-6));
    private static string Above(double maximum, bool integer) => integer ? Literal(maximum + 1) : Literal(maximum + Math.Max(1e-6, Math.Abs(maximum) * 1e-6));
    private static string Literal(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- JSON helpers

    /// <summary>Enumerates mutable property paths: top-level, nested objects and the first item of arrays.</summary>
    private static IEnumerable<(List<object> Path, JsonElement Schema)> Paths(JsonNode? node, JsonElement schema, List<object> prefix)
    {
        if (prefix.Count > 3 || schema.ValueKind != JsonValueKind.Object) yield break;
        if (node is JsonObject obj && schema.TryGetProperty("properties", out var properties))
        {
            foreach (var property in properties.EnumerateObject())
            {
                if (!obj.TryGetPropertyValue(property.Name, out var child)) continue;
                var path = new List<object>(prefix) { property.Name };
                yield return (path, EffectiveSchema(property.Value, child));
                foreach (var nested in Paths(child, EffectiveSchema(property.Value, child), path)) yield return nested;
            }
        }
        else if (node is JsonArray array && array.Count > 0 && schema.TryGetProperty("items", out var items))
        {
            var path = new List<object>(prefix) { 0 };
            var itemSchema = EffectiveSchema(items, array[0]);
            if (array[0] is JsonObject) foreach (var nested in Paths(array[0], itemSchema, path)) yield return nested;
        }
    }

    /// <summary>For a oneOf/anyOf property, the branch the current value matches.</summary>
    private static JsonElement EffectiveSchema(JsonElement schema, JsonNode? value)
    {
        if (schema.TryGetProperty("type", out _)) return schema;
        foreach (var keyword in new[] { "oneOf", "anyOf" })
            if (schema.TryGetProperty(keyword, out var branches))
                foreach (var branch in branches.EnumerateArray())
                    if (Matches(value, branch)) return branch;
        return schema;
    }

    private static JsonNode? Get(JsonNode root, List<object> path)
    {
        JsonNode? node = root;
        foreach (var segment in path)
            node = segment is string name ? node?[name] : node?[(int)segment];
        return node;
    }

    private static JsonObject With(JsonObject root, IReadOnlyList<object> path, JsonNode? value)
    {
        var copy = (JsonObject)root.DeepClone();
        JsonNode node = copy;
        for (var index = 0; index < path.Count - 1; index++)
            node = path[index] is string name ? node[name]! : node[(int)path[index]]!;
        if (path[^1] is string last) node.AsObject()[last] = value;
        else node.AsArray()[(int)path[^1]] = value;
        return copy;
    }

    private static JsonObject Without(JsonObject root, string name) => Without(root, [name]);

    private static JsonObject Without(JsonObject root, IReadOnlyList<object> path)
    {
        var copy = (JsonObject)root.DeepClone();
        JsonNode node = copy;
        for (var index = 0; index < path.Count - 1; index++)
            node = path[index] is string name ? node[name]! : node[(int)path[index]]!;
        node.AsObject().Remove((string)path[^1]);
        return copy;
    }

    private static IEnumerable<JsonNode> Descendants(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (_, child) in obj)
                    if (child is not null) { yield return child; foreach (var nested in Descendants(child)) yield return nested; }
                break;
            case JsonArray array:
                foreach (var child in array)
                    if (child is not null) { yield return child; foreach (var nested in Descendants(child)) yield return nested; }
                break;
        }
    }

    private static JsonValue Raw(string literal) => JsonValue.Create(RawMarker + literal + "\u0001");

    /// <summary>Serializes arguments, writing raw number literals (50.0, -0.0, 1e300) exactly as spelled.</summary>
    public static string Serialize(JsonNode? node)
    {
        var text = node?.ToJsonString() ?? "null";
        return RawPattern().Replace(text, match => match.Groups[1].Value);
    }

    [GeneratedRegex(@"""\\u0001raw:(.*?)\\u0001""")]
    private static partial Regex RawPattern();

    private static HashSet<string> Required(JsonElement schema) =>
        schema.TryGetProperty("required", out var required)
            ? required.EnumerateArray().Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal)
            : [];

    private static List<string> Types(JsonElement schema)
    {
        if (!schema.TryGetProperty("type", out var type))
            return schema.TryGetProperty("properties", out _) ? ["object"] : [];
        return type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Select(item => item.GetString()!).ToList()
            : [type.GetString()!];
    }

    private bool IsSchemaValid(JsonObject arguments) => TrySchemaError(arguments) is null;

    private string? TrySchemaError(JsonObject arguments)
    {
        try
        {
            CadToolSchemaValidator.NormalizeAndValidate(Tool, CadJson.SerializeToElement(arguments), CadWorkspaceToolExecutor.ToolDefinitions);
            return null;
        }
        catch (ArgumentException exception) { return exception.Message; }
    }

    private T Pick<T>(IReadOnlyList<T> items) => items[_random.Next(items.Count)];
}
