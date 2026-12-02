using System.Text.Json;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Application.Tools;
using Direct2dCad.Db;
using Direct2dCad.Db.Data.Entities;

namespace Direct2dCad.Application.Tests.ToolFuzzing;

/// <summary>Focused regressions for the defects the tool fuzzer found, one test per defect.</summary>
[Collection(ToolFuzzCollection.Name)]
public sealed class ToolFuzzRegressionTests : IDisposable
{
    private readonly FuzzWorkspace _workspace = new(FuzzSeed.Shared);

    public void Dispose() => _workspace.Dispose();

    private CadToolDocumentSession Alpha => (CadToolDocumentSession)_workspace.GetRequiredDocument("doc-1").Session;

    private async Task<JsonElement> Call(string tool, string arguments)
    {
        var executor = new CadWorkspaceToolExecutor(_workspace, _workspace);
        var text = await executor.ExecuteAsync(new AiToolCall(Guid.NewGuid().ToString("N"), tool, arguments), CancellationToken.None);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static bool Succeeded(JsonElement result) => result.GetProperty("success").GetBoolean();

    private static string Error(JsonElement result) => result.TryGetProperty("error", out var error) ? error.GetString() ?? "" : "";

    private static long CreatedId(JsonElement result) =>
        result.GetProperty("result").TryGetProperty("created_entity_id", out var id)
            ? id.GetInt64()
            : result.GetProperty("result").GetProperty("result").GetProperty("created_entity_id").GetInt64();

    [Fact]
    public async Task CreationAppliesTheLockAfterFillStrokeAndTextProperties()
    {
        var circle = await Call("add_circle", """
            {"center_x":0,"center_y":0,"radius":5,"locked":true,"fill":{"mode":"solid","color":"red"},"stroke_style":{"dash_style":"dash"}}
            """);
        Assert.True(Succeeded(circle), Error(circle));
        var entity = (CadCircle)Alpha.CadEditor.Document.GetEntity(new EntityId(CreatedId(circle)));
        Assert.True(entity.IsLocked);
        Assert.NotNull(entity.FillStyleId);

        var text = await Call("add_text", """{"text":"Locked","x":0,"y":0,"height":2,"locked":true,"font_family":"Arial","inverted":true}""");
        Assert.True(Succeeded(text), Error(text));
        Assert.True(Alpha.CadEditor.Document.GetEntity(new EntityId(CreatedId(text))).IsLocked);
    }

    [Fact]
    public void FailedAtomicOperationRestoresTheSelection()
    {
        var ids = Alpha.CadEditor.Document.Entities.Values.Where(entity => !entity.IsErased && entity.OwnerBlockId == BlockId.ModelSpace)
            .Select(entity => entity.Id).Take(2).ToArray();
        Alpha.SelectEntities([ids[0]]);
        var executor = new CadDocumentToolExecutor(Alpha, Guid.NewGuid());

        Assert.Throws<InvalidOperationException>(() => executor.ExecuteAtomically<object>(() =>
        {
            Alpha.SelectEntities([ids[1]]);
            throw new InvalidOperationException("Simulated failure after the operation selected its result.");
        }));

        Assert.Equal([ids[0]], Alpha.CadEditor.Selection.EntityIds);
    }

    [Theory]
    [InlineData("array_entities", """{"operation":"rectangular","entity_ids":[ID,ID],"rows":1,"columns":2,"spacing_x":10,"spacing_y":0}""")]
    [InlineData("edit_curves", """{"operation":"offset","entity_ids":[ID,ID],"distance":5,"x":0,"y":10}""")]
    public async Task RepeatedEntityIdsAreRejectedLikeInEveryOtherTool(string tool, string template)
    {
        var line = Alpha.CadEditor.Document.Entities.Values.First(entity => entity is CadLine && !entity.IsErased &&
            entity.OwnerBlockId == BlockId.ModelSpace && !entity.IsLocked && entity.LayerId == LayerId.Default).Id.Value;
        var count = Alpha.CadEditor.Document.Entities.Count;

        var result = await Call(tool, template.Replace("ID", line.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        Assert.False(Succeeded(result));
        Assert.Contains("entity_ids", Error(result));
        Assert.Equal(count, Alpha.CadEditor.Document.Entities.Count);
    }

    [Fact]
    public async Task HugeFiniteAnglesGiveAFiniteDirectionInsteadOfAnInternalError()
    {
        var arc = await Call("add_ellipse_arc", """
            {"center_x":0,"center_y":0,"radius_x":5,"radius_y":3,"start_angle_degrees":1.7976931348623157e308,"sweep_angle_degrees":90}
            """);
        Assert.True(Succeeded(arc), Error(arc));
        var entity = (CadEllipseArc)Alpha.CadEditor.Document.GetEntity(new EntityId(CreatedId(arc)));
        Assert.True(double.IsFinite(entity.StartAngleRadians));
        Assert.Equal(1.7976931348623157e308 % 360 * Math.PI / 180, entity.StartAngleRadians, 12);

        var block = await Call("insert_block", """{"block":"Bolt","x":0,"y":0,"rotation_degrees":-1e308}""");
        Assert.True(Succeeded(block), Error(block));
        // Angles within one turn are converted exactly as before.
        Assert.Equal(Math.PI / 2, CadAngles.ToRadians(90));
    }

    [Theory]
    [InlineData("undo_view", "nothing_to_undo_view")]
    [InlineData("redo_view", "nothing_to_redo_view")]
    public async Task EmptyViewHistoryIsAnErrorLikeEmptyDocumentHistory(string tool, string code)
    {
        Assert.False(Alpha.CadEditor.EditorCommands.CanUndo || Alpha.CadEditor.EditorCommands.CanRedo);
        var result = await Call(tool, "{}");
        Assert.False(Succeeded(result));
        Assert.Equal(code, result.GetProperty("code").GetString());
    }

    [Fact]
    public async Task IdempotentWorkspaceAndViewCallsSayWhetherAnythingChanged()
    {
        static bool Changed(JsonElement result)
        {
            Assert.True(Succeeded(result), Error(result));
            var body = result.GetProperty("result");
            return (body.TryGetProperty("changed", out var flag) ? flag : body.GetProperty("result").GetProperty("changed")).GetBoolean();
        }

        Assert.False(Changed(await Call("exit_block_edit", "{}")));
        Assert.True(Succeeded(await Call("edit_block", """{"block":"Bolt"}""")));
        Assert.True(Changed(await Call("exit_block_edit", "{}")));
        Assert.False(Changed(await Call("activate_document", """{"document_id":"doc-1"}""")));
        Assert.True(Changed(await Call("activate_document", """{"document_id":"doc-3"}""")));
        Assert.False(Changed(await Call("activate_space", """{"document_id":"doc-1","space":"model"}""")));
        Assert.False(Changed(await Call("set_drawing_layer", """{"document_id":"doc-1","layer":"DefaultLayer"}""")));
        Assert.True(Changed(await Call("set_drawing_layer", """{"document_id":"doc-1","layer":"Walls"}""")));
    }

    [Fact]
    public async Task ClearingRecoveryCopiesReportsHowManyWereRemoved()
    {
        var none = await Call("clear_recovery_copies", """{"confirm":true,"source_document_id":"no-such-source"}""");
        Assert.True(Succeeded(none), Error(none));
        Assert.False(none.GetProperty("result").GetProperty("cleared").GetBoolean());
        Assert.Equal(0, none.GetProperty("result").GetProperty("cleared_count").GetInt32());
        Assert.Single(_workspace.Recovery);

        var all = await Call("clear_recovery_copies", """{"confirm":true}""");
        Assert.True(all.GetProperty("result").GetProperty("cleared").GetBoolean());
        Assert.Equal(1, all.GetProperty("result").GetProperty("cleared_count").GetInt32());
        Assert.Empty(_workspace.Recovery);
    }

    [Theory]
    [InlineData("open_recovery_copy", """{"recovery_id":"recovery-missing"}""", "recovery_id")]
    [InlineData("manage_grid_presets", """{"operation":"delete","preset_id":"00000000-0000-0000-0000-000000000001"}""", "preset_id")]
    [InlineData("set_viewport", """{"operation":"zoom_entity","entity_id":987654321}""", "entity_id")]
    public async Task ReferenceErrorsNameTheArgument(string tool, string arguments, string argument)
    {
        var before = WorkspaceSnapshot.Capture(_workspace);
        var result = await Call(tool, arguments);
        Assert.False(Succeeded(result));
        Assert.Contains(argument, Error(result));
        Assert.Equal(StateArea.None, WorkspaceSnapshot.Compare(before, WorkspaceSnapshot.Capture(_workspace)).Areas);
    }

    [Fact]
    public async Task McpDuplicateArgumentErrorAnswersTheRequestAndNamesTheArgument()
    {
        using var context = new SynchronizationContextThread();
        await using var server = await Direct2dCad.Mcp.CadMcpServer.StartAsync(0, context, _workspace);
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        http.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
        using var content = new StringContent("""
            {"jsonrpc":"2.0","id":41,"method":"tools/call","params":{"name":"add_circle","arguments":{"center_x":0,"center_y":0,"radius":1,"radius":10}}}
            """, System.Text.Encoding.UTF8, "application/json");
        var before = WorkspaceSnapshot.Capture(_workspace);

        using var response = await http.PostAsync(server.Endpoint, content);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(41, body.RootElement.GetProperty("id").GetInt32());
        Assert.Contains("radius", body.RootElement.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(StateArea.None, WorkspaceSnapshot.Compare(before, WorkspaceSnapshot.Capture(_workspace)).Areas);
    }

    /// <summary>A minimal UI thread for the MCP server; the duplicate is refused before any dispatch.</summary>
    private sealed class SynchronizationContextThread : SynchronizationContext, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback, object?)> _queue = new();
        private readonly Thread _thread;
        public SynchronizationContextThread()
        {
            _thread = new Thread(() => { foreach (var (callback, state) in _queue.GetConsumingEnumerable()) callback(state); }) { IsBackground = true };
            _thread.Start();
        }
        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));
        public void Dispose() { _queue.CompleteAdding(); _thread.Join(); _queue.Dispose(); }
    }

