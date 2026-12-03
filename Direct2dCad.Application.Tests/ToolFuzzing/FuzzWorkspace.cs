using System.Text.Json;
using System.Text.Json.Nodes;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Application.Platform;
using Direct2dCad.Application.Tools;
using Direct2dCad.Db.Cad;
using Direct2dCad.IO;

namespace Direct2dCad.Application.Tests.ToolFuzzing;

/// <summary>
/// A headless workspace for the tool fuzzer. Document IDs are deterministic, every file operation is
/// confined to one sandbox directory, application settings live in memory only, and view capture,
/// PNG rendering, printing and image import are fakes. Reset reloads the seeded documents so each case starts from
/// the same drawing without paying for the seeding tool calls again.
/// </summary>
internal sealed class FuzzWorkspace : ICadToolWorkspace, IImageImportService, IDisposable
{
    private readonly List<FuzzDocumentHost> _documents = [];
    private readonly FuzzSeed _seed;
    private string? _active;
    private int _nextDocumentNumber;

    private string? _pristineFiles;

    public FuzzWorkspace(FuzzSeed seed)
    {
        _seed = seed;
        WorkDirectory = seed.CreateWorkDirectory();
        Reset();
    }

    /// <summary>Holds the files that tools may read or write; restored by every reset.</summary>
    public string WorkDirectory { get; }
    public JsonObject Settings { get; private set; } = DefaultSettings();
    public List<CadToolRecoveryEntry> Recovery { get; } = [];
    public int PrintCount { get; private set; }

