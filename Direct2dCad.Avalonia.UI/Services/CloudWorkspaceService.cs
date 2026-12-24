using System.Collections.Concurrent;
using System.Net;
using DialogHostAvalonia;
using Direct2dCad.Avalonia.Views;
using Direct2dCad.Cloud.Contracts;
using Direct2dCad.IO;
using Direct2dCad.ViewModels;
using Direct2dCad.ViewModels.Services.Platform;
using global::Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;

namespace Direct2dCad.Avalonia.Services;

public sealed record CloudConnectionSettings(
    string ServerUrl,
    string? AccessToken = null,
    Guid? SelectedWorkspaceId = null);

public interface ICadCloudStorageStore
{
    string DefaultServerUrl { get; }
    CloudConnectionSettings Load();
    void Save(CloudConnectionSettings settings);
    Task SaveExportedFileAsync(string fileName, string mimeType, byte[] bytes, CancellationToken ct = default);
}

public sealed class CloudDrawingBinding(Guid workspaceId, Guid drawingId, string name, int version, string localCachePath)
{
    public Guid WorkspaceId { get; } = workspaceId;
    public Guid DrawingId { get; } = drawingId;
    public string Name { get; set; } = name;
    public int Version { get; set; } = version;
    public string LocalCachePath { get; } = localCachePath;
}

/// <summary>
/// Cross-platform Cloud Workspace coordinator shared by Browser WebAssembly and Desktop Avalonia hosts.
/// Manages JWT sessions, workspaces, drawings, revision history, editing locks, SignalR collaboration presence,
/// and automatic Ctrl+S synchronization for cloud-opened drawings.
/// </summary>
public sealed class CloudWorkspaceService : IAsyncDisposable, IDisposable
{
    private static readonly string CacheRoot = Path.Combine(Path.GetTempPath(), "direct2dcad-cloud-cache");
    private readonly ICadCloudStorageStore _storageStore;
    private readonly ISnackbarService _snackbar;
    private readonly Func<string, CadCloudApiClient> _apiFactory;
    private readonly Func<Uri, Func<Task<string?>>, CadCloudRealtimeClient> _realtimeFactory;
    private readonly CadDocumentStorage _documentStorage = new();
    private readonly ConcurrentDictionary<string, CloudDrawingBinding> _bindingsByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, CloudDrawingBinding> _bindingsById = new();

    private CadCloudApiClient? _api;
    private CadCloudRealtimeClient? _realtime;
    private string _serverUrl;

    [ActivatorUtilitiesConstructor]
    public CloudWorkspaceService(ICadCloudStorageStore storageStore, ISnackbarService snackbar)
        : this(storageStore, snackbar, null, null)
    {
    }

    internal CloudWorkspaceService(
        ICadCloudStorageStore storageStore,
        ISnackbarService snackbar,
        Func<string, CadCloudApiClient>? apiFactory,
        Func<Uri, Func<Task<string?>>, CadCloudRealtimeClient>? realtimeFactory)
    {
        _storageStore = storageStore;
        _snackbar = snackbar;
        _apiFactory = apiFactory ?? (url => new CadCloudApiClient(url));
        _realtimeFactory = realtimeFactory ?? ((uri, tokenProvider) => new CadCloudRealtimeClient(uri, tokenProvider));
        _serverUrl = storageStore.DefaultServerUrl;
    }

    public event Action? StateChanged;

    public string ServerUrl => _serverUrl;
    public AuthResponse? Session { get; private set; }
    public bool IsSignedIn => Session is not null && _api?.IsAuthenticated == true;
    public WorkspaceDto? SelectedWorkspace { get; private set; }
    public IReadOnlyList<WorkspaceDto> Workspaces => Session?.Workspaces ?? [];
    public IReadOnlyList<DrawingSummaryDto> Drawings { get; private set; } = [];
    public IReadOnlyList<DrawingPresenceDto> ActiveCollaborators { get; private set; } = [];
    public Guid? ActiveRealtimeDrawingId { get; private set; }
    public string RealtimeStatus { get; private set; } = "Disconnected";

    public async Task TryRestoreSessionAsync(CancellationToken ct = default)
    {
        var saved = _storageStore.Load();
        _serverUrl = NormalizeServerUrl(saved.ServerUrl, _storageStore.DefaultServerUrl);
        if (string.IsNullOrWhiteSpace(saved.AccessToken))
            return;

        try
        {
            EnsureApiClient(_serverUrl);
            _api!.SetAccessToken(saved.AccessToken);
            var me = await _api.GetMeAsync(ct);
            await ApplySessionAsync(me, saved.SelectedWorkspaceId, ct);
        }
        catch
        {
            // Expired token or server unreachable on startup; remain cleanly signed out.
            Session = null;
            SelectedWorkspace = null;
            Drawings = [];
            _storageStore.Save(new CloudConnectionSettings(_serverUrl));
            NotifyStateChanged();
        }
    }

