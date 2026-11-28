using Direct2dCad.Application.Platform;
using Direct2dCad.Application.Tools;
using MessagePipe;

namespace Direct2dCad.Mcp;

/// <summary>Serializes live configuration changes and owns the desktop HTTP listener.</summary>
public sealed class CadMcpService(
    SynchronizationContext uiContext,
    ICadToolWorkspace workspace,
    IImageImportService? imageImportService = null,
    IAsyncPublisher<CadToolActivityMessage>? activityPublisher = null) : ICadMcpService, IDisposable, IAsyncDisposable
{
    private readonly SemaphoreSlim _configuration = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private CadMcpServer? _server;
    // Bound by PrepareAsync for settings that are about to be saved; ConfigureAsync switches to it.
    private CadMcpServer? _prepared;
    private CadMcpStatus _status = new(CadMcpState.Stopped);
    private readonly object _disposeLock = new();
    private Task? _disposeTask;

    public CadMcpStatus Status => Volatile.Read(ref _status);
    public event EventHandler? StatusChanged;

    public async Task ConfigureAsync(bool enabled, int port, string? accessToken = null)
    {
        accessToken = NormalizeToken(accessToken);
        ValidatePort(port);
        if (!await EnterConfigurationAsync().ConfigureAwait(false))
            return;
        CadMcpServer? started = null;
        try
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            var prepared = await TakePreparedAsync(enabled, port, accessToken).ConfigureAwait(false);
            if (enabled && Serves(_server, port, accessToken))
            {
                // Settings that match the running listener also clear the error of an earlier failed change.
                if (Status.Error is not null)
                    SetStatus(new(CadMcpState.Running, _server!.Endpoint));
                return;
            }

            var previous = _server;
            if (enabled && previous?.Endpoint.Port != port)
            {
                // Bind the new port before releasing the old one. If it cannot be bound, the clients keep
                // the listener they are using instead of being locked out.
                if (prepared is null)
                {
                    if (previous is null)
                        SetStatus(new(CadMcpState.Starting));
                    try
                    {
                        prepared = await StartServerAsync(port, accessToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (previous is not null &&
                        !(exception is OperationCanceledException && _shutdown.IsCancellationRequested))
                    {
                        SetStatus(new(CadMcpState.Running, previous.Endpoint,
                            $"Could not listen on port {port}: {exception.GetBaseException().Message} " +
                            $"MCP is still listening on port {previous.Endpoint.Port}."));
                        return;
                    }
                }
                started = prepared;
            }

            if (previous is not null)
            {
                SetStatus(new(CadMcpState.Stopping, previous.Endpoint));
                // A settings tool may reconfigure its own listener. Finish its HTTP response first.
                await previous.DrainToolResponsesAsync(_shutdown.Token).ConfigureAwait(false);
                _server = null;
                await previous.DisposeAsync().ConfigureAwait(false);
            }

            _shutdown.Token.ThrowIfCancellationRequested();
            if (!enabled)
            {
                SetStatus(new(CadMcpState.Stopped));
                return;
            }

            if (started is null)
            {
                // Only the token changed: the old listener had to release the port first.
                SetStatus(new(CadMcpState.Starting));
                started = await StartServerAsync(port, accessToken).ConfigureAwait(false);
            }
            _server = started;
            started = null;
            SetStatus(new(CadMcpState.Running, _server.Endpoint));
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SetStatus(new(CadMcpState.Failed, Error: exception.GetBaseException().Message));
        }
        finally
        {
            // A listener bound for a change that shutdown interrupted must not outlive the service.
            if (started is not null)
                await DisposeQuietlyAsync(started).ConfigureAwait(false);
            _configuration.Release();
        }
    }

    public async Task<string?> PrepareAsync(bool enabled, int port, string? accessToken = null)
    {
        accessToken = NormalizeToken(accessToken);
        ValidatePort(port);
        // Stopping always succeeds, and the running port cannot be bound twice: a token-only change
        // restarts the listener in place when it is applied.
        if (!enabled)
            return null;
        if (!await EnterConfigurationAsync().ConfigureAwait(false))
            return "MCP is shutting down.";
        try
        {
            if (_server?.Endpoint.Port == port || Serves(_prepared, port, accessToken))
                return null;
            if (_prepared is { } stale)
            {
                _prepared = null;
                await DisposeQuietlyAsync(stale).ConfigureAwait(false);
            }
            try
            {
                _prepared = await StartServerAsync(port, accessToken).ConfigureAwait(false);
                return null;
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
            {
                return "MCP is shutting down.";
            }
            catch (Exception exception)
            {
                return exception.GetBaseException().Message;
            }
        }
        finally
        {
            _configuration.Release();
        }
    }

    private async Task<bool> EnterConfigurationAsync()
    {
        try
        {
            await _configuration.WaitAsync(_shutdown.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Returns the prepared listener when it serves these settings, and closes it otherwise.</summary>
    private async Task<CadMcpServer?> TakePreparedAsync(bool enabled, int port, string? accessToken)
    {
        var prepared = _prepared;
        _prepared = null;
        if (prepared is null || enabled && Serves(prepared, port, accessToken))
            return prepared;
        await DisposeQuietlyAsync(prepared).ConfigureAwait(false);
        return null;
    }

    private Task<CadMcpServer> StartServerAsync(int port, string? accessToken) =>
        CadMcpServer.StartAsync(port, uiContext, workspace, imageImportService, activityPublisher, accessToken, _shutdown.Token);

    private static bool Serves(CadMcpServer? server, int port, string? accessToken) =>
        server is not null && server.Endpoint.Port == port && server.AccessToken == accessToken;

    private static string? NormalizeToken(string? accessToken) =>
        string.IsNullOrWhiteSpace(accessToken) ? null : accessToken.Trim();

    private static void ValidatePort(int port)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
    }

    private static async Task DisposeQuietlyAsync(CadMcpServer server)
    {
        try
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // An unused listener that fails to stop cleanly is released with the process; nothing depends on it.
        }
    }

    private void SetStatus(CadMcpStatus status)
    {
        Volatile.Write(ref _status, status);
        try
        {
            uiContext.Post(_ => StatusChanged?.Invoke(this, EventArgs.Empty), null);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceWarning($"The MCP service could not publish its status: {exception.Message}");
        }
    }

    /// <summary>How long <see cref="Dispose"/> waits for the listener to stop before it gives up.</summary>
    internal TimeSpan SynchronousDisposeTimeout { get; init; } = TimeSpan.FromSeconds(5);

    private int _synchronousDisposeStarted;

    /// <summary>
    /// Stops the listener when the desktop host exits. The wait is bounded so a stuck stop cannot hang
    /// process exit; the asynchronous stop still finishes in the background if the timeout elapses.
    /// </summary>
    public void Dispose()
    {
        // Both CadDesktopServices.DisposeServices and the DI container call Dispose on exit; wait at most once.
        if (Interlocked.Exchange(ref _synchronousDisposeStarted, 1) != 0)
            return;
        // Off the UI thread, so continuations that need the UI context cannot deadlock against this wait.
        var stopping = Task.Run(() => DisposeAsync().AsTask());
        if (Task.WaitAny([stopping], SynchronousDisposeTimeout) < 0)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"The MCP service did not stop within {SynchronousDisposeTimeout.TotalSeconds:0.#} s; it finishes stopping in the background.");
            _ = stopping.ContinueWith(
                static task => System.Diagnostics.Trace.TraceWarning(
                    $"The MCP service failed while stopping in the background: {task.Exception?.GetBaseException().Message}"),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return;
        }
        stopping.GetAwaiter().GetResult();
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock)
            return new ValueTask(_disposeTask ??= StopAsync());
    }

    private async Task StopAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        await _configuration.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_prepared is { } prepared)
            {
                _prepared = null;
                await DisposeQuietlyAsync(prepared).ConfigureAwait(false);
            }
            if (_server is { } server)
            {
                _server = null;
                await DisposeQuietlyAsync(server).ConfigureAwait(false);
            }
            SetStatus(new(CadMcpState.Stopped));
        }
        finally
        {
            _configuration.Release();
        }
    }
}