    [Fact]
    public async Task SettingCurrentValuesAddsNoUndoStepAndSaysNothingChanged()
    {
        var document = Alpha.CadEditor.Document;
        var layout = document.Layouts.Values.Single(item => item.Name == "Sheet 1");
        var preset = document.ViewSettings.Grid.SpacingPresets[0].Id;
        var dimension = document.Entities.Values.OfType<CadDimension>()
            .First(item => !item.IsErased && item.Definition.Anchors.All(anchor => anchor.Reference is null)).Id.Value;
        var line = document.Entities.Values.OfType<CadLine>().First(item => !item.IsErased && item.Name == "Base line");
        (string Tool, string Arguments)[] calls =
        [
            ("rename_layer", """{"layer":"Walls","new_name":"Walls"}"""),
            ("rename_style", """{"style":"Thin","new_name":"Thin"}"""),
            ("rename_line_type", """{"line_type":"Dashed","new_name":"Dashed"}"""),
            ("rename_block", """{"block":"Bolt","new_name":"Bolt"}"""),
            ("rename_layout", $$$"""{"layout_id":{{{layout.Id.Value}}},"name":"Sheet 1"}"""),
            ("set_layout_viewport", $$$"""{"layout_id":{{{layout.Id.Value}}},"viewport_id":{{{layout.Viewports[0].Id.Value}}},"visible":true}"""),
            ("change_entity_layer", $$$"""{"entity_ids":[{{{line.Id.Value}}}],"layer":"Walls"}"""),
            ("set_entity_common_properties", $$$"""{"entity_ids":[{{{line.Id.Value}}}],"visible":true,"z_index":0}"""),
            ("set_graphic_style_properties", """{"graphic_style":"Thin","color":"#000000","line_weight":0.1}"""),
            ("set_text_style_properties", """{"text_style":"Notes","font_family":"Arial","bold":false}"""),
            ("manage_grid_presets", $$$"""{"operation":"update","preset_id":"{{{preset}}}"}"""),
            ("detach_dimension", $$$"""{"entity_id":{{{dimension}}}}"""),
            ("set_dimension", $$$"""{"entity_id":{{{dimension}}},"text_override":null}""")
        ];
        foreach (var (tool, arguments) in calls)
        {
            var history = Alpha.CadEditor.DocumentCommands.CreateUndoHistorySnapshot();
            var before = WorkspaceSnapshot.CaptureDocument(Alpha).Content;

            var result = await Call(tool, arguments);

            Assert.True(Succeeded(result), $"{tool}: {Error(result)}");
            Assert.True(Alpha.CadEditor.DocumentCommands.UndoHistoryEquals(history), $"{tool} added an undo step that changes nothing");
            Assert.Equal(before, WorkspaceSnapshot.CaptureDocument(Alpha).Content);
            Assert.True(ToolFuzzRunner.SaysNoChange(result.GetProperty("result")), $"{tool} does not say nothing changed: {result}");
        }
    }

