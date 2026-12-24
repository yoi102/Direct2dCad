using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Direct2dCad.Agent;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Application.Tools;
using Direct2dCad.CommandLine;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Agents;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Toolboxes;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;
using MessagePipe;

namespace Direct2dCad.ViewModels.Tests;

public sealed class Phase4ReviewFixesTests
{
    [Fact]
    public void GradientFillShowsGradientOptionInsteadOfNoFillInSingleAndMultiSelection()
    {
        using var context = new CadToolboxTestContext();
        context.Properties.Attach(context.Document);
        var document = context.Document.CadEditor.Document;
        var gradientA = document.CreateGradientFillStyle(
            "Sunset",
            CadGradientKind.Linear,
            [new CadGradientStop(0, CadColor.Red), new CadGradientStop(1, CadColor.Blue)]);
        var gradientB = document.CreateGradientFillStyle(
            "Ocean",
            CadGradientKind.Radial,
            [new CadGradientStop(0, CadColor.Green), new CadGradientStop(1, CadColor.Blue)]);

        var rect1 = document.AddRectangle(CadRectD.FromXYWH(0, 0, 20, 10), fillStyleId: gradientA);
        var rect2 = document.AddRectangle(CadRectD.FromXYWH(30, 0, 20, 10), fillStyleId: gradientA);
        var rect3 = document.AddRectangle(CadRectD.FromXYWH(60, 0, 20, 10), fillStyleId: gradientB);

        // Single entity selection shows Gradient option (not None) and disables solid fill color override.
        context.Document.CadEditor.Selection.Replace([rect1.Id]);
        context.Publish();
        var single = Assert.IsType<RectanglePropertyViewModel>(context.Properties.Entity);
        Assert.NotNull(single.SelectedFillStyleOption);
        Assert.Equal(FillStyleOptionKind.Gradient, single.SelectedFillStyleOption!.Kind);
        Assert.Equal(gradientA, single.SelectedFillStyleOption.Id);
        Assert.False(single.FillColorControlsEnabled);
        Assert.Equal(gradientA, rect1.FillStyleId);

        // Multi-selection sharing the same gradient shows that gradient cleanly.
        context.Document.CadEditor.Selection.Replace([rect1.Id, rect2.Id]);
        context.Publish();
        var sharedMulti = Assert.IsType<MultiEntityPropertyViewModel>(context.Properties.Entity);
        Assert.False(sharedMulti.HasMixedFillStyle);
        Assert.NotNull(sharedMulti.SelectedFillStyleOption);
        Assert.Equal(FillStyleOptionKind.Gradient, sharedMulti.SelectedFillStyleOption!.Kind);
        Assert.False(sharedMulti.FillColorControlsEnabled);

        // Multi-selection with two different gradients marks HasMixedFillStyle=true and lists both options.
        context.Document.CadEditor.Selection.Replace([rect1.Id, rect3.Id]);
        context.Publish();
        var mixedMulti = Assert.IsType<MultiEntityPropertyViewModel>(context.Properties.Entity);
        Assert.True(mixedMulti.HasMixedFillStyle);
        Assert.Null(mixedMulti.SelectedFillStyleOption);
        Assert.Contains(mixedMulti.FillStyleOptions, o => o.Kind == FillStyleOptionKind.Gradient && o.Id == gradientA);
        Assert.Contains(mixedMulti.FillStyleOptions, o => o.Kind == FillStyleOptionKind.Gradient && o.Id == gradientB);

        // Switching away from gradient to Solid Fill replaces the fill style cleanly.
        context.Document.CadEditor.Selection.Replace([rect1.Id]);
        context.Publish();
        single = Assert.IsType<RectanglePropertyViewModel>(context.Properties.Entity);
        var solidOption = single.FillStyleOptions.Single(o => o.Kind == FillStyleOptionKind.Solid);
        single.SelectedFillStyleOption = solidOption;
        Assert.NotEqual(gradientA, rect1.FillStyleId);
        Assert.True(single.FillColorControlsEnabled);
    }

