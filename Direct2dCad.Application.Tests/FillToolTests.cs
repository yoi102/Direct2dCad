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

    private static Task<System.Text.Json.JsonElement> AddCircle(LayerToolTests.ToolWorkspace workspace, object fill, bool success = true) =>
        workspace.Run("add_entities", new { entities = new object[] { new { type = "circle", center_x = 0, center_y = 0, radius = 2, fill } } }, success);

    private static CadCircle[] Circles(LayerToolTests.ToolWorkspace workspace) =>
        workspace.Document.Entities.Values.OfType<CadCircle>().Where(circle => !circle.IsErased).OrderBy(circle => circle.Id.Value).ToArray();
}