    public void Reset()
    {
        foreach (var document in _documents) document.Dispose();
        _documents.Clear();
        _pristineFiles = _seed.RecreateWorkDirectory(WorkDirectory, _pristineFiles);
        _nextDocumentNumber = 1;
        foreach (var template in _seed.Templates)
        {
            var host = Add(new CadDocumentStorage().Load(template.TemplatePath), template.Name,
                template.WorkingFileName is null ? "" : Path.Combine(WorkDirectory, template.WorkingFileName));
            template.PrepareSession?.Invoke(host.Session);
            host.MarkSaved();
        }
        _active = _documents[0].DocumentId;
        Settings = DefaultSettings();
        Recovery.Clear();
        Recovery.Add(new("recovery-1", "doc-lost", "Lost drawing", Path.Combine(WorkDirectory, "recovery.d2cad"),
            new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero), 7));
        PrintCount = 0;
    }

    private FuzzDocumentHost Add(CadDocument document, string name, string filePath)
    {
        var host = new FuzzDocumentHost($"doc-{_nextDocumentNumber++}", document, name, filePath);
        _documents.Add(host);
        return host;
    }

    public IReadOnlyList<CadToolWorkspaceDocument> GetDocuments() =>
        _documents.Select(document => new CadToolWorkspaceDocument(document.DocumentId,
            document.Session.CadEditor.Document.Id.Value, document.Name, document.FilePath, document.IsModified,
            document.DocumentId == _active, document)).ToArray();

    public CadToolWorkspaceDocument? GetActiveDocument() => GetDocuments().FirstOrDefault(document => document.IsActive);

    public CadToolWorkspaceDocument GetRequiredDocument(string documentId) =>
        GetDocuments().FirstOrDefault(document => document.DocumentId == documentId)
        ?? throw new ArgumentException($"Document not found: {documentId}");

    public CadToolWorkspaceDocument CreateDocument(string? name) => CreateDocument(name, null);

    public CadToolWorkspaceDocument CreateDocument(string? name, string? template)
    {
        var document = template is null ? CadDocument.Create(name ?? "Untitled") : CadEngineeringTemplates.Create(template);
        var host = Add(document, name ?? template ?? "Untitled", "");
        _active = host.DocumentId;
        return GetRequiredDocument(host.DocumentId);
    }

    public async Task<CadToolWorkspaceDocument> OpenDocumentAsync(string filePath, CancellationToken cancellationToken)
    {
        var path = Sandboxed(filePath);
        var document = await new CadDocumentStorage().LoadAsync(path, cancellationToken);
        var host = Add(document, Path.GetFileNameWithoutExtension(path), path);
        _active = host.DocumentId;
        return GetRequiredDocument(host.DocumentId);
    }

    public bool ActivateDocument(string documentId)
    {
        _active = GetRequiredDocument(documentId).DocumentId;
        return true;
    }

    public bool RenameDocument(string documentId, string name)
    {
        var host = Find(documentId);
        if (string.IsNullOrWhiteSpace(name)) return false;
        host.Name = name.Trim();
        return true;
    }

    public Task<bool> SaveDocumentAsync(string documentId, string? filePath, CancellationToken cancellationToken) =>
        SaveDocumentAsync(documentId, filePath, new CadToolSaveOptions(), cancellationToken);

    public async Task<bool> SaveDocumentAsync(string documentId, string? filePath, CadToolSaveOptions options, CancellationToken cancellationToken)
    {
        var host = Find(documentId);
        var target = filePath ?? (host.FilePath.Length > 0 ? host.FilePath : null);
        if (target is null)
        {
            // There is no save dialog here; a non-interactive save without a destination is an error.
            if (!options.Interactive) throw new InvalidOperationException("A new drawing needs file_path for a non-interactive save.");
            return false;
        }
        target = Sandboxed(target);
        var replacingOther = !string.Equals(target, host.FilePath, StringComparison.OrdinalIgnoreCase);
        EnsureWritable(target, options, replacingOther);
        await new CadDocumentStorage().SaveAsync(host.Session.CadEditor.Document, target, cancellationToken);
        host.FilePath = target;
        host.MarkSaved();
        return true;
    }

    public Task<bool> CloseDocumentAsync(string documentId) =>
        CloseDocumentAsync(documentId, new CadToolCloseOptions(), CancellationToken.None);

    public async Task<bool> CloseDocumentAsync(string documentId, CadToolCloseOptions options, CancellationToken cancellationToken)
    {
        var host = Find(documentId);
        if (host.IsModified)
        {
            switch (options.OnUnsaved)
            {
                case "discard": break;
                case "save":
                    if (!await SaveDocumentAsync(documentId, options.FilePath,
                            new CadToolSaveOptions(options.Overwrite, options.ExpectedSha256, Interactive: false), cancellationToken))
                        return false;
                    break;
                // "ask" would show a dialog; a headless host answers it like cancel.
                default: return false;
            }
        }
        _documents.Remove(host);
        host.Dispose();
        if (_active == documentId) _active = _documents.FirstOrDefault()?.DocumentId;
        return true;
    }

    public IReadOnlyList<CadToolRecoveryEntry> ListRecoveryCopies() => Recovery.ToArray();

    public async Task<CadToolWorkspaceDocument> OpenRecoveryCopyAsync(string recoveryId, CancellationToken cancellationToken)
    {
        var entry = Recovery.FirstOrDefault(entry => entry.RecoveryId == recoveryId)
            ?? throw new ArgumentException("Recovery copy was not found or belongs to a live session.");
        var document = await new CadDocumentStorage().LoadAsync(Sandboxed(entry.SourcePath), cancellationToken);
        var host = Add(document, entry.Name, "");
        host.MarkSaved(modified: true);
        _active = host.DocumentId;
        return GetRequiredDocument(host.DocumentId);
    }

    public Task ClearRecoveryCopiesAsync(string? sourceDocumentId, CancellationToken cancellationToken)
    {
        Recovery.RemoveAll(entry => sourceDocumentId is null || entry.SourceDocumentId == sourceDocumentId);
        return Task.CompletedTask;
    }

    public async Task<bool> SaveCompatibleCopyAsync(string documentId, string filePath, CadToolSaveOptions options, CancellationToken cancellationToken)
    {
        var host = Find(documentId);
        var target = Sandboxed(filePath);
        if (string.Equals(target, host.FilePath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A compatible copy requires a separate destination.");
        EnsureWritable(target, options, replacingOther: true);
        await new CadDocumentStorage().SaveAsync(host.Session.CadEditor.Document, target, cancellationToken);
        host.FilePath = target;
        host.MarkSaved();
        return true;
    }

    public JsonElement GetApplicationSettings() => CadJson.SerializeToElement(new JsonObject
    {
        ["settings"] = Settings.DeepClone(),
        ["radial_actions"] = new JsonArray(RadialActions.Select(action => (JsonNode)action).ToArray()),
        ["mcp_service"] = new JsonObject { ["available"] = false, ["state"] = "Stopped" }
    });

    public JsonElement SetApplicationSettings(JsonElement settings, bool reset)
    {
        var next = reset ? DefaultSettings() : (JsonObject)Settings.DeepClone();
        Merge(next, JsonNode.Parse(settings.GetRawText())!.AsObject());
        if (next["interaction"]?["radial_menu"] is JsonObject radial)
            foreach (var (name, actions) in radial)
                if (actions is JsonArray list && list.Any(action => !RadialActions.Contains(action?.GetValue<string>())))
                    throw new ArgumentException($"settings.interaction.radial_menu.{name} contains an unsupported action.");
        Settings = next;
        return GetApplicationSettings();
    }

    public bool SupportsViewCapture => true;
    public bool SupportsPrinting => true;

    public Task<CadToolImage> CaptureViewAsync(string documentId, int maximumSize, CancellationToken cancellationToken)
    {
        Find(documentId);
        return Task.FromResult(new CadToolImage([0x89, 0x50, 0x4E, 0x47], "image/png", 1, 1));
    }

    public Task<CadToolPrintResult> PrintDocumentAsync(string documentId, CancellationToken cancellationToken)
    {
        Find(documentId);
        PrintCount++;
        return Task.FromResult(new CadToolPrintResult(CadToolPrintStatus.Spooled));
    }

    // A fake renderer, so export_png's destination checks and file write are fuzzed like the other exports.
    public bool SupportsPngExport => true;

    public Task<byte[]> RenderPngExportAsync(string documentId, CadDocument snapshot, CancellationToken cancellationToken)
    {
        Find(documentId);
        return Task.FromResult<byte[]>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
    }

    CadImageImportData IImageImportService.LoadFromFile(string filePath)
    {
        var path = Sandboxed(filePath);
        if (!File.Exists(path)) throw new FileNotFoundException("The image file does not exist.", path);
        return TestImage(Path.GetFileName(path));
    }

    CadImageImportData? IImageImportService.LoadFromClipboard() => TestImage("clipboard");

    string IImageImportService.CreatePngDataUrl(CadImageImportData image) => "data:image/png;base64,iVBORw0KGgo=";

    public void Dispose()
    {
        foreach (var document in _documents) document.Dispose();
        _documents.Clear();
    }

    private static CadImageImportData TestImage(string name) =>
        new(2, 2, 8, [.. Enumerable.Range(0, 16).Select(value => (byte)(value * 16))], "image/png", name);

    private FuzzDocumentHost Find(string documentId) =>
        _documents.FirstOrDefault(document => document.DocumentId == documentId)
        ?? throw new ArgumentException($"Document not found: {documentId}");

    /// <summary>
    /// Refuses any path outside the sandbox, so a generator mistake can never touch the user's files.
    /// </summary>
    private string Sandboxed(string path)
    {
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(_seed.SandboxRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The fuzz workspace only accesses its sandbox directory.");
        return full;
    }

    private static void EnsureWritable(string target, CadToolSaveOptions options, bool replacingOther)
    {
        if (!replacingOther || !File.Exists(target)) return;
        var current = CadFileRevision.Capture(target);
        if (!options.Overwrite ||
            options.ExpectedSha256 is { } expected && !string.Equals(expected, current.Hash, StringComparison.OrdinalIgnoreCase))
            throw new CadFileConflictException(current);
    }

    private static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (name, value) in patch)
        {
            if (value is JsonObject child && target[name] is JsonObject existing) Merge(existing, child);
            else target[name] = value?.DeepClone();
        }
    }

    internal static readonly string[] RadialActions =
        ["none", "undo", "redo", "fit", "select", "line", "circle", "rectangle", "pan", "zoom_in", "zoom_out"];

    private static JsonObject DefaultSettings() => new()
    {
        ["general"] = new JsonObject { ["history_budget_megabytes"] = 256, ["is_dark_theme"] = false, ["culture_lcid"] = 1033 },
        ["rendering"] = new JsonObject { ["is_antialiasing_enabled"] = true, ["graphics_device_mode"] = "Automatic" },
        ["interaction"] = new JsonObject { ["grip_size"] = 8.0 },
        ["mcp"] = new JsonObject { ["is_enabled"] = false, ["port"] = 5277 }
    };
}

