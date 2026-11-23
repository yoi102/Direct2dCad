using System.Text.Json;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Application.Tools;

namespace Direct2dCad.Application.Tests;

/// <summary>Keyword-level behaviour of the tool-schema validator, including inclusive and exclusive boundaries.</summary>
public sealed class CadToolSchemaKeywordTests
{
    [Theory]
    [InlineData("5", """{"type":"number","minimum":5}""")]
    [InlineData("5", """{"type":"number","maximum":5}""")]
    [InlineData("5.000001", """{"type":"number","exclusiveMinimum":5}""")]
    [InlineData("4.999999", """{"type":"number","exclusiveMaximum":5}""")]
    [InlineData("[1]", """{"type":"array","minItems":1}""")]
    [InlineData("[1,2]", """{"type":"array","maxItems":2}""")]
    [InlineData("\"ab\"", """{"type":"string","minLength":2}""")]
    [InlineData("\"ab\"", """{"type":"string","maxLength":2}""")]
    [InlineData("\"\U0001F600\U0001F600\"", """{"type":"string","maxLength":2}""")]
    [InlineData("3.0", """{"type":"integer"}""")]
    [InlineData("-9223372036854775808", """{"type":"integer"}""")]
    [InlineData("null", """{"type":["number","null"]}""")]
    [InlineData("true", """{"type":"boolean"}""")]
    [InlineData("false", """{"type":"boolean"}""")]
    [InlineData("{}", """{"type":"object"}""")]
    [InlineData("[1,2,3]", """{"type":"array","uniqueItems":true}""")]
    [InlineData("[[1,2],[2,1]]", """{"type":"array","uniqueItems":true}""")]
    [InlineData("[{\"a\":1,\"b\":2},{\"a\":2,\"b\":1}]", """{"type":"array","uniqueItems":true}""")]
    [InlineData("\"x\"", "true")]
    [InlineData("{\"x\":1}", """{"type":"object","properties":{"x":{"type":"integer"}},"additionalProperties":false}""")]
    [InlineData("{\"y\":\"text\"}", """{"type":"object","additionalProperties":{"type":"string"}}""")]
    [InlineData("{\"mode\":\"style\",\"style\":1}", """{"if":{"properties":{"mode":{"const":"style"}}},"then":{"required":["style"]}}""")]
    [InlineData("{\"mode\":\"other\"}", """{"if":{"properties":{"mode":{"const":"style"}},"required":["mode"]},"then":{"required":["style"]},"else":{"required":["mode"]}}""")]
    [InlineData("3.5", """{"oneOf":[{"type":"number"},{"type":"integer"}]}""")]
    [InlineData("{\"a\":1}", """{"anyOf":[{"required":["a"]},{"required":["b"]}]}""")]
    [InlineData("{\"x\":1}", """{"not":{"required":["x","y"]}}""")]
    [InlineData("4", """{"allOf":[{"type":"integer"},{"minimum":3}]}""")]
    [InlineData("\"red\"", """{"enum":["red","blue"]}""")]
    [InlineData("\"red\"", """{"const":"red"}""")]
    public void ValidValuesAreAccepted(string value, string schema)
    {
        using var data = JsonDocument.Parse(value);
        using var contract = JsonDocument.Parse(schema);

        CadToolSchemaValidator.Validate(data.RootElement, contract.RootElement);
    }

