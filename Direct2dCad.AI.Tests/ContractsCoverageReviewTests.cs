using System.Text.Json;
using System.Text.Json.Nodes;
using Direct2dCad.AI.Contracts;

namespace Direct2dCad.AI.Tests;

/// <summary>Paths of the AI contracts no test reached: every scalar the tool JSON writer supports, its depth
/// budget, reasoning-effort normalization and the tool-result image parser.</summary>
public sealed class ContractsCoverageReviewTests
{
    private enum Shade { Light = 3 }

    [Fact]
    public void EveryScalarIsWrittenLikeSystemTextJson()
    {
        var value = new
        {
            letter = 'x', small = (byte)7, signed = (sbyte)-7, shortValue = (short)-300, unsignedShort = (ushort)300,
            unsignedInt = 4_000_000_000u, unsignedLong = 18_000_000_000_000_000_000ul, single = 1.5f, money = 12.25m,
            id = Guid.Parse("4b8f5f55-6e0c-4f73-9c1f-3d7d1a2b9e10"),
            when = new DateTime(2026, 11, 23, 12, 30, 0, DateTimeKind.Utc),
            whenOffset = new DateTimeOffset(2026, 11, 23, 12, 30, 0, TimeSpan.FromHours(8)),
            bytes = new byte[] { 1, 2, 3 }
        };
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(value), CadJson.SerializeToElement(value)));
    }

    [Fact]
    public void EnumsAreWrittenAsTheirNumbers() =>
        Assert.Equal("{\"shade\":3}", CadJson.Serialize(new { shade = Shade.Light }));

    [Fact]
    public void NestingBeyondTheDepthBudgetIsRejected()
    {
        object nested = 1;
        for (var level = 0; level < 10; level++) nested = new[] { nested };
        Assert.Throws<JsonException>(() => CadJson.Serialize(nested, new JsonSerializerOptions { MaxDepth = 4 }));
        Assert.Equal("[[[[[[[[[[1]]]]]]]]]]", CadJson.Serialize(nested));
    }

    [Theory]
    [InlineData(" None ", "none")]
    [InlineData("MINIMAL", "minimal")]
    [InlineData("low", "low")]
    [InlineData("high", "high")]
    [InlineData("xhigh", "xhigh")]
    [InlineData("extreme", "medium")]
    [InlineData(null, "medium")]
    public void ReasoningEffortIsNormalizedToAKnownLevel(string? effort, string expected) =>
        Assert.Equal(expected, new AiAssistantSettings { CodexReasoningEffort = effort! }.Clone().CodexReasoningEffort);

    [Fact]
    public void ToolResultsThatAreNotJsonAreKeptAsText()
    {
        var parsed = AiToolResultContent.Parse("not json {");
        Assert.Equal("not json {", parsed.Text);
        Assert.Empty(parsed.Images);
    }

    [Fact]
    public void AValidCapturedImageBecomesAnImagePartAndLeavesTheText()
    {
        var png = Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var result = new JsonObject
        {
            ["success"] = true,
            ["result"] = new JsonObject
            {
                ["image"] = new JsonObject { ["mime_type"] = "image/png", ["width"] = 2, ["height"] = 2, ["data_base64"] = png }
            }
        };

        var parsed = AiToolResultContent.Parse(result.ToJsonString());

        Assert.Equal($"data:image/png;base64,{png}", Assert.Single(parsed.Images).DataUrl);
        Assert.DoesNotContain(png, parsed.Text);
        Assert.Contains("image content part", parsed.Text);
    }
}
