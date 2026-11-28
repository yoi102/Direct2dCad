using Direct2dCad.AI.Contracts;

namespace Direct2dCad.Agent;

public sealed class AgentRunner(IAiChatClient chatClient) : IAgentRunner
{
    public async Task<AgentRunResult> RunAsync(
        AgentRunRequest request,
        Func<AgentRunEvent, ValueTask>? reportEvent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Validate(request);

        var selectedTools = SelectInitialTools(request);
        var deltas = reportEvent is null ? null : new AssistantDeltaRelay(reportEvent, SynchronizationContext.Current);
        var contextWindowTokens = NormalizeContextWindow(request.ContextWindowTokens);
        var systemPrompt = $"{request.SystemPrompt.TrimEnd()}\n\n{AgentToolApprovalPolicy.ModelInstructions}";

        for (var round = 0; round < request.MaximumToolRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CompletionAttempt attempt;
            try
            {
                attempt = await CompleteWithContextRetryAsync(
                    request,
                    systemPrompt,
                    selectedTools,
                    contextWindowTokens,
                    reportEvent,
                    deltas,
                    cancellationToken);
            }
            finally
            {
                deltas?.Reset();
            }
            cancellationToken.ThrowIfCancellationRequested();
            contextWindowTokens = attempt.ContextWindowTokens;
            var completion = attempt.Completion;
            if (completion.IncompleteReason is { } incomplete)
                completion = completion with { Content = MarkCutOff(completion.Content, incomplete) };

            request.Conversation.AddAssistant(completion);
            var images = new List<(string ToolName, IReadOnlyList<AiChatContentPart> Parts)>();
            var replied = 0;
            var executing = false;
            Exception? failure = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(completion.Content))
                {
                    await ReportAsync(reportEvent, new AgentRunEvent(
                        AgentRunEventKind.AssistantMessage, completion.Content.Trim()));
                }
                if (completion.IncompleteReason is { } reason)
                {
                    await ReportAsync(reportEvent, new AgentRunEvent(
                        AgentRunEventKind.ResponseIncomplete, DescribeIncomplete(reason, attempt.MaxOutputTokens)));
                }

                if (completion.ToolCalls.Count == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return new AgentRunResult(completion.Model, contextWindowTokens,
                        string.IsNullOrWhiteSpace(completion.Content));
                }

                if (request.Toolset is null)
                    throw new InvalidOperationException("The model requested tools, but no agent toolset is available.");

                foreach (var toolCall in completion.ToolCalls)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string result;
                    if (completion.IncompleteReason is { } cutOff && !AgentToolReceipts.IsJsonObject(toolCall.ArgumentsJson))
                    {
                        // Running the fragment would only fail validation, and the model would send
                        // the same oversized call again. Tell it why, so it can split the work.
                        result = AgentToolReceipts.OutputCutOff(cutOff, attempt.MaxOutputTokens);
                    }
                    else if (toolCall.Name == AgentToolDiscovery.Name)
                    {
                        executing = true;
                        var discovered = AgentToolDiscovery.Execute(request.Toolset, toolCall.ArgumentsJson);
                        result = discovered.Result;
                        selectedTools = new[] { AgentToolDiscovery.Definition }.Concat(discovered.Tools).Concat(selectedTools)
                            .DistinctBy(tool => tool.Name).ToArray();
                    }
                    else if (await AgentToolApprovalPolicy.RequestApprovalAsync(
                                 toolCall, request.ApproveToolCall, cancellationToken) is { } declined)
                    {
                        result = declined;
                    }
                    else
                    {
                        executing = true;
                        result = await request.Toolset.ExecuteAsync(toolCall, cancellationToken);
                    }
                    if (cancellationToken.IsCancellationRequested && !AgentToolReceipts.HasExecutionReceipt(result))
                        cancellationToken.ThrowIfCancellationRequested();
                    // A returned receipt is an execution fact even when cancellation raced with it.
                    var content = request.Conversation.AddToolResult(toolCall, result);
                    replied++;
                    executing = false;
                    if (content.Images.Count > 0) images.Add((toolCall.Name, content.Images));
                    await ReportAsync(reportEvent, new AgentRunEvent(
                        AgentRunEventKind.ToolResult, content.Text, toolCall.Name));
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            catch (Exception exception) { failure = exception; throw; }
            finally
            {
                // Keep completed receipts and finish the protocol exchange, without executing
                // pending calls. An interrupted call can have committed before throwing.
                var cancelled = failure is OperationCanceledException;
                for (var i = replied; i < completion.ToolCalls.Count; i++)
                {
                    request.Conversation.AddToolResult(completion.ToolCalls[i], executing && i == replied
                        ? AgentToolReceipts.Interrupted(cancelled)
                        : AgentToolReceipts.NotExecuted(cancelled));
                }
                // Providers require contiguous tool replies before image-bearing user messages.
                foreach (var item in images) request.Conversation.AddToolImages(item.ToolName, item.Parts);
            }
        }