    [Theory]
    [InlineData("4.999999", """{"type":"number","minimum":5}""", "$: must be at least 5.")]
    [InlineData("5.000001", """{"type":"number","maximum":5}""", "$: must be at most 5.")]
    [InlineData("5", """{"type":"number","exclusiveMinimum":5}""", "$: must be greater than 5.")]
    [InlineData("5", """{"type":"number","exclusiveMaximum":5}""", "$: must be less than 5.")]
    [InlineData("[1,2,3]", """{"type":"array","maxItems":2}""", "$: allows at most 2 items.")]
    [InlineData("[]", """{"type":"array","minItems":1}""", "$: requires at least 1 items.")]
    [InlineData("\"abc\"", """{"type":"string","maxLength":2}""", "$: allows at most 2 characters.")]
    [InlineData("\"a\"", """{"type":"string","minLength":2}""", "$: requires at least 2 characters.")]
    [InlineData("3.5", """{"type":"integer"}""", "$: expected \"integer\", got number 3.5.")]
    [InlineData("9223372036854775808", """{"type":"integer"}""", "$: expected \"integer\", got number 9223372036854775808.")]
    [InlineData("1", """{"type":"string"}""", "$: expected \"string\", got number 1.")]
    [InlineData("null", """{"type":"number"}""", "$: expected \"number\", got null.")]
    [InlineData("1", """{"type":"boolean"}""", "$: expected \"boolean\", got number 1.")]
    [InlineData("1", """{"type":"object"}""", "$: expected \"object\", got number 1.")]
    [InlineData("1", """{"type":"array"}""", "$: expected \"array\", got number 1.")]
    [InlineData("1", """{"type":"null"}""", "$: expected \"null\", got number 1.")]
    [InlineData("1", """{"type":"unknown"}""", "$: expected \"unknown\", got number 1.")]
    [InlineData("\"x\"", "false", "$: this value is not allowed.")]
    [InlineData("\"x\"", "3", "$: invalid tool schema.")]
    [InlineData("\"green\"", """{"enum":["red","blue"]}""", "$: expected one of [\"red\",\"blue\"], got string \"green\".")]
    [InlineData("\"blue\"", """{"const":"red"}""", "$: expected \"red\", got string \"blue\".")]
    [InlineData("{\"y\":2}", """{"type":"object","additionalProperties":{"type":"string"}}""", "$.y: expected \"string\", got number 2.")]
    [InlineData("{\"x\":\"a\"}", """{"type":"object","properties":{"x":{"type":"integer"}}}""", "$.x: expected \"integer\", got string \"a\".")]
    [InlineData("{}", """{"type":"object","required":["x"]}""", "$.x: required property is missing.")]
    [InlineData("[1,\"a\"]", """{"type":"array","items":{"type":"integer"}}""", "$[1]: expected \"integer\", got string \"a\".")]
    [InlineData("[[1,2],[1,2]]", """{"type":"array","uniqueItems":true}""", "$: duplicate items are not allowed.")]
    [InlineData("[{\"a\":1,\"b\":2},{\"b\":2,\"a\":1}]", """{"type":"array","uniqueItems":true}""", "$: duplicate items are not allowed.")]
    [InlineData("[\"a\",\"a\"]", """{"type":"array","uniqueItems":true}""", "$: duplicate items are not allowed.")]
    [InlineData("2", """{"allOf":[{"type":"integer"},{"minimum":3}]}""", "$: must be at least 3.")]
    [InlineData("3", """{"oneOf":[{"type":"number"},{"type":"integer"}]}""", "$: must match exactly one allowed argument combination.")]
    // No branch matches: the error names the closest branch's problem, or the alternatives of an
    // at-least-one-of rule, rather than only saying that nothing matched.
    [InlineData("\"s\"", """{"oneOf":[{"type":"number"},{"type":"integer"}]}""", "$: does not match any allowed argument combination; closest: $: expected \"number\", got string \"s\".")]
    [InlineData("{\"x\":1}", """{"anyOf":[{"required":["a"]},{"required":["b"]}]}""", "$: requires at least one of a, b.")]
    [InlineData("{\"x\":1,\"y\":2}", """{"not":{"required":["x","y"]}}""", "$: incompatible argument combination.")]
    [InlineData("{\"mode\":\"style\"}", """{"if":{"properties":{"mode":{"const":"style"}}},"then":{"required":["style"]}}""", "$.style: required property is missing.")]
    [InlineData("{}", """{"if":{"required":["mode"]},"then":{"required":["a"]},"else":{"required":["b"]}}""", "$.b: required property is missing.")]
    [InlineData("{\"x\":{\"y\":[0,\"z\"]}}", """{"properties":{"x":{"properties":{"y":{"items":{"type":"number"}}}}}}""", "$.x.y[1]: expected \"number\", got string \"z\".")]
    public void InvalidValuesReportTheFailingPathAndRule(string value, string schema, string expected)
    {
        using var data = JsonDocument.Parse(value);
        using var contract = JsonDocument.Parse(schema);

        var error = Assert.Throws<ArgumentException>(() => CadToolSchemaValidator.Validate(data.RootElement, contract.RootElement));

        Assert.Equal(expected, error.Message);
    }