    [Fact]
    public void AvaloniaAndWpfViewsPreserveMultilineTextTunnelTerminalKeyAndTwoStateCheckBoxes()
    {
        var root = FindRepoRoot();

        foreach (var viewName in new[] { "TextPropertyView.axaml", "TransientTextPropertyView.axaml" })
        {
            var doc = XDocument.Load(Path.Combine(root, "Direct2dCad.Avalonia.UI", "Views", "Generated", viewName));
            var contentBox = doc.Descendants().Single(e =>
                e.Name.LocalName == "TextBox" &&
                ((string?)e.Attribute("Text"))?.Contains("TextContent", StringComparison.Ordinal) == true);
            Assert.Equal("True", (string?)contentBox.Attribute("AcceptsReturn"));
            Assert.Equal("64", (string?)contentBox.Attribute("MinHeight"));
        }

        var terminalAxaml = File.ReadAllText(Path.Combine(root, "Direct2dCad.Avalonia.UI", "Views", "Toolboxes", "TerminalView.axaml"));
        Assert.DoesNotContain("KeyDown=\"TerminalKey\"", terminalAxaml, StringComparison.Ordinal);
        var terminalCs = File.ReadAllText(Path.Combine(root, "Direct2dCad.Avalonia.UI", "Views", "Toolboxes", "TerminalView.axaml.cs"));
        Assert.Contains("Input.AddHandler(KeyDownEvent, TerminalKey, RoutingStrategies.Tunnel);", terminalCs, StringComparison.Ordinal);
        Assert.DoesNotContain("_ = clipboard.SetTextAsync(text);", terminalCs, StringComparison.Ordinal);
        Assert.Contains("AppCrashLog.Write", terminalCs, StringComparison.Ordinal);

        foreach (var relativePath in new[]
        {
            Path.Combine("Direct2dCad.wpf", "Views", "Toolboxes", "SelectionFilterToolboxView.xaml"),
            Path.Combine("Direct2dCad.Avalonia.UI", "Views", "Toolboxes", "FilterView.axaml"),
            Path.Combine("Direct2dCad.wpf", "Views", "Toolboxes", "EntityProperty", "MultiEntityPropertyView.xaml")
        })
        {
            var content = File.ReadAllText(Path.Combine(root, relativePath));
            Assert.DoesNotContain("IsThreeState=\"True\"", content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ActivatingLayoutDirectlyFromBlockEditPreservesModelSpaceViewport()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var document = vm.CadEditor.Document;
        var layoutId = document.CreateLayout("SheetA", 297, 210);
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var blockId = vm.CadEditor.CreateBlock([line.Id], "BlockA", CadPointD.Origin, LayerId.Default).CreatedBlockId!.Value;

        vm.CadEditor.Viewport.SetSize(800, 600);
        vm.CadEditor.Viewport.SetView(2.5, new CadPointD(123, 456));
        var savedModelCenter = vm.CadEditor.Viewport.ScreenToWorld(new CadPointD(400, 300));
        var savedModelZoom = vm.CadEditor.Viewport.Zoom;

        vm.EditBlockDefinition(blockId);
        Assert.True(vm.IsEditingBlock);
        vm.CadEditor.Viewport.SetView(9.0, new CadPointD(-999, -888));

        vm.ActivateLayout(layoutId);
        Assert.Equal(layoutId, vm.ActiveLayoutId);
        Assert.False(vm.IsEditingBlock);

        vm.ActivateModelSpace();
        var restoredCenter = vm.CadEditor.Viewport.ScreenToWorld(new CadPointD(400, 300));
        Assert.Equal(savedModelZoom, vm.CadEditor.Viewport.Zoom, 6);
        Assert.Equal(savedModelCenter.X, restoredCenter.X, 4);
        Assert.Equal(savedModelCenter.Y, restoredCenter.Y, 4);
    }

    [Fact]
    public void TogglingMirrorKeepSourceOffPrunesLockedTransformTargets()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var document = vm.CadEditor.Document;
        var unlockedLine = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var lockedLine = document.AddLine(new CadPointD(0, 10), new CadPointD(10, 10));
        vm.CadEditor.SetEntityLocked(lockedLine.Id, true);

        vm.CadEditor.Selection.Replace([unlockedLine.Id, lockedLine.Id]);
        vm.MirrorKeepSource = true;
        vm.SetToolMode(CadCanvasToolMode.Mirror);

        // With MirrorKeepSource=true, both unlocked and locked lines are accepted.
        Assert.Equal(2, vm.CadEditor.Selection.EntityIds.Count);

        // Turning MirrorKeepSource off must prune the locked target immediately.
        vm.MirrorKeepSource = false;
        Assert.Single(vm.CadEditor.Selection.EntityIds, unlockedLine.Id);
    }

    [Fact]
    public void EraseCommandReportsOnlyEditableDeletedCountAndClearLockedFeedback()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var document = vm.CadEditor.Document;
        var unlockedLine = document.AddLine(new CadPointD(0, 0), new CadPointD(10, 0));
        var lockedLine = document.AddLine(new CadPointD(0, 10), new CadPointD(10, 10));
        vm.CadEditor.SetEntityLocked(lockedLine.Id, true);

        var service = new CadCommandLineService();

        // Mixed selection: deletes 1 editable entity, reports 1 (not 2).
        vm.CadEditor.Selection.Replace([unlockedLine.Id, lockedLine.Id]);
        var mixedResult = service.Execute("ERASE", vm);
        Assert.True(mixedResult.Success);
        Assert.Equal(CadUiText.Format(LangKeys.L10nTerminalDeletedFormat, 1), mixedResult.Message);
        Assert.True(unlockedLine.IsErased);
        Assert.False(lockedLine.IsErased);

        // Locked-only selection: reports locked message (not "Nothing selected").
        vm.CadEditor.Selection.Replace([lockedLine.Id]);
        var lockedResult = service.Execute("ERASE", vm);
        Assert.False(lockedResult.Success);
        Assert.Equal(CadUiText.Get(LangKeys.L10nTerminalSelectionLocked), lockedResult.Message);
    }

