using Direct2dCad.AI.Contracts;
using Direct2dCad.Client.Common.Settings;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.ViewModels.Services.Tests;

/// <summary>
/// The Avalonia host reads the WPF host's workspace, toolbox and AI settings until it has saved its own, as it
/// already does for user settings; the WPF files are never written.
/// </summary>
public sealed class SettingsFallbackReviewTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "d2cad-settings-fallback-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private string PathOf(string name) => Path.Combine(_directory, name);

    [Fact]
    public void WorkspaceSettingsAdoptTheFallbackUntilTheirOwnFileIsSaved()
    {
        var drawing = PathOf("drawing.d2cad");
        var other = PathOf("other.d2cad");
        new JsonWorkspaceSettingsStore(PathOf("wpf-workspace.json"))
            .SaveDocument(drawing, new CadDocumentWorkspaceSettings { DisabledSelectionEntityTypes = { "Line" } });
        var wpfText = File.ReadAllText(PathOf("wpf-workspace.json"));

        var store = new JsonWorkspaceSettingsStore(PathOf("avalonia-workspace.json"), PathOf("wpf-workspace.json"));
        Assert.Contains("Line", store.LoadDocument(drawing).DisabledSelectionEntityTypes);
        Assert.False(File.Exists(PathOf("avalonia-workspace.json")));

        store.SaveDocument(other, new CadDocumentWorkspaceSettings { DisabledSelectionEntityTypes = { "Circle" } });
        Assert.Equal(wpfText, File.ReadAllText(PathOf("wpf-workspace.json")));
        var reopened = new JsonWorkspaceSettingsStore(PathOf("avalonia-workspace.json"), PathOf("wpf-workspace.json"));
        Assert.Contains("Line", reopened.LoadDocument(drawing).DisabledSelectionEntityTypes);
        Assert.Contains("Circle", reopened.LoadDocument(other).DisabledSelectionEntityTypes);

        // Once the host has its own file, later WPF changes are not read again.
        new JsonWorkspaceSettingsStore(PathOf("wpf-workspace.json"))
            .SaveDocument(other, new CadDocumentWorkspaceSettings { DisabledSelectionEntityTypes = { "Text" } });
        var later = new JsonWorkspaceSettingsStore(PathOf("avalonia-workspace.json"), PathOf("wpf-workspace.json"));
        Assert.DoesNotContain("Text", later.LoadDocument(other).DisabledSelectionEntityTypes);
    }

    [Fact]
    public void ToolboxLayoutAdoptsTheFallbackUntilItsOwnFileIsSaved()
    {
        new JsonToolboxLayoutSettingsStore(PathOf("wpf-toolbox.json"))
            .Save([new("toolbox.layers", new CadToolboxState { Zone = "RightTop", IsOpen = false })]);
        var wpfText = File.ReadAllText(PathOf("wpf-toolbox.json"));

        var store = new JsonToolboxLayoutSettingsStore(PathOf("avalonia-toolbox.json"), PathOf("wpf-toolbox.json"));
        var adopted = store.Load("toolbox.layers");
        Assert.NotNull(adopted);
        Assert.Equal("RightTop", adopted.Zone);
        Assert.False(adopted.IsOpen);

        store.Save([new("toolbox.layers", new CadToolboxState { Zone = "LeftTop", IsOpen = true })]);
        Assert.Equal(wpfText, File.ReadAllText(PathOf("wpf-toolbox.json")));
        Assert.Equal("LeftTop", new JsonToolboxLayoutSettingsStore(PathOf("avalonia-toolbox.json"), PathOf("wpf-toolbox.json")).Load("toolbox.layers")!.Zone);
    }

    [Fact]
    public void AiSettingsAdoptTheFallbackUntilTheirOwnFileIsSaved()
    {
        var wpf = new AiAssistantSettings { Endpoint = "http://wpf-host:1234/v1" };
        new JsonAiAssistantSettingsStore(PathOf("wpf-ai.json")).Save(wpf);
        var wpfText = File.ReadAllText(PathOf("wpf-ai.json"));

        var store = new JsonAiAssistantSettingsStore(PathOf("avalonia-ai.json"), PathOf("wpf-ai.json"));
        var adopted = store.Load();
        Assert.Equal("http://wpf-host:1234/v1", adopted.Endpoint);
        Assert.False(File.Exists(PathOf("avalonia-ai.json")));

        adopted.Endpoint = "http://avalonia-host:1234/v1";
        store.Save(adopted);
        Assert.Equal(wpfText, File.ReadAllText(PathOf("wpf-ai.json")));
        Assert.Equal("http://avalonia-host:1234/v1", new JsonAiAssistantSettingsStore(PathOf("avalonia-ai.json"), PathOf("wpf-ai.json")).Load().Endpoint);
    }

    [Fact]
    public void AStoreWithoutAFallbackStillStartsFromDefaults()
    {
        Assert.Null(new JsonToolboxLayoutSettingsStore(PathOf("missing-toolbox.json")).Load("toolbox.layers"));
        Assert.Equal(AiAssistantSettings.DefaultEndpoint, new JsonAiAssistantSettingsStore(PathOf("missing-ai.json")).Load().Endpoint);
        Assert.Empty(new JsonWorkspaceSettingsStore(PathOf("missing-workspace.json")).LoadDocument(PathOf("drawing.d2cad")).DisabledSelectionEntityTypes);
    }

    [Fact]
    public void CorruptFallbackFilesAreNeverBackedUpOrModifiedInTheFallbackDirectory()
    {
        var fallbackDirectory = PathOf("fallback-host");
        Directory.CreateDirectory(fallbackDirectory);
        var corruptUser = Path.Combine(fallbackDirectory, "user.json");
        var corruptWorkspace = Path.Combine(fallbackDirectory, "workspace.json");
        var corruptToolbox = Path.Combine(fallbackDirectory, "toolbox.json");
        var corruptAi = Path.Combine(fallbackDirectory, "ai.json");
        foreach (var file in new[] { corruptUser, corruptWorkspace, corruptToolbox, corruptAi })
            File.WriteAllText(file, "{not-valid-json");

        _ = new JsonUserSettingsStore(PathOf("own-user.json"), corruptUser).Load();
        _ = new JsonWorkspaceSettingsStore(PathOf("own-workspace.json"), corruptWorkspace).LoadDocument(PathOf("drawing.d2cad"));
        _ = new JsonToolboxLayoutSettingsStore(PathOf("own-toolbox.json"), corruptToolbox).Load("toolbox.layers");
        _ = new JsonAiAssistantSettingsStore(PathOf("own-ai.json"), corruptAi).Load();

        Assert.Empty(Directory.GetFiles(fallbackDirectory, "*.corrupt-*.json"));
    }
}
