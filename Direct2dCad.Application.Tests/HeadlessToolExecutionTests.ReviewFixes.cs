using System.Text.Json;
using Direct2dCad.Application.Tools;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Mcp;
using ModelContextProtocol.Client;

namespace Direct2dCad.Application.Tests;

/// <summary>Regression tests for reviewed tool-layer defects. Each one fails without its fix.</summary>
public sealed partial class HeadlessToolExecutionTests
{
    [Fact]
    public async Task TransformsThatWouldOverflowAreRefusedAndLeaveTheDrawingUnchanged()
    {
        using var workspace = new HeadlessWorkspace();
        var session = workspace.CreateDocument("Overflow").Session;
        var document = session.CadEditor.Document;
        // Long enough that its length survives rounding where it is moved: a 10 mm line at 1.7e308
        // collapsed to a point, which the guard now refuses as well.
        var far = document.AddLine(new(0, 0), new(1e300, 0));
        var near = document.AddLine(new(0, 0), new(1e10, 0));
        var executor = new CadWorkspaceToolExecutor(workspace);
        // The first move stays within range. Repeating it would leave the usable coordinate range.
        await Execute(executor, "move_entities", new { entity_ids = new[] { far.Id.Value }, delta_x = 4e307, delta_y = 0 });
        var (farStart, farEnd, nearStart, nearEnd) = (far.Start, far.End, near.Start, near.End);
        var history = session.CadEditor.CreateDocumentHistorySnapshot();
        var entityCount = document.Entities.Count;

        (string Tool, object Arguments)[] overflowing =
        [
            ("move_entities", new { entity_ids = new[] { far.Id.Value }, delta_x = 4e307, delta_y = 0 }),
            ("transform_entities", new { entity_ids = new[] { far.Id.Value }, operation = "move", delta_x = 4e307, delta_y = 0 }),
            ("transform_entities", new { entity_ids = new[] { near.Id.Value }, operation = "rotate", pivot_x = 1.7e308, pivot_y = 0, angle_degrees = 180 }),
            ("transform_entities", new { entity_ids = new[] { near.Id.Value }, operation = "mirror", axis_x = 1.7e308, axis_y = 0, axis_angle_degrees = 90 }),
            ("transform_entities", new { entity_ids = new[] { near.Id.Value }, operation = "scale", pivot_x = 0, pivot_y = 0, factor = 1e300 }),
            ("duplicate_entities", new { entity_ids = new[] { far.Id.Value }, delta_x = 4e307, delta_y = 0 }),
            ("array_entities", new { operation = "rectangular", entity_ids = new[] { far.Id.Value }, rows = 1, columns = 2, spacing_x = 4e307, spacing_y = 0 }),
            ("array_entities", new { operation = "polar", entity_ids = new[] { near.Id.Value }, center_x = 1.7e308, center_y = 0, count = 2, sweep_degrees = 180 })
        ];
        foreach (var (tool, arguments) in overflowing)
        {
            var refused = await Execute(executor, tool, arguments, success: false);
            Assert.Contains("finite coordinate range", refused.GetProperty("error").GetString());
        }

        Assert.Equal((farStart, farEnd, nearStart, nearEnd), (far.Start, far.End, near.Start, near.End));
        Assert.Equal(entityCount, document.Entities.Count);
        Assert.True(session.CadEditor.DocumentHistoryEquals(history));
        await Execute(executor, "undo", new { });
        Assert.Equal(new CadPointD(0, 0), far.Start);
    }

    [Fact]
    public async Task DeleteLayerRequiresAndAcceptsConfirmAsTheContractSays()
    {
        using var workspace = new HeadlessWorkspace();
        var document = workspace.CreateDocument("Layers").Session.CadEditor.Document;
        var layer = document.CreateLayer("Temporary", CadColor.Green, CadLineWeight.Default);
        var line = document.AddLine(default, new(10, 0), layer);
        var executor = new CadWorkspaceToolExecutor(workspace);

        var missing = await Execute(executor, "delete_layer", new { layer = "Temporary", delete_entities = true }, success: false);
        Assert.Contains("confirm", missing.GetProperty("error").GetString());
        Assert.False(line.IsErased);

        await Execute(executor, "delete_layer", new { layer = "Temporary", delete_entities = true, confirm = true });
        Assert.False(document.TryGetLayer(layer, out _));
        Assert.True(line.IsErased);
    }

