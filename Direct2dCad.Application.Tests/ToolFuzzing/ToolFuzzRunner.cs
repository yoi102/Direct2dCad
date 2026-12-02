using System.Text.Json;
using System.Text.RegularExpressions;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Application.Tools;
using Direct2dCad.Mcp;

namespace Direct2dCad.Application.Tests.ToolFuzzing;

/// <summary>A broken invariant, with the call that broke it.</summary>
internal sealed record FuzzViolation(string Invariant, FuzzCase Case, string Detail)
{
    public override string ToString() => $"[{Invariant}] {Case}\n    {Detail}";
}

/// <summary>What one tool's fuzz run did.</summary>
internal sealed class ToolFuzzReport
{
    public required string Tool { get; init; }
    public int Calls { get; set; }
    public int McpCalls { get; set; }
    public int Successes { get; set; }
    public int Errors { get; set; }
    public List<FuzzViolation> Violations { get; } = [];
}

/// <summary>The outcome of the same call made through MCP tools/call.</summary>
/// <remarks>A JSON-RPC error instead of a tool result says whether it answered the request's id, and why.</remarks>
internal sealed record McpOutcome(bool? IsError, string Body, bool AnswersRequest = false, string? RpcError = null);

/// <summary>
/// Executes generated calls against a seeded workspace and checks the invariants every tool must keep:
/// (a) no exception escapes, (b) an error changes nothing and adds no history, (c) a reported change is
/// real and one undo restores the previous state exactly, (d) a success that changed nothing says so,
/// (e) all resulting geometry is finite, (f) validation errors name the offending argument, (g) the
/// executor never fails with an internal exception on input the validator accepted. The same call
/// through MCP must report isError exactly when the tool reported an error.
/// </summary>
internal sealed partial class ToolFuzzRunner(FuzzWorkspace workspace, Func<string, string, Task<McpOutcome>>? mcp, TimeSpan callTimeout)
{
    private bool _dirty;
    // The last captured state while nothing has changed since, so the next call need not capture it again.
    private WorkspaceSnapshot? _known;
    // The state the last direct call started from; its MCP twin starts from the same selection.
    private WorkspaceSnapshot? _directStart;
    private readonly Dictionary<int, bool> _succeeded = [];

    private void Reset()
    {
        workspace.Reset();
        _dirty = false;
        _known = null;
    }

    private WorkspaceSnapshot Current() => _known ?? WorkspaceSnapshot.Capture(workspace);

    public async Task<ToolFuzzReport> RunAsync(string tool, IReadOnlyList<FuzzCase> cases)
    {
        var report = new ToolFuzzReport { Tool = tool };
        var freshBases = cases.Where(item => item.Expectation == FuzzExpectation.SameAsBase).Select(item => item.BaseIndex!.Value).ToHashSet();
        var baseOutcomes = new Dictionary<int, (bool Success, string Content)>();
        _succeeded.Clear();
        Reset();
        _dirty = false;
        foreach (var item in cases)
        {
            var needsFresh = freshBases.Contains(item.Index) || item.Expectation == FuzzExpectation.SameAsBase;
            if (_dirty || needsFresh) Reset();
            if (UnsafePath(item.Arguments) is { } unsafePath)
            {
                report.Violations.Add(new("generator", item, $"refused to run a call that names a path outside the sandbox: {unsafePath}"));
                continue;
            }
            var outcome = await RunDirectAsync(item, report);
            if (outcome is not null) _succeeded[item.Index] = outcome.Value.Success;
            if (outcome is null) return report;
            if (freshBases.Contains(item.Index)) baseOutcomes[item.Index] = (outcome.Value.Success, outcome.Value.Content);
            if (item.Expectation == FuzzExpectation.SameAsBase && baseOutcomes.TryGetValue(item.BaseIndex!.Value, out var expected))
            {
                if (expected.Success != outcome.Value.Success)
                    report.Violations.Add(new("equivalence", item, $"base succeeded={expected.Success} but this spelling succeeded={outcome.Value.Success}: {outcome.Value.Result}"));
                else if (expected.Success && MaskVolatile(expected.Content) != MaskVolatile(outcome.Value.Content))
                    report.Violations.Add(new("equivalence", item, "the drawing differs from the base call's result: " +
                        Difference(expected.Content, outcome.Value.Content)));
            }
            if (mcp is not null && item.Arguments.TrimStart().StartsWith('{'))
                await RunMcpAsync(item, outcome.Value.Success, report);
        }
        return report;
    }

