using System.Globalization;
using Direct2dCad.Agent;
using Direct2dCad.CommandLine;
using Direct2dCad.ViewModels.Agents;
using Direct2dCad.ViewModels.Toolboxes;
using Direct2dCad.ViewModels.Tools;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Input;
using MessagePipe;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// The terminal shows each interaction step the document publishes. The MVIEW steps, block editing and zoom to
/// selection published English text although their commands are localized.
/// </summary>
public sealed class TerminalPromptLocalizationTests
{
    [Fact]
    public void MviewBlockEditingAndZoomSelectionStepsFollowTheUiLanguage()
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            using var context = new CadToolboxTestContext();
            var vm = context.Document;
            vm.SetViewportSize(800, 600);
            var steps = new List<string>();
            using var subscription = context.GetService<IAsyncSubscriber<CadInteractionActivityMessage>>()
                .Subscribe((message, _) => { steps.Add(message.Name); return ValueTask.CompletedTask; });

            vm.ActivateLayout(vm.CadEditor.Document.Layouts.Values.First().Id);
            var service = new CadCommandLineService();
            Assert.True(service.Execute("MVIEW", vm).Success);
            Assert.False(service.Execute("-100000,-100000", vm).Success);
            Assert.Equal("视口角点必须位于纸张范围内。", vm.StepInputError);
            foreach (var command in new[] { "10,10", "@0.1,0.1", "DONE" })
                Assert.True(service.Execute(command, vm).Success, command);

            vm.ActivateModelSpace();
            var block = vm.CadEditor.Document.CreateBlockDefinition("Frame", default);
            vm.EditBlockDefinition(block);
            vm.ExitBlockEditing();
            var line = vm.CadEditor.AddLine(default, new(10, 10));
            vm.SelectEntities([line]);
            vm.HandleShortcut(CadShortcutAction.ZoomSelection, isRepeat: false);

            foreach (var expected in new[]
                     {
                         "MVIEW：指定第一个角点", "MVIEW：指定对角点", "MVIEW：用滚轮和右键拖动调整视图；单击完成", "MVIEW 已完成",
                         "编辑块: Frame", "退出块编辑", "缩放到选择集"
                     })
                Assert.Contains(expected, steps);
            Assert.DoesNotContain(steps, step => step.StartsWith("MVIEW:", StringComparison.Ordinal) || step.StartsWith("Edit block", StringComparison.Ordinal) ||
                step is "MVIEW complete" or "Exit block editor" or "Zoom to selection");
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Fact]
    public async Task InteractionStepsAndTheTerminalLogFollowTheUiLanguage()
    {
        // Copy, paste, the tool mode, step errors and the log's own tags ("[Interaction]", "[Document]", "Execute",
        // "(no changes)", the AI outcome) were English whatever the language.
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            using var bus = new CadToolboxTestContext();
            using var workspace = new ToolExecutionWorkspace();
            var other = workspace.CreateDocument("Other");
            using var terminal = new CommandLineToolboxViewModel(bus.Platform, bus.Platform, new CadCommandLineService(),
                new CadToolCommandLineService(workspace), bus.GetService<IAsyncSubscriber<CadCommandActivityMessage>>(),
                bus.GetService<IAsyncSubscriber<CadInteractionActivityMessage>>(), bus.GetService<IAsyncSubscriber<CadToolActivityMessage>>());
            terminal.Attach(bus.Document);
            terminal.FlushPendingEntries();
            var agent = new CadAgentToolset(workspace, activityPublisher: bus.GetService<IAsyncPublisher<CadToolActivityMessage>>());
            await agent.ExecuteAsync(new("query", "get_document_summary", "{}"), default);

            var vm = bus.Document;
            vm.SetViewportSize(800, 600);
            var line = vm.CadEditor.AddLine(default, new(10, 10));
            vm.SelectEntities([line]);
            vm.CopySelection();
            vm.BeginPastePreview();
            var service = new CadCommandLineService();
            Assert.True(service.Execute("ESC", vm).Success);
            Assert.False(service.Execute("10,10", vm).Success);
            Assert.Equal("请先开始绘图命令或粘贴预览，再输入点。", vm.StepInputError);
            Assert.True(service.Execute("LINE", vm).Success);
            await bus.GetService<IAsyncPublisher<CadCommandActivityMessage>>().PublishAsync(new(other.GetViewModel(), "Other",
                new("Move Entities", Direct2dCad.Editor.Commands.CadCommandActivityKind.Undo,
                    Direct2dCad.Editor.Commands.CadCommandActivityScope.Document, 1, false)));
            terminal.FlushPendingEntries();

            var texts = terminal.Entries.Select(entry => entry.Text).ToList();
            foreach (var expected in new[]
                     {
                         "] 复制选择集（1 个实体）", "] 开始粘贴预览", "] 取消当前操作", "] 工具模式：", "[交互] [",
                         "[图纸] [Other] 撤销: Move Entities （无更改）", "get_document_summary 完成"
                     })
                Assert.Contains(texts, text => text.Contains(expected, StringComparison.Ordinal));
            Assert.DoesNotContain(texts, text => text.Contains("[Interaction]", StringComparison.Ordinal) ||
                text.Contains("Copy selection", StringComparison.Ordinal) || text.Contains("Tool mode", StringComparison.Ordinal));
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }
}