    [Fact]
    public async Task StyleAndHatchPatternNamesStayUniqueAndAmbiguousNamesAskForTheId()
    {
        using var workspace = new HeadlessWorkspace();
        var document = workspace.CreateDocument("Styles").Session.CadEditor.Document;
        var executor = new CadWorkspaceToolExecutor(workspace);
        await Execute(executor, "create_graphic_style", new { name = "Thick", color = "#FF0000" });
        var styleCount = document.Styles.Count;
        var duplicate = await Execute(executor, "create_graphic_style", new { name = "thick", color = "#00FF00" }, success: false);
        Assert.Contains("already exists", duplicate.GetProperty("error").GetString());
        // All style kinds share one name table.
        await Execute(executor, "create_text_style", new { name = "THICK", font_family = "Arial" }, success: false);
        await Execute(executor, "create_fill_style", new { name = "Thick", mode = "solid", color = "#0000FF" }, success: false);
        Assert.Equal(styleCount, document.Styles.Count);
        object[] lines = [new { angle_degrees = 0, origin = new { x = 0, y = 0 }, offset = new { x = 0, y = 5 } }];
        await Execute(executor, "create_hatch_pattern", new { name = "Bars", lines });
        await Execute(executor, "create_hatch_pattern", new { name = "bars", lines }, success: false);
        Assert.Single(document.HatchPatterns.Values, pattern => pattern.Name.Equals("bars", StringComparison.OrdinalIgnoreCase));

        // Paste, import and other internal code can still bring in a second item with the same name.
        var first = document.CreateGraphicStyle("Shared", CadColor.Red, new CadLineWeight(0.25), LineTypeId.Continuous);
        var second = document.CreateGraphicStyle("Shared", CadColor.Blue, new CadLineWeight(0.5), LineTypeId.Continuous);
        foreach (var (tool, arguments) in new (string, object)[]
        {
            ("delete_style", new { style = "Shared", confirm = true }),
            ("rename_style", new { style = "shared", new_name = "Renamed" }),
            ("set_graphic_style_properties", new { graphic_style = "Shared", color = "#00FF00" })
        })
        {
            var error = (await Execute(executor, tool, arguments, success: false)).GetProperty("error").GetString()!;
            Assert.Contains($"{first.Value}", error);
            Assert.Contains($"{second.Value}", error);
            Assert.Contains("ID", error);
        }
        Assert.True(document.Styles.ContainsKey(first));
        Assert.Equal("Shared", document.Styles[second].Name);
        await Execute(executor, "delete_style", new { style = second.Value.ToString(), confirm = true });
        Assert.True(document.Styles.ContainsKey(first));
        Assert.False(document.Styles.ContainsKey(second));

        var dots = document.CreateHatchPattern("Dots", CadHatchPatternLines.Horizontal(), "");
        document.CreateHatchPattern("Dots", CadHatchPatternLines.Vertical(), "");
        await Execute(executor, "delete_hatch_pattern", new { pattern = "Dots", confirm = true }, success: false);
        Assert.Equal(2, document.HatchPatterns.Values.Count(pattern => pattern.Name == "Dots"));
        await Execute(executor, "delete_hatch_pattern", new { pattern = dots.Value.ToString(), confirm = true });
        Assert.Single(document.HatchPatterns.Values, pattern => pattern.Name == "Dots");
    }

