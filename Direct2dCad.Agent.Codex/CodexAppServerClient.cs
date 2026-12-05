using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Direct2dCad.AI.Contracts;

namespace Direct2dCad.Agent.Codex;

public sealed class CodexAppServerClient : ICodexAgentClient, IDisposable
{
    private const string CadToolNamespace = "direct2dcad";
    // Only one turn's own input is capped, so a huge attachment is truncated with a marker instead
    // of failing the turn. The thread is not budgeted here: the app server compacts its own history,
    // and the CAD tools are registered with deferLoading, so their schemas are not loaded up front.
    private const int MaximumTurnInputTokens = 128 * 1024;
    private const string TruncatedContentMarker = "\n[content truncated to fit the model context window]";
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan UnsubscribeTimeout = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ICodexAppServerTransportFactory _transportFactory;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private Connection? _connection;
    private volatile ActiveTurn? _activeTurn;
    private string? _threadId;
    private string? _threadKey;
    private long _nextRequestId;
    private int _runInProgress;
    private volatile bool _disposed;

    public CodexAppServerClient() : this(new CodexAppServerTransportFactory()) { }
    internal CodexAppServerClient(ICodexAppServerTransportFactory transportFactory) => _transportFactory = transportFactory;

    // Bounds every app-server request. A server that never answers would otherwise keep its caller
    // waiting forever, often while holding the lifecycle gate that every other call needs.
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(60);
    internal TimeSpan TurnStartCancelGrace { get; init; } = TimeSpan.FromSeconds(2);