    [Fact]
    public void LongStringsAreClippedInErrorMessages()
    {
        var text = new string('x', 100);
        using var data = JsonDocument.Parse($"\"{text}\"");
        using var contract = JsonDocument.Parse("""{"type":"number"}""");

        var error = Assert.Throws<ArgumentException>(() => CadToolSchemaValidator.Validate(data.RootElement, contract.RootElement));

        Assert.Equal("$: expected \"number\", got string \"" + new string('x', 60) + "…\".", error.Message);
    }

    [Fact]
    public void DeeplyNestedValuesStopAtTheNestingLimit()
    {
        var depth = 70;
        var value = string.Concat(Enumerable.Repeat("[", depth)) + string.Concat(Enumerable.Repeat("]", depth));
        var deep = new JsonDocumentOptions { MaxDepth = 256 };
        using var data = JsonDocument.Parse(value, deep);
        using var nested = JsonDocument.Parse(BuildNestedArraySchema(depth), deep);

        var error = Assert.Throws<ArgumentException>(() => CadToolSchemaValidator.Validate(data.RootElement, nested.RootElement));

        Assert.Contains("nesting exceeds the validation limit", error.Message);
    }

    [Fact]
    public void UnknownToolsAndDuplicatePropertiesAreRejected()
    {
        var definitions = new[] { Tool("tool", """{"type":"object","properties":{"a":{"type":"object"}}}""") };
        using var args = JsonDocument.Parse("""{"a":{"b":1,"b":2}}""");
        using var listArgs = JsonDocument.Parse("""{"a":[{"c":1,"c":1}]}""");

        Assert.Equal("Unknown CAD tool: other", Assert.Throws<ArgumentException>(() =>
            CadToolSchemaValidator.Validate("other", args.RootElement, definitions)).Message);
        Assert.Equal("Unknown CAD tool: other", Assert.Throws<ArgumentException>(() =>
            CadToolSchemaValidator.NormalizeAndValidate("other", args.RootElement, definitions)).Message);
        Assert.Equal("$.a.b: duplicate property.", Assert.Throws<ArgumentException>(() =>
            CadToolSchemaValidator.NormalizeAndValidate("tool", args.RootElement, definitions)).Message);
        Assert.Equal("$.a[0].c: duplicate property.", Assert.Throws<ArgumentException>(() =>
            CadToolSchemaValidator.NormalizeAndValidate("tool", listArgs.RootElement, definitions)).Message);
        Assert.Equal("$.a.b: duplicate property.", Assert.Throws<ArgumentException>(() =>
            CadToolSchemaValidator.Validate("tool", args.RootElement, definitions)).Message);
    }

    [Theory]
    [InlineData("\"60\"", """{"type":"number"}""", "60")]
    [InlineData("\" -2.5 \"", """{"type":"number"}""", "-2.5")]
    [InlineData("\"1e1\"", """{"type":"number"}""", "10")]
    [InlineData("\"7\"", """{"type":"integer"}""", "7")]
    [InlineData("\"7.0\"", """{"type":"integer"}""", "7")]
    [InlineData("50.0", """{"type":"integer"}""", "50")]
    [InlineData("3e2", """{"type":"integer"}""", "300")]
    [InlineData("\"4\"", """{"type":["integer","null"]}""", "4")]
    [InlineData("\"7\"", """{"type":["number","string"]}""", "\"7\"")]
    [InlineData("\"7\"", """{"type":"string"}""", "\"7\"")]
    [InlineData("50.5", """{"type":["integer","number"]}""", "50.5")]
    [InlineData("50.0", """{"type":"number"}""", "50.0")]
    [InlineData("\"DASH_DOT\"", """{"type":"string","enum":["dashdot","solid"]}""", "\"dashdot\"")]
    [InlineData("\"Dash-Dot\"", """{"type":"string","enum":["dash_dot","solid"]}""", "\"dash_dot\"")]
    [InlineData("\"SOLID\"", """{"type":"string","const":"solid"}""", "\"solid\"")]
    public void NormalizationCoercesOnlyUnambiguousSpellings(string value, string schema, string expected)
    {
        var definitions = new[] { Tool("tool", $$$"""{"type":"object","properties":{"v":{{{schema}}}}}""") };
        using var args = JsonDocument.Parse($$$"""{"v":{{{value}}}}""");

        var normalized = CadToolSchemaValidator.NormalizeAndValidate("tool", args.RootElement, definitions);

        Assert.Equal(expected, normalized.GetProperty("v").GetRawText());
    }