    [Fact]
    public async Task WholeNumberSpellingsAreIntegersAndOutOfRangeIntegersAreErrors()
    {
        using var workspace = new HeadlessWorkspace();
        var document = workspace.CreateDocument("Paging").Session.CadEditor.Document;
        for (var index = 0; index < 60; index++)
            document.AddLine(new(index, 0), new(index, 10));
        var executor = new CadWorkspaceToolExecutor(workspace);

        var second = (await ExecuteJson(executor, "list_entities", """{"limit":50,"offset":50.0}""")).GetProperty("result");
        Assert.Equal(50, second.GetProperty("offset").GetInt32());
        Assert.Equal(10, second.GetProperty("returned_count").GetInt32());
        Assert.False(second.GetProperty("has_more").GetBoolean());
        var exponent = (await ExecuteJson(executor, "list_entities", """{"limit":5e1,"offset":5E1}""")).GetProperty("result");
        Assert.Equal(10, exponent.GetProperty("returned_count").GetInt32());

        foreach (var json in new[] { """{"offset":3e9}""", """{"offset":50.5}""", """{"offset":1e30}""", """{"limit":2.5}""" })
            await ExecuteJson(executor, "list_entities", json, success: false);
        var zIndex = await ExecuteJson(executor, "add_ole_object",
            """{"ole_base64":"AAAA","bounds":{"min_x":0,"min_y":0,"max_x":10,"max_y":10},"z_index":3e9}""", success: false);
        Assert.Contains("z_index", zIndex.GetProperty("error").GetString());
        Assert.DoesNotContain(document.Entities.Values, entity => entity is CadOleObject);
    }

