using Direct2dCad.Client.Common.Settings;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.ViewModels.Services.Tests;

/// <summary>A settings file that cannot be read or parsed must never be replaced with this session's defaults.</summary>
public sealed class SettingsPersistenceReviewTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "d2cad-settings-review-" + Guid.NewGuid().ToString("N"));

    public SettingsPersistenceReviewTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private string PathOf(string name) => Path.Combine(_directory, name);

    private static FileStream Lock(string path) => new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private string SaveUserSettingsWithToken(string token)
    {
        var settings = CadUserSettings.CreateDefault();
        settings.Mcp.AccessToken = token;
        new JsonUserSettingsStore(PathOf("user.json")).Save(settings);
        return File.ReadAllText(PathOf("user.json"));
    }

    [Fact]
    public void UserSettingsLockedAtLoadAreNotOverwrittenWithDefaults()
    {
        var original = SaveUserSettingsWithToken("secret-token");
        var store = new JsonUserSettingsStore(PathOf("user.json"));
        CadUserSettings loaded;
        using (Lock(PathOf("user.json")))
            loaded = store.Load();
        Assert.Equal(string.Empty, loaded.Mcp.AccessToken);

        // The lock is gone, but what this session holds is defaults: saving it would wipe the stored token.
        loaded.General.IsDarkTheme = !loaded.General.IsDarkTheme;
        Assert.ThrowsAny<IOException>(() => store.Save(loaded));
        Assert.Equal(original, File.ReadAllText(PathOf("user.json")));
        Assert.Equal("secret-token", new JsonUserSettingsStore(PathOf("user.json")).Load().Mcp.AccessToken);
    }

    [Fact]
    public void BriefLockIsRetriedAndLoadsTheRealFile()
    {
        SaveUserSettingsWithToken("secret-token");
        var held = Lock(PathOf("user.json"));
        var retries = new List<int>();
        // The lock is released when the first attempt has failed, not after a fixed delay that a busy machine
        // could outlast all retries with.
        var read = CadSettingsFile.TryRead(PathOf("user.json"), CadSettingsJsonContext.Default.CadUserSettings, attempt =>
        {
            retries.Add(attempt);
            held.Dispose();
        });
        Assert.Equal([0], retries);
        Assert.Equal(CadSettingsReadStatus.Loaded, read.Status);
        Assert.Equal("secret-token", read.Value!.Mcp.AccessToken);
    }

    [Fact]
    public void WorkspaceSaveMergesIntoAFileThatWasLockedAtLoadAndIsRefusedWhileStillLocked()
    {
        var store = new JsonWorkspaceSettingsStore(PathOf("workspace.json"));
        store.SaveDocument(PathOf("a.d2cad"), new CadDocumentWorkspaceSettings { DisabledSelectionEntityTypes = ["line"] });
        var original = File.ReadAllText(PathOf("workspace.json"));

        var session = new JsonWorkspaceSettingsStore(PathOf("workspace.json"));
        using (Lock(PathOf("workspace.json")))
        {
            Assert.Empty(session.LoadDocument(PathOf("a.d2cad")).DisabledSelectionEntityTypes);
            Assert.ThrowsAny<IOException>(() => session.SaveDocument(PathOf("b.d2cad"), new CadDocumentWorkspaceSettings()));
        }
        Assert.Equal(original, File.ReadAllText(PathOf("workspace.json")));

        session.SaveDocument(PathOf("b.d2cad"), new CadDocumentWorkspaceSettings { DisabledSelectionEntityTypes = ["circle"] });
        var reloaded = new JsonWorkspaceSettingsStore(PathOf("workspace.json"));
        Assert.Equal(["line"], reloaded.LoadDocument(PathOf("a.d2cad")).DisabledSelectionEntityTypes);
        Assert.Equal(["circle"], reloaded.LoadDocument(PathOf("b.d2cad")).DisabledSelectionEntityTypes);
    }

    [Fact]
    public void ToolboxLayoutLockedAtLoadIsNotOverwritten()
    {
        new JsonToolboxLayoutSettingsStore(PathOf("toolbox.json")).Save([new("toolbox.layers", new CadToolboxState { Zone = "Left", IsOpen = true })]);
        var original = File.ReadAllText(PathOf("toolbox.json"));
        var store = new JsonToolboxLayoutSettingsStore(PathOf("toolbox.json"));
        using (Lock(PathOf("toolbox.json")))
            Assert.Null(store.Load("toolbox.layers"));

        Assert.ThrowsAny<IOException>(() => store.Save([new("toolbox.layers", new CadToolboxState { Zone = "Right" })]));
        Assert.Equal(original, File.ReadAllText(PathOf("toolbox.json")));
    }

    [Fact]
    public void MalformedFilesAreBackedUpOnceBeforeDefaultsReplaceThem()
    {
        File.WriteAllText(PathOf("user.json"), "{ \"mcp\": { \"accessToken\": \"typo\" ");
        var store = new JsonUserSettingsStore(PathOf("user.json"));
        var loaded = store.Load();
        store.Load(); // Every editor tab loads again before the first save.
        var backup = Assert.Single(Directory.GetFiles(_directory, "user.corrupt-*.json"));
        Assert.Equal("{ \"mcp\": { \"accessToken\": \"typo\" ", File.ReadAllText(backup));

        // The copy is kept, so saving defaults over the broken file is allowed.
        store.Save(loaded);
        Assert.NotNull(new JsonUserSettingsStore(PathOf("user.json")).Load());
        Assert.Equal("{ \"mcp\": { \"accessToken\": \"typo\" ", File.ReadAllText(backup));
    }

    [Fact]
    public void TryReadReportsEachOutcome()
    {
        var type = CadSettingsJsonContext.Default.CadUserSettings;
        Assert.Equal(CadSettingsReadStatus.Missing, CadSettingsFile.TryRead(PathOf("none.json"), type).Status);
        SaveUserSettingsWithToken("t");
        Assert.Equal(CadSettingsReadStatus.Loaded, CadSettingsFile.TryRead(PathOf("user.json"), type).Status);
        File.WriteAllText(PathOf("bad.json"), "null");
        var corrupt = CadSettingsFile.TryRead(PathOf("bad.json"), type);
        Assert.Equal(CadSettingsReadStatus.Corrupt, corrupt.Status);
        Assert.True(File.Exists(corrupt.BackupPath));
        using (Lock(PathOf("user.json")))
            Assert.Equal(CadSettingsReadStatus.Unreadable, CadSettingsFile.TryRead(PathOf("user.json"), type).Status);
    }
}