        throw new InvalidOperationException("The model exceeded the maximum number of agent tool rounds.");
    }

    // The streamed text already showed the reply; the stored and final text say where it stopped,
    // so neither the user nor the model takes the fragment for a whole answer.
    private static string? MarkCutOff(string? content, AiChatIncompleteReason reason) =>
        string.IsNullOrWhiteSpace(content)
            ? content
            : content.TrimEnd() + (reason == AiChatIncompleteReason.OutputTokenLimit
                ? "\n[Reply cut off at the output-token limit.]"
                : "\n[Reply cut off: the response stream ended early.]");

    private static string DescribeIncomplete(AiChatIncompleteReason reason, int maxOutputTokens) =>
        reason == AiChatIncompleteReason.OutputTokenLimit
            ? $"The model's reply was cut off: it reached the output-token limit of {maxOutputTokens} tokens."
            : "The model's reply is incomplete: the server closed the response stream before the model finished.";

    private async Task<CompletionAttempt> CompleteWithContextRetryAsync(
        AgentRunRequest request,
        string systemPrompt,
        IReadOnlyList<AiToolDefinition> selectedTools,
        int contextWindowTokens,
        Func<AgentRunEvent, ValueTask>? reportEvent,
        AssistantDeltaRelay? deltas,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var aggressive = attempt > 0;
            var context = AgentRequestContextBuilder.Build(
                systemPrompt,
                request.Conversation.Messages,
                selectedTools,
                contextWindowTokens,
                aggressive);
            try
            {
                var completion = await chatClient.CompleteAsync(
                    new AiChatRequest(
                        request.Endpoint,
                        request.Model,
                        context.Messages,
                        context.Tools,
                        request.Temperature,
                        context.MaxOutputTokens,
                        deltas is null ? null : deltas.OnDelta),
                    cancellationToken);
                return new CompletionAttempt(completion, contextWindowTokens, context.MaxOutputTokens);
            }
            catch (AiContextWindowExceededException exception) when (attempt == 0)
            {
                deltas?.Reset();
                if (exception.ContextWindowTokens is { } reportedContext)
                    contextWindowTokens = NormalizeContextWindow(reportedContext);

                await ReportAsync(
                    reportEvent,
                    new AgentRunEvent(
                        AgentRunEventKind.ContextReduced,
                        ContextWindowTokens: contextWindowTokens));
            }
        }

        throw new InvalidOperationException("The agent request could not fit in the configured context window.");
    }

    private static IReadOnlyList<AiToolDefinition> SelectInitialTools(AgentRunRequest request)
    {
        if (request.Toolset is null) return [];
        var selected = request.Toolset.SelectTools(request.UserPrompt).AsEnumerable();
        var prompt = request.UserPrompt.Trim();
        var continuation = new[] { "继续", "接着", "然后", "同样", "刚才", "上一个", "这个", "那个", "它" }
            .Any(term => prompt.Contains(term, StringComparison.Ordinal)) ||
            System.Text.RegularExpressions.Regex.IsMatch(
                prompt, @"\b(continue|go\s+on|same|that|it)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (continuation)
        {
            var previous = request.Conversation.Messages
                .Where(
                    message => message.Role == AiChatRole.User
                        && !message.IsToolResultAttachment
                        && message.Content is not null
                        && message.Content != request.UserPrompt)
                .TakeLast(4).Reverse();
            var previousTools = previous.SelectMany(message => request.Toolset.SelectTools(message.Content!));
            var calledNames = request.Conversation.Messages.SelectMany(message => message.ToolCalls ?? [])
                .TakeLast(12)
                .Select(call => call.Name)
                .ToHashSet(StringComparer.Ordinal);
            selected = request.Toolset.ToolDefinitions.Where(tool => calledNames.Contains(tool.Name)).Concat(previousTools).Concat(selected);
        }
        return new[] { AgentToolDiscovery.Definition }.Concat(selected).DistinctBy(tool => tool.Name).ToArray();
    }

    private static void Validate(AgentRunRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Model);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SystemPrompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.UserPrompt);
        ArgumentNullException.ThrowIfNull(request.Conversation);
        if (request.MaximumToolRounds <= 0)
            throw new ArgumentOutOfRangeException(nameof(request.MaximumToolRounds));
    }

    private static int NormalizeContextWindow(int value) =>
        Math.Clamp(
            value,
            AiAssistantSettings.MinimumContextWindowTokens,
            AiAssistantSettings.MaximumContextWindowTokens);

    private static ValueTask ReportAsync(
        Func<AgentRunEvent, ValueTask>? reportEvent,
        AgentRunEvent agentEvent) =>
        reportEvent?.Invoke(agentEvent) ?? ValueTask.CompletedTask;

    /// <summary>
    /// Forwards streamed text to the caller's synchronization context (the UI thread) without
    /// blocking the network reader: pieces that arrive while a post is pending are coalesced.
    /// </summary>
    private sealed class AssistantDeltaRelay(
        Func<AgentRunEvent, ValueTask> reportEvent,
        SynchronizationContext? synchronizationContext)
    {
        private readonly Lock _gate = new();
        private readonly System.Text.StringBuilder _pending = new();
        private bool _scheduled;
        private int _generation;

        public ValueTask OnDelta(string delta)
        {
            if (synchronizationContext is null)
                return reportEvent(new AgentRunEvent(AgentRunEventKind.AssistantDelta, delta));

            int generation;
            lock (_gate)
            {
                _pending.Append(delta);
                if (_scheduled)
                    return ValueTask.CompletedTask;
                _scheduled = true;
                generation = _generation;
            }
            synchronizationContext.Post(static state =>
            {
                var (relay, generation) = ((AssistantDeltaRelay, int))state!;
                relay.Flush(generation);
            }, (this, generation));
            return ValueTask.CompletedTask;
        }

        // Called once the completion is in hand (or abandoned): text not yet shown is dropped,
        // because the final AssistantMessage or a retry supersedes it.
        public void Reset()
        {
            lock (_gate)
            {
                _pending.Clear();
                _scheduled = false;
                _generation++;
            }
        }

        private void Flush(int generation)
        {
            string text;
            lock (_gate)
            {
                if (generation != _generation)
                    return;
                text = _pending.ToString();
                _pending.Clear();
                _scheduled = false;
            }
            if (text.Length == 0)
                return;
            try
            {
                var pending = reportEvent(new AgentRunEvent(AgentRunEventKind.AssistantDelta, text));
                if (!pending.IsCompletedSuccessfully)
                {
                    _ = pending.AsTask().ContinueWith(
                        static task => _ = task.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
            catch (Exception)
            {
                // Delta relay callbacks run asynchronously on the UI context; never crash it if the UI closed.
            }
        }
    }

    private sealed record CompletionAttempt(
        AiChatCompletion Completion,
        int ContextWindowTokens,
        int MaxOutputTokens);
}
