using System.Runtime.Versioning;
using Direct2dCad.Agent;
using Direct2dCad.Agent.Codex;
using Direct2dCad.Application.Platform;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.Db;
using Direct2dCad.Rendering.Skia;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Updates;
using global::Avalonia.Input.Platform;
using global::Avalonia.Platform;

namespace Direct2dCad.Browser.Services;

[SupportedOSPlatform("browser")]
internal sealed class BrowserClipboardTextService(ICadHostAccessor host) : IClipboardTextService
{
    public string? LoadFromClipboard() => null;

    public Task SetTextAsync(string text) =>
        host.TopLevel?.Clipboard?.SetTextAsync(text) ?? Task.CompletedTask;
}

internal sealed class BrowserFileLocationService : IFileLocationService
{
    public bool CanOpenContainingFolder(string? filePath) => false;
    public void OpenContainingFolder(string filePath) { }
}

/// <summary>
/// Read-only browser fallback for Windows OLE objects: raw OLE storage bytes are preserved untouched in documents,
/// while rendering falls back to the Skia OLE placeholder frame.
/// </summary>
internal sealed class BrowserOleHostService : IOleHostService
{
    public CadOleImportData? LoadFromClipboard() => null;
    public CadOleDrawData? DrawOleObject(Guid sessionId, CadOleDrawRequest request) => null;
    public void BeginEdit(Guid sessionId, EntityId entityId, byte[] oleBytes, string objectName) =>
        throw new NotSupportedException("In-place OLE editing requires the Windows desktop edition.");
    public void EndEditSession(Guid sessionId, EntityId entityId) { }
    public void EndEditSessions(Guid sessionId) { }
    public void ReleaseRenderSession(Guid sessionId, EntityId entityId) { }
    public void ReleaseTransientRenderSession(Guid sessionId, Guid renderId) { }
    public void ReleaseRenderSessions(Guid sessionId) { }
}

internal sealed class BrowserMcpService : ICadMcpService
{
    public CadMcpStatus Status { get; private set; } = new(CadMcpState.Stopped);
    public event EventHandler? StatusChanged;

    public Task ConfigureAsync(bool enabled, int port, string? accessToken = null)
    {
        Status = enabled
            ? new CadMcpStatus(CadMcpState.Failed, Error: "Local MCP listener is only available in the desktop edition.")
            : new CadMcpStatus(CadMcpState.Stopped);
        StatusChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }
}

[SupportedOSPlatform("browser")]
internal sealed class BrowserUpdateCheckService : ICadUpdateCheckService
{
    public bool IsDisabled => true;
    public string CurrentVersion => typeof(BrowserUpdateCheckService).Assembly.GetName().Version?.ToString(3) ?? "0.2.2";
    public Task<CadUpdateCheckResult?> CheckIfDueAsync(CancellationToken cancellationToken = default) => Task.FromResult<CadUpdateCheckResult?>(null);
    public Task<CadUpdateCheckResult> CheckNowAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new CadUpdateCheckResult(CadUpdateCheckStatus.Disabled, CurrentVersion));
    public bool OpenReleasePage(Uri? releasePage) =>
        BrowserInterop.OpenUrl((releasePage ?? CadUpdateCheckService.LatestReleasePage).AbsoluteUri);
}

internal sealed class BrowserCodexAgentClient : ICodexAgentClient
{
    public Task<IReadOnlyList<string>> GetModelsAsync(CodexAgentOptions options, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<CodexAgentRunResult> RunAsync(
        CodexAgentRunRequest request,
        Func<AgentRunEvent, ValueTask>? reportEvent = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Local Codex CLI requires the desktop edition. Use an HTTP OpenAI-compatible endpoint in Web mode.");

    public Task ResetConversationAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

internal static class BrowserFontBootstrap
{
    /// <summary>
    /// Registers the bundled Inter font bytes from Avalonia.Fonts.Inter into <see cref="SkiaFontResolver"/>
    /// so canvas CAD text and <c>ICadTextMetrics</c> work in WebAssembly without OS font directories.
    /// </summary>
    public static void RegisterBundledFonts()
    {
        (string Uri, string Alias, bool DefaultFallback)[] assets =
        [
            ("avares://Avalonia.Fonts.Inter/Assets/Inter-Regular.ttf", "Inter", true),
            ("avares://Avalonia.Fonts.Inter/Assets/Inter-Bold.ttf", "Inter Bold", false),
            ("avares://Avalonia.Fonts.Inter/Assets/Inter-Italic.ttf", "Inter Italic", false)
        ];

        foreach (var (uriString, alias, isDefault) in assets)
        {
            try
            {
                var uri = new Uri(uriString);
                if (!AssetLoader.Exists(uri))
                    continue;
                using var stream = AssetLoader.Open(uri);
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                SkiaFontResolver.RegisterFont(ms.ToArray(), alias, setAsDefaultFallback: isDefault);
            }
            catch
            {
                // Best-effort font bootstrap.
            }
        }

        if (BrowserInterop.GetCjkFontBytes() is { Length: > 0 } cjkBytes)
        {
            RegisterCjkFontBytes(cjkBytes);
            BrowserInterop.ClearCjkFontBytes();
        }
    }

    public static void RegisterCjkFontBytes(byte[] cjkBytes)
    {
        if (cjkBytes is not { Length: > 0 })
            return;

        SkiaFontResolver.RegisterFont(
            cjkBytes,
            ["Noto Sans CJK", "Noto Sans CJK SC", "Noto Sans CJK JP", "Meiryo", "Microsoft YaHei", "Microsoft YaHei UI", "SimSun", "Yu Gothic"],
            setAsDefaultFallback: false);
    }
}
