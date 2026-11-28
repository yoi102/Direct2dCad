using System.Text.Json;
using Direct2dCad.Application.Tools;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles;

namespace Direct2dCad.Application.Tests;

/// <summary>Changing shared text and graphic styles, which every entity and layer using them follows.</summary>
public sealed partial class HeadlessToolExecutionTests
{
    private static JsonElement DocumentResult(JsonElement root) => root.GetProperty("result").GetProperty("result");

    [Fact]
    public async Task TextStyleToolChangesSharedPropertiesAndReportsTheTextUsingThem()
    {
        using var workspace = new HeadlessWorkspace();
        var session = workspace.CreateDocument("Text styles").Session;
        var document = session.CadEditor.Document;
        var notes = document.CreateTextStyle("Notes", "Arial", 5);
        var titles = document.CreateTextStyle("Titles", "Arial", 10);
        var first = document.AddText("A", default, 5, textStyleId: notes).Id.Value;
        var second = document.AddText("B", new(0, 10), 5, textStyleId: notes).Id.Value;
        document.AddText("C", new(0, 20), 5, textStyleId: titles);

        var change = DocumentResult(await Execute(new CadWorkspaceToolExecutor(workspace), "set_text_style_properties", new
        {
            text_style = "notes", font_family = "Consolas", text_height = 7, width_factor = 0.8,
            oblique_angle_degrees = 15, bold = true, italic = true
        }));
        Assert.Equal(notes.Value, change.GetProperty("text_style_id").GetInt64());
        Assert.Equal("Notes", change.GetProperty("text_style").GetString());
        Assert.Equal(new[] { "font_family", "text_height", "width_factor", "oblique_angle_degrees", "bold", "italic" },
            change.GetProperty("changed_fields").EnumerateArray().Select(field => field.GetString()));
        Assert.Equal(new[] { first, second }, change.GetProperty("affected_entity_ids").EnumerateArray().Select(id => id.GetInt64()).Order());
        Assert.Equal(new[] { first, second }, session.CadEditor.Selection.EntityIds.Select(id => id.Value).Order());
        var style = (CadTextStyle)document.Styles[notes];
        Assert.Equal(("Consolas", 7.0, 0.8, true, true), (style.FontFamily, style.TextHeight, style.WidthFactor, style.IsBold, style.IsItalic));
        Assert.Equal(15 * Math.PI / 180, style.ObliqueAngle, 12);

        // One tool call is one undo step that restores every property.
        await Execute(new CadWorkspaceToolExecutor(workspace), "undo", new { });
        Assert.Equal(("Arial", 5.0, 1.0, false, false, 0.0),
            (style.FontFamily, style.TextHeight, style.WidthFactor, style.IsBold, style.IsItalic, style.ObliqueAngle));

        var byId = DocumentResult(await Execute(new CadWorkspaceToolExecutor(workspace), "set_text_style_properties",
            new { text_style = titles.Value.ToString(), italic = true }));
        Assert.Equal(new[] { "italic" }, byId.GetProperty("changed_fields").EnumerateArray().Select(field => field.GetString()));
        Assert.True(((CadTextStyle)document.Styles[titles]).IsItalic);
        Assert.False(style.IsItalic);

        var executor = new CadWorkspaceToolExecutor(workspace);
        Assert.Contains("At least one", (await Execute(executor, "set_text_style_properties", new { text_style = "Notes" }, success: false))
            .GetProperty("error").GetString());
        Assert.Contains("not found", (await Execute(executor, "set_text_style_properties", new { text_style = "Missing", bold = true }, success: false))
            .GetProperty("error").GetString());
        await Execute(executor, "set_text_style_properties", new { text_style = "Notes", text_height = 0 }, success: false);
        await Execute(executor, "set_text_style_properties", new { text_style = "Notes", font_family = "" }, success: false);
        var graphic = document.CreateGraphicStyle("Pen", CadColor.Black, new CadLineWeight(0.25), LineTypeId.Continuous);
        await Execute(executor, "set_text_style_properties", new { text_style = graphic.Value.ToString(), bold = true }, success: false);
        Assert.False(style.IsBold);
    }

    [Fact]
    public async Task GraphicStyleToolChangesColorWeightAndLineTypeForEveryUser()
    {
        using var workspace = new HeadlessWorkspace();
        var document = workspace.CreateDocument("Graphic styles").Session.CadEditor.Document;
        var dashed = document.CreateLineType("Dashed", [5, -2], "Dashes");
        var outline = document.CreateGraphicStyle("Outline", CadColor.Red, new CadLineWeight(0.25), LineTypeId.Continuous);
        document.CreateLayer("Parts", CadColor.Green, CadLineWeight.Default, outline);
        document.AddLine(default, new(10, 0), graphicStyleId: outline);
        var style = (CadGraphicStyle)document.Styles[outline];

        var change = DocumentResult(await Execute(new CadWorkspaceToolExecutor(workspace), "set_graphic_style_properties", new
        {
            graphic_style = "outline", color = "#112233", line_weight = 0.5, line_type_id = dashed.Value
        }));
        Assert.Equal(outline.Value, change.GetProperty("graphic_style_id").GetInt64());
        Assert.Equal(new[] { "color", "line_weight", "line_type_id" },
            change.GetProperty("changed_fields").EnumerateArray().Select(field => field.GetString()));
        Assert.Equal("#FF112233", change.GetProperty("color").GetString());
        Assert.Equal(0.5, change.GetProperty("line_weight").GetDouble());
        Assert.Equal(dashed.Value, change.GetProperty("line_type_id").GetInt64());
        Assert.Equal((CadColor.FromRgb(0x11, 0x22, 0x33), 0.5, dashed), (style.StrokeColor, style.LineWeight.Value, style.LineTypeId));

        await Execute(new CadWorkspaceToolExecutor(workspace), "undo", new { });
        Assert.Equal((CadColor.Red, 0.25, LineTypeId.Continuous), (style.StrokeColor, style.LineWeight.Value, style.LineTypeId));

        var byLayer = DocumentResult(await Execute(new CadWorkspaceToolExecutor(workspace), "set_graphic_style_properties",
            new { graphic_style = outline.Value.ToString(), line_weight = "by_layer" }));
        Assert.Equal("by_layer", byLayer.GetProperty("line_weight").GetString());
        Assert.Equal(JsonValueKind.Null, byLayer.GetProperty("color").ValueKind);
        Assert.True(style.LineWeight.IsByLayer);

        var executor = new CadWorkspaceToolExecutor(workspace);
        Assert.Contains("At least one", (await Execute(executor, "set_graphic_style_properties", new { graphic_style = "Outline" }, success: false))
            .GetProperty("error").GetString());
        Assert.Contains("Line type not found", (await Execute(executor, "set_graphic_style_properties",
            new { graphic_style = "Outline", line_type_id = 999999 }, success: false)).GetProperty("error").GetString());
        Assert.Contains("not found", (await Execute(executor, "set_graphic_style_properties",
            new { graphic_style = "Missing", color = "#000000" }, success: false)).GetProperty("error").GetString());
        await Execute(executor, "set_graphic_style_properties", new { graphic_style = "Outline", color = "#12" }, success: false);
        await Execute(executor, "set_graphic_style_properties", new { graphic_style = "Outline", line_weight = 0 }, success: false);
        Assert.Equal(CadColor.Red, style.StrokeColor);
    }
}
