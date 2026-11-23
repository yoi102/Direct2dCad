using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Direct2dCad.Application.Tools;
using Direct2dCad.Db.Cad;
using Direct2dCad.Editor;
using Direct2dCad.IO;

namespace Direct2dCad.Application.Tests.ToolFuzzing;

/// <summary>The independently comparable parts of a workspace's state.</summary>
[Flags]
internal enum StateArea
{
    None = 0,
    Content = 1,
    UndoHistory = 2,
    EditorHistory = 4,
    Session = 8,
    Selection = 16,
    Workspace = 32,
    Files = 64
}

/// <summary>A canonical copy of one document: its persisted content plus the live editing state.</summary>
internal sealed record DocumentState(
    string Content,
    string Session,
    string Selection,
    object UndoToken,
    int UndoCount,
    int RedoCount,
    int EditorUndoCount,
    int EditorRedoCount,
    string? NonFiniteValue);

/// <summary>
/// An exact, canonical snapshot of a fuzz workspace. Document content is the persisted model the file
/// format writes (every section, every field), minus erased entities that only exist as undo payloads.
/// </summary>
internal sealed record WorkspaceSnapshot(string Workspace, string Files, IReadOnlyDictionary<string, DocumentState> Documents)
{
    private static readonly MethodInfo CreateSectionPayloads = typeof(CadDocumentStorage).GetMethod(
        "CreateSectionPayloads", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new MissingMethodException(nameof(CadDocumentStorage), "CreateSectionPayloads");

    private static readonly JsonSerializerOptions ContentOptions = new()
    {
        IncludeFields = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        MaxDepth = 256
    };

    private static readonly JsonSerializerOptions StrictOptions = new()
    {
        IncludeFields = true,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        MaxDepth = 256
    };

    public static WorkspaceSnapshot Capture(FuzzWorkspace workspace)
    {
        var documents = new SortedDictionary<string, DocumentState>(StringComparer.Ordinal);
        foreach (var document in workspace.GetDocuments())
            documents[document.DocumentId] = CaptureDocument((CadToolDocumentSession)document.Session);
        var meta = new JsonObject
        {
            ["documents"] = new JsonArray(workspace.GetDocuments().Select(document => (JsonNode)new JsonObject
            {
                ["id"] = document.DocumentId, ["name"] = document.Name, ["path"] = document.FilePath,
                ["active"] = document.IsActive, ["modified"] = document.IsModified
            }).ToArray()),
            ["settings"] = workspace.Settings.DeepClone(),
            ["recovery"] = new JsonArray(workspace.Recovery.Select(entry => (JsonNode)entry.RecoveryId).ToArray()),
            ["printed"] = workspace.PrintCount
        };
        return new(meta.ToJsonString(), CaptureFiles(workspace.WorkDirectory), documents);
    }

    public static DocumentState CaptureDocument(CadToolDocumentSession session)
    {
        var editor = session.CadEditor;
        var content = new StringBuilder();
        string? nonFinite = null;
        var erasedIds = editor.Document.Entities.Values
            .Where(entity => entity.IsErased)
            .Select(entity => entity.Id.Value)
            .ToHashSet();
        foreach (var payload in (IEnumerable)CreateSectionPayloads.Invoke(null, [editor.Document])!)
        {
            var type = payload.GetType();
            var kind = type.GetProperty("Kind")!.GetValue(payload)!.ToString()!;
            var value = type.GetProperty("Payload")!.GetValue(payload)!;
            string section;
            try
            {
                // Strict number handling throws on NaN and infinities, so finite content costs nothing extra.
                section = JsonSerializer.Serialize(value, value.GetType(), StrictOptions);
            }
            catch (ArgumentException)
            {
                nonFinite ??= FindNonFinite(value, kind, 0, new HashSet<object>(ReferenceEqualityComparer.Instance)) ?? kind;
                section = JsonSerializer.Serialize(value, value.GetType(), ContentOptions);
            }
            if (kind == "Blocks" && erasedIds.Count > 0)
                section = RemoveErasedFromEntityOrders(section, erasedIds);
            if (section.Contains("\"IsErased\":true", StringComparison.Ordinal) ||
                section.Contains("\\u0022IsErased\\u0022:true", StringComparison.Ordinal))
            {
                var node = JsonNode.Parse(section);
                RemoveErased(node);
                section = node!.ToJsonString();
                // The file format writes the Regions section only when it holds a region, so one that
                // holds only erased regions is the same drawing as one without the section.
                if (kind == "Regions" && node["Regions"] is JsonArray { Count: 0 }) continue;
            }
            content.Append(kind).Append('=').Append(section).Append('\n');
        }
        var viewport = editor.Viewport;
        if (!double.IsFinite(viewport.Zoom) || !double.IsFinite(viewport.Offset.X) || !double.IsFinite(viewport.Offset.Y))
            nonFinite ??= "viewport";
        var sessionState = new JsonObject
        {
            ["owner"] = editor.ActiveOwnerBlockId.Value,
            ["editing_block"] = session.EditingBlockId?.Value,
            ["layout"] = session.ActiveLayoutId?.Value,
            ["layout_viewport"] = session.ActiveLayoutViewportId?.Value,
            ["drawing_layer"] = session.DrawingLayerId.Value,
            ["zoom"] = Text(viewport.Zoom),
            ["offset"] = Text(viewport.Offset.X) + "," + Text(viewport.Offset.Y)
        };
        var (editorUndo, editorRedo) = HistoryCounts(editor.EditorCommands);
        var (undo, redo) = HistoryCounts(editor.DocumentCommands);
        return new(content.ToString(), sessionState.ToJsonString(),
            string.Join(",", editor.Selection.EntityIds.Select(id => id.Value).Order()),
            editor.DocumentCommands.CreateUndoHistorySnapshot(), undo, redo, editorUndo, editorRedo, nonFinite);
    }

    /// <summary>Areas that differ between two snapshots, with a short description of the first difference.</summary>
    public static (StateArea Areas, string Description) Compare(WorkspaceSnapshot before, WorkspaceSnapshot after)
    {
        var areas = StateArea.None;
        var description = new StringBuilder();
        void Note(StateArea area, string text)
        {
            areas |= area;
            if (description.Length < 600) description.Append(text).Append("; ");
        }
        if (before.Workspace != after.Workspace) Note(StateArea.Workspace, "workspace " + FirstDifference(before.Workspace, after.Workspace));
        if (before.Files != after.Files) Note(StateArea.Files, "files " + FirstDifference(before.Files, after.Files));
        foreach (var id in before.Documents.Keys.Union(after.Documents.Keys))
        {
            if (!before.Documents.TryGetValue(id, out var left) || !after.Documents.TryGetValue(id, out var right))
            {
                Note(StateArea.Workspace, $"{id} opened or closed");
                continue;
            }
            var area = CompareDocument(left, right, out var text);
            if (area != StateArea.None) Note(area, $"{id}: {text}");
        }
        return (areas, description.ToString());
    }

    public static StateArea CompareDocument(DocumentState before, DocumentState after, out string description)
    {
        var areas = StateArea.None;
        var text = new StringBuilder();
        if (before.Content != after.Content) { areas |= StateArea.Content; text.Append("content ").Append(FirstDifference(before.Content, after.Content)).Append(' '); }
        if (!ReferenceEquals(before.UndoToken, after.UndoToken) || before.UndoCount != after.UndoCount || before.RedoCount != after.RedoCount)
        { areas |= StateArea.UndoHistory; text.Append($"undo {before.UndoCount}/{before.RedoCount} -> {after.UndoCount}/{after.RedoCount} "); }
        if (before.EditorUndoCount != after.EditorUndoCount || before.EditorRedoCount != after.EditorRedoCount)
        { areas |= StateArea.EditorHistory; text.Append($"editor undo {before.EditorUndoCount}/{before.EditorRedoCount} -> {after.EditorUndoCount}/{after.EditorRedoCount} "); }
        if (before.Session != after.Session) { areas |= StateArea.Session; text.Append("session ").Append(FirstDifference(before.Session, after.Session)).Append(' '); }
        if (before.Selection != after.Selection) { areas |= StateArea.Selection; text.Append($"selection [{before.Selection}] -> [{after.Selection}] "); }
        description = text.ToString();
        return areas;
    }

    private static (int Undo, int Redo) HistoryCounts(object manager)
    {
        var history = manager.GetType().GetField("_history", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(manager);
        if (history is null) return (-1, -1);
        var type = history.GetType();
        return ((int)type.GetProperty("UndoCount")!.GetValue(history)!, (int)type.GetProperty("RedoCount")!.GetValue(history)!);
    }

    private static string CaptureFiles(string directory)
    {
        if (!Directory.Exists(directory)) return "";
        var text = new StringBuilder();
        // Length and write time are enough to see a write; hashing every file per call would dominate the run.
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories).OrderBy(file => file.FullName, StringComparer.OrdinalIgnoreCase))
            text.Append(Path.GetRelativePath(directory, file.FullName)).Append(':').Append(file.Length).Append(':')
                .Append(file.LastWriteTimeUtc.Ticks).Append('\n');
        return text.ToString();
    }