    [Fact]
    public async Task LayerStrokeAndFillCallsWithCurrentValuesAddNoUndoStep()
    {
        var document = Alpha.CadEditor.Document;
        var line = document.Entities.Values.OfType<CadLine>().First(item => !item.IsErased && item.Name == "Side line");
        var unfilled = document.Entities.Values.OfType<CadEllipse>().First(item => !item.IsErased && item.FillStyleId is null && !item.IsLocked &&
            item.OwnerBlockId == BlockId.ModelSpace);
        (string Tool, string Arguments)[] calls =
        [
            ("set_layer_properties", """{"layer":"Walls","visible":true,"locked":false}"""),
            ("set_entity_stroke_style", $$$"""{"entity_ids":[{{{line.Id.Value}}}],"dash_style":"solid"}"""),
            ("set_entity_fill", $$$"""{"entity_ids":[{{{unfilled.Id.Value}}}],"mode":"none"}""")
        ];
        foreach (var (tool, arguments) in calls)
        {
            var history = Alpha.CadEditor.DocumentCommands.CreateUndoHistorySnapshot();
            var result = await Call(tool, arguments);
            Assert.True(Succeeded(result), $"{tool}: {Error(result)}");
            Assert.True(Alpha.CadEditor.DocumentCommands.UndoHistoryEquals(history), $"{tool} added an undo step that changes nothing");
            Assert.True(ToolFuzzRunner.SaysNoChange(result.GetProperty("result")), $"{tool} does not say nothing changed: {result}");
        }
    }