/// <summary>Owns one headless document session and its workspace metadata.</summary>
internal sealed class FuzzDocumentHost : ICadWorkspaceDocument, IDisposable
{
    private CadToolDocumentSession _session;
    private object? _savedHistory;
    private bool _forcedModified;

    public FuzzDocumentHost(string documentId, CadDocument document, string name, string filePath)
    {
        DocumentId = documentId;
        Name = name;
        FilePath = filePath;
        _session = new CadToolDocumentSession(document);
    }

    public string DocumentId { get; }
    public string Name { get; set; }
    public string FilePath { get; set; }
    public CadToolDocumentSession Session => _session;
    ICadToolDocumentSession ICadWorkspaceDocument.Session => _session;
    // Like the desktop save session: an unsaved drawing, or one whose undo position moved since saving.
    public bool IsModified => _forcedModified || FilePath.Length == 0 || !_session.CadEditor.DocumentCommands.UndoHistoryEquals(_savedHistory);

    public void MarkSaved(bool modified = false)
    {
        _savedHistory = _session.CadEditor.DocumentCommands.CreateUndoHistorySnapshot();
        _forcedModified = modified;
    }

    public void Load(CadDocument document, string filePath)
    {
        _session.Dispose();
        _session = new CadToolDocumentSession(document);
        FilePath = filePath;
        MarkSaved(modified: true);
    }

    public Task<T> RunAsync<T>(string message, Func<CancellationToken, Task<T>> operation, CancellationToken token = default) =>
        operation(token);

    public void Dispose() => _session.Dispose();
}