    private async Task<(bool Success, string Content, string Result)?> RunDirectAsync(FuzzCase item, ToolFuzzReport report)
    {
        var before = Current();
        _directStart = before;
        _known = null;
        string text;
        try
        {
            var executor = new CadWorkspaceToolExecutor(workspace, workspace);
            var call = new AiToolCall(Guid.NewGuid().ToString("N"), item.Tool, item.Arguments);
            text = await Task.Run(() => executor.ExecuteAsync(call, CancellationToken.None)).WaitAsync(callTimeout);
        }
        catch (TimeoutException)
        {
            report.Violations.Add(new("a-timeout", item, $"the call did not finish within {callTimeout.TotalSeconds:0} s; the rest of this tool's run is skipped"));
            return null;
        }
        catch (Exception exception)
        {
            report.Violations.Add(new("a-throws", item, $"{exception.GetType().Name}: {exception.Message}"));
            Reset();
            return (false, "", "");
        }
        report.Calls++;

        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(text);
            root = document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            report.Violations.Add(new("a-structure", item, $"result is not JSON: {exception.Message}"));
            _dirty = true;
            return (false, "", text);
        }
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("success", out var flag) ||
            flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            report.Violations.Add(new("a-structure", item, "result has no boolean success: " + Clip(text)));
            _dirty = true;
            return (false, "", text);
        }
        var success = flag.GetBoolean();
        var after = WorkspaceSnapshot.Capture(workspace);
        var (areas, description) = WorkspaceSnapshot.Compare(before, after);
        var accepted = ValidatorAccepts(item);

        if (!success)
        {
            report.Errors++;
            var error = root.TryGetProperty("error", out var message) && message.ValueKind == JsonValueKind.String ? message.GetString()! : "";
            if (areas != StateArea.None)
                report.Violations.Add(new("b-error-changed-state", item, $"error '{Clip(error)}' but {areas}: {description}"));
            // Only a mutation of a call that worked isolates the offending argument; otherwise the error may be about the base.
            if (item.Expectation == FuzzExpectation.Rejected && item.Offending is { } offending && offending != "$" &&
                (item.BaseIndex is not { } baseIndex || _succeeded.GetValueOrDefault(baseIndex)) &&
                !NamesArgument(error + " " + (root.TryGetProperty("code", out var code) ? code.ToString() : ""), offending))
                report.Violations.Add(new("f-unnamed-argument", item, $"error does not name '{offending}': {Clip(error)}"));
            if (accepted && InternalError(error) is { } leak)
                report.Violations.Add(new("g-internal-error", item, $"validator accepted the call but the executor failed with an internal error ({leak}): {Clip(error)}"));
            if (areas != StateArea.None) _dirty = true;
            else _known = after;
            return (false, after.Documents.Values.Select(state => state.Content).Aggregate("", string.Concat), text);
        }

        report.Successes++;
        if (item.Expectation == FuzzExpectation.Rejected)
            report.Violations.Add(new("accepted-invalid", item, $"invalid input succeeded ({(areas == StateArea.None ? "nothing changed" : areas.ToString())}): {Clip(text)}"));
        foreach (var (id, state) in after.Documents)
            if (state.NonFiniteValue is { } value)
                report.Violations.Add(new("e-non-finite", item, $"{id} holds a non-finite value at {value}"));

        var content = after.Documents.Values.Select(state => state.Content).Aggregate("", string.Concat);
        if (areas == StateArea.None)
        {
            // operation=list is the read-only mode of a tool that can also modify.
            if (!CadMcpToolCatalog.ReadOnlyTools.Contains(item.Tool) && !SaysNoChange(root) &&
                !item.Arguments.Contains("\"operation\":\"list\"", StringComparison.Ordinal))
                report.Violations.Add(new("d-silent-no-op", item, "succeeded without changing anything and without saying so: " + Clip(text)));
            _known = after;
            return (true, content, text);
        }
        if (CadMcpToolCatalog.ReadOnlyTools.Contains(item.Tool) && (areas & ~(StateArea.Selection)) != StateArea.None)
            report.Violations.Add(new("read-only-changed-state", item, $"{areas}: {description}"));

        CheckUndo(item, before, after, report);
        if (StateDiffersFrom(before)) _dirty = true;
        return (true, content, text);
    }

    /// <summary>(c): a document change has exactly one undo step that restores the previous content.</summary>
    private void CheckUndo(FuzzCase item, WorkspaceSnapshot before, WorkspaceSnapshot after, ToolFuzzReport report)
    {
        foreach (var (id, previous) in before.Documents)
        {
            if (!after.Documents.TryGetValue(id, out var current)) continue;
            var changed = WorkspaceSnapshot.CompareDocument(previous, current, out var text);
            var session = (CadToolDocumentSession)workspace.GetRequiredDocument(id).Session;
            if ((changed & StateArea.Content) != 0 && (changed & StateArea.UndoHistory) == 0)
                report.Violations.Add(new("c-change-without-undo", item, $"{id} content changed without an undo step: {text}"));
            if ((changed & StateArea.UndoHistory) != 0 && (changed & StateArea.Content) == 0 && item.Tool is not ("undo" or "redo"))
                report.Violations.Add(new("c-undo-without-change", item, $"{id} gained undo history but its content did not change: {text}"));
            if ((changed & (StateArea.Content | StateArea.UndoHistory)) == 0) continue;

            var commands = session.CadEditor.DocumentCommands;
            try
            {
                if (item.Tool == "undo") commands.Redo();
                else commands.Undo();
            }
            catch (Exception exception)
            {
                report.Violations.Add(new("c-undo-failed", item, $"{id}: {exception.GetType().Name}: {exception.Message}"));
                _dirty = true;
                continue;
            }
            var restored = WorkspaceSnapshot.CaptureDocument(session);
            if (restored.Content != previous.Content)
                report.Violations.Add(new("c-undo-mismatch", item, $"{id}: one {(item.Tool == "undo" ? "redo" : "undo")} did not restore the previous content: " +
                    Difference(previous.Content, restored.Content)));
            else if (item.Tool is not ("undo" or "redo") && !ReferenceEquals(restored.UndoToken, previous.UndoToken))
                report.Violations.Add(new("c-undo-mismatch", item, $"{id}: one undo restored the content but not the previous undo position ({previous.UndoCount} -> {current.UndoCount} -> {restored.UndoCount})"));
        }
    }

    private bool StateDiffersFrom(WorkspaceSnapshot before)
    {
        var now = WorkspaceSnapshot.Capture(workspace);
        _known = now;
        var (areas, _) = WorkspaceSnapshot.Compare(before, now);
        // A selection change or a redo entry left by the undo check does not affect the next case.
        return (areas & ~(StateArea.Selection | StateArea.UndoHistory | StateArea.EditorHistory)) != StateArea.None;
    }

    private async Task RunMcpAsync(FuzzCase item, bool directSuccess, ToolFuzzReport report)
    {
        if (_dirty) Reset();
        RestoreDirectSelection();
        var before = Current();
        _known = null;
        McpOutcome outcome;
        try
        {
            outcome = await mcp!(item.Tool, item.Arguments).WaitAsync(callTimeout);
        }
        catch (Exception exception)
        {
            report.Violations.Add(new("mcp-throws", item, $"{exception.GetType().Name}: {exception.Message}"));
            Reset();
            return;
        }
        report.McpCalls++;
        var after = WorkspaceSnapshot.Capture(workspace);
        var (areas, description) = WorkspaceSnapshot.Compare(before, after);
        if (outcome.IsError is null && item.Kind == "invalid-duplicate-key" && !directSuccess)
        {
            // Duplicate names are refused before the SDK can silently keep one value, as a JSON-RPC error.
            // That is fine as long as the client can tell which request failed and why.
            if (!outcome.AnswersRequest)
                report.Violations.Add(new("mcp-error-without-id", item, "the protocol error does not carry the request id: " + Clip(outcome.Body)));
            else if (item.Offending is { } duplicate && !NamesArgument(outcome.RpcError ?? "", duplicate))
                report.Violations.Add(new("f-unnamed-argument", item, $"MCP error does not name the duplicated '{duplicate}': {Clip(outcome.Body)}"));
        }
        else if (outcome.IsError is null)
            report.Violations.Add(new("mcp-no-result", item, "tools/call returned no tool result: " + Clip(outcome.Body)));
        else if (outcome.IsError.Value == directSuccess)
            report.Violations.Add(new("mcp-isError-mismatch", item, $"direct success={directSuccess} but MCP isError={outcome.IsError}: {Clip(outcome.Body)}"));
        if (outcome.IsError != false && areas != StateArea.None)
            report.Violations.Add(new("mcp-error-changed-state", item, $"{areas}: {description}"));
        if (areas == StateArea.None) { _known = after; return; }
        // Restore with one undo per changed document; anything else needs a fresh workspace.
        foreach (var (id, previous) in before.Documents)
        {
            if (!after.Documents.TryGetValue(id, out var current) || previous.Content == current.Content) continue;
            var commands = ((CadToolDocumentSession)workspace.GetRequiredDocument(id).Session).CadEditor.DocumentCommands;
            try { if (item.Tool == "undo") commands.Redo(); else commands.Undo(); }
            catch (Exception) { _dirty = true; }
        }
        if (StateDiffersFrom(before)) _dirty = true;
    }

    /// <summary>
    /// A direct call may select what it created; its undo then leaves that selection behind, and a selection-fallback
    /// call through MCP would act on other entities than the direct call did. The MCP twin starts from the same selection.
    /// </summary>
    private void RestoreDirectSelection()
    {
        if (_directStart is not { } start) return;
        foreach (var (id, state) in start.Documents)
        {
            if (!workspace.GetDocuments().Any(document => document.DocumentId == id)) continue;
            var editor = ((CadToolDocumentSession)workspace.GetRequiredDocument(id).Session).CadEditor;
            var selection = state.Selection.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(value => new Direct2dCad.Db.EntityId(long.Parse(value, System.Globalization.CultureInfo.InvariantCulture)))
                .Where(entityId => editor.Document.TryGetEntity(entityId, out var entity) && entity is { IsErased: false })
                .ToArray();
            if (editor.Selection.EntityIds.SetEquals(selection)) continue;
            editor.Selection.Replace(selection);
            _known = null;
        }
    }

    private static bool ValidatorAccepts(FuzzCase item)
    {
        try
        {
            using var document = JsonDocument.Parse(item.Arguments);
            CadToolSchemaValidator.NormalizeAndValidate(item.Tool, document.RootElement, CadWorkspaceToolExecutor.ToolDefinitions);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException) { return false; }
    }

    private string? UnsafePath(string arguments)
    {
        foreach (Match match in QuotedString().Matches(arguments))
        {
            string value;
            try { value = JsonSerializer.Deserialize<string>(match.Value)!; }
            catch (JsonException) { continue; }
            if (value.Length < 3 || !(Path.IsPathRooted(value) || value.StartsWith(@"\\", StringComparison.Ordinal))) continue;
            string full;
            try { full = Path.GetFullPath(value); }
            catch (Exception) { return value; }
            if (!full.StartsWith(workspace.WorkDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return value;
        }
        return null;
    }

    [GeneratedRegex("\"(?:[^\"\\\\]|\\\\.)*\"")]
    private static partial Regex QuotedString();

    /// <summary>
    /// The default messages of exceptions that only escape when code meets a state it did not expect.
    /// A tool must turn such cases into its own explanation instead.
    /// </summary>
    private static readonly string[] InternalMessages =
    [
        "was not present in the dictionary", "Object reference not set to an instance", "Unable to cast object",
        "Specified cast is not valid", "Index was outside the bounds", "Index was out of range", "Sequence contains",
        "Nullable object must have a value", "Arithmetic operation resulted in an overflow", "Input string was not in a correct format",
        "The input string", "requires an element of type", "Operation is not valid due to the current state",
        "Value cannot be null", "Specified argument was out of the range of valid values", "Exception of type",
        "cannot be written as valid JSON", "Unrecognized Guid format", "Guid should contain", "Collection was modified",
        "Attempted to divide by zero", "Requested value", "could not be converted to", "Cannot access a disposed object",
        "An item with the same key has already been added", "Stack empty", "Queue empty"
    ];

    internal static string? InternalError(string error) =>
        InternalMessages.FirstOrDefault(pattern => error.Contains(pattern, StringComparison.Ordinal) &&
            !(pattern is "NaN" or "Infinity" && error.Contains("finite", StringComparison.OrdinalIgnoreCase)));

    private static bool NamesArgument(string error, string offending)
    {
        foreach (var token in offending.Split('|'))
        {
            if (error.Contains(token, StringComparison.OrdinalIgnoreCase)) return true;
            // "entity_ids" is also named by "entity_id" or "entity"; "source_document_id" by "source document".
            var spaced = token.Replace('_', ' ');
            if (error.Contains(spaced, StringComparison.OrdinalIgnoreCase)) return true;
            if (token.EndsWith("_ids", StringComparison.Ordinal) && error.Contains(token[..^1], StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static readonly string[] ChangeFlags =
        ["changed", "modified", "applied", "updated", "deleted", "created", "saved", "closed", "exported", "moved", "renamed", "cleared", "selected", "activated"];

    /// <summary>True when the result admits that the call left everything as it was.</summary>
    internal static bool SaysNoChange(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var name = property.Name.ToLowerInvariant();
                    var value = property.Value;
                    if (name is "unchanged" or "no_op" or "noop" or "already_active" or "already" && value.ValueKind == JsonValueKind.True) return true;
                    if (ChangeFlags.Any(flag => name == flag || name == flag + "_count" || name == "changed_" + flag) &&
                        (value.ValueKind == JsonValueKind.False || value.ValueKind == JsonValueKind.Number && value.GetDouble() == 0))
                        return true;
                    if (SaysNoChange(value)) return true;
                }
                return false;
            case JsonValueKind.Array:
                return element.EnumerateArray().Any(SaysNoChange);
            case JsonValueKind.String:
                var text = element.GetString()!;
                return text.Contains("no change", StringComparison.OrdinalIgnoreCase) || text.Contains("unchanged", StringComparison.OrdinalIgnoreCase) ||
                       text.Contains("already", StringComparison.OrdinalIgnoreCase) || text.Contains("nothing", StringComparison.OrdinalIgnoreCase);
            default:
                return false;
        }
    }

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();

    private static string MaskVolatile(string content) => GuidPattern().Replace(content, "<guid>");

    private static string Difference(string left, string right)
    {
        var index = 0;
        while (index < left.Length && index < right.Length && left[index] == right[index]) index++;
        var start = Math.Max(0, index - 100);
        static string Part(string text, int start) => text.Length <= start ? "" : text.Substring(start, Math.Min(220, text.Length - start));
        return $"at {index}: «{Part(left, start)}» vs «{Part(right, start)}»";
    }

    private static string Clip(string text) => text.Length <= 500 ? text : text[..500] + "…";
}
