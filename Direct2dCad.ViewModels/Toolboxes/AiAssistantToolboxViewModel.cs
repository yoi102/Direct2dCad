using System.Collections.ObjectModel;
using AvalonDock.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Direct2dCad.Agent;
using Direct2dCad.Agent.Codex;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Lang.Strings;
using Direct2dCad.ViewModels.Agents;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using MessagePipe;

namespace Direct2dCad.ViewModels.Toolboxes;

public partial class AiAssistantToolboxViewModel : CadToolboxViewModelBase, IDisposable
{
    private readonly IAiChatClient _chatClient;
    private readonly IAgentRunner _agentRunner;
    private readonly ICodexAgentClient _codexAgentClient;
    private readonly IAiAssistantSettingsStore _settingsStore;
    private readonly IDialogService _dialogService;
    private readonly ICadToolWorkspace _workspace;
    private readonly IImageImportService _imageImportService;
    private readonly IAiFileImportService _fileImportService;
    private readonly IFileDialogService _fileDialogService;
    private readonly IAsyncPublisher<CadToolActivityMessage>? _toolActivityPublisher;
    private readonly IAccessibilityAnnouncer _accessibilityAnnouncer;
    private readonly AgentConversation _conversation = new();
    // Tool calls run one at a time on both paths; the gate keeps a second prompt from replacing the
    // first should that ever change.
    private readonly SemaphoreSlim _approvalGate = new(1, 1);
    private CancellationTokenSource? _requestCancellation;
    private CadDocumentViewModel? _documentViewModel;
    private readonly System.Text.StringBuilder _streamingText = new();
    private AiChatItemViewModel? _streamingMessage;

    public AiAssistantToolboxViewModel(
        IToolboxLayoutSettingsStore toolboxLayoutSettingsStore,
        IToolboxIconProvider toolboxIconProvider,
        IAiChatClient chatClient,
        IAgentRunner agentRunner,
        ICodexAgentClient codexAgentClient,
        IAiAssistantSettingsStore settingsStore,
        IDialogService dialogService,
        ICadToolWorkspace workspace,
        IImageImportService imageImportService,
        IAiFileImportService fileImportService,
        IFileDialogService fileDialogService,
        IAsyncPublisher<CadToolActivityMessage>? toolActivityPublisher = null,
        IAccessibilityAnnouncer? accessibilityAnnouncer = null)
        : base(toolboxLayoutSettingsStore, "toolbox.ai-assistant", DockZone.RightBottom, isOpenByDefault: false)
    {
        _accessibilityAnnouncer = accessibilityAnnouncer ?? NullAccessibilityAnnouncer.Instance;
        _chatClient = chatClient;
        _agentRunner = agentRunner;
        _codexAgentClient = codexAgentClient;
        _settingsStore = settingsStore;
        _dialogService = dialogService;
        _workspace = workspace;
        _imageImportService = imageImportService;
        _fileImportService = fileImportService;
        _fileDialogService = fileDialogService;
        _toolActivityPublisher = toolActivityPublisher;
        TitleKey = Direct2dCad.Lang.LangKeys.AiAssistant;
        Icon = toolboxIconProvider.Assistant;
        Shortcut = "Ctrl+Shift+A";
        CanClose = false;

        ApplySettings(settingsStore.Load());
        PropertyChanged += OnSetupPropertyChanged;
        UpdateConfiguredStatus();
        Messages.Add(new AiChatItemViewModel(
            AiChatItemKind.System,
            Resource("AiAssistantWelcome", "Configure LM Studio or Codex, then ask me to inspect or edit documents in the workspace.")));
    }