    /// <summary>
    /// The saved draw order of each block lists its erased entities (undo payloads) too. Like the entity
    /// lists, the drawing is compared without them; the writer leaves out blocks with fewer than two
    /// entities, so an order that shrinks below two goes as well.
    /// </summary>
    private static string RemoveErasedFromEntityOrders(string section, HashSet<long> erasedIds)
    {
        var node = JsonNode.Parse(section);
        if (node?["EntityOrders"] is not JsonArray orders)
            return section;
        for (var index = orders.Count - 1; index >= 0; index--)
        {
            if (orders[index]?["EntityIds"] is not JsonArray ids)
                continue;
            for (var position = ids.Count - 1; position >= 0; position--)
            {
                if (ids[position] is JsonValue id && id.TryGetValue<long>(out var value) && erasedIds.Contains(value))
                    ids.RemoveAt(position);
            }
            if (ids.Count < 2)
                orders.RemoveAt(index);
        }
        return node.ToJsonString();
    }

    /// <summary>
    /// Erased entities stay in the document as undo payloads. They are not part of the drawing, so an
    /// entity that was created and undone again leaves the canonical content exactly as it was.
    /// </summary>
    private static void RemoveErased(JsonNode? node)
    {
        switch (node)
        {
            case JsonArray array:
                for (var index = array.Count - 1; index >= 0; index--)
                {
                    if (array[index] is JsonObject item && IsErased(item))
                        array.RemoveAt(index);
                    else RemoveErased(array[index]);
                }
                break;
            case JsonObject obj:
                foreach (var (_, value) in obj.ToArray()) RemoveErased(value);
                break;
        }
    }