    [Fact]
    public void ToolSelectorMatchesExportToPngAndExportAsPngWithoutHijackingInsertPng()
    {
        var schema = JsonDocument.Parse("{}").RootElement;
        AiToolDefinition[] tools =
        [
            new("export_png", "Export PNG", schema),
            new("insert_image_from_file", "Insert image", schema),
            new("get_document_summary", "Summary", schema)
        ];

        var exportTo = CadAgentToolSelector.Select("Please export to png", tools);
        Assert.Equal("export_png", exportTo[0].Name);

        var exportAs = CadAgentToolSelector.Select("export as png at 1200px", tools);
        Assert.Equal("export_png", exportAs[0].Name);

        var insertPng = CadAgentToolSelector.Select("insert png image from disk", tools);
        Assert.NotEqual("export_png", insertPng[0].Name);
        Assert.Contains(insertPng, t => t.Name == "insert_image_from_file");
    }

    [Fact]
    public void AnUnansweredUserTurnIsJoinedByTheNextOneWithItsTextStatedOnce()
    {
        var conversation = new AgentConversation();
        conversation.AddUser("First", [AiChatContentPart.TextPart("First"), AiChatContentPart.Image("data:image/png;base64,AAAA")]);
        conversation.AddUser("Second");

        var turn = Assert.Single(conversation.Messages);
        Assert.Equal("First\n\nSecond", turn.Content);
        Assert.Equal(
            [(AiChatContentPartType.Text, "First\n\nSecond"), (AiChatContentPartType.Image, null)],
            turn.ContentParts!.Select(part => (part.Type, part.Type == AiChatContentPartType.Text ? part.Text : null)));

        // Text only stays text only.
        var plain = new AgentConversation();
        plain.AddUser("One");
        plain.AddUser("Two");
        Assert.Null(Assert.Single(plain.Messages).ContentParts);
    }

    [Fact]
    public async Task CommandLineSupportsDupAliasNormalizedHelpAndRejectsUncScriptPath()
    {
        using var context = new CadToolboxTestContext();
        var service = new CadCommandLineService();
        var dupResult = service.Execute("DUP", context.Document);
        Assert.True(dupResult.Success);
        Assert.Equal(CadCanvasToolMode.Copy, context.Document.CadCanvasToolMode);

        // Verify point parser error messages localize in zh-CN.
        var previousUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("zh-CN");
            Assert.False(CadCommandLinePointParser.TryParse("@10,20", null, out _, out var relativeError));
            Assert.Contains("相对坐标", relativeError, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousUi;
        }

        // Verify CommandLineToolboxViewModel rejects UNC script paths via CadToolPathPolicy and handles _HELP.
        var stubTools = new StubToolCommandLineService();
        using var terminal = new CommandLineToolboxViewModel(
            context.Platform,
            context.Platform,
            service,
            stubTools,
            context.GetService<IAsyncSubscriber<CadCommandActivityMessage>>(),
            context.GetService<IAsyncSubscriber<CadInteractionActivityMessage>>());
        terminal.Attach(context.Document);

        terminal.CommandText = @"SCRIPT ""\\server\share\evil.scr""";
        await terminal.ExecuteCommandCommand.ExecuteAsync(null);
        // In the UI language, not the path policy's English text for tools.
        Assert.Contains(CadUiText.Get(LangKeys.L10nTerminalScriptLocalPathOnly), terminal.LatestOutputText, StringComparison.Ordinal);

        terminal.CommandText = @"SCRIPT ""relativeun.scr""";
        await terminal.ExecuteCommandCommand.ExecuteAsync(null);
        Assert.Contains(CadUiText.Get(LangKeys.L10nTerminalScriptUsage), terminal.LatestOutputText, StringComparison.Ordinal);

        terminal.CommandText = "_HELP";
        await terminal.ExecuteCommandCommand.ExecuteAsync(null);
        Assert.Contains("CADHELP-OK", terminal.LatestOutputText, StringComparison.Ordinal);
    }

    private sealed class StubToolCommandLineService : ICadToolCommandLineService
    {
        public Task<CadToolCommandLineExecution?> TryExecuteAsync(string commandLine, CancellationToken cancellationToken = default) =>
            Task.FromResult(commandLine == "CADHELP"
                ? new CadToolCommandLineExecution(true, "CADHELP-OK")
                : (CadToolCommandLineExecution?)null);

        public IReadOnlyList<string> Complete(string commandPrefix, int maximumCount = 12) => [];
        public string? GetInputHint(string commandText) => null;
        public bool HasShortcut(string normalizedName) => false;
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Direct2dCad.slnx")))
                return dir.FullName;
        }
        throw new InvalidOperationException("Repository root not found.");
    }
}