    [Fact]
    public async Task PagingTokensChangeWithTheActiveSpaceAndStaleQueriesReturnTheCurrentVersion()
    {
        using var workspace = new HeadlessWorkspace();
        var session = workspace.CreateDocument("Spaces").Session;
        var document = session.CadEditor.Document;
        document.AddLine(default, new(10, 0));
        document.AddLine(default, new(0, 10));
        document.CreateBlockDefinition("Part", default);
        var layout = document.Layouts.Values.Single();
        var executor = new CadWorkspaceToolExecutor(workspace);
        static long Version(JsonElement page) => page.GetProperty("result").GetProperty("document_version").GetInt64();

        var modelVersion = Version(await Execute(executor, "list_entities", new { limit = 1 }));
        await Execute(executor, "activate_space", new { space = "paper", layout_id = layout.Id.Value });
        var stale = await Execute(executor, "list_entities", new { limit = 1, offset = 1, expected_document_version = modelVersion }, success: false);
        Assert.Equal("stale_document_version", stale.GetProperty("code").GetString());
        var paperVersion = stale.GetProperty("document_version").GetInt64();
        Assert.NotEqual(modelVersion, paperVersion);
        var message = stale.GetProperty("error").GetString()!;
        Assert.Contains(paperVersion.ToString(), message);
        Assert.DoesNotContain("sav", message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(paperVersion, Version(await Execute(executor, "list_entities", new { limit = 1, expected_document_version = paperVersion })));

        // Returning to the same space gives the same token, so a paging caller can continue.
        await Execute(executor, "activate_space", new { space = "model" });
        Assert.Equal(modelVersion, Version(await Execute(executor, "list_entities", new { limit = 1, expected_document_version = modelVersion })));

        await Execute(executor, "edit_block", new { block = "Part" });
        var inBlock = await Execute(executor, "list_entities", new { limit = 1, expected_document_version = modelVersion }, success: false);
        Assert.Equal("stale_document_version", inBlock.GetProperty("code").GetString());
        await Execute(executor, "exit_block_edit", new { });

        // A selected_only page depends on the selection as well.
        var line = document.Entities.Values.OfType<CadLine>().First();
        var selectedVersion = Version(await Execute(executor, "list_entities", new { selected_only = true }));
        await Execute(executor, "select_entities", new { entity_ids = new[] { line.Id.Value } });
        await Execute(executor, "list_entities", new { selected_only = true, expected_document_version = selectedVersion }, success: false);
    }

    [Fact]
    public async Task SelectByFilterMatchesTypesIgnoringCaseAndRejectsUnknownTypes()
    {
        using var workspace = new HeadlessWorkspace();
        var session = workspace.CreateDocument("Filter").Session;
        var document = session.CadEditor.Document;
        var line = document.AddLine(default, new(10, 0));
        var circle = document.AddCircle(new(20, 0), 5);
        var executor = new CadWorkspaceToolExecutor(workspace);
        await Execute(executor, "select_entities", new { entity_ids = new[] { circle.Id.Value } });

        await Execute(executor, "select_by_filter", new { type = "line" });
        Assert.Equal(new[] { line.Id }, session.CadEditor.Selection.EntityIds);

        var unknown = await Execute(executor, "select_by_filter", new { type = "lines" }, success: false);
        Assert.Contains("Circle", unknown.GetProperty("error").GetString());
        Assert.Equal(new[] { line.Id }, session.CadEditor.Selection.EntityIds);

        await Execute(executor, "select_by_filter", new { type = "CADCIRCLE", mode = "Add" });
        Assert.Equal(2, session.CadEditor.Selection.Count);
    }

    [Fact]
    public async Task SetEntityGeometryKeepsOmittedCornerRadiusAndSplineClosure()
    {
        using var workspace = new HeadlessWorkspace();
        var document = workspace.CreateDocument("Geometry").Session.CadEditor.Document;
        var rectangle = document.AddRectangle(CadRectD.FromLTRB(0, 0, 20, 10), 3, 2);
        var spline = document.AddSpline([new(0, 0), new(10, 10), new(20, 0), new(10, -10)], closed: true);
        var executor = new CadWorkspaceToolExecutor(workspace);

        await Execute(executor, "set_entity_geometry", new
        {
            entity_id = rectangle.Id.Value, entity_type = "Rectangle",
            bounds = new { min_x = 0, min_y = 0, max_x = 40, max_y = 20 }
        });
        Assert.Equal(40, rectangle.FrameBounds.MaxX);
        Assert.Equal((3.0, 2.0), (rectangle.CornerRadiusX, rectangle.CornerRadiusY));
        // A lone corner_radius_x still sets both radii.
        await Execute(executor, "set_entity_geometry", new
        {
            entity_id = rectangle.Id.Value, bounds = new { min_x = 0, min_y = 0, max_x = 40, max_y = 20 }, corner_radius_x = 1
        });
        Assert.Equal((1.0, 1.0), (rectangle.CornerRadiusX, rectangle.CornerRadiusY));

        var points = new[] { new { x = 0, y = 0 }, new { x = 30, y = 10 }, new { x = 40, y = 0 }, new { x = 20, y = -10 } };
        await Execute(executor, "set_entity_geometry", new { entity_id = spline.Id.Value, entity_type = "Spline", fit_points = points });
        Assert.True(spline.Closed);
        Assert.Equal(new CadPointD(30, 10), spline.FitPoints[1]);
        await Execute(executor, "set_entity_geometry", new { entity_id = spline.Id.Value, fit_points = points, closed = false });
        Assert.False(spline.Closed);
    }

    [Fact]
    public async Task FileToolsRejectRelativePaths()
    {
        using var workspace = new HeadlessWorkspace();
        workspace.CreateDocument("Paths");
        var executor = new CadWorkspaceToolExecutor(workspace);
        var relative = $"relative-{Guid.NewGuid():N}.dxf";
        foreach (var (tool, arguments) in new (string, object)[]
        {
            ("get_file_revision", new { file_path = relative }),
            ("export_dxf", new { file_path = relative }),
            ("export_svg", new { file_path = relative }),
            ("export_pdf", new { file_path = relative }),
            ("export_png", new { file_path = relative }),
            ("open_dxf", new { file_path = relative }),
            ("open_document", new { file_path = relative }),
            ("save_document", new { file_path = relative, interactive = false }),
            ("close_document", new { on_unsaved = "save", file_path = relative }),
            ("save_compatible_copy", new { file_path = relative, allow_loss = true }),
            ("get_file_revision", new { file_path = @"C:relative.dxf" })
        })
        {
            var error = (await Execute(executor, tool, arguments, success: false)).GetProperty("error").GetString();
            Assert.Contains("absolute path", error);
        }
        Assert.False(File.Exists(Path.GetFullPath(relative)));
        Assert.Single(workspace.GetDocuments());
    }

    [Fact]
    public async Task UndoAndRedoWithNothingToDoAndLossyExportsReportFailure()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var workspace = new HeadlessWorkspace();
        var session = workspace.CreateDocument("Nothing").Session;
        var executor = new CadWorkspaceToolExecutor(workspace);
        Assert.Equal("nothing_to_undo", (await Execute(executor, "undo", new { }, success: false)).GetProperty("code").GetString());
        Assert.Equal("nothing_to_redo", (await Execute(executor, "redo", new { }, success: false)).GetProperty("code").GetString());
        await Execute(executor, "add_line", new { x1 = 0, y1 = 0, x2 = 10, y2 = 0 });
        await Execute(executor, "undo", new { });
        await Execute(executor, "redo", new { });
        Assert.Single(session.CadEditor.Document.Entities.Values, entity => !entity.IsErased);

        session.CadEditor.Document.AddShapeText("A", default, 2.5);
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.dxf");
        try
        {
            var lossy = await Execute(executor, "export_dxf", new { file_path = path }, success: false);
            Assert.Equal("export_loss_not_allowed", lossy.GetProperty("code").GetString());
            Assert.Contains("allow_loss", lossy.GetProperty("error").GetString());
            Assert.True(lossy.GetProperty("result").GetProperty("losses").TryGetProperty("Shape text", out _));
            Assert.False(File.Exists(path));

            // MCP marks the result as an error, so a client does not read it as a completed export.
            using var ui = new McpUiContext();
            await using var server = await CadMcpServer.StartAsync(0, ui, workspace, cancellationToken: timeout.Token);
            await using var client = await ConnectMcpAsync(server.Endpoint, "2025-11-25", timeout.Token);
            var viaMcp = await client.CallToolAsync("export_dxf", new Dictionary<string, object?> { ["file_path"] = path },
                cancellationToken: timeout.Token);
            Assert.True(viaMcp.IsError);
            Assert.True((await client.CallToolAsync("redo", cancellationToken: timeout.Token)).IsError);

            await Execute(executor, "export_dxf", new { file_path = path, allow_loss = true });
            Assert.True(File.Exists(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ObliqueAnglesAreLimitedTo85Degrees()
    {
        using var workspace = new HeadlessWorkspace();
        var document = workspace.CreateDocument("Oblique").Session.CadEditor.Document;
        var executor = new CadWorkspaceToolExecutor(workspace);
        await Execute(executor, "add_shape_text", new { text = "A", x = 0, y = 0, height = 5, oblique_angle_degrees = 85 });
        await Execute(executor, "add_shape_text", new { text = "B", x = 0, y = 0, height = 5, oblique_angle_degrees = 85.5 }, success: false);
        await Execute(executor, "add_entities", new
        {
            entities = new[] { new { type = "shape_text", text = "C", x = 0, y = 0, height = 5, oblique_angle_degrees = -86 } }
        }, success: false);
        var shape = Assert.Single(document.Entities.Values.OfType<CadShapeText>());
        await Execute(executor, "set_entity_geometry", new
        {
            entity_id = shape.Id.Value, position = new { x = 0, y = 0 }, height = 5, rotation_degrees = 0, oblique_angle_degrees = 120
        }, success: false);
        Assert.Equal(85 * Math.PI / 180, shape.ObliqueAngleRadians, 12);

        await Execute(executor, "create_text_style", new { name = "Steep", font_family = "Arial", oblique_angle_degrees = 90 }, success: false);
        await Execute(executor, "create_text_style", new { name = "Slanted", font_family = "Arial", oblique_angle_degrees = -85 });
        await Execute(executor, "set_text_style_properties", new { text_style = "Slanted", oblique_angle_degrees = -89 }, success: false);
        var style = Assert.Single(document.Styles.Values.OfType<Direct2dCad.Db.Data.Styles.CadTextStyle>(), item => item.Name == "Slanted");
        Assert.Equal(-85 * Math.PI / 180, style.ObliqueAngle, 12);
    }

    [Fact]
    public async Task CreateFillStyleRejectsFieldsItsModeDoesNotUse()
    {
        using var workspace = new HeadlessWorkspace();
        var document = workspace.CreateDocument("Fill").Session.CadEditor.Document;
        document.CreateHatchPattern("Lines", CadHatchPatternLines.Horizontal(), "");
        var executor = new CadWorkspaceToolExecutor(workspace);
        var stops = new[] { new { offset = 0.0, color = "#FF0000" }, new { offset = 1.0, color = "#0000FF" } };
        var styleCount = document.Styles.Count;
        (object Arguments, string Field)[] rejected =
        [
            (new { name = "A", mode = "solid", color = "#FF0000", pattern = "Lines" }, "pattern"),
            (new { name = "B", mode = "solid", color = "#FF0000", scale = 2 }, "scale"),
            (new { name = "C", mode = "gradient", color = "#FF0000", stops }, "color"),
            (new { name = "D", mode = "hatch", color = "#FF0000", pattern = "Lines", stops }, "stops"),
            (new { name = "E", mode = "hatch", color = "#FF0000", pattern = "Lines", centered = true }, "centered")
        ];
        foreach (var (arguments, field) in rejected)
        {
            var error = (await Execute(executor, "create_fill_style", arguments, success: false)).GetProperty("error").GetString()!;
            Assert.Contains("does not accept", error);
            Assert.Contains(field, error);
        }
        // Gradient stops follow the set_entity_fill rule: they must span offsets 0 to 1.
        await Execute(executor, "create_fill_style", new
        {
            name = "F", mode = "gradient", stops = new[] { new { offset = 0.2, color = "#FF0000" }, new { offset = 0.8, color = "#0000FF" } }
        }, success: false);
        Assert.Equal(styleCount, document.Styles.Count);

        await Execute(executor, "create_fill_style", new { name = "G", mode = "gradient", stops, angle_degrees = 45, scale = 2 });
        await Execute(executor, "create_fill_style", new { name = "H", mode = "hatch", color = "#FF0000", pattern = "Lines", scale = 2, annotative = true });
        Assert.Equal(styleCount + 2, document.Styles.Count);
    }

    [Fact]
    public async Task ArrayAndSpaceToolsReportMissingArgumentsAsValidationErrors()
    {
        using var workspace = new HeadlessWorkspace();
        var session = workspace.CreateDocument("Missing").Session;
        var line = session.CadEditor.Document.AddLine(default, new(10, 0));
        var layout = session.CadEditor.Document.Layouts.Values.Single();
        var executor = new CadWorkspaceToolExecutor(workspace);
        (string Tool, object Arguments, string Field)[] missing =
        [
            ("array_entities", new { operation = "rectangular", entity_ids = new[] { line.Id.Value }, spacing_x = 5, spacing_y = 5 }, "rows"),
            ("array_entities", new { operation = "polar", entity_ids = new[] { line.Id.Value }, center_x = 0, center_y = 0 }, "count"),
            ("activate_space", new { space = "paper" }, "layout_id"),
            ("activate_space", new { space = "viewport", layout_id = layout.Id.Value }, "viewport_id")
        ];
        foreach (var (tool, arguments, field) in missing)
        {
            var error = (await Execute(executor, tool, arguments, success: false)).GetProperty("error").GetString()!;
            Assert.Contains(field, error);
            Assert.Contains("required", error);
            Assert.DoesNotContain("dictionary", error);
        }
        Assert.Single(session.CadEditor.Document.Entities);
        Assert.Equal(BlockId.ModelSpace, session.CadEditor.ActiveOwnerBlockId);
    }

    [Fact]
    public async Task AddEntitiesNamesTheItemThatFailed()
    {
        using var workspace = new HeadlessWorkspace();
        var document = workspace.CreateDocument("Bulk").Session.CadEditor.Document;
        var executor = new CadWorkspaceToolExecutor(workspace);
        var result = await Execute(executor, "add_entities", new
        {
            entities = new object[]
            {
                new { type = "line", x1 = 0, y1 = 0, x2 = 10, y2 = 0 },
                new { type = "circle", center_x = 0, center_y = 0, radius = 5, layer = "Missing" }
            }
        }, success: false);
        var error = result.GetProperty("error").GetString()!;
        Assert.StartsWith("entities[1] (circle):", error);
        Assert.Contains("Missing", error);
        Assert.Empty(document.Entities);
    }

    private static async Task<JsonElement> ExecuteJson(CadWorkspaceToolExecutor executor, string tool, string json, bool success = true)
    {
        var result = await executor.ExecuteAsync(new(Guid.NewGuid().ToString(), tool, json), default);
        using var document = JsonDocument.Parse(result);
        Assert.True(success == document.RootElement.GetProperty("success").GetBoolean(), document.RootElement.GetRawText());
        return document.RootElement.Clone();
    }
}