    [Theory]
    [InlineData("\"NaN\"")]
    [InlineData("\"Infinity\"")]
    [InlineData("\"1e999\"")]
    [InlineData("\"1,000\"")]
    [InlineData("\"   \"")]
    [InlineData("\"7.5\"")]
    [InlineData("\"99999999999999999999\"")]
    public void UncoercibleStringsStayStringsAndFailNumericValidation(string value)
    {
        var definitions = new[] { Tool("tool", """{"type":"object","properties":{"v":{"type":"integer"}}}""") };
        using var args = JsonDocument.Parse($$$"""{"v":{{{value}}}}""");

        var error = Assert.Throws<ArgumentException>(() => CadToolSchemaValidator.NormalizeAndValidate("tool", args.RootElement, definitions));

        Assert.StartsWith("$.v: expected \"integer\", got string", error.Message);
    }

    [Fact]
    public void OverlongNumericStringsAreNotCoerced()
    {
        var definitions = new[] { Tool("tool", """{"type":"object","properties":{"v":{"type":"number"}}}""") };
        var digits = "1" + new string('0', 64);
        using var args = JsonDocument.Parse($$$"""{"v":"{{{digits}}}"}""");

        Assert.Throws<ArgumentException>(() => CadToolSchemaValidator.NormalizeAndValidate("tool", args.RootElement, definitions));
    }

    [Fact]
    public void AmbiguousEnumSpellingsAreNotGuessed()
    {
        var definitions = new[] { Tool("tool", """{"type":"object","properties":{"v":{"enum":["dash_dot","dashdot"]}}}""") };
        using var args = JsonDocument.Parse("""{"v":"DASHDOT"}""");

        var error = Assert.Throws<ArgumentException>(() => CadToolSchemaValidator.NormalizeAndValidate("tool", args.RootElement, definitions));

        Assert.Contains("expected one of", error.Message);
    }

    [Fact]
    public void OptionalNullsAreDroppedUnlessNullIsMeaningfulOrRequired()
    {
        var definitions = new[] { Tool("tool", """
            {"type":"object","properties":{
              "optional":{"type":"number"},
              "nullable":{"type":["number","null"]},
              "required":{"type":"number"}},
             "required":["required"]}
            """) };
        using var args = JsonDocument.Parse("""{"optional":null,"nullable":null,"required":1}""");
        using var requiredNull = JsonDocument.Parse("""{"required":null}""");

        var normalized = CadToolSchemaValidator.NormalizeAndValidate("tool", args.RootElement, definitions);

        Assert.False(normalized.TryGetProperty("optional", out _));
        Assert.Equal(JsonValueKind.Null, normalized.GetProperty("nullable").ValueKind);
        Assert.Equal("$.required: expected \"number\", got null.", Assert.Throws<ArgumentException>(() =>
            CadToolSchemaValidator.NormalizeAndValidate("tool", requiredNull.RootElement, definitions)).Message);
    }

    [Fact]
    public void NormalizationRecursesIntoArrayItemsAndCombinatorBranches()
    {
        var definitions = new[] { Tool("tool", """
            {"type":"object","properties":{
              "list":{"type":"array","items":{"type":"integer"}},
              "either":{"anyOf":[{"type":"integer"},{"type":"boolean"}]},
              "all":{"allOf":[{"type":"number","minimum":0}]}}}
            """) };
        using var args = JsonDocument.Parse("""{"list":["1","2.0",3],"either":"5","all":"2.5"}""");

        var normalized = CadToolSchemaValidator.NormalizeAndValidate("tool", args.RootElement, definitions);

        Assert.Equal("[1,2,3]", normalized.GetProperty("list").GetRawText());
        Assert.Equal("5", normalized.GetProperty("either").GetRawText());
        Assert.Equal("2.5", normalized.GetProperty("all").GetRawText());
    }

    private static AiToolDefinition Tool(string name, string schema) =>
        new(name, "test", JsonDocument.Parse(schema).RootElement.Clone());

    private static string BuildNestedArraySchema(int depth)
    {
        var schema = "{\"type\":\"array\"}";
        for (var i = 0; i < depth; i++)
            schema = "{\"type\":\"array\",\"items\":" + schema + "}";
        return schema;
    }
}