    public async Task LoginAsync(string serverUrl, string email, string password, CancellationToken ct = default)
    {
        var resolvedUrl = NormalizeServerUrl(serverUrl, _storageStore.DefaultServerUrl);
        EnsureApiClient(resolvedUrl);
        var auth = await _api!.LoginAsync(new LoginRequest(email.Trim(), password), ct);
        await ApplySessionAsync(auth, null, ct);
    }

    public async Task RegisterAsync(string serverUrl, string email, string displayName, string password, CancellationToken ct = default)
    {
        var resolvedUrl = NormalizeServerUrl(serverUrl, _storageStore.DefaultServerUrl);
        EnsureApiClient(resolvedUrl);
        var auth = await _api!.RegisterAsync(new RegisterRequest(email.Trim(), displayName.Trim(), password), ct);
        await ApplySessionAsync(auth, null, ct);
    }

    public async Task SignOutAsync()
    {
        await DisconnectRealtimeAsync();
        _api?.SetAccessToken(null);
        Session = null;
        SelectedWorkspace = null;
        Drawings = [];
        ActiveCollaborators = [];
        ActiveRealtimeDrawingId = null;
        _storageStore.Save(new CloudConnectionSettings(_serverUrl));
        NotifyStateChanged();
    }

    public async Task SelectWorkspaceAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (Session is null)
            return;
        var target = Session.Workspaces.FirstOrDefault(w => w.Id == workspaceId);
        if (target is null)
            return;
        SelectedWorkspace = target;
        PersistSession();
        await RefreshDrawingsAsync(ct);
    }

    public async Task CreateWorkspaceAsync(string name, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var created = await _api!.CreateWorkspaceAsync(new CreateWorkspaceRequest(name.Trim()), ct);
        var workspaces = await _api.ListWorkspacesAsync(ct);
        Session = Session! with { Workspaces = workspaces };
        SelectedWorkspace = workspaces.FirstOrDefault(w => w.Id == created.Id) ?? created;
        PersistSession();
        await RefreshDrawingsAsync(ct);
    }

    public Task<IReadOnlyList<WorkspaceMemberDto>> ListMembersAsync(CancellationToken ct = default)
    {
        EnsureWorkspaceSelected();
        return _api!.ListMembersAsync(SelectedWorkspace!.Id, ct);
    }

    public async Task<WorkspaceMemberDto> AddMemberAsync(string email, WorkspaceRole role, CancellationToken ct = default)
    {
        EnsureWorkspaceSelected();
        return await _api!.AddOrUpdateMemberAsync(SelectedWorkspace!.Id, new AddWorkspaceMemberRequest(email.Trim(), role), ct);
    }

    public async Task RefreshDrawingsAsync(CancellationToken ct = default)
    {
        if (!IsSignedIn || SelectedWorkspace is null)
        {
            Drawings = [];
            NotifyStateChanged();
            return;
        }
        Drawings = await _api!.ListDrawingsAsync(SelectedWorkspace.Id, ct);
        NotifyStateChanged();
    }

    public async Task<DrawingSummaryDto> CreateDrawingAsync(string name, string? description = null, CancellationToken ct = default)
    {
        EnsureWorkspaceSelected();
        var created = await _api!.CreateDrawingAsync(SelectedWorkspace!.Id, new CreateDrawingRequest(name.Trim(), description), ct);
        await RefreshDrawingsAsync(ct);
        return created;
    }

    public async Task DeleteDrawingAsync(Guid drawingId, CancellationToken ct = default)
    {
        EnsureWorkspaceSelected();
        await _api!.DeleteDrawingAsync(SelectedWorkspace!.Id, drawingId, ct);
        if (_bindingsById.TryRemove(drawingId, out var binding))
            _bindingsByPath.TryRemove(binding.LocalCachePath, out _);
        await RefreshDrawingsAsync(ct);
    }

    public Task<IReadOnlyList<DrawingRevisionDto>> ListRevisionsAsync(Guid drawingId, CancellationToken ct = default)
    {
        EnsureWorkspaceSelected();
        return _api!.ListRevisionsAsync(SelectedWorkspace!.Id, drawingId, ct);
    }

    public async Task<SaveDrawingResponse> RestoreRevisionAsync(Guid drawingId, int version, CancellationToken ct = default)
    {
        EnsureWorkspaceSelected();
        var result = await _api!.RestoreRevisionAsync(SelectedWorkspace!.Id, drawingId, version, $"Restored from v{version}", ct);
        if (_bindingsById.TryGetValue(drawingId, out var binding))
            binding.Version = result.Version;
        await RefreshDrawingsAsync(ct);
        _snackbar.Enqueue($"Restored revision v{version} as v{result.Version}.");
        return result;
    }

    public async Task<DrawingLockDto> AcquireLockAsync(Guid drawingId, CancellationToken ct = default)
    {
        EnsureWorkspaceSelected();
        var lockDto = await _api!.AcquireLockAsync(SelectedWorkspace!.Id, drawingId, ct: ct);
        await RefreshDrawingsAsync(ct);
        return lockDto;
    }

    public async Task ReleaseLockAsync(Guid drawingId, CancellationToken ct = default)
    {
        EnsureWorkspaceSelected();
        await _api!.ReleaseLockAsync(SelectedWorkspace!.Id, drawingId, ct);
        await RefreshDrawingsAsync(ct);
    }

    public async Task OpenDrawingInEditorAsync(MainViewModel main, DrawingSummaryDto drawing, CancellationToken ct = default)
    {
        EnsureWorkspaceSelected();
        var (bytes, version) = await _api!.DownloadDrawingContentAsync(drawing.WorkspaceId, drawing.Id, null, ct);
        var cachePath = AllocateCachePath(drawing.WorkspaceId, drawing.Id, drawing.Name);
        await File.WriteAllBytesAsync(cachePath, bytes, ct);

        var binding = new CloudDrawingBinding(drawing.WorkspaceId, drawing.Id, drawing.Name, version, cachePath);
        _bindingsByPath[cachePath] = binding;
        _bindingsById[drawing.Id] = binding;

        await main.OpenDrawingFileAsync(cachePath);

        if (SelectedWorkspace?.Role >= WorkspaceRole.Editor)
        {
            try
            {
                await _api.AcquireLockAsync(drawing.WorkspaceId, drawing.Id, ct: ct);
            }
            catch (CloudApiException ex) when (ex.StatusCode == HttpStatusCode.Locked)
            {
                _snackbar.Enqueue($"Opened read-mostly: {ex.Message}");
            }
            catch
            {
                // Non-fatal lock failure.
            }
        }

        await JoinRealtimeDrawingAsync(drawing.WorkspaceId, drawing.Id, ct);
        await RefreshDrawingsAsync(ct);
        _snackbar.Enqueue($"Opened cloud drawing '{drawing.Name}' (v{version}). Ctrl+S will auto-sync.");
    }

    public async Task<SaveDrawingResponse> PushActiveTabToCloudAsync(
        MainViewModel main,
        string? newDrawingName = null,
        string? comment = null,
        CancellationToken ct = default)
    {
        EnsureWorkspaceSelected();
        var tab = main.CurrentEditorTabViewModel
            ?? throw new InvalidOperationException("No active drawing tab to upload.");

        using var ms = new MemoryStream();
        await _documentStorage.SaveAsync(tab.CadDocumentViewModel.CadEditor.Document, ms, ct);
        var bytes = ms.ToArray();

        if (!string.IsNullOrWhiteSpace(tab.CurrentFilePath) &&
            _bindingsByPath.TryGetValue(tab.CurrentFilePath, out var existing))
        {
            var updated = await _api!.UploadDrawingContentAsync(
                existing.WorkspaceId,
                existing.DrawingId,
                bytes,
                existing.Version,
                string.IsNullOrWhiteSpace(comment) ? "Pushed from editor" : comment,
                ct);
            existing.Version = updated.Version;
            await RefreshDrawingsAsync(ct);
            _snackbar.Enqueue($"Synced '{existing.Name}' to cloud (v{updated.Version}).");
            return updated;
        }

        var title = string.IsNullOrWhiteSpace(newDrawingName)
            ? (string.IsNullOrWhiteSpace(tab.DocumentName) ? "Untitled Drawing" : tab.DocumentName)
            : newDrawingName.Trim();

        var created = await _api!.CreateDrawingAsync(SelectedWorkspace!.Id, new CreateDrawingRequest(title), ct);
        var saved = await _api.UploadDrawingContentAsync(
            created.WorkspaceId,
            created.Id,
            bytes,
            created.CurrentVersion,
            string.IsNullOrWhiteSpace(comment) ? "Initial upload" : comment,
            ct);

        var cachePath = AllocateCachePath(created.WorkspaceId, created.Id, created.Name);
        await File.WriteAllBytesAsync(cachePath, bytes, ct);
        var binding = new CloudDrawingBinding(created.WorkspaceId, created.Id, created.Name, saved.Version, cachePath);
        _bindingsByPath[cachePath] = binding;
        _bindingsById[created.Id] = binding;

        await JoinRealtimeDrawingAsync(created.WorkspaceId, created.Id, ct);
        await RefreshDrawingsAsync(ct);
        _snackbar.Enqueue($"Uploaded '{created.Name}' to cloud (v{saved.Version}).");
        return saved;
    }

    /// <summary>
    /// Called by platform <see cref="Direct2dCad.ViewModels.Services.Platform.IFileDialogService.NotifyFileWrittenAsync"/>
    /// after saving a file. If the file belongs to a cloud-bound drawing, automatically uploads the new revision.
    /// </summary>
    public async Task<bool> TrySyncSavedFileAsync(string localPath, CancellationToken ct = default)
    {
        if (!IsSignedIn || string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
            return false;
        if (!_bindingsByPath.TryGetValue(localPath, out var binding))
            return false;

        try
        {
            var bytes = await File.ReadAllBytesAsync(localPath, ct);
            var response = await _api!.UploadDrawingContentAsync(
                binding.WorkspaceId,
                binding.DrawingId,
                bytes,
                binding.Version,
                "Saved from editor",
                ct);
            binding.Version = response.Version;
            _snackbar.Enqueue($"Synced '{binding.Name}' to cloud (v{response.Version}).");
            _ = RefreshDrawingsSafeAsync();
            return true;
        }
        catch (CloudApiException ex) when (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.Locked)
        {
            _snackbar.Enqueue($"Cloud sync blocked: {ex.Message}");
            return true;
        }
        catch (Exception ex)
        {
            _snackbar.Enqueue($"Cloud sync failed: {ex.Message}");
            return false;
        }
    }

    public async Task ExportDrawingAsync(DrawingSummaryDto drawing, CloudExportFormat format, CancellationToken ct = default)
    {
        EnsureWorkspaceSelected();
        var (bytes, contentType, fileName) = await _api!.ExportDrawingAsync(drawing.WorkspaceId, drawing.Id, format, ct: ct);
        await _storageStore.SaveExportedFileAsync(fileName, contentType, bytes, ct);
        _snackbar.Enqueue($"Exported '{fileName}' from cloud server.");
    }

    public async Task OpenDialogAsync(MainViewModel main)
    {
        var dialog = new CloudWorkspaceDialog(this, main);
        try
        {
            await DialogHost.Show(dialog, "Root");
        }
        catch (Exception ex)
        {
            AppCrashLog.Write(ex, "Cloud workspace dialog");
            _snackbar.Enqueue(ex.Message);
        }
    }

    public bool TryGetBindingForPath(string? path, out CloudDrawingBinding? binding)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            binding = null;
            return false;
        }
        return _bindingsByPath.TryGetValue(path, out binding);
    }

    private async Task ApplySessionAsync(AuthResponse auth, Guid? preferredWorkspaceId, CancellationToken ct)
    {
        Session = auth;
        _api?.SetAccessToken(auth.AccessToken);
        SelectedWorkspace = preferredWorkspaceId is { } id
            ? auth.Workspaces.FirstOrDefault(w => w.Id == id) ?? auth.Workspaces.FirstOrDefault()
            : auth.Workspaces.FirstOrDefault();
        PersistSession();
        await RefreshDrawingsAsync(ct);
    }

    private void PersistSession()
    {
        _storageStore.Save(new CloudConnectionSettings(
            _serverUrl,
            Session?.AccessToken,
            SelectedWorkspace?.Id));
    }

    private void EnsureApiClient(string serverUrl)
    {
        if (_api is not null && string.Equals(_serverUrl, serverUrl, StringComparison.OrdinalIgnoreCase))
            return;
        _api?.Dispose();
        _serverUrl = serverUrl;
        _api = _apiFactory(_serverUrl);
    }

    private async Task JoinRealtimeDrawingAsync(Guid workspaceId, Guid drawingId, CancellationToken ct)
    {
        if (!IsSignedIn || _api is null)
            return;
        try
        {
            if (_realtime is null)
            {
                _realtime = _realtimeFactory(_api.BaseUri, () => Task.FromResult(_api.AccessToken));
                _realtime.PresenceUpdated += OnPresenceUpdated;
                _realtime.DrawingChanged += OnDrawingChanged;
                _realtime.LockChanged += OnLockChanged;
                _realtime.ConnectionStateChanged += (state, _) =>
                {
                    RealtimeStatus = state.ToString();
                    NotifyStateChanged();
                };
            }
            var collaborators = await _realtime.JoinDrawingAsync(workspaceId, drawingId, ct);
            ActiveRealtimeDrawingId = drawingId;
            ActiveCollaborators = collaborators;
            RealtimeStatus = _realtime.State.ToString();
            NotifyStateChanged();
        }
        catch
        {
            RealtimeStatus = "Offline";
            NotifyStateChanged();
        }
    }

    private async Task DisconnectRealtimeAsync()
    {
        if (_realtime is not null)
        {
            try { await _realtime.DisposeAsync(); }
            catch { /* Best-effort dispose. */ }
            _realtime = null;
        }
        RealtimeStatus = "Disconnected";
        ActiveRealtimeDrawingId = null;
        ActiveCollaborators = [];
    }

    private void OnPresenceUpdated(DrawingPresenceChangedEvent evt)
    {
        if (evt.DrawingId != ActiveRealtimeDrawingId)
            return;
        ActiveCollaborators = evt.Collaborators;
        NotifyStateChanged();
    }

    private void OnDrawingChanged(DrawingChangedEvent evt)
    {
        if (Session is not null && evt.UpdatedByUserId != Session.User.Id)
        {
            Dispatcher.UIThread.Post(() =>
                _snackbar.Enqueue($"Cloud update: {evt.UpdatedByName} saved v{evt.Version}. Re-open from Cloud Workspace to load latest."));
        }
        _ = RefreshDrawingsSafeAsync();
    }

    private void OnLockChanged(DrawingLockChangedEvent evt)
    {
        if (evt.Lock is { } lockInfo && Session is not null && lockInfo.HolderUserId != Session.User.Id)
        {
            Dispatcher.UIThread.Post(() =>
                _snackbar.Enqueue($"Drawing locked by {lockInfo.HolderDisplayName}."));
        }
        _ = RefreshDrawingsSafeAsync();
    }

    private async Task RefreshDrawingsSafeAsync()
    {
        try { await RefreshDrawingsAsync(); }
        catch { /* Background refresh best-effort. */ }
    }

    private void EnsureAuthenticated()
    {
        if (!IsSignedIn || _api is null)
            throw new InvalidOperationException("Please sign in to a Direct2dCad Cloud server first.");
    }

    private void EnsureWorkspaceSelected()
    {
        EnsureAuthenticated();
        if (SelectedWorkspace is null)
            throw new InvalidOperationException("No workspace is selected.");
    }

    private static string AllocateCachePath(Guid workspaceId, Guid drawingId, string name)
    {
        var folder = Path.Combine(CacheRoot, workspaceId.ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        var safeName = string.IsNullOrWhiteSpace(name) ? "drawing" : name.Trim();
        foreach (var ch in Path.GetInvalidFileNameChars())
            safeName = safeName.Replace(ch, '_');
        if (!safeName.EndsWith(".d2cad", StringComparison.OrdinalIgnoreCase))
            safeName += ".d2cad";
        return Path.Combine(folder, $"{drawingId:N}_{safeName}");
    }

    private static string NormalizeServerUrl(string? candidate, string fallback)
    {
        var raw = string.IsNullOrWhiteSpace(candidate) ? fallback : candidate.Trim();
        if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            raw = "http://" + raw;
        }
        return raw.TrimEnd('/');
    }

    private void NotifyStateChanged() =>
        Dispatcher.UIThread.Post(() => StateChanged?.Invoke());

    public void Dispose()
    {
        if (_realtime is { } rt)
        {
            _realtime = null;
            _ = DisposeRealtimeInBackgroundAsync(rt);
        }
        RealtimeStatus = "Disconnected";
        ActiveRealtimeDrawingId = null;
        ActiveCollaborators = [];
        _api?.Dispose();
    }

    private static async Task DisposeRealtimeInBackgroundAsync(CadCloudRealtimeClient realtime)
    {
        try { await realtime.DisposeAsync(); }
        catch { /* Best-effort dispose. */ }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectRealtimeAsync();
        _api?.Dispose();
    }
}
