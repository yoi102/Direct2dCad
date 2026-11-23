using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Application.Tests;

public sealed class EntitySpecificPropertyToolTests
{
    [Fact]
    public async Task TextContentInversionAndMarginApplyToTextAndShapeText()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var text = workspace.Document.AddText("Old", CadPointD.Origin, 2);
        var shape = workspace.Document.AddShapeText("Old", new CadPointD(10, 0), 2);

        var result = await workspace.Run("set_entity_specific_properties", new
        {
            entity_ids = new[] { text.Id.Value, shape.Id.Value },
            text = "",
            inverted = true,
            inverted_margin_factor = 0.3
        });

        Assert.Equal(new[] { "text", "inverted", "inverted_margin_factor" },
            result.GetProperty("changed_fields").EnumerateArray().Select(field => field.GetString()));
        Assert.Equal("", text.Text);
        Assert.Equal("", shape.Text);
        Assert.True(text.IsInverted);
        Assert.True(shape.IsInverted);
        Assert.Equal(0.3, text.InvertedMarginFactor);
        Assert.Equal(0.3, shape.InvertedMarginFactor);
        Assert.Equal(new[] { text.Id, shape.Id }, workspace.Session.CadEditor.Selection.EntityIds);
    }

    [Fact]
    public async Task FontFamilyCreatesOrReusesAPlainTextStyleAndTextStyleNoneClearsIt()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var first = workspace.Document.AddText("A", CadPointD.Origin, 2);
        var second = workspace.Document.AddText("B", new CadPointD(0, 5), 2);
        workspace.Document.CreateTextStyle("Font - Consolas", "Arial", 1.0);

        await workspace.Run("set_entity_specific_properties", new { entity_ids = new[] { first.Id.Value }, font_family = "Consolas" });
        await workspace.Run("set_entity_specific_properties", new { entity_ids = new[] { second.Id.Value }, font_family = "consolas" });

        var style = Assert.IsType<CadTextStyle>(workspace.Document.Styles[first.TextStyleId!.Value]);
        Assert.Equal("Font - Consolas (2)", style.Name);
        Assert.Equal("Consolas", style.FontFamily);
        Assert.Equal(first.TextStyleId, second.TextStyleId);

        await workspace.Run("set_entity_specific_properties", new { entity_ids = new[] { first.Id.Value }, text_style = "none" });
        Assert.Null(first.TextStyleId);
        await workspace.Run("set_entity_specific_properties", new { entity_ids = new[] { first.Id.Value }, text_style = "Font - Consolas (2)" });
        Assert.Equal(style.Id, first.TextStyleId);
        await workspace.Run("set_entity_specific_properties", new { entity_ids = new[] { first.Id.Value }, font_family = "Meiryo" });
        Assert.Null(first.TextStyleId);
    }

    [Fact]
    public async Task OpacityShapeFontAndBlockDefinitionTargetTheirOwnEntityTypes()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var document = workspace.Document;
        var image = document.AddImage(CadRectD.FromLTRB(0, 0, 4, 4), 1, 1, 4, [1, 2, 3, 4]);
        var shape = document.AddShapeText("S", CadPointD.Origin, 2);
        var symbol = document.CreateBlockDefinition("Symbol", CadPointD.Origin);
        var other = document.CreateBlockDefinition("Other", CadPointD.Origin);
        var child = document.AddLine(CadPointD.Origin, new CadPointD(1, 1));
        document.MoveEntityToBlock(child.Id, symbol);
        var otherChild = document.AddLine(CadPointD.Origin, new CadPointD(2, 1));
        document.MoveEntityToBlock(otherChild.Id, other);
        var reference = document.AddBlockReference(symbol, new CadPointD(20, 0));

        await workspace.Run("set_entity_specific_properties", new { entity_ids = new[] { image.Id.Value }, opacity = 0.4 });
        await workspace.Run("set_entity_specific_properties", new { entity_ids = new[] { shape.Id.Value }, shape_font = "SIMPLEX" });
        await workspace.Run("set_entity_specific_properties", new { entity_ids = new[] { reference.Id.Value }, block_definition = "other" });

        Assert.Equal(0.4, image.Opacity);
        Assert.Equal("simplex", shape.ShapeFontId.Value);
        Assert.Equal(other, reference.DefinitionBlockId);
        await workspace.Run("set_entity_specific_properties", new { entity_ids = new[] { reference.Id.Value }, block_definition = symbol.Value.ToString() });
        Assert.Equal(symbol, reference.DefinitionBlockId);
    }

    [Theory]
    [InlineData("opacity")]
    [InlineData("shape_font")]
    [InlineData("text_style")]
    [InlineData("block_definition")]
    [InlineData("inverted")]
    [InlineData("text")]
    public async Task PropertiesOnTheWrongEntityTypeFailWithoutChanges(string property)
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var line = workspace.Document.AddLine(CadPointD.Origin, new CadPointD(1, 0));
        var text = workspace.Document.AddText("Keep", new CadPointD(0, 5), 2);
        object value = property switch
        {
            "opacity" => 0.5,
            "shape_font" => "simplex",
            "text_style" => "none",
            "block_definition" => "Symbol",
            "inverted" => true,
            _ => "Changed"
        };
        var args = new Dictionary<string, object> { ["entity_ids"] = new[] { text.Id.Value, line.Id.Value }, [property] = value };

        var error = await workspace.Run("set_entity_specific_properties", args, success: false);

        Assert.Contains("only supported", error.GetProperty("error").GetString());
        Assert.Equal("Keep", text.Text);
        Assert.False(text.IsInverted);
    }

    [Fact]
    public async Task InvalidValuesAndMissingTargetsFailBeforeAnyChange()
    {
        using var workspace = new LayerToolTests.ToolWorkspace();
        var text = workspace.Document.AddText("Keep", CadPointD.Origin, 2);
        var image = workspace.Document.AddImage(CadRectD.FromLTRB(0, 0, 4, 4), 1, 1, 4, [1, 2, 3, 4]);
        var block = workspace.Document.CreateBlockDefinition("Symbol", CadPointD.Origin);
        var child = workspace.Document.AddLine(CadPointD.Origin, new CadPointD(1, 1));
        workspace.Document.MoveEntityToBlock(child.Id, block);
        var reference = workspace.Document.AddBlockReference(block, CadPointD.Origin);

        await workspace.Run("set_entity_specific_properties", new { entity_ids = new[] { text.Id.Value }, text = "New", text_style = "Missing" }, success: false);
        await workspace.Run("set_entity_specific_properties", new { entity_ids = new[] { text.Id.Value }, text = "New", inverted_margin_factor = -1 }, success: false);
        await workspace.Run("set_entity_specific_properties", new { entity_ids = new[] { text.Id.Value }, text_style = "none", font_family = "Arial" }, success: false);
        await workspace.Run("set_entity_specific_properties", new { entity_ids = new[] { image.Id.Value }, opacity = 1.5 }, success: false);
        await workspace.Run("set_entity_specific_properties", new { entity_ids = new[] { reference.Id.Value }, block_definition = "Nope" }, success: false);
        await workspace.Run("set_entity_specific_properties", new { entity_ids = new[] { text.Id.Value } }, success: false);
        text.SetLocked(true);
        await workspace.Run("set_entity_specific_properties", new { entity_ids = new[] { text.Id.Value }, text = "New" }, success: false);

        Assert.Equal("Keep", text.Text);
        Assert.Null(text.TextStyleId);
        Assert.Equal(1.0, image.Opacity);
        Assert.Equal(block, reference.DefinitionBlockId);
    }
}