    [Fact]
    public async Task ApplicationSettingsReportWhetherThePreferencesChanged()
    {
        var same = await Call("set_application_settings", """{"settings":{"general":{"is_dark_theme":false}}}""");
        Assert.True(Succeeded(same), Error(same));
        Assert.False(same.GetProperty("result").GetProperty("changed").GetBoolean());

        var changed = await Call("set_application_settings", """{"settings":{"general":{"is_dark_theme":true}}}""");
        Assert.True(changed.GetProperty("result").GetProperty("changed").GetBoolean());
        Assert.True(_workspace.Settings["general"]!["is_dark_theme"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("add_composite_path", """{"start":{"x":0,"y":0},"closed":false,"segments":[{"type":"line","end":{"x":5,"y":0,"typo_field":1}}]}""", "typo_field")]
    [InlineData("set_entity_common_properties", """{"entity_ids":[1]}""", "visible")]
    public async Task CombinationErrorsNameTheOffendingArgument(string tool, string arguments, string argument)
    {
        var result = await Call(tool, arguments);
        Assert.False(Succeeded(result));
        Assert.Contains(argument, Error(result));
    }

    [Fact]
    public async Task ResultsThatOverflowToInfinityGiveAToolErrorNotTheSerializerMessage()
    {
        var line = Alpha.CadEditor.Document.Entities.Values.OfType<CadLine>().First(entity => !entity.IsErased && entity.Name == "Base line").Id.Value;
        var result = await Call("measure_geometry", $$$"""
            {"operation":"measure","entity_ids":[{{{line}}}],"points":[{"x":0,"y":1e300},{"x":0,"y":-1e300},{"x":5,"y":0}]}
            """);

        Assert.False(Succeeded(result));
        Assert.Null(ToolFuzzRunner.InternalError(Error(result)));
        Assert.Contains("overflowed to infinity", Error(result));
    }

    [Fact]
    public async Task ReassociatingADimensionToItsCurrentSourceAddsNoUndoStep()
    {
        var document = Alpha.CadEditor.Document;
        var dimension = document.Entities.Values.OfType<CadDimension>()
            .First(item => !item.IsErased && item.Definition.Anchors.Any(anchor => anchor.Reference is not null));
        var source = dimension.Definition.Anchors.First(anchor => anchor.Reference is not null).Reference!.EntityId;
        var history = Alpha.CadEditor.DocumentCommands.CreateUndoHistorySnapshot();

        var result = await Call("reassociate_dimension", $$$"""{"entity_id":{{{dimension.Id.Value}}},"source_entity_id":{{{source}}}}""");

        Assert.True(Succeeded(result), Error(result));
        Assert.True(Alpha.CadEditor.DocumentCommands.UndoHistoryEquals(history));
        Assert.True(ToolFuzzRunner.SaysNoChange(result.GetProperty("result")));
    }

    [Fact]
    public async Task OmittedViewportAndDimensionRotationKeepTheirStoredRadiansExactly()
    {
        var document = Alpha.CadEditor.Document;
        var layout = document.Layouts.Values.Single(item => item.Name == "Sheet 1");
        var viewport = layout.Viewports[0];
        // A rotation whose radians do not survive the trip through degrees and back, as many do not.
        var degrees = Enumerable.Range(1, 2000).Select(step => step * 0.37)
            .First(value => CadAngles.ToRadians(value) * 180 / Math.PI * Math.PI / 180 != CadAngles.ToRadians(value));
        var rotated = await Call("set_layout_viewport",
            $$$"""{"layout_id":{{{layout.Id.Value}}},"viewport_id":{{{viewport.Id.Value}}},"rotation_degrees":{{{degrees.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}}},"x":0.1,"width":0.2}""");
        Assert.True(Succeeded(rotated), Error(rotated));
        var stored = viewport.RotationRadians;
        var bounds = viewport.Bounds;

        var scaled = await Call("set_layout_viewport", $$$"""{"layout_id":{{{layout.Id.Value}}},"viewport_id":{{{viewport.Id.Value}}},"scale":0.75}""");

        Assert.True(Succeeded(scaled), Error(scaled));
        Assert.Equal(stored, viewport.RotationRadians);
        Assert.Equal(bounds, viewport.Bounds);
    }

    [Fact]
    public async Task DocumentToolErrorAfterItsCommandLeavesTheDrawingUnchanged()
    {
        var before = WorkspaceSnapshot.Capture(_workspace);

        var result = await Call("add_dimension", """
            {"kind":"Aligned","anchors":[{"x":0,"y":1.7976931348623157e308},{"x":0,"y":-1.7976931348623157e308}],"x":0,"y":0}
            """);

        Assert.False(Succeeded(result));
        Assert.Contains("anchors", Error(result));
        var (areas, description) = WorkspaceSnapshot.Compare(before, WorkspaceSnapshot.Capture(_workspace));
        Assert.True(areas == StateArea.None, description);
    }

    [Theory]
    [InlineData("move_entities", """{"entity_ids":[ID],"delta_x":0,"delta_y":-1e300}""")]
    [InlineData("move_entities", """{"entity_ids":[ID],"delta_x":1.7976931348623157e308,"delta_y":0}""")]
    [InlineData("transform_entities", """{"entity_ids":[ID],"operation":"move","delta_x":1.7976931348623157e308,"delta_y":0}""")]
    [InlineData("duplicate_entities", """{"entity_ids":[ID],"delta_x":0,"delta_y":1e300}""")]
    public async Task HugeFiniteMovesAreRefusedWithTheGuardMessageInsteadOfAnInternalError(string tool, string template)
    {
        var rectangle = Alpha.CadEditor.Document.Entities.Values.OfType<CadRectangle>().First(entity => !entity.IsErased).Id.Value;
        var before = WorkspaceSnapshot.Capture(_workspace);

        var result = await Call(tool, template.Replace("ID", rectangle.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        Assert.False(Succeeded(result));
        Assert.Contains("finite coordinate range", Error(result));
        Assert.Equal(StateArea.None, WorkspaceSnapshot.Compare(before, WorkspaceSnapshot.Capture(_workspace)).Areas);
    }

    [Theory]
    [InlineData("array_entities", """{"operation":"rectangular","entity_ids":[ID],"rows":2,"columns":3,"spacing_x":0,"spacing_y":5}""", "spacing_x")]
    [InlineData("array_entities", """{"operation":"polar","entity_ids":[ID],"center_x":0,"center_y":0,"count":3,"sweep_degrees":1e308}""", "sweep_degrees")]
    [InlineData("edit_curves", """{"operation":"offset","entity_ids":[ID],"distance":-5,"x":0,"y":10}""", "distance")]
    public async Task ArrayAndCurveEditSizeErrorsNameTheToolArgument(string tool, string template, string argument)
    {
        var line = Alpha.CadEditor.Document.Entities.Values.OfType<CadLine>().First(entity => !entity.IsErased && entity.Name == "Base line").Id.Value;
        var before = WorkspaceSnapshot.Capture(_workspace);

        var result = await Call(tool, template.Replace("ID", line.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        Assert.False(Succeeded(result));
        Assert.Contains(argument, Error(result));
        Assert.Null(ToolFuzzRunner.InternalError(Error(result)));
        Assert.Equal(StateArea.None, WorkspaceSnapshot.Compare(before, WorkspaceSnapshot.Capture(_workspace)).Areas);
    }

    [Theory]
    [InlineData("set_viewport", """{"operation":"zoom_entity","padding":5}""", "entity_id")]
    [InlineData("set_viewport", """{"operation":"pan","delta_x":5}""", "delta_y")]
    [InlineData("reassociate_dimension", """{"entity_id":DIM,"references":[{"entity_id":POLY,"feature":"PolylineVertex"},{"entity_id":POLY,"feature":"PolylineVertex","vertex_index":1}]}""", "vertex_index")]
    public async Task MissingConditionalArgumentsAreNamedNotKeyNotFound(string tool, string template, string argument)
    {
        var document = Alpha.CadEditor.Document;
        var dimension = document.Entities.Values.OfType<CadDimension>().First(entity => !entity.IsErased).Id.Value;
        var polyline = document.Entities.Values.OfType<CadPolyline>().First(entity => !entity.IsErased).Id.Value;
        var arguments = template.Replace("DIM", dimension.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("POLY", polyline.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var result = await Call(tool, arguments);

        Assert.False(Succeeded(result));
        Assert.Contains(argument, Error(result));
        Assert.Null(ToolFuzzRunner.InternalError(Error(result)));
    }

    [Fact]
    public async Task GridPresetCreationSchemaRequiresTheYSpacingTheExecutorNeeds()
    {
        var missing = await Call("manage_grid_presets", """{"operation":"create","name":"Square","spacing_x_millimeters":5}""");
        Assert.False(Succeeded(missing));
        // The validator names the field; before the fix the executor failed after validation instead.
        Assert.Contains("$.spacing_y_millimeters", Error(missing));

        var linked = await Call("manage_grid_presets", """{"operation":"create","name":"Linked","spacing_x_millimeters":5,"link_axes":true}""");
        Assert.True(Succeeded(linked), Error(linked));
    }

    [Theory]
    [InlineData("transform_entities", """{"entity_ids":[ID],"operation":"scale","pivot_x":-127.03,"pivot_y":-112.94,"factor":1}""")]
    [InlineData("transform_entities", """{"entity_ids":[ID],"operation":"move","delta_x":0,"delta_y":0}""")]
    [InlineData("transform_entities", """{"entity_ids":[ID],"operation":"rotate","pivot_x":3,"pivot_y":4,"angle_degrees":0}""")]
    [InlineData("move_entities", """{"entity_ids":[ID],"delta_x":0,"delta_y":0}""")]
    public async Task AnIdentityTransformAddsNoUndoStepAndSaysSo(string tool, string template)
    {
        // Found by the long fuzz run: a scale by 1 recorded an undo step that changed nothing.
        var circle = Alpha.CadEditor.Document.Entities.Values.OfType<CadCircle>()
            .First(entity => !entity.IsErased && entity.OwnerBlockId == BlockId.ModelSpace &&
                Direct2dCad.Db.Cad.CadEntityAccessPolicy.IsEditable(Alpha.CadEditor.Document, entity));
        var history = Alpha.CadEditor.DocumentCommands.CreateUndoHistorySnapshot();

        var result = await Call(tool, template.Replace("ID", circle.Id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        Assert.True(Succeeded(result), Error(result));
        Assert.True(ToolFuzzRunner.SaysNoChange(result));
        Assert.True(Alpha.CadEditor.DocumentCommands.UndoHistoryEquals(history));
    }

    [Fact]
    public async Task ACompositePathOfManySplineSegmentsIsCreatedWithinOneMeasurementBudget()
    {
        // Found by the long fuzz run: measuring the new path's length gave every spline segment its own million-node
        // subdivision budget, so 300 spline segments took about a minute. The bound is generous; the fix takes well under it.
        var segment = """{"type":"spline","fit_points":[{"x":219.25,"y":125.95},{"x":-11.37,"y":207.59},{"x":-89.16,"y":195.62}]}""";
        var arguments = $$"""{"start":{"x":23.23,"y":54.45},"closed":false,"segments":[{{string.Join(",", Enumerable.Repeat(segment, 300))}}]}""";
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var created = await Call("add_composite_path", arguments);

        Assert.True(Succeeded(created), Error(created));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"took {watch.Elapsed.TotalSeconds:0.0} s");
        var path = (CadCompositePath)Alpha.CadEditor.Document.GetEntity(new EntityId(CreatedId(created)));
        Assert.True(double.IsFinite(path.Length) && path.Length > 0);
    }

    [Fact]
    public async Task AnUndoneEntityLeavesTheHeadlessSelection()
    {
        // Found by the long fuzz run: after undoing a mirror copy the copy stayed selected, so get_document_summary
        // listed an erased entity and a selection-fallback call failed with "Entity not found".
        var line = await Call("add_line", """{"x1":0,"y1":0,"x2":10,"y2":0}""");
        Assert.True(Succeeded(line), Error(line));
        var mirrored = await Call("transform_entities", $$"""{"entity_ids":[{{CreatedId(line)}}],"operation":"mirror","axis_x":0,"axis_y":0,"axis_angle_degrees":90,"keep_source":true}""");
        Assert.True(Succeeded(mirrored), Error(mirrored));
        var copy = mirrored.GetProperty("result").GetProperty("result").GetProperty("created_entity_ids")[0].GetInt64();
        Assert.Contains(new EntityId(copy), Alpha.CadEditor.Selection.EntityIds);

        Assert.True(Succeeded(await Call("undo", "{}")));

        Assert.DoesNotContain(new EntityId(copy), Alpha.CadEditor.Selection.EntityIds);
        var summary = await Call("get_document_summary", "{}");
        Assert.DoesNotContain(copy, summary.GetProperty("result").GetProperty("selected_entity_ids").EnumerateArray().Select(id => id.GetInt64()));
    }
}
