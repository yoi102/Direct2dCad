using System.Net;
using System.Net.Sockets;
using Direct2dCad.Agent;
using Direct2dCad.Agent.Codex;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Lang.Strings;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Toolboxes;
using Direct2dCad.ViewModels.Tools;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>The AI panel without a working model: an inline setup prompt, an honest Codex status, readable failures.</summary>
public sealed class AiAssistantSetupReviewTests
{
    [Fact]
    public void WithoutAModelThePanelOffersToConfigure()
    {
        using var viewModel = Create(new AiAssistantSettings { Provider = AiAssistantProvider.LmStudio, Model = "" });

        Assert.True(viewModel.NeedsSetup);
        Assert.Equal(Strings.StartAiSetupLmStudio, viewModel.SetupMessage);
        Assert.Equal(Strings.AiDisconnected, viewModel.ConnectionStatus);
        Assert.True(viewModel.OpenSettingsCommand.CanExecute(null));
        viewModel.UserInput = "hello";
        Assert.False(viewModel.SendCommand.CanExecute(null));
    }

    [Fact]
    public void WithAModelNoSetupIsShown()
    {
        using var viewModel = Create(new AiAssistantSettings { Provider = AiAssistantProvider.LmStudio, Model = "qwen" });

        Assert.False(viewModel.NeedsSetup);
        Assert.Equal(string.Format(Strings.AiReadyModelFormat, "qwen"), viewModel.ConnectionStatus);
    }

    [Fact]
    public async Task CodexIsCheckingUntilItAnswersOnceThePanelIsShown()
    {
        var codex = new ScriptedCodex();
        using var viewModel = Create(new AiAssistantSettings { Provider = AiAssistantProvider.Codex, CodexModel = "gpt-test" }, codex: codex);

        Assert.Equal(Strings.StartAiChecking, viewModel.ConnectionStatus);
        Assert.Equal(0, codex.ModelRequests); // Nothing is started while the panel is hidden.

        viewModel.IsOpen = true;
        Assert.Equal(Strings.StartAiChecking, viewModel.ConnectionStatus);
        codex.Answer.SetResult(["gpt-test"]);
        await viewModel.CodexCheck;

        Assert.Equal(1, codex.ModelRequests);
        Assert.Equal(string.Format(Strings.AiReadyModelFormat, "gpt-test"), viewModel.ConnectionStatus);
        Assert.False(viewModel.NeedsSetup);
    }

    [Fact]
    public async Task AMissingCodexCliIsReportedWithASetupAction()
    {
        var codex = new ScriptedCodex();
        codex.Answer.SetException(new FileNotFoundException("Codex executable 'codex' was not found. Install Codex CLI or set its executable path."));
        using var viewModel = Create(new AiAssistantSettings { Provider = AiAssistantProvider.Codex, CodexExecutablePath = "codex" }, codex: codex);

        viewModel.IsOpen = true;
        await viewModel.CodexCheck;

        Assert.Equal(Strings.StartAiCodexUnavailable, viewModel.ConnectionStatus);
        Assert.True(viewModel.NeedsSetup);
        Assert.Equal(string.Format(Strings.StartAiCodexNotFoundFormat, "codex"), viewModel.SetupMessage);
    }

    [Fact]
    public async Task OtherCodexStartFailuresKeepTheirReason()
    {
        var codex = new ScriptedCodex();
        codex.Answer.SetException(new InvalidOperationException("Not signed in."));
        using var viewModel = Create(new AiAssistantSettings { Provider = AiAssistantProvider.Codex }, codex: codex);

        viewModel.IsOpen = true;
        await viewModel.CodexCheck;

        Assert.Equal(string.Format(Strings.StartAiSetupCodexFormat, "Not signed in."), viewModel.SetupMessage);
    }

    [Fact]
    public void ARefusedConnectionAsksToStartTheLocalServer()
    {
        var refused = new HttpRequestException(HttpRequestError.ConnectionError, "No connection could be made because the target machine actively refused it. (localhost:1234)",
            new SocketException((int)SocketError.ConnectionRefused));

        var text = AiAssistantToolboxViewModel.DescribeFailure(refused, AiAssistantProvider.LmStudio, "http://localhost:1234/v1", null);

        Assert.Equal(string.Format(Strings.StartAiLmStudioUnreachableFormat, "http://localhost:1234/v1"), text.Message);
        Assert.Null(text.Details);
    }

    [Fact]
    public void AnUnknownHostAsksToStartTheLocalServer()
    {
        var unknown = new HttpRequestException("No such host is known.", new SocketException((int)SocketError.HostNotFound));

        var text = AiAssistantToolboxViewModel.DescribeFailure(unknown, AiAssistantProvider.LmStudio, "http://studio.invalid:1234/v1", null);

        Assert.Equal(string.Format(Strings.StartAiLmStudioUnreachableFormat, "http://studio.invalid:1234/v1"), text.Message);
    }

