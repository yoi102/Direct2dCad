using System.ComponentModel;
using System.Net.Sockets;
using CommunityToolkit.Mvvm.ComponentModel;
using Direct2dCad.AI.Contracts;

namespace Direct2dCad.ViewModels.Toolboxes;

/// <summary>A failure as the AI panel shows it: one short localized line and, when the server said more, its text.</summary>
public sealed record AiFailureText(string Message, string? Details = null);

/// <summary>What the panel needs before it can chat: a model or a working Codex, and readable failures.</summary>
public partial class AiAssistantToolboxViewModel
{
    private enum CodexCheckState { NotChecked, Checking, Verified, Failed }

    private CodexCheckState _codexCheck;
    private Exception? _lastCodexFailure;
    // Bumped whenever the settings change or a run proves Codex works, so an older check's result is dropped.
    private int _codexCheckGeneration;
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>The Codex check in flight, or the last one (tests await it).</summary>
    internal Task CodexCheck { get; private set; } = Task.CompletedTask;

    /// <summary>Shown inline above the prompt, with a "Configure…" action, while the assistant cannot answer.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsSetup))]
    public partial string? SetupMessage { get; private set; }

    public bool NeedsSetup => !string.IsNullOrWhiteSpace(SetupMessage);

    private void OnSetupPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IsOpen)) StartCodexCheckIfNeeded();
    }

    private void UpdateConfiguredStatus()
    {
        _codexCheckGeneration++;
        if (Provider == AiAssistantProvider.Codex)
        {
            // Nothing is known about Codex until it answers; the check starts once the panel is shown.
            _codexCheck = CodexCheckState.NotChecked;
            SetupMessage = null;
            ConnectionStatus = Resource("StartAiChecking", "Checking…");
            StartCodexCheckIfNeeded();
            return;
        }

        _codexCheck = CodexCheckState.NotChecked;
        var hasModel = !string.IsNullOrWhiteSpace(SelectedModel);
        SetupMessage = hasModel ? null : Resource("StartAiSetupLmStudio",
            "No model is selected. Start LM Studio's local server and choose a model in the AI settings.");
        ConnectionStatus = hasModel
            ? string.Format(Resource("AiReadyModelFormat", "Ready: {0}"), SelectedModel)
            : Resource("AiDisconnected", "Not connected");
    }

    private void StartCodexCheckIfNeeded()
    {
        if (_disposed || Provider != AiAssistantProvider.Codex || _codexCheck != CodexCheckState.NotChecked || !IsOpen || IsBusy ||
            _lifetime.IsCancellationRequested)
            return;
        _codexCheck = CodexCheckState.Checking;
        CodexCheck = CheckCodexAsync(_codexCheckGeneration, CreateCodexOptions(CreateSettings()));
    }

    private async Task CheckCodexAsync(int generation, Direct2dCad.Agent.Codex.CodexAgentOptions options)
    {
        Exception? failure = null;
        try { await _codexAgentClient.GetModelsAsync(options, _lifetime.Token); }
        catch (OperationCanceledException) when (_disposed || _lifetime.IsCancellationRequested) { return; }
        catch (ObjectDisposedException) when (_disposed) { return; }
        catch (Exception exception) { failure = exception; }

        if (_disposed || _lifetime.IsCancellationRequested || generation != _codexCheckGeneration || Provider != AiAssistantProvider.Codex) return;
        if (failure is null)
        {
            MarkCodexVerified();
            if (!IsBusy) ConnectionStatus = string.Format(Resource("AiReadyModelFormat", "Ready: {0}"), SelectedCodexModel ?? "Codex");
            return;
        }

        _codexCheck = CodexCheckState.Failed;
        _lastCodexFailure = failure;
        SetupMessage = DescribeCodexSetupFailure(failure);
        if (!IsBusy) ConnectionStatus = Resource("StartAiCodexUnavailable", "Codex unavailable");
    }

    private void MarkCodexVerified()
    {
        _codexCheckGeneration++;
        _codexCheck = CodexCheckState.Verified;
        _lastCodexFailure = null;
        SetupMessage = null;
    }

    private void RefreshLocalizedStatus()
    {
        if (Provider == AiAssistantProvider.Codex)
        {
            switch (_codexCheck)
            {
                case CodexCheckState.Verified:
                    SetupMessage = null;
                    ConnectionStatus = string.Format(Resource("AiReadyModelFormat", "Ready: {0}"), SelectedCodexModel ?? "Codex");
                    break;
                case CodexCheckState.Failed:
                    ConnectionStatus = Resource("StartAiCodexUnavailable", "Codex unavailable");
                    if (_lastCodexFailure is not null)
                        SetupMessage = DescribeCodexSetupFailure(_lastCodexFailure);
                    break;
                default:
                    ConnectionStatus = Resource("StartAiChecking", "Checking…");
                    break;
            }
            return;
        }

        var hasModel = !string.IsNullOrWhiteSpace(SelectedModel);
        SetupMessage = hasModel ? null : Resource("StartAiSetupLmStudio",
            "No model is selected. Start LM Studio's local server and choose a model in the AI settings.");
        ConnectionStatus = hasModel
            ? string.Format(Resource("AiReadyModelFormat", "Ready: {0}"), SelectedModel)
            : Resource("AiDisconnected", "Not connected");
    }

    private string DescribeCodexSetupFailure(Exception exception)
    {
        if (IsCodexMissing(exception))
            return DescribeFailure(exception, AiAssistantProvider.Codex, Endpoint, CodexExecutablePath).Message;
        return string.Format(Resource("StartAiSetupCodexFormat", "Codex could not be started: {0} Check its path and sign-in in the AI settings."),
            exception.Message.Trim());
    }

    /// <summary>
    /// Turns a provider failure into what the user can act on: a server that is not running, a Codex CLI that is
    /// not installed, or a server error whose own text goes to <see cref="AiFailureText.Details"/>. Anything else
    /// keeps its message.
    /// </summary>
    public static AiFailureText DescribeFailure(Exception exception, AiAssistantProvider provider, string? endpoint, string? codexExecutablePath)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (provider == AiAssistantProvider.Codex && IsCodexMissing(exception))
            return new(
                string.Format(Resource("StartAiCodexNotFoundFormat", "The Codex CLI \"{0}\" was not found. Install it, or set its path in the AI settings."),
                string.IsNullOrWhiteSpace(codexExecutablePath) ? "codex" : codexExecutablePath.Trim()));
        if (IsServerUnreachable(exception))
            return new(
                string.Format(
                    Resource("StartAiLmStudioUnreachableFormat", "LM Studio is not reachable. Start LM Studio's local server at {0}, then try again."),
                string.IsNullOrWhiteSpace(endpoint) ? AiAssistantSettings.DefaultEndpoint : endpoint.Trim()));
        if (Find<AiServiceException>(exception) is { } service)
        {
            var message = service.StatusCode is { } status
                ? string.Format(Resource("StartAiServerErrorFormat", "The AI server returned an error ({0})."),
                    $"{(int)status} {service.ReasonPhrase}".Trim())
                : Resource("AiRequestFailed", "Request failed");
            return new(message, service.ServerResponse);
        }
        return new(exception.Message);
    }

    private static bool IsServerUnreachable(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError })
                return true;
            if (current is SocketException
                {
                    SocketErrorCode: SocketError.ConnectionRefused or SocketError.HostNotFound or SocketError.HostUnreachable or
                    SocketError.NetworkUnreachable or SocketError.NoData or SocketError.TryAgain
                })
                return true;
        }
        return false;
    }

    // The Codex transport reports a missing executable as FileNotFoundException; starting a path that is not a
    // program fails in the OS with ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND.
    private static bool IsCodexMissing(Exception exception) =>
        Find<FileNotFoundException>(exception) is not null ||
        Find<Win32Exception>(exception) is { NativeErrorCode: 2 or 3 };

    private static T? Find<T>(Exception exception) where T : Exception
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is T match) return match;
        return null;
    }

    private void AddFailure(Exception exception)
    {
        var text = DescribeFailure(exception, Provider, Endpoint, CodexExecutablePath);
        AddError(text.Message, text.Details);
        if (Provider == AiAssistantProvider.Codex && IsCodexMissing(exception))
        {
            _codexCheck = CodexCheckState.Failed;
            _lastCodexFailure = exception;
            SetupMessage = text.Message;
        }
    }
}