    public async Task<IReadOnlyList<string>> GetModelsAsync(CodexAgentOptions options, CancellationToken cancellationToken = default)
    {
        var connection = await EnsureConnectedAsync(options, cancellationToken).ConfigureAwait(false);
        var response = await SendRequestAsync(connection, "model/list", new { limit = 100, includeHidden = false }, cancellationToken).ConfigureAwait(false);
        if (!response.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return [];
        return data.EnumerateArray()
            .Select(item => item.TryGetProperty("model", out var model) ? model.GetString() :
                item.TryGetProperty("id", out var id) ? id.GetString() : null)
            .Where(model => !string.IsNullOrWhiteSpace(model)).Cast<string>().Distinct(StringComparer.Ordinal).ToArray();
    }

    public async Task<CodexAgentRunResult> RunAsync(CodexAgentRunRequest request,
        Func<AgentRunEvent, ValueTask>? reportEvent = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        // CAD tools, approvals and events run on the caller's context (the UI thread). Protocol work
        // does not, so the context is captured before the first await leaves it.
        var synchronizationContext = SynchronizationContext.Current;
        if (Interlocked.CompareExchange(ref _runInProgress, 1, 0) != 0)
            throw new InvalidOperationException("A Codex turn is already running.");
        ActiveTurn? active = null;
        var completed = false;
        var turnStartSent = false;
        var turnStartRejected = false;
        try
        {
            var connection = await EnsureConnectedAsync(request.Options, cancellationToken).ConfigureAwait(false);
            await EnsureThreadAsync(request, connection, cancellationToken).ConfigureAwait(false);
            active = new ActiveTurn(connection, _threadId!, request.Toolset, request.ApproveToolCall, reportEvent,
                synchronizationContext, cancellationToken);
            _activeTurn = active;
            active.NotificationPump = PumpTurnNotificationsAsync(active);
            using var registration = active.Token.Register(() => active.Completion.TrySetCanceled(active.Token));
            var prompt = string.IsNullOrWhiteSpace(request.WorkspaceContext)
                ? request.Prompt
                : $"""
                   <cad_workspace_context>
                   {request.WorkspaceContext}
                   </cad_workspace_context>

                   <user_request>
                   {request.Prompt}
                   </user_request>
                   """;
            var inputTooLarge = EstimateInputTokens(prompt, request.ContentParts) > MaximumTurnInputTokens;
            var limitedInput = inputTooLarge
                ? LimitInputToTokenBudget(prompt, request.ContentParts, MaximumTurnInputTokens)
                : (Prompt: prompt, ContentParts: request.ContentParts);
            if (inputTooLarge)
                await ReportAsync(active, new AgentRunEvent(AgentRunEventKind.ContextReduced)).ConfigureAwait(false);

            // A cancel while turn/start is out would leave a turn whose id is never learned, and only closing the
            // whole connection could stop it. The request keeps a short grace to be answered, so the turn can be
            // interrupted by id instead; without an answer in time the connection is closed as before.
            cancellationToken.ThrowIfCancellationRequested();
            using var startRequest = new CancellationTokenSource();
            using var startCancellation = cancellationToken.Register(() => startRequest.CancelAfter(TurnStartCancelGrace));
            JsonElement turnResult;
            try
            {
                turnResult = await SendRequestAsync(connection, "turn/start", new
                {
                    threadId = active.ThreadId,
                    input = CreateTurnInput(limitedInput.Prompt, limitedInput.ContentParts),
                    model = NullIfWhiteSpace(request.Options.Model),
                    effort = NormalizeReasoningEffort(request.Options.ReasoningEffort)
                }, startRequest.Token, cancellationToken, onBeforeWrite: () => turnStartSent = true).ConfigureAwait(false);
            }
            catch (TimeoutException) when (cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
            catch (InvalidOperationException ex) when (ex.Data.Contains(ServerErrorMarker))
            {
                turnStartRejected = true;
                throw;
            }
            if (!turnResult.TryGetProperty("turn", out var turn) ||
                !turn.TryGetProperty("id", out var turnId) || string.IsNullOrWhiteSpace(turnId.GetString()))
                throw new InvalidOperationException("Codex app-server did not return a turn id.");
            active.TurnId = turnId.GetString();
            cancellationToken.ThrowIfCancellationRequested();
            active.Ready.TrySetResult(true);
            await active.Completion.Task.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            completed = true;
            return new CodexAgentRunResult(NullIfWhiteSpace(request.Options.Model), active.AssistantMessageCount == 0);
        }
        finally
        {
            if (active is not null)
            {
                active.Stop();
                if (!completed && !active.ProviderFinished && active.Connection.IsAlive)
                {
                    if (active.TurnId is { } turnId)
                        await InterruptTurnAsync(active.Connection, active.ThreadId, turnId).ConfigureAwait(false);
                    else if (turnStartSent && !turnStartRejected)
                        FailConnection(active.Connection, new InvalidOperationException("The turn was cancelled before its id was received."));
                }
                // Keep the run gate closed until every accepted CAD request has actually exited.
                await active.DrainToolsAsync().ConfigureAwait(false);
                await active.NotificationPump.ConfigureAwait(false);
                Interlocked.CompareExchange(ref _activeTurn, null, active);
                active.Dispose();
            }
            Interlocked.Exchange(ref _runInProgress, 0);
        }
    }

    private static IReadOnlyList<object> CreateTurnInput(
        string prompt,
        IReadOnlyList<AiChatContentPart>? contentParts)
    {
        var input = new List<object> { new { type = "text", text = prompt } };
        foreach (var part in contentParts ?? [])
        {
            if (part.Type == AiChatContentPartType.Image)
            {
                input.Add(new
                {
                    type = "image",
                    url = part.DataUrl ?? throw new ArgumentException("Image content requires a data URL.")
                });
                continue;
            }

            if (part.Type == AiChatContentPartType.Text && part.FileName is not null)
                input.Add(new { type = "text", text = part.Text ?? string.Empty });
        }

        return input;
    }

    private static (string Prompt, IReadOnlyList<AiChatContentPart>? ContentParts) LimitInputToTokenBudget(
        string prompt,
        IReadOnlyList<AiChatContentPart>? contentParts,
        int tokenBudget)
    {
        if ((contentParts ?? []).Count(part => part.Type == AiChatContentPartType.Image) * 1024 + 8 >= tokenBudget)
            throw new InvalidOperationException(
                "The image input cannot fit in the configured context window. Increase the context window or reduce the attached images.");
        var textLength = prompt.Length + (contentParts ?? [])
            .Where(part => part.Type == AiChatContentPartType.Text && part.FileName is not null)
            .Sum(part => part.Text?.Length ?? 0);
        if (textLength == 0)
            return (prompt, contentParts);

        var low = 0;
        var high = textLength;
        while (low < high)
        {
            var keptCharacters = low + (high - low + 1) / 2;
            var candidate = CreateCharacterBudgetInput(prompt, contentParts, keptCharacters);
            if (EstimateInputTokens(candidate.Prompt, candidate.ContentParts) <= tokenBudget)
                low = keptCharacters;
            else
                high = keptCharacters - 1;
        }

        return CreateCharacterBudgetInput(prompt, contentParts, low);
    }

    private static (string Prompt, IReadOnlyList<AiChatContentPart>? ContentParts) CreateCharacterBudgetInput(
        string prompt,
        IReadOnlyList<AiChatContentPart>? contentParts,
        int characterBudget)
    {
        var remaining = characterBudget;
        var limitedPrompt = AllocateText(prompt, ref remaining);
        var limitedParts = contentParts?
            .Select(part => part.Type == AiChatContentPartType.Text && part.FileName is not null
                ? part with { Text = AllocateText(part.Text ?? string.Empty, ref remaining) }
                : part)
            .ToArray();
        return (limitedPrompt, limitedParts);
    }

    private static string AllocateText(string text, ref int remaining)
    {
        var kept = Math.Min(text.Length, Math.Max(remaining, 0));
        remaining -= kept;
        if (kept == text.Length)
            return text;
        if (kept <= TruncatedContentMarker.Length + 8)
            return text[..kept];

        var contentCharacters = kept - TruncatedContentMarker.Length;
        var prefixLength = (int)(contentCharacters * 0.75);
        var suffixLength = contentCharacters - prefixLength;
        return string.Concat(
            text.AsSpan(0, prefixLength),
            TruncatedContentMarker,
            text.AsSpan(text.Length - suffixLength));
    }

    private static int EstimateInputTokens(
        string prompt,
        IReadOnlyList<AiChatContentPart>? contentParts)
    {
        var total = 8 + EstimateTextTokens(prompt);
        foreach (var part in contentParts ?? [])
        {
            if (part.Type == AiChatContentPartType.Image)
                total += 1024;
            else if (part.Type == AiChatContentPartType.Text && part.FileName is not null)
                total += EstimateTextTokens(part.Text);
        }
        return total;
    }

    private static int EstimateTextTokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        var ascii = text.Count(character => character <= 0x7f);
        return (int)Math.Ceiling(ascii / 3.6 + (text.Length - ascii) / 1.25);
    }

    public async Task ResetConversationAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _runInProgress) != 0)
            throw new InvalidOperationException("Cannot reset a conversation while a Codex turn is running.");
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await ResetThreadCoreAsync(_connection, cancellationToken).ConfigureAwait(false); }
        finally { _lifecycleGate.Release(); }
    }

    private async Task ResetThreadCoreAsync(Connection? connection, CancellationToken cancellationToken)
    {
        // Forget the thread first: whatever happens to the best-effort unsubscribe below, the next
        // turn must start a fresh thread rather than continue the old one.
        var threadId = _threadId;
        _threadId = null;
        _threadKey = null;
        if (threadId is null || connection is not { IsAlive: true })
            return;
        using var timeout = new CancellationTokenSource(UnsubscribeTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try { await SendRequestAsync(connection, "thread/unsubscribe", new { threadId }, linked.Token).ConfigureAwait(false); }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException ||
                                          exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // The ephemeral thread is gone from this client either way; the server drops it with the connection.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (Volatile.Read(ref _connection) is { } connection)
            FailConnection(connection, new ObjectDisposedException(nameof(CodexAppServerClient)));
        // Async operations can still be unwinding; their finally blocks own semaphore release.
    }

    private async Task<Connection> EnsureConnectedAsync(CodexAgentOptions options, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var key = $"{options.ExecutablePath.Trim()}|{NormalizeServiceTier(options.ServiceTier)}";
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connection is { IsAlive: true } existing && existing.Key == key)
                return existing;
            if (_connection is { } old)
                FailConnection(old, new InvalidOperationException("Codex app-server connection was reset."));
            var connection = new Connection(_transportFactory.Start(options), key);
            Volatile.Write(ref _connection, connection);
            if (_disposed)
            {
                FailConnection(connection, new ObjectDisposedException(nameof(CodexAppServerClient)));
                throw new ObjectDisposedException(nameof(CodexAppServerClient));
            }
            _threadId = null;
            _threadKey = null;
            connection.ReadLoop = ReadLoopAsync(connection);
            try
            {
                await SendRequestAsync(connection, "initialize", new
                {
                    clientInfo = new { name = "direct2dcad", title = "Direct2dCad", version = "1.0" },
                    capabilities = new { experimentalApi = true }
                }, cancellationToken).ConfigureAwait(false);
                await WriteMessageAsync(connection, new { method = "initialized", @params = new { } }, cancellationToken).ConfigureAwait(false);
                return connection;
            }
            catch (Exception exception) { FailConnection(connection, exception); throw; }
        }
        finally { _lifecycleGate.Release(); }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<AiToolDefinition>, string> DefinitionsKeyCache = new();

    private static string GetDefinitionsKey(IReadOnlyList<AiToolDefinition> definitions)
    {
        if (definitions.Count == 0)
            return "[]";
        if (definitions is System.Collections.ObjectModel.ReadOnlyCollection<AiToolDefinition>)
            return DefinitionsKeyCache.GetValue(definitions, static d => Direct2dCad.AI.Contracts.CadJson.Serialize(d));
        return Direct2dCad.AI.Contracts.CadJson.Serialize(definitions);
    }

    private async Task EnsureThreadAsync(CodexAgentRunRequest request, Connection connection, CancellationToken cancellationToken)
    {
        var definitions = request.Toolset?.ToolDefinitions ?? [];
        var key = Direct2dCad.AI.Contracts.CadJson.Serialize(new
        {
            request.Options.Model,
            effort = NormalizeReasoningEffort(request.Options.ReasoningEffort),
            cwd = NormalizeWorkingDirectory(request.Options.WorkingDirectory),
            definitionsKey = GetDefinitionsKey(definitions)
        });
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            connection.Token.ThrowIfCancellationRequested();
            if (_threadId is not null && _threadKey == key) return;
            await ResetThreadCoreAsync(connection, cancellationToken).ConfigureAwait(false);
            var response = await SendRequestAsync(connection, "thread/start", new
            {
                model = NullIfWhiteSpace(request.Options.Model),
                cwd = NormalizeWorkingDirectory(request.Options.WorkingDirectory),
                approvalPolicy = "never",
                sandbox = "read-only",
                ephemeral = true,
                developerInstructions = "You are the CAD assistant embedded in Direct2dCad. " +
                    "Use the provided dynamic CAD tools for every document inspection or modification. " +
                    "Do not use shell or file editing tools to change CAD documents. " +
                    "Never claim an operation succeeded before its CAD tool result confirms it. " +
                    AgentToolApprovalPolicy.ModelInstructions,
                dynamicTools = definitions.Select(definition => new
                {
                    name = definition.Name,
                    @namespace = CadToolNamespace,
                    description = definition.Description,
                    inputSchema = definition.Parameters,
                    deferLoading = true
                }).ToArray()
            }, cancellationToken).ConfigureAwait(false);
            if (!response.TryGetProperty("thread", out var thread) || !thread.TryGetProperty("id", out var id) ||
                string.IsNullOrWhiteSpace(id.GetString()))
                throw new InvalidOperationException("Codex app-server did not return a thread id.");
            _threadId = id.GetString();
            _threadKey = key;
        }
        finally { _lifecycleGate.Release(); }
    }

    private async Task<JsonElement> SendRequestAsync(
        Connection connection,
        string method,
        object parameters,
        CancellationToken cancellationToken,
        CancellationToken beforeWriteCancellation = default,
        Action? onBeforeWrite = null)
    {
        using var timeout = new CancellationTokenSource(RequestTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connection.Token, timeout.Token);
        using var writeLinked = beforeWriteCancellation.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(linked.Token, beforeWriteCancellation)
            : null;
        var id = Interlocked.Increment(ref _nextRequestId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Pending[id] = completion;
        try
        {
            await WriteMessageAsync(connection, new { method, id, @params = parameters }, writeLinked?.Token ?? linked.Token, onBeforeWrite).ConfigureAwait(false);
            return await completion.Task.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested &&
                                                 !cancellationToken.IsCancellationRequested &&
                                                 !beforeWriteCancellation.IsCancellationRequested &&
                                                 !connection.Token.IsCancellationRequested)
        {
            // A timeout is a server failure, not a user cancel. The server that stopped answering is
            // closed, so the next request starts a fresh one.
            var exception = new TimeoutException(
                $"Codex app-server did not answer '{method}' within {RequestTimeout.TotalSeconds:0.#} seconds.");
            FailConnection(connection, exception);
            throw exception;
        }
        finally { connection.Pending.TryRemove(id, out _); }
    }

    private async Task WriteMessageAsync(Connection connection, object message, CancellationToken cancellationToken, Action? onBeforeWrite = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connection.Token);
        await _writeGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            onBeforeWrite?.Invoke();
            await connection.Transport.WriteLineAsync(Direct2dCad.AI.Contracts.CadJson.Serialize(message, JsonOptions), linked.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            FailConnection(connection, exception);
            throw;
        }
        finally { _writeGate.Release(); }
    }

    private async Task ReadLoopAsync(Connection connection)
    {
        try
        {
            // Parsing and dispatch stay off the caller's (UI) thread; tool calls and events are
            // marshalled back to it explicitly.
            while (await connection.Transport.ReadLineAsync(connection.Token).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var document = JsonDocument.Parse(line);
                var message = document.RootElement.Clone();
                if (message.TryGetProperty("id", out var idElement))
                {
                    if (message.TryGetProperty("method", out _))
                    {
                        if (idElement.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                            DispatchServerRequest(connection, idElement.Clone(), message);
                        continue;
                    }
                    if (idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt64(out var id))
                        CompletePendingRequest(connection, id, message);
                    continue;
                }
                if (message.TryGetProperty("method", out var method) &&
                    method.ValueKind == JsonValueKind.String &&
                    _activeTurn is { } active &&
                    ReferenceEquals(active.Connection, connection))
                    active.Notifications.Writer.TryWrite((method.GetString(), message));
            }
            throw new InvalidOperationException($"Codex app-server closed its output stream. {connection.Transport.GetErrorSummary()}".Trim());
        }
        catch (OperationCanceledException) when (connection.Token.IsCancellationRequested) { }
        catch (Exception exception) { FailConnection(connection, exception); }
    }

    private static readonly object ServerErrorMarker = new();

    private static void CompletePendingRequest(Connection connection, long id, JsonElement message)
    {
        if (!connection.Pending.TryGetValue(id, out var completion)) return;
        if (message.TryGetProperty("error", out var error))
        {
            var detail = error.ValueKind == JsonValueKind.Object &&
                         error.TryGetProperty("message", out var text) &&
                         text.ValueKind == JsonValueKind.String
                ? text.GetString()
                : error.GetRawText();
            var exception = new InvalidOperationException($"Codex app-server: {detail}");
            exception.Data[ServerErrorMarker] = true;
            completion.TrySetException(exception);
        }
        else completion.TrySetResult(
            message.TryGetProperty("result", out var result) ? result.Clone() : Direct2dCad.AI.Contracts.CadJson.SerializeToElement(new { }));
    }

    private void DispatchServerRequest(Connection connection, JsonElement id, JsonElement message)
    {
        // Only dynamic CAD tool calls are served. Anything else (for example an approval request from a
        // future app-server) gets a JSON-RPC "method not found" error rather than a tool-shaped result.
        var method = message.GetProperty("method").ValueKind == JsonValueKind.String ? message.GetProperty("method").GetString() : null;
        if (method != "item/tool/call")
        {
            _ = ReplyMethodNotFoundAsync(connection, id, method);
            return;
        }
        var active = _activeTurn;
        if (active is null || !ReferenceEquals(active.Connection, connection) || !active.TryBeginTool(out var finished))
        {
            _ = ReplyToolFailureAsync(connection, id, "No active CAD turn accepts this request.");
            return;
        }
        _ = HandleServerRequestAsync(active, id, message, finished!);
    }

    private async Task HandleServerRequestAsync(ActiveTurn active, JsonElement id, JsonElement message, TaskCompletionSource finished)
    {
        try
        {
            (string ToolName, string Result) outcome;
            try { outcome = await RunToolCallAsync(active, message).ConfigureAwait(false); }
            catch (Exception exception)
            {
                await ReplyToolFailureAsync(active.Connection, id, $"Tool execution failed: {exception.Message}").ConfigureAwait(false);
                return;
            }
            await SendToolResultAsync(active, id, outcome.ToolName, outcome.Result).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The receipt was already written, or its failed write closed the connection.
        }
        finally { finished.TrySetResult(); }
    }

    // Throws only while nothing has run. Once the CAD tool has started, the result is its receipt,
    // or an interrupted receipt when it ended without one, exactly as AgentRunner reports it.
    private static async Task<(string ToolName, string Result)> RunToolCallAsync(ActiveTurn active, JsonElement message)
    {
        await active.Ready.Task.WaitAsync(active.Token).ConfigureAwait(false);
        if (!message.TryGetProperty("method", out var methodProp) ||
            methodProp.ValueKind != JsonValueKind.String ||
            methodProp.GetString() != "item/tool/call")
            throw new InvalidOperationException("Unsupported server request.");
        if (!message.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Missing tool call parameters.");
        if (!MatchesTurn(active, parameters, nestedTurn: false))
            throw new InvalidOperationException("The CAD tool request belongs to another thread or turn.");
        if (!parameters.TryGetProperty("namespace", out var ns) ||
            ns.ValueKind != JsonValueKind.String ||
            ns.GetString() != CadToolNamespace)
            throw new InvalidOperationException("Unsupported dynamic tool namespace.");
        if (active.Toolset is not { } toolset) throw new InvalidOperationException("CAD tools are disabled.");
        var name = parameters.GetProperty("tool").GetString() ?? throw new InvalidOperationException("Missing CAD tool name.");
        var callId = parameters.GetProperty("callId").GetString() ?? throw new InvalidOperationException("Missing CAD tool call id.");
        var arguments = parameters.TryGetProperty("arguments", out var args)
            ? args.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => "{}",
                JsonValueKind.String => string.IsNullOrWhiteSpace(args.GetString()) ? "{}" : args.GetString()!,
                _ => args.GetRawText()
            }
            : "{}";
        var call = new AiToolCall(callId, name, arguments);
        await active.ToolGate.WaitAsync(active.Token).ConfigureAwait(false);
        try
        {
            active.Token.ThrowIfCancellationRequested();
            // The approval prompt is UI, so it runs on the caller's context like the tool itself.
            if (await InvokeAsync(active.SynchronizationContext, () =>
                    AgentToolApprovalPolicy.RequestApprovalAsync(call, active.ApproveToolCall, active.Token), active.Token)
                    .ConfigureAwait(false) is { } declined)
                return (name, declined);

            var started = false;
            try
            {
                var result = await InvokeAsync(active.SynchronizationContext, () =>
                {
                    active.Token.ThrowIfCancellationRequested();
                    started = true;
                    return toolset.ExecuteAsync(call, active.Token);
                }, active.Token).ConfigureAwait(false);
                // Only an explicit receipt proves what happened once the turn was cancelled.
                return (name, active.Token.IsCancellationRequested && !AgentToolReceipts.HasExecutionReceipt(result)
                    ? AgentToolReceipts.Interrupted(cancelled: true)
                    : result);
            }
            catch (Exception exception) when (started)
            {
                // The call began and may have committed before it threw.
                return (name, AgentToolReceipts.Interrupted(exception is OperationCanceledException));
            }
        }
        finally { active.ToolGate.Release(); }
    }

    private async Task SendToolResultAsync(ActiveTurn active, JsonElement id, string toolName, string result)
    {
        var content = AiToolResultContent.Parse(result);
        try
        {
            // Shown even when the turn was cancelled meanwhile: a committed edit must stay visible.
            // The wait for the UI is bounded, so a dispatcher that has shut down never stalls DrainToolsAsync. The
            // report itself is not cancelled: cancelling it dropped the result of a tool whenever the UI thread was
            // busy for longer than the wait (the next tool call running there), and a busy thread shows it when free.
            var report = ReportAsync(
                active, new AgentRunEvent(AgentRunEventKind.ToolResult, content.Text, toolName), afterCancellation: true);
            using var waitLimit = new CancellationTokenSource();
            if (await Task.WhenAny(report, Task.Delay(ReplyTimeout, waitLimit.Token)).ConfigureAwait(false) == report)
            {
                waitLimit.Cancel();
                await report.ConfigureAwait(false);
            }
            else
            {
                _ = report.ContinueWith(static late => _ = late.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        finally
        {
            // Sent even after a cancellation, so the thread records what really happened.
            var items = new List<object> { new { type = "inputText", text = content.Text } };
            items.AddRange(content.Images.Select(image => new { type = "inputImage", imageUrl = image.DataUrl }));
            using var timeout = new CancellationTokenSource(ReplyTimeout);
            await WriteMessageAsync(active.Connection, new
            {
                id,
                result = new { contentItems = items, success = IsSuccessfulToolResult(content.Text) }
            }, timeout.Token).ConfigureAwait(false);
        }
    }

    private async Task ReplyMethodNotFoundAsync(Connection connection, JsonElement id, string? method)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ReplyTimeout);
            await WriteMessageAsync(connection, new
            {
                id,
                error = new { code = -32601, message = $"Direct2dCad does not handle '{method ?? "(none)"}' requests." }
            }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception) { /* Connection failure already invalidates its pending requests. */ }
    }

    private async Task ReplyToolFailureAsync(Connection connection, JsonElement id, string message)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ReplyTimeout);
            await WriteMessageAsync(connection, new
            {
                id,
                result = new
                {
                    contentItems = new[] { new { type = "inputText", text = message } },
                    success = false
                }
            }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception) { /* Connection failure already invalidates its pending requests. */ }
    }

    private async Task PumpTurnNotificationsAsync(ActiveTurn active)
    {
        try
        {
            // Notifications can precede the turn/start reply. Buffer them without blocking the reader.
            await active.Ready.Task.WaitAsync(active.Token).ConfigureAwait(false);
            await foreach (var (method, message) in active.Notifications.Reader.ReadAllAsync(active.Token).ConfigureAwait(false))
            {
                if (!message.TryGetProperty("params", out var parameters) ||
                    !MatchesTurn(active, parameters, method == "turn/completed")) continue;
                if (method == "item/completed" && parameters.TryGetProperty("item", out var item) &&
                    item.TryGetProperty("type", out var type) && type.GetString() == "agentMessage" &&
                    item.TryGetProperty("text", out var text) && !string.IsNullOrWhiteSpace(text.GetString()))
                {
                    await ReportAsync(active, new AgentRunEvent(AgentRunEventKind.AssistantMessage, text.GetString()!.Trim())).ConfigureAwait(false);
                    active.AssistantMessageCount++;
                }
                else if (method == "turn/completed")
                {
                    active.ProviderFinished = true;
                    var turn = parameters.GetProperty("turn");
                    var status = turn.TryGetProperty("status", out var state) ? state.GetString() : null;
                    if (status == "completed") active.Completion.TrySetResult(true);
                    else active.Completion.TrySetException(new InvalidOperationException(
                        $"Codex turn ended with status '{status}': {(turn.TryGetProperty("error", out var error) ? error.GetRawText() : status)}"));
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (active.Token.IsCancellationRequested) { }
        catch (Exception exception) { active.Completion.TrySetException(exception); }
    }

    private static bool MatchesTurn(ActiveTurn active, JsonElement parameters, bool nestedTurn)
    {
        if (!parameters.TryGetProperty("threadId", out var threadId) || threadId.ValueKind != JsonValueKind.String ||
            threadId.GetString() != active.ThreadId) return false;
        var turn = parameters;
        if (nestedTurn && !parameters.TryGetProperty("turn", out turn)) return false;
        return turn.TryGetProperty(nestedTurn ? "id" : "turnId", out var turnId) &&
               turnId.ValueKind == JsonValueKind.String && turnId.GetString() == active.TurnId;
    }

    private async Task InterruptTurnAsync(Connection connection, string threadId, string turnId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ReplyTimeout);
            await SendRequestAsync(connection, "turn/interrupt", new { threadId, turnId }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // A rejected or unanswered interrupt cannot leave an unowned remote turn running.
            FailConnection(connection, new InvalidOperationException("Unable to interrupt the Codex turn; its connection was closed.", exception));
        }
    }

    private static async Task ReportAsync(
        ActiveTurn active,
        AgentRunEvent agentEvent,
        bool afterCancellation = false,
        CancellationToken dispatchCancellation = default)
    {
        if (!afterCancellation) active.Token.ThrowIfCancellationRequested();
        if (active.ReportEvent is null) return;
        var effectiveDispatchToken = afterCancellation ? dispatchCancellation : active.Token;
        await InvokeAsync(active.SynchronizationContext, async () =>
        {
            if (!afterCancellation) active.Token.ThrowIfCancellationRequested();
            await active.ReportEvent(agentEvent);
            return true;
        }, effectiveDispatchToken).ConfigureAwait(false);
    }

    private static async Task<T> InvokeAsync<T>(
        SynchronizationContext? synchronizationContext,
        Func<Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        if (synchronizationContext is null || ReferenceEquals(SynchronizationContext.Current, synchronizationContext))
            return await action().ConfigureAwait(false);
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var invoked = 0;
        using var registration = cancellationToken.Register(() =>
        {
            if (Volatile.Read(ref invoked) == 0)
                completion.TrySetCanceled(cancellationToken);
        });
        try
        {
            synchronizationContext.Post(async _ =>
            {
                if (cancellationToken.IsCancellationRequested || Interlocked.Exchange(ref invoked, 1) != 0)
                {
                    completion.TrySetCanceled(cancellationToken);
                    return;
                }
                try { completion.TrySetResult(await action()); }
                catch (Exception exception) { completion.TrySetException(exception); }
            }, null);
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
        return await completion.Task.ConfigureAwait(false);
    }

    private void FailConnection(Connection connection, Exception exception)
    {
        if (_activeTurn is { } active && ReferenceEquals(active.Connection, connection))
            active.Completion.TrySetException(exception);
        connection.Fail(exception);
    }

    private static bool IsSuccessfulToolResult(string result)
    {
        try
        {
            using var document = JsonDocument.Parse(result);
            return document.RootElement.ValueKind != JsonValueKind.Object ||
                   !document.RootElement.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.False;
        }
        catch (JsonException) { return false; }
    }

    private static string NormalizeReasoningEffort(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "none" => "none",
            "minimal" => "minimal",
            "low" => "low",
            "high" => "high",
            "xhigh" => "xhigh",
            _ => "medium"
        };

    private static string NormalizeServiceTier(string value) =>
        string.Equals(value, "fast", StringComparison.OrdinalIgnoreCase) ? "fast" : "default";

    private static string NormalizeWorkingDirectory(string value) =>
        Directory.Exists(value) ? Path.GetFullPath(value) : Environment.CurrentDirectory;

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class Connection(ICodexAppServerTransport transport, string key)
    {
        private readonly CancellationTokenSource _cancellation = new();
        private int _failed;
        public ICodexAppServerTransport Transport { get; } = transport;
        public string Key { get; } = key;
        public CancellationToken Token => _cancellation.Token;
        public bool IsAlive => Volatile.Read(ref _failed) == 0;
        public Task? ReadLoop { get; set; }
        public ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> Pending { get; } = new();
        public void Fail(Exception exception)
        {
            if (Interlocked.Exchange(ref _failed, 1) != 0) return;
            foreach (var pending in Pending.Values) pending.TrySetException(exception);
            _cancellation.Cancel();
            try { Transport.Dispose(); }
            catch (Exception) { /* The connection is already invalidated; preserve its original failure. */ }
        }
    }

    private sealed class ActiveTurn : IDisposable
    {
        private readonly object _toolLock = new();
        private readonly List<Task> _tools = [];
        private readonly CancellationTokenSource _cancellation;
        private bool _stopping;
        public ActiveTurn(Connection connection, string threadId, IAgentToolset? toolset,
            Func<AgentToolApprovalRequest, CancellationToken, Task<bool>>? approveToolCall,
            Func<AgentRunEvent, ValueTask>? reportEvent, SynchronizationContext? synchronizationContext, CancellationToken token)
        {
            Connection = connection; ThreadId = threadId; Toolset = toolset; ApproveToolCall = approveToolCall;
            ReportEvent = reportEvent; SynchronizationContext = synchronizationContext;
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, connection.Token);
        }
        public Connection Connection { get; }
        public string ThreadId { get; }
        public string? TurnId { get; set; }
        public IAgentToolset? Toolset { get; }
        public Func<AgentToolApprovalRequest, CancellationToken, Task<bool>>? ApproveToolCall { get; }
        public Func<AgentRunEvent, ValueTask>? ReportEvent { get; }
        public SynchronizationContext? SynchronizationContext { get; }
        public CancellationToken Token => _cancellation.Token;
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Channel<(string? Method, JsonElement Message)> Notifications { get; } = Channel.CreateUnbounded<(string?, JsonElement)>();
        public Task NotificationPump { get; set; } = Task.CompletedTask;
        public SemaphoreSlim ToolGate { get; } = new(1, 1);
        public int AssistantMessageCount { get; set; }
        public bool ProviderFinished { get; set; }
        public bool TryBeginTool(out TaskCompletionSource? finished)
        {
            lock (_toolLock)
            {
                finished = null;
                if (_stopping || Completion.Task.IsCompleted || Token.IsCancellationRequested) return false;
                finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _tools.Add(finished.Task);
                return true;
            }
        }
        public void Stop()
        {
            lock (_toolLock) _stopping = true;
            _cancellation.Cancel();
            Notifications.Writer.TryComplete();
        }
        public Task DrainToolsAsync() { lock (_toolLock) return Task.WhenAll(_tools); }
        public void Dispose() { _cancellation.Dispose(); ToolGate.Dispose(); }
    }
}
