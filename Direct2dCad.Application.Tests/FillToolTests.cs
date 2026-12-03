using Direct2dCad.Application.Tools;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Application.Tests;

public sealed class FillToolTests
{
    [Fact]
    public async Task SolidFillsReuseAStyleWithTheSameColour()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();

        await AddCircle(workspace, new { mode = "solid", color = "#FF0000" });
        await AddCircle(workspace, new { mode = "solid", color = "#FF0000" });
        await AddCircle(workspace, new { mode = "solid", color = "#0000FF" });

        var circles = Circles(workspace);
        Assert.Equal(circles[0].FillStyleId, circles[1].FillStyleId);
        Assert.NotEqual(circles[0].FillStyleId, circles[2].FillStyleId);
        var red = Assert.IsType<CadGradientFillStyle>(workspace.Document.Styles[circles[0].FillStyleId!.Value]);
        Assert.True(red.IsSolid);
        Assert.Equal(CadColor.FromRgb(255, 0, 0), red.Stops[0].Color);
    }

    [Fact]
    public async Task GradientFillsConvertDegreesAndReuseIdenticalDefinitions()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var fill = new
        {
            mode = "gradient",
            gradient_kind = "radial",
            stops = new object[] { new { offset = 0, color = "red" }, new { offset = 1, color = "blue" } },
            gradient_scale = 2.5,
            gradient_angle_degrees = 90,
            gradient_origin_x = 3,
            gradient_origin_y = -4,
            gradient_centered = false
        };

        await AddCircle(workspace, fill);
        await AddCircle(workspace, fill);

        var circles = Circles(workspace);
        Assert.Equal(circles[0].FillStyleId, circles[1].FillStyleId);
        var style = Assert.IsType<CadGradientFillStyle>(workspace.Document.Styles[circles[0].FillStyleId!.Value]);
        Assert.Equal(CadGradientKind.Radial, style.GradientKind);
        Assert.Equal(Math.PI / 2, style.GradientAngle, 12);
        Assert.Equal(2.5, style.GradientScale);
        Assert.Equal(new CadPointD(3, -4), style.GradientOrigin);
        Assert.False(style.IsCentered);
        Assert.Equal(2, style.Stops.Count);
    }

    [Fact]
    public async Task HatchFillsCreateThePatternOnceAndKeepScaleAngleAndOrigin()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var fill = new { mode = "hatch", pattern = "ANSI31", color = "#00FF00", scale = 2, angle_degrees = 45, origin_x = 1, origin_y = 2 };

        await AddCircle(workspace, fill);
        await AddCircle(workspace, fill);
        await AddCircle(workspace, new { mode = "hatch", pattern = "ANSI31", color = "#00FF00", scale = 3 });

        var circles = Circles(workspace);
        Assert.Equal(circles[0].FillStyleId, circles[1].FillStyleId);
        Assert.NotEqual(circles[0].FillStyleId, circles[2].FillStyleId);
        var hatch = Assert.IsType<CadHatchFillStyle>(workspace.Document.Styles[circles[0].FillStyleId!.Value]);
        Assert.Equal(2, hatch.HatchScale);
        Assert.Equal(Math.PI / 4, hatch.HatchAngle, 12);
        Assert.Equal(new CadPointD(1, 2), hatch.HatchOrigin);
        Assert.Equal(CadColor.FromRgb(0, 255, 0), hatch.ForegroundColor);
        Assert.Single(workspace.Document.HatchPatterns.Values, pattern => pattern.Name.Equals("ANSI31", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task NamedStyleAndNoneModesAndUnknownModes()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var styleId = workspace.Document.CreateSolidFillStyle("Brand", CadColor.Blue);

        await AddCircle(workspace, new { mode = "style", style = "brand" });
        await AddCircle(workspace, new { mode = "NONE" });
        var stylesBefore = workspace.Document.Styles.Count;
        await AddCircle(workspace, new { mode = "style", style = "Missing" }, success: false);
        await AddCircle(workspace, new { mode = "gradient", gradient_kind = "linear", stops = new object[] { new { offset = 0, color = "red" } } }, success: false);

        var circles = Circles(workspace);
        Assert.Equal(2, circles.Length);
        Assert.Equal(styleId, circles[0].FillStyleId);
        Assert.Null(circles[1].FillStyleId);
        Assert.Equal(stylesBefore, workspace.Document.Styles.Count);
    }

    [Theory]
    [InlineData("set_entity_fill", "gradient_scale", "gradient_origin_x", "gradient_centered")]
    [InlineData("create_fill_style", "scale", "origin_x", "centered")]
    public void GradientScaleAndCentreArgumentsSayWhatTheyDo(string tool, string scale, string origin, string centered)
    {
        // The arguments were accepted and stored without a word on what they mean; an agent could not tell that the
        // origin is an offset from the shape's centre in millimetres that applies only to an uncentred gradient.
        var properties = CadWorkspaceToolExecutor.ToolDefinitions.Single(definition => definition.Name == tool)
            .Parameters.GetProperty("properties");
        string Description(string name) => properties.GetProperty(name).GetProperty("description").GetString()!;

        Assert.Contains("about its centre", Description(scale), StringComparison.Ordinal);
        Assert.Contains("only when the gradient is not centred", Description(origin), StringComparison.Ordinal);
        Assert.Contains("millimetres", Description(origin), StringComparison.Ordinal);
        Assert.Contains("fill frame's centre", Description(origin), StringComparison.Ordinal);
        Assert.Contains("ignored", Description(centered), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("gradient_scale", 1e300, "between 0.000001 and 1000000")]
    [InlineData("gradient_scale", 1e-8, "between 0.000001 and 1000000")]
    [InlineData("gradient_origin_x", 1e12, "between -1000000000 and 1000000000 millimetres")]
    [InlineData("gradient_origin_y", -1e300, "between -1000000000 and 1000000000 millimetres")]
    public async Task GradientScaleAndOffsetOutsideWhatEveryOutputDrawsAlikeAreRefused(string name, double value, string message)
    {
        // Accepted before: the screen drew the middle or last colour, PDF no fill and SVG a singular transform.
        using var workspace = new LayerToolTests.ToolWorkspace();
        var fill = new Dictionary<string, object>
        {
            ["mode"] = "gradient",
            ["stops"] = new object[] { new { offset = 0, color = "red" }, new { offset = 1, color = "blue" } },
            ["gradient_centered"] = false,
            [name] = value
        };
        await AddCircle(workspace, new { mode = "solid", color = "#00FF00" });
        var circle = Circles(workspace)[0];
        var styles = workspace.Document.Styles.Count;

        var created = await AddCircle(workspace, fill, success: false);
        var set = await workspace.Run("set_entity_fill", new Dictionary<string, object>(fill) { ["entity_ids"] = new[] { circle.Id.Value } }, success: false);
        var style = await workspace.Run("create_fill_style", new Dictionary<string, object>
        {
            ["name"] = "Extreme",
            ["mode"] = "gradient",
            ["stops"] = fill["stops"],
            [name.Replace("gradient_", "", StringComparison.Ordinal)] = value
        }, success: false);

        Assert.Contains(message, created.GetRawText(), StringComparison.Ordinal);
        Assert.Contains(message, set.GetRawText(), StringComparison.Ordinal);
        Assert.Contains(message, style.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(styles, workspace.Document.Styles.Count);
        Assert.Single(Circles(workspace));
    }

    [Theory]
    [InlineData("set_entity_fill", "gradient_scale", "gradient_origin_x")]
    [InlineData("create_fill_style", "scale", "origin_x")]
    public void GradientDescriptionsGiveTheBounds(string tool, string scale, string origin)
    {
        var properties = CadWorkspaceToolExecutor.ToolDefinitions.Single(definition => definition.Name == tool)
            .Parameters.GetProperty("properties");
        string Description(string name) => properties.GetProperty(name).GetProperty("description").GetString()!;

        Assert.Contains("from 0.000001 to 1000000", Description(scale), StringComparison.Ordinal);
        Assert.Contains("at most 1000000000 either way", Description(origin), StringComparison.Ordinal);
    }

    private static Task<System.Text.Json.JsonElement> AddCircle(LayerToolTests.ToolWorkspace workspace, object fill, bool success = true) =>
        workspace.Run("add_entities", new { entities = new object[] { new { type = "circle", center_x = 0, center_y = 0, radius = 2, fill } } }, success);

    private static CadCircle[] Circles(LayerToolTests.ToolWorkspace workspace) =>
        workspace.Document.Entities.Values.OfType<CadCircle>().Where(circle => !circle.IsErased).OrderBy(circle => circle.Id.Value).ToArray();
}