    /// <summary>
    /// An entity record carries IsErased itself, in its nested common Entity part, or inside a JSON text
    /// payload (dimensions are stored that way).
    /// </summary>
    private static bool IsErased(JsonObject item)
    {
        static bool Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
        if (Flag(item["IsErased"])) return true;
        foreach (var (_, child) in item)
        {
            if (child is JsonObject nested && Flag(nested["IsErased"])) return true;
            if (child is JsonValue text && text.TryGetValue<string>(out var json) && json.StartsWith('{') &&
                json.Contains("\"IsErased\":true", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string? FindNonFinite(object? value, string path, int depth, HashSet<object> visited)
    {
        switch (value)
        {
            case null or string or bool or byte[]: return null;
            case double number: return double.IsFinite(number) ? null : $"{path}={number}";
            case float single: return float.IsFinite(single) ? null : $"{path}={single}";
        }
        var type = value.GetType();
        if (type.IsPrimitive || type.IsEnum || value is decimal or Guid or DateTime or DateTimeOffset || depth > 32) return null;
        if (!type.IsValueType && !visited.Add(value)) return null;
        if (value is IEnumerable sequence)
        {
            var index = 0;
            foreach (var item in sequence)
                if (FindNonFinite(item, $"{path}[{index++}]", depth + 1, visited) is { } found) return found;
            return null;
        }
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length != 0 || property.PropertyType.IsByRefLike ||
                property.PropertyType.IsGenericType && property.PropertyType.GetGenericTypeDefinition() is var generic &&
                (generic == typeof(ReadOnlyMemory<>) || generic == typeof(Memory<>))) continue;
            if (FindNonFinite(property.GetValue(value), $"{path}.{property.Name}", depth + 1, visited) is { } found) return found;
        }
        return null;
    }

    private static string Text(double value) => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    private static string FirstDifference(string left, string right)
    {
        var index = 0;
        while (index < left.Length && index < right.Length && left[index] == right[index]) index++;
        var start = Math.Max(0, index - 80);
        static string Clip(string text, int start) => text.Length <= start ? "" : text.Substring(start, Math.Min(160, text.Length - start));
        return $"at {index}: «{Clip(left, start)}» vs «{Clip(right, start)}»";
    }
}