    public ObservableCollection<AiChatItemViewModel> Messages { get; } = [];
    public ObservableCollection<AiImageAttachmentViewModel> Attachments { get; } = [];
    public ObservableCollection<AiImageAttachmentViewModel> ImageAttachments => Attachments;
    public ObservableCollection<string> LmStudioModels { get; } = [];
    public ObservableCollection<string> CodexModels { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string UserInput { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial AiAssistantProvider Provider { get; set; }

    [ObservableProperty]
    public partial string Endpoint { get; set; } = AiAssistantSettings.DefaultEndpoint;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string? SelectedModel { get; set; }

    [ObservableProperty]
    public partial double Temperature { get; set; } = 0.2;

    [ObservableProperty]
    public partial bool EnableCadTools { get; set; } = true;

    [ObservableProperty]
    public partial int ContextWindowTokens { get; set; } = AiAssistantSettings.DefaultContextWindowTokens;

    [ObservableProperty]
    public partial string CodexExecutablePath { get; set; } = "codex";

    [ObservableProperty]
    public partial string? SelectedCodexModel { get; set; }

    [ObservableProperty]
    public partial string CodexReasoningEffort { get; set; } = "medium";

    [ObservableProperty]
    public partial string CodexServiceTier { get; set; } =
        AiAssistantSettings.DefaultCodexServiceTier;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenSettingsCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddFileFromFileCommand))]
    [NotifyCanExecuteChangedFor(nameof(PasteFileCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveImageCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearConversationCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string ConnectionStatus { get; private set; } = Resource("AiDisconnected", "Not connected");

    // A tool call that cannot be undone, waiting for the user in the panel.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingToolApproval))]
    [NotifyCanExecuteChangedFor(nameof(ApproveToolCallCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeclineToolCallCommand))]
    public partial AiToolApprovalViewModel? PendingToolApproval { get; private set; }

    public bool HasPendingToolApproval => PendingToolApproval is not null;

    public bool HasDocument => _documentViewModel is not null;

    private AiChatItemViewModel? _lastActiveDocumentNotice;

    public void Attach(CadDocumentViewModel? documentViewModel)
    {
        if (ReferenceEquals(_documentViewModel, documentViewModel))
            return;

        _documentViewModel = documentViewModel;
        OnPropertyChanged(nameof(HasDocument));
        if (documentViewModel is not null)
        {
            var notice = new AiChatItemViewModel(
                AiChatItemKind.System,
                string.Format(Resource("AiActiveDocumentFormat", "Active document: {0}"), documentViewModel.CadEditor.Document.Name));
            if (Messages.Count > 0 && ReferenceEquals(Messages[^1], _lastActiveDocumentNotice))
                Messages[^1] = notice;
            else
                Messages.Add(notice);
            _lastActiveDocumentNotice = notice;
        }
    }

    [RelayCommand(CanExecute = nameof(CanOpenSettings))]
    private async Task OpenSettingsAsync()
    {
        if (IsBusy)
            return;
        IsBusy = true;
        var applied = false;
        string? resetError = null;
        try
        {
            var result = await _dialogService.ShowAiAssistantSettingsDialogAsync(
                new AiAssistantSettingsDialogRequest(
                    CreateSettings(),
                    LmStudioModels.ToArray(),
                    CodexModels.ToArray(),
                    LoadModelsAsync),
                ViewServiceIdentifiers.RootDialogHost);
            if (result is null)
                return;

            ApplySettings(result.Settings);
            ReplaceModels(LmStudioModels, result.LmStudioModels);
            ReplaceModels(CodexModels, result.CodexModels);
            SaveSettings();
            resetError = await ResetCodexConversationAsync();
            _conversation.Clear();
            applied = true;
        }
        finally
        {
            IsBusy = false;
        }

        if (applied)
        {
            UpdateConfiguredStatus();
            if (resetError is not null)
                AddError(resetError);
        }
    }

    // The local conversation is cleared whatever happens here; a failed Codex reset only means the
    // app-server thread could not be released cleanly, and the next turn starts a new one anyway.
    private async Task<string?> ResetCodexConversationAsync()
    {
        try
        {
            await _codexAgentClient.ResetConversationAsync();
            return null;
        }
        catch (Exception exception)
        {
            return exception.Message;
        }
    }

    private bool CanOpenSettings() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanManageImages))]
    private void AddFileFromFile()
    {
        AttachFile(_fileDialogService.OpenFile());
    }

    public void AttachFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        try
        {
            AddAttachment(_fileImportService.Load(filePath));
        }
        catch (Exception exception)
        {
            AddError(exception.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageImages))]
    private void PasteFile()
    {
        try
        {
            var files = _fileImportService.LoadFilesFromClipboard();
            if (files.Count > 0)
            {
                foreach (var file in files)
                    AddAttachment(file);
                return;
            }

            var image = _imageImportService.LoadFromClipboard();
            if (image is null)
            {
                AddError(Resource("AiClipboardNoImage", "The clipboard does not contain an image."));
                return;
            }

            AddAttachment(new AiFileImportData(
                image.SourceName,
                image.ContentType,
                DataUrl: _imageImportService.CreatePngDataUrl(image)));
        }
        catch (Exception exception)
        {
            AddError(exception.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageImages))]
    private void RemoveImage(AiImageAttachmentViewModel? attachment)
    {
        if (attachment is not null)
            ImageAttachments.Remove(attachment);
        SendCommand.NotifyCanExecuteChanged();
    }

    private bool CanManageImages() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        var prompt = UserInput.Trim();
        var attachments = Attachments.ToArray();
        if (prompt.Length == 0 && attachments.Length == 0 ||
            (Provider == AiAssistantProvider.LmStudio && string.IsNullOrWhiteSpace(SelectedModel)))
            return;

        var requestPrompt = prompt.Length > 0
            ? prompt
            : Resource("AiImagePrompt", "Please analyze the attached files.");
        var contentParts = new List<AiChatContentPart>
        {
            AiChatContentPart.TextPart(requestPrompt)
        };
        contentParts.AddRange(attachments.Select(CreateContentPart));

        UserInput = string.Empty;
        Attachments.Clear();
        SendCommand.NotifyCanExecuteChanged();
        Messages.Add(new AiChatItemViewModel(AiChatItemKind.User, requestPrompt, attachments));
        var toolset = new CadAgentToolset(_workspace, _imageImportService, _toolActivityPublisher);

        BeginRequest();
        var cancellationToken = _requestCancellation!.Token;
        try
        {
            ConnectionStatus = Resource("AiGenerating", "Generating...");
            if (Provider == AiAssistantProvider.Codex)
                await RunCodexAsync(requestPrompt, contentParts, toolset, cancellationToken);
            else
                await RunLmStudioAsync(requestPrompt, contentParts, toolset, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Only the Stop command is a cancel. An HTTP timeout or a document closed under a tool
            // also arrives as OperationCanceledException and is reported below as the failure it is.
            ConnectionStatus = Resource("AiCancelled", "Cancelled");
            Messages.Add(new AiChatItemViewModel(AiChatItemKind.System, ConnectionStatus));
        }
        catch (Exception exception)
        {
            ConnectionStatus = Resource("AiRequestFailed", "Request failed");
            AddFailure(exception);
        }
        finally
        {
            EndRequest();
        }
    }

    private async Task RunLmStudioAsync(
        string prompt,
        IReadOnlyList<AiChatContentPart> contentParts,
        CadAgentToolset toolset,
        CancellationToken cancellationToken)
    {
        var expectedCount = _conversation.Messages.Count + 1;
        _conversation.AddUser(prompt, contentParts);
        AgentRunResult result;
        try
        {
            result = await _agentRunner.RunAsync(
                new AgentRunRequest(
                    Endpoint,
                    SelectedModel!,
                    toolset.CreateSystemPrompt(),
                    prompt,
                    _conversation,
                    ContextWindowTokens,
                    Temperature,
                    EnableCadTools ? toolset : null,
                    ApproveToolCall: ApproveToolCallAsync),
                ReportAgentEventAsync,
                cancellationToken);
        }
        catch
        {
            _conversation.RemoveTrailingUserMessage(expectedCount);
            throw;
        }

        ContextWindowTokens = result.ContextWindowTokens;
        SaveSettings();
        CompleteRun(result.ResponseWasEmpty, result.Model ?? SelectedModel);
    }

    private async Task RunCodexAsync(
        string prompt,
        IReadOnlyList<AiChatContentPart> contentParts,
        CadAgentToolset toolset,
        CancellationToken cancellationToken)
    {
        var result = await _codexAgentClient.RunAsync(
            new CodexAgentRunRequest(
                prompt,
                toolset.CreateSystemPrompt(),
                CreateCodexOptions(CreateSettings()),
                EnableCadTools ? toolset : null,
                contentParts,
                ApproveToolCallAsync),
            ReportAgentEventAsync,
            cancellationToken);
        CompleteRun(
            result.ResponseWasEmpty,
            result.Model ?? SelectedCodexModel ?? "Codex");
    }

    private void CompleteRun(bool responseWasEmpty, string? model)
    {
        if (responseWasEmpty)
            AddError(Resource("AiEmptyResponse", "The model returned an empty response."));
        if (Provider == AiAssistantProvider.Codex)
            MarkCodexVerified();
        ConnectionStatus = string.Format(
            Resource("AiReadyModelFormat", "Ready: {0}"),
            model);
    }

    private bool CanSend() =>
        !IsBusy &&
        (!string.IsNullOrWhiteSpace(UserInput) || Attachments.Count > 0) &&
        (Provider == AiAssistantProvider.Codex || !string.IsNullOrWhiteSpace(SelectedModel));

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        try { _requestCancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private bool CanStop() => IsBusy;

    [RelayCommand(CanExecute = nameof(HasPendingToolApproval))]
    private void ApproveToolCall() => PendingToolApproval?.Decide(approved: true);

    [RelayCommand(CanExecute = nameof(HasPendingToolApproval))]
    private void DeclineToolCall() => PendingToolApproval?.Decide(approved: false);

    // Called by both agent paths, on this view model's thread, before a tool call that cannot be
    // undone. The flags the model sets on such calls are no evidence that the user agreed.
    internal async Task<bool> ApproveToolCallAsync(
        AgentToolApprovalRequest request,
        CancellationToken cancellationToken)
    {
        await _approvalGate.WaitAsync(cancellationToken);
        try
        {
            var pending = new AiToolApprovalViewModel(request.ToolCall.Name, CreateApprovalDescription(request));
            var status = ConnectionStatus;
            PendingToolApproval = pending;
            ConnectionStatus = Resource("AiWaitingForApproval", "Waiting for your approval...");
            try
            {
                // Stop cancels the wait; the call then counts as not executed.
                using var registration = cancellationToken.Register(() => pending.Cancel(cancellationToken));
                return await pending.Decision;
            }
            finally
            {
                PendingToolApproval = null;
                ConnectionStatus = status;
            }
        }
        finally
        {
            _approvalGate.Release();
        }
    }

    private static string CreateApprovalDescription(AgentToolApprovalRequest request)
    {
        var lines = new List<string>
        {
            string.Format(
                Resource("AiApprovalRequiredFormat", "The assistant wants to run {0}, which cannot be undone:"),
                request.ToolCall.Name)
        };
        lines.AddRange(request.Kinds.Select(kind => "• " + kind switch
        {
            AgentToolApprovalKind.DiscardUnsavedChanges =>
                Resource("AiApprovalDiscardUnsavedChanges", "Discard unsaved changes when the document closes."),
            AgentToolApprovalKind.OverwriteFile =>
                Resource("AiApprovalOverwriteFile", "Write over an existing file."),
            AgentToolApprovalKind.ReplaceWithCompatibleCopy =>
                Resource("AiApprovalReplaceWithCompatibleCopy", "Replace the open drawing with a compatible copy that may lose unsupported content."),
            AgentToolApprovalKind.ClearRecoveryCopies =>
                Resource("AiApprovalClearRecoveryCopies", "Delete recovery copies."),
            _ => Resource("AiApprovalChangeApplicationSettings", "Change application settings, including the MCP service.")
        }));
        // The arguments show which document, file or setting is affected.
        lines.Add(Truncate(request.ToolCall.ArgumentsJson, 400));
        return string.Join(Environment.NewLine, lines);
    }

    [RelayCommand(CanExecute = nameof(CanClearConversation))]
    private async Task ClearConversationAsync()
    {
        if (IsBusy)
            return;
        IsBusy = true;
        try
        {
            var resetError = await ResetCodexConversationAsync();
            _conversation.Clear();
            Messages.Clear();
            Attachments.Clear();
            SendCommand.NotifyCanExecuteChanged();
            Messages.Add(new AiChatItemViewModel(
                AiChatItemKind.System,
                Resource("AiConversationCleared", "Conversation cleared.")));
            if (resetError is not null)
                AddError(resetError);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplySettings(AiAssistantSettings settings)
    {
        settings.Normalize();
        Endpoint = settings.Endpoint;
        Provider = settings.Provider;
        SelectedModel = settings.Model;
        Temperature = settings.Temperature;
        EnableCadTools = settings.EnableCadTools;
        ContextWindowTokens = settings.ContextWindowTokens;
        CodexExecutablePath = settings.CodexExecutablePath;
        SelectedCodexModel = settings.CodexModel;
        CodexReasoningEffort = settings.CodexReasoningEffort;
        CodexServiceTier = settings.CodexServiceTier;
        if (!string.IsNullOrWhiteSpace(settings.Model))
            ReplaceModels(LmStudioModels, [settings.Model]);
        if (!string.IsNullOrWhiteSpace(settings.CodexModel))
            ReplaceModels(CodexModels, [settings.CodexModel]);
    }

    private void SaveSettings()
    {
        try
        {
            _settingsStore.Save(CreateSettings());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AddError(exception.Message);
        }
    }

    private void BeginRequest()
    {
        _requestCancellation?.Dispose();
        _requestCancellation = new CancellationTokenSource();
        IsBusy = true;
    }

    private async Task<IReadOnlyList<string>> LoadModelsAsync(
        AiAssistantSettings settings,
        CancellationToken cancellationToken)
    {
        settings.Normalize();
        return settings.Provider == AiAssistantProvider.Codex
            ? await _codexAgentClient.GetModelsAsync(CreateCodexOptions(settings), cancellationToken)
            : await _chatClient.GetModelsAsync(settings.Endpoint, cancellationToken);
    }

    private AiAssistantSettings CreateSettings()
    {
        var settings = new AiAssistantSettings
        {
            Provider = Provider,
            Endpoint = Endpoint,
            Model = SelectedModel ?? string.Empty,
            Temperature = Temperature,
            EnableCadTools = EnableCadTools,
            ContextWindowTokens = ContextWindowTokens,
            CodexExecutablePath = CodexExecutablePath,
            CodexModel = SelectedCodexModel ?? string.Empty,
            CodexReasoningEffort = CodexReasoningEffort,
            CodexServiceTier = CodexServiceTier
        };
        settings.Normalize();
        return settings;
    }

    private static CodexAgentOptions CreateCodexOptions(AiAssistantSettings settings) =>
        new(
            settings.CodexExecutablePath,
            settings.CodexModel,
            settings.CodexReasoningEffort,
            settings.CodexServiceTier,
            Environment.CurrentDirectory);

    private ValueTask ReportAgentEventAsync(AgentRunEvent agentEvent)
    {
        switch (agentEvent.Kind)
        {
            case AgentRunEventKind.AssistantDelta when !string.IsNullOrEmpty(agentEvent.Content):
                AppendStreamingText(agentEvent.Content);
                break;
            case AgentRunEventKind.AssistantMessage when !string.IsNullOrWhiteSpace(agentEvent.Content):
                // The complete text replaces the streamed preview so both always end up identical.
                if (_streamingMessage is { } streamed)
                    streamed.Content = agentEvent.Content;
                else
                    Messages.Add(new AiChatItemViewModel(AiChatItemKind.Assistant, agentEvent.Content));
                EndStreaming();
                // Streamed deltas are not announced; the finished reply is spoken once.
                _accessibilityAnnouncer.Announce(string.Format(Resource("A11yAiReplyFormat", "AI reply: {0}"), agentEvent.Content));
                break;
            case AgentRunEventKind.ToolResult when agentEvent.ToolName is not null:
                EndStreaming();
                Messages.Add(new AiChatItemViewModel(
                    AiChatItemKind.Tool,
                    $"{agentEvent.ToolName}: {CreateToolResultSummary(agentEvent.Content ?? string.Empty)}"));
                break;
            case AgentRunEventKind.ContextReduced:
                // The request is retried with less context, so the partial reply is obsolete.
                if (_streamingMessage is { } obsolete)
                    Messages.Remove(obsolete);
                EndStreaming();
                if (agentEvent.ContextWindowTokens is { } contextWindowTokens)
                    ContextWindowTokens = contextWindowTokens;
                ConnectionStatus = Resource("AiReducingContext", "Reducing conversation context and retrying...");
                break;
            case AgentRunEventKind.ResponseIncomplete when !string.IsNullOrWhiteSpace(agentEvent.Content):
                EndStreaming();
                AddError(agentEvent.Content);
                break;
        }

        return ValueTask.CompletedTask;
    }

    private void AppendStreamingText(string delta)
    {
        _streamingText.Append(delta);
        if (_streamingMessage is not null)
        {
            _streamingMessage.Content = _streamingText.ToString().TrimStart();
            return;
        }
        // Leading whitespace or newlines alone do not open a bubble.
        var text = _streamingText.ToString().TrimStart();
        if (text.Length == 0)
            return;
        _streamingMessage = new AiChatItemViewModel(AiChatItemKind.Assistant, text);
        Messages.Add(_streamingMessage);
    }

    private void EndStreaming()
    {
        _streamingText.Clear();
        _streamingMessage = null;
    }

    private void EndRequest()
    {
        // A cancelled or failed run keeps whatever text had already arrived.
        EndStreaming();
        IsBusy = false;
        Interlocked.Exchange(ref _requestCancellation, null)?.Dispose();
    }

    private bool CanClearConversation() => !IsBusy;

    private void AddError(string message, string? details = null)
    {
        Messages.Add(new AiChatItemViewModel(AiChatItemKind.Error, message, details: details));
        _accessibilityAnnouncer.Announce(message, AccessibilityAnnouncementPriority.Assertive);
    }

    private void AddAttachment(AiFileImportData file)
    {
        if (file.IsImage && file.DataUrl!.Length > 14_000_000)
        {
            AddError(Resource("AiImageTooLarge", "The image is too large to attach."));
            return;
        }

        if (!file.IsImage && string.IsNullOrWhiteSpace(file.TextContent))
        {
            AddError("The selected file is empty.");
            return;
        }

        Attachments.Add(new AiImageAttachmentViewModel(
            file.SourceName,
            file.DataUrl,
            file.TextContent,
            file.ContentType));
        SendCommand.NotifyCanExecuteChanged();
    }

    private static AiChatContentPart CreateContentPart(AiImageAttachmentViewModel attachment) =>
        attachment.IsImage
            ? AiChatContentPart.Image(attachment.DataUrl!)
            : AiChatContentPart.FileText(
                attachment.SourceName,
                attachment.ContentType,
                attachment.TextContent!);

    private static string CreateToolResultSummary(string result) => Truncate(result, 180);

    private static string Truncate(string text, int maximumLength) =>
        text.Length <= maximumLength ? text : string.Concat(text.AsSpan(0, maximumLength - 3), "...");

    private static void ReplaceModels(
        ObservableCollection<string> target,
        IEnumerable<string> models)
    {
        target.Clear();
        foreach (var model in models
                     .Where(model => !string.IsNullOrWhiteSpace(model))
                     .Distinct(StringComparer.Ordinal)
                     .Order(StringComparer.Ordinal))
        {
            target.Add(model);
        }
    }

    private static string Resource(string key, string fallback) =>
        Strings.ResourceManager.GetString(key, Strings.Culture) ?? fallback;

    private bool _disposed;

    protected override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        if (!IsBusy)
            RefreshLocalizedStatus();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        PropertyChanged -= OnSetupPropertyChanged;
        if (!_lifetime.IsCancellationRequested)
            _lifetime.Cancel();
        _lifetime.Dispose();
        var requestCancellation = Interlocked.Exchange(ref _requestCancellation, null);
        if (requestCancellation is not null)
        {
            try { requestCancellation.Cancel(); }
            catch (ObjectDisposedException) { }
            requestCancellation.Dispose();
        }
    }
}

public enum AiChatItemKind
{
    System,
    User,
    Assistant,
    Tool,
    Error
}

public sealed partial class AiChatItemViewModel : ObservableObject
{
    public AiChatItemViewModel(
        AiChatItemKind kind,
        string content,
        IReadOnlyList<AiImageAttachmentViewModel>? attachments = null,
        string? details = null)
    {
        Kind = kind;
        Content = content;
        Attachments = attachments?.ToArray() ?? [];
        Details = string.IsNullOrWhiteSpace(details) ? null : details;
        Direct2dCad.Lang.CadUiText.Track(this, static item => item.OnPropertyChanged(nameof(Role)));
    }

    public AiChatItemKind Kind { get; }

    /// <summary>What a server said about a failure, shown collapsed under the message; null when there is none.</summary>
    public string? Details { get; }

    public bool HasDetails => Details is not null;

    // Assistant replies grow while the model streams, so the bubble text must notify.
    [ObservableProperty]
    public partial string Content { get; internal set; }

    public IReadOnlyList<AiImageAttachmentViewModel> Attachments { get; }
    public IReadOnlyList<AiImageAttachmentViewModel> Images =>
        Attachments.Where(attachment => attachment.IsImage).ToArray();
    public string Role => Kind switch
    {
        AiChatItemKind.User => Resource("AiYou", "You"),
        AiChatItemKind.Assistant => Resource("AiAssistantShort", "AI"),
        AiChatItemKind.Tool => Resource("AiCadTool", "CAD tool"),
        AiChatItemKind.Error => Resource("Error", "Error"),
        _ => Resource("Status", "Status")
    };

    private static string Resource(string key, string fallback) =>
        Direct2dCad.Lang.CadUiText.GetOrDefault(key, fallback);
}

/// <summary>A tool call that cannot be undone, shown in the panel until the user decides.</summary>
public sealed class AiToolApprovalViewModel
{
    private readonly TaskCompletionSource<bool> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal AiToolApprovalViewModel(string toolName, string description)
    {
        ToolName = toolName;
        Description = description;
    }

    public string ToolName { get; }
    public string Description { get; }

    internal Task<bool> Decision => _decision.Task;

    internal void Decide(bool approved) => _decision.TrySetResult(approved);

    internal void Cancel(CancellationToken cancellationToken) => _decision.TrySetCanceled(cancellationToken);
}

public sealed record AiImageAttachmentViewModel(
    string SourceName,
    string? DataUrl = null,
    string? TextContent = null,
    string ContentType = "text/plain")
{
    public bool IsImage => !string.IsNullOrWhiteSpace(DataUrl);
}
