using System.Reflection;
using Direct2dCad.Agent;
using Direct2dCad.Agent.Codex;
using Direct2dCad.AI.Contracts;
using Direct2dCad.CommandLine;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Interactions;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.ViewModels.Toolboxes;
using Direct2dCad.ViewModels.Tools;
using MessagePipe;
using Microsoft.Extensions.DependencyInjection;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>Results that appear away from the focused control are spoken through the announcer.</summary>
public sealed class AccessibilityAnnouncementReviewTests
{
    [Fact]
    public void RejectedStepInputIsAnnouncedAssertively()
    {
        var announcer = new RecordingAnnouncer();
        var services = new ServiceCollection();
        services.AddMessagePipe();
        services.AddSingleton<Direct2dCad.Rendering.ICadRenderSessionFactory, TestRenderSessionFactory>();
        var platform = new CadTestPlatform();
        services.AddSingleton<IImageImportService>(platform);
        services.AddSingleton<IClipboardTextService>(platform);
        services.AddSingleton<IOleHostService>(platform);
        services.AddSingleton<ISnackbarService>(platform);
        services.AddSingleton<IAccessibilityAnnouncer>(announcer);
        using var provider = services.BuildServiceProvider();
        using var vm = ActivatorUtilities.CreateInstance<CadDocumentViewModel>(provider, new CadClipboardStore());
        vm.SetToolMode(CadCanvasToolMode.EllipseAxisEnd);
        foreach (var point in new[] { "0,0", "20,0" }) { vm.StepInput = point; vm.SubmitStepInputCommand.Execute(null); }
        Assert.Empty(announcer.Messages);

        vm.StepInput = "10,0";
        vm.SubmitStepInputCommand.Execute(null);

        Assert.NotEmpty(vm.StepInputError);
        Assert.Equal((vm.StepInputError, AccessibilityAnnouncementPriority.Assertive), Assert.Single(announcer.Messages));
    }

    [Fact]
    public async Task CommandLineResultsAreAnnouncedAndErrorsInterrupt()
    {
        var announcer = new RecordingAnnouncer();
        using var context = new CadToolboxTestContext();
        using var view = new CommandLineToolboxViewModel(context.Platform, context.Platform, new CadCommandLineService(),
            new NoTools(), context.GetService<IAsyncSubscriber<CadCommandActivityMessage>>(),
            context.GetService<IAsyncSubscriber<CadInteractionActivityMessage>>(), accessibilityAnnouncer: announcer);
        view.Attach(context.Document);

        view.CommandText = "HELP LINE";
        await view.ExecuteCommandCommand.ExecuteAsync(null);
        Assert.Contains((view.LatestOutputText, AccessibilityAnnouncementPriority.Polite), announcer.Messages);

        view.CommandText = "HELP missing";
        await view.ExecuteCommandCommand.ExecuteAsync(null);
        Assert.Equal((view.LatestOutputText, AccessibilityAnnouncementPriority.Assertive), announcer.Messages[^1]);
    }

    [Fact]
    public async Task OnlyTheCompletedAiReplyIsAnnouncedNotItsStreamedParts()
    {
        var announcer = new RecordingAnnouncer();
        var runner = Fake<IAgentRunner>("FakeAgentRunner");
        runner.GetType().GetProperty("Events")!.SetValue(runner, new List<AgentRunEvent>
        {
            new(AgentRunEventKind.AssistantDelta, "Hel"),
            new(AgentRunEventKind.AssistantDelta, "lo"),
            new(AgentRunEventKind.AssistantMessage, "Hello world")
        });
        var platform = new CadTestPlatform();
        using var viewModel = new AiAssistantToolboxViewModel(platform, platform, Fake<IAiChatClient>("FakeAiChatClient"), runner,
            Fake<ICodexAgentClient>("FakeCodexAgentClient"), Fake<IAiAssistantSettingsStore>("FakeSettingsStore"),
            Fake<IDialogService>("FakeDialogService"), Fake<ICadToolWorkspace>("FakeToolWorkspace"), platform,
            Fake<IAiFileImportService>("FakeAiFileImportService"), Fake<IFileDialogService>("FakeFileDialogService"),
            accessibilityAnnouncer: announcer)
        {
            Provider = AiAssistantProvider.LmStudio,
            SelectedModel = "local-model",
            UserInput = "inspect"
        };

        await viewModel.SendCommand.ExecuteAsync(null);

        var expected = string.Format(CadUiText.Get(LangKeys.A11yAiReplyFormat), "Hello world");
        Assert.Equal((expected, AccessibilityAnnouncementPriority.Polite), Assert.Single(announcer.Messages));
    }

    [Fact]
    public async Task AiRequestFailuresAreAnnouncedAssertively()
    {
        var announcer = new RecordingAnnouncer();
        var runner = new FailingAgentRunner(new HttpRequestException("connection refused"));
        var platform = new CadTestPlatform();
        using var viewModel = new AiAssistantToolboxViewModel(platform, platform, Fake<IAiChatClient>("FakeAiChatClient"), runner,
            Fake<ICodexAgentClient>("FakeCodexAgentClient"), Fake<IAiAssistantSettingsStore>("FakeSettingsStore"),
            Fake<IDialogService>("FakeDialogService"), Fake<ICadToolWorkspace>("FakeToolWorkspace"), platform,
            Fake<IAiFileImportService>("FakeAiFileImportService"), Fake<IFileDialogService>("FakeFileDialogService"),
            accessibilityAnnouncer: announcer)
        {
            Provider = AiAssistantProvider.LmStudio,
            SelectedModel = "local-model",
            UserInput = "inspect"
        };

        await viewModel.SendCommand.ExecuteAsync(null);

        var (message, priority) = Assert.Single(announcer.Messages);
        Assert.Equal(AccessibilityAnnouncementPriority.Assertive, priority);
        Assert.False(string.IsNullOrWhiteSpace(message));
        // Repeated Dispose does not throw ObjectDisposedException.
        viewModel.Dispose();
        viewModel.Dispose();
    }

    private sealed class FailingAgentRunner(Exception failure) : IAgentRunner
    {
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, Func<AgentRunEvent, ValueTask>? reportEvent = null,
            CancellationToken cancellationToken = default) => Task.FromException<AgentRunResult>(failure);
    }

    // The AI view model tests already provide complete fakes for its many services.
    private static T Fake<T>(string name)
    {
        var constructor = typeof(AiAssistantToolboxViewModelTests).GetNestedType(name, BindingFlags.NonPublic)!
            .GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Single();
        return (T)constructor.Invoke(constructor.GetParameters().Select(parameter => parameter.DefaultValue).ToArray());
    }

    private sealed class RecordingAnnouncer : IAccessibilityAnnouncer
    {
        public List<(string Message, AccessibilityAnnouncementPriority Priority)> Messages { get; } = [];
        public void Announce(string message, AccessibilityAnnouncementPriority priority = AccessibilityAnnouncementPriority.Polite) =>
            Messages.Add((message, priority));
    }

    private sealed class NoTools : ICadToolCommandLineService
    {
        public Task<CadToolCommandLineExecution?> TryExecuteAsync(string commandLine, CancellationToken cancellationToken = default) =>
            Task.FromResult<CadToolCommandLineExecution?>(null);
        public IReadOnlyList<string> Complete(string commandText, int maximumCount = 12) => [];
    }
}