    [Fact]
    public void AServerErrorKeepsItsTextAsDetails()
    {
        var error = new AiServiceException("LM Studio returned 400 (Bad Request).", HttpStatusCode.BadRequest, "Bad Request",
            new string('x', 2000));

        var text = AiAssistantToolboxViewModel.DescribeFailure(error, AiAssistantProvider.LmStudio, null, null);

        Assert.Equal(string.Format(Strings.StartAiServerErrorFormat, "400 Bad Request"), text.Message);
        Assert.Equal(AiServiceException.MaximumServerResponseLength, text.Details!.Length);
    }

    [Fact]
    public void OtherFailuresKeepTheirMessage()
    {
        var text = AiAssistantToolboxViewModel.DescribeFailure(new InvalidOperationException("boom"), AiAssistantProvider.LmStudio, null, null);
        Assert.Equal(new AiFailureText("boom"), text);
    }

    [Fact]
    public async Task AFailedRequestShowsTheMappedMessageWithDetails()
    {
        var runner = new FailingRunner(new AiServiceException("LM Studio returned 500 (Internal Server Error).",
            HttpStatusCode.InternalServerError, "Internal Server Error", "model crashed: out of memory"));
        using var viewModel = Create(new AiAssistantSettings { Provider = AiAssistantProvider.LmStudio, Model = "qwen" }, runner: runner);
        viewModel.UserInput = "draw";

        await viewModel.SendCommand.ExecuteAsync(null);

        var error = Assert.Single(viewModel.Messages, message => message.Kind == AiChatItemKind.Error);
        Assert.Equal(string.Format(Strings.StartAiServerErrorFormat, "500 Internal Server Error"), error.Content);
        Assert.True(error.HasDetails);
        Assert.Equal("model crashed: out of memory", error.Details);
    }

    [Fact]
    public async Task ARunThatReachesCodexClearsAFailedCheck()
    {
        var codex = new ScriptedCodex();
        codex.Answer.SetException(new InvalidOperationException("Transient."));
        using var viewModel = Create(new AiAssistantSettings { Provider = AiAssistantProvider.Codex, CodexModel = "gpt-test" }, codex: codex);
        viewModel.IsOpen = true;
        await viewModel.CodexCheck;
        Assert.True(viewModel.NeedsSetup);

        viewModel.UserInput = "hello";
        await viewModel.SendCommand.ExecuteAsync(null);

        Assert.False(viewModel.NeedsSetup);
        Assert.Equal(string.Format(Strings.AiReadyModelFormat, "gpt-test"), viewModel.ConnectionStatus);
    }

    private static AiAssistantToolboxViewModel Create(AiAssistantSettings settings, ScriptedCodex? codex = null, IAgentRunner? runner = null)
    {
        var platform = new CadTestPlatform();
        return new AiAssistantToolboxViewModel(platform, platform, new UnusedChatClient(), runner ?? new FailingRunner(null),
            codex ?? new ScriptedCodex(), new FixedSettingsStore(settings), new RecordingDialogService(), new NoDocuments(),
            platform, new NoFiles(), new RecordingFileDialogs());
    }

    private sealed class ScriptedCodex : ICodexAgentClient
    {
        public TaskCompletionSource<IReadOnlyList<string>> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ModelRequests { get; private set; }

        public Task<IReadOnlyList<string>> GetModelsAsync(CodexAgentOptions options, CancellationToken cancellationToken = default)
        {
            ModelRequests++;
            return Answer.Task;
        }

        public Task<CodexAgentRunResult> RunAsync(CodexAgentRunRequest request, Func<AgentRunEvent, ValueTask>? reportEvent = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new CodexAgentRunResult(request.Options.Model, false));

        public Task ResetConversationAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FailingRunner(Exception? failure) : IAgentRunner
    {
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, Func<AgentRunEvent, ValueTask>? reportEvent = null,
            CancellationToken cancellationToken = default) =>
            failure is null ? Task.FromResult(new AgentRunResult(request.Model, 8192, false)) : Task.FromException<AgentRunResult>(failure);
    }

    private sealed class UnusedChatClient : IAiChatClient
    {
        public Task<IReadOnlyList<string>> GetModelsAsync(string endpoint, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task<AiChatCompletion> CompleteAsync(AiChatRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FixedSettingsStore(AiAssistantSettings settings) : IAiAssistantSettingsStore
    {
        public AiAssistantSettings Load() => settings;
        public void Save(AiAssistantSettings value) { }
    }

    private sealed class NoFiles : IAiFileImportService
    {
        public AiFileImportData Load(string filePath) => throw new NotSupportedException();
        public IReadOnlyList<AiFileImportData> LoadFilesFromClipboard() => [];
    }

    private sealed class NoDocuments : ICadToolWorkspace
    {
        public IReadOnlyList<CadToolWorkspaceDocument> GetDocuments() => [];
        public CadToolWorkspaceDocument? GetActiveDocument() => null;
        public CadToolWorkspaceDocument GetRequiredDocument(string documentId) => throw new NotSupportedException();
        public CadToolWorkspaceDocument CreateDocument(string? name) => throw new NotSupportedException();
        public Task<CadToolWorkspaceDocument> OpenDocumentAsync(string filePath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public bool ActivateDocument(string documentId) => false;
        public bool RenameDocument(string documentId, string name) => false;
        public Task<bool> SaveDocumentAsync(string documentId, string? filePath, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<bool> CloseDocumentAsync(string documentId) => Task.FromResult(false);
    }
}
