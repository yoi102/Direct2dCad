using System.Globalization;
using Direct2dCad.Db.Cad;
using Direct2dCad.IO;
using Direct2dCad.ViewModels.Start;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// A drawing's tab, document explorer entry and recovery copies are named after its file unless the user named it.
/// Before this, every drawing saved from a new document kept the tab title "Untitled" for good, also when reopened.
/// </summary>
public sealed class EditorTabDocumentNameTests
{
    [Fact]
    public async Task NewDrawingSavedToAFileTakesTheFileNameWithoutBecomingModified()
    {
        using var context = new CadToolboxTestContext();
        using var tab = context.CreateEditorTab(new RecordingDialogService(), new RecordingFileDialogs(), new RecordingDocumentWriter());
        Assert.Equal(CadDocument.DefaultName, tab.Title);
        Assert.Equal(CadDocument.DefaultName, tab.ToolTip);

        Assert.True(await tab.SaveToFileForWorkspaceToolAsync("bracket.d2cad", default));

        Assert.Equal("bracket", tab.Title);
        Assert.Equal("bracket", tab.DocumentName);
        Assert.Equal(tab.CurrentFilePath, tab.ToolTip);
        Assert.EndsWith("bracket.d2cad", tab.ToolTip, StringComparison.OrdinalIgnoreCase);
        Assert.False(tab.IsModified);
    }

    [Fact]
    public async Task NameTakenFromAFileFollowsSaveAsButNotAPlainSave()
    {
        using var context = new CadToolboxTestContext();
        using var tab = context.CreateEditorTab(new RecordingDialogService(), new RecordingFileDialogs(), new RecordingDocumentWriter());
        Assert.True(await tab.SaveToFileForWorkspaceToolAsync("first.d2cad", default));
        Assert.Equal("first", tab.Title);

        Assert.True(await tab.SaveToFileForWorkspaceToolAsync("second.d2cad", default));
        Assert.Equal("second", tab.Title);

        Assert.True(tab.TryRenameDocument("Second floor"));
        Assert.True(await tab.SaveToFileForWorkspaceToolAsync("second.d2cad", default));
        Assert.Equal("Second floor", tab.Title);
        Assert.Equal(tab.CurrentFilePath, tab.ToolTip);
    }

    [Fact]
    public async Task NameTheUserTypedIsKeptOnSaveAs()
    {
        using var context = new CadToolboxTestContext();
        using var tab = context.CreateEditorTab(new RecordingDialogService(), new RecordingFileDialogs(), new RecordingDocumentWriter());
        Assert.True(tab.TryRenameDocument("Bracket assembly"));
        Assert.Equal("Bracket assembly", tab.ToolTip);

        Assert.True(await tab.SaveToFileForWorkspaceToolAsync("bracket.d2cad", default));

        Assert.Equal("Bracket assembly", tab.Title);
        Assert.Equal("Bracket assembly", tab.DocumentName);
        Assert.Equal(tab.CurrentFilePath, tab.ToolTip);
    }

    [Theory]
    [InlineData(CadDocument.DefaultName, "plan")]
    [InlineData("A4", "plan")]
    [InlineData("Loaded", "Loaded")]
    public void OpeningAFileUsesItsNameUnlessTheDrawingWasNamed(string storedName, string expectedTitle)
    {
        using var context = new CadToolboxTestContext();
        using var tab = context.CreateEditorTab(new RecordingDialogService(), new RecordingFileDialogs(), new RecordingDocumentWriter());

        tab.Load(CadDocument.Create(storedName), Path.GetFullPath("plan.d2cad"));

        Assert.Equal(expectedTitle, tab.Title);
        Assert.Equal(expectedTitle, tab.DocumentName);
        Assert.Equal(Path.GetFullPath("plan.d2cad"), tab.ToolTip);
        Assert.False(tab.IsModified);
    }

    [Fact]
    public async Task RecoveredDrawingTakesTheNameOfTheFileItIsSavedTo()
    {
        using var context = new CadToolboxTestContext();
        using var tab = context.CreateEditorTab(new RecordingDialogService(), new RecordingFileDialogs(), new RecordingDocumentWriter());
        var recovered = CadDocument.Create(CadDocumentNames.Recovered("bracket"));
        tab.Load(recovered, string.Empty);
        Assert.Equal(CadDocumentNames.Recovered("bracket"), tab.Title);
        Assert.Equal(tab.Title, tab.ToolTip);

        Assert.True(await tab.SaveToFileForWorkspaceToolAsync("bracket-restored.d2cad", default));

        Assert.Equal("bracket-restored", tab.Title);
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("", null, true)]
    [InlineData(CadDocument.DefaultName, null, true)]
    [InlineData("Letter", null, true)]
    [InlineData("Bracket", null, false)]
    [InlineData("bracket", @"C:\drawings\Bracket.d2cad", true)]
    [InlineData("Bracket v2", @"C:\drawings\Bracket.d2cad", false)]
    public void AutomaticNames(string? name, string? previousFilePath, bool automatic) =>
        Assert.Equal(automatic, CadDocumentNames.IsAutomatic(name, previousFilePath));

    [Fact]
    public async Task SaveAsStoresTheNameItGivesTheDrawing()
    {
        // New drawing, Save As Plan, Save As Plan-v2: the files stored "Untitled" and "Plan", because the tab took the
        // new name only after the save, so Plan-v2.d2cad reopened as "Plan".
        var folder = Directory.CreateTempSubdirectory("d2cad-names-");
        try
        {
            var storage = new CadDocumentStorage();
            using var context = new CadToolboxTestContext();
            using var tab = context.CreateEditorTab(new RecordingDialogService(), new RecordingFileDialogs(), storage);
            var plan = Path.Combine(folder.FullName, "Plan.d2cad");
            var planV2 = Path.Combine(folder.FullName, "Plan-v2.d2cad");

            Assert.True(await tab.SaveToFileForWorkspaceToolAsync(plan, default));
            Assert.True(await tab.SaveToFileForWorkspaceToolAsync(planV2, default));

            Assert.Equal("Plan-v2", tab.Title);
            Assert.False(tab.IsModified);
            Assert.False(tab.UndoCommand.CanExecute(null));
            Assert.Equal("Plan", (await storage.LoadAsync(plan)).Name);
            Assert.Equal("Plan-v2", (await storage.LoadAsync(planV2)).Name);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task SaveAndSaveAsCommandsStoreTheNameTheTabShows()
    {
        using var context = new CadToolboxTestContext();
        var files = new RecordingFileDialogs { SavePath = Path.GetFullPath("first.d2cad") };
        var writer = new RecordingDocumentWriter();
        using var tab = context.CreateEditorTab(new RecordingDialogService(), files, writer);

        await tab.SaveFileCommand.ExecuteAsync(null);
        await tab.SaveFileCommand.ExecuteAsync(null);
        files.SavePath = Path.GetFullPath("second.d2cad");
        await tab.SaveAsFileCommand.ExecuteAsync(null);

        Assert.Equal(["first", "first", "second"], writer.StoredNames);
        Assert.Equal("second", tab.Title);
        Assert.False(tab.IsModified);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveAsThatDoesNotFinishKeepsTheName(bool cancelled)
    {
        using var context = new CadToolboxTestContext();
        var dialogs = new RecordingDialogService();
        var writer = new RecordingDocumentWriter { Failure = cancelled ? new OperationCanceledException() : new IOException("Disk full.") };
        using var tab = context.CreateEditorTab(dialogs, new RecordingFileDialogs { SavePath = Path.GetFullPath("plan.d2cad") }, writer);

        await tab.SaveAsFileCommand.ExecuteAsync(null);

        Assert.Equal(CadDocument.DefaultName, tab.Title);
        Assert.Equal(CadDocument.DefaultName, tab.DocumentName);
        Assert.Equal(string.Empty, tab.CurrentFilePath);
        Assert.Equal(cancelled ? 0 : 1, dialogs.Errors.Count);
    }

    [Fact]
    public async Task CompatibleCopyStoresAndShowsTheCopysName()
    {
        var folder = Directory.CreateTempSubdirectory("d2cad-names-");
        try
        {
            var storage = new CadDocumentStorage();
            var original = Path.Combine(folder.FullName, "Plan.d2cad");
            await storage.SaveAsync(CadDocument.Create(CadDocument.DefaultName), original);
            using var context = new CadToolboxTestContext();
            using var tab = context.CreateEditorTab(new RecordingDialogService(), new RecordingFileDialogs(), storage);
            var document = await storage.LoadAsync(original);
            document.SetCompatibilityReadOnly("Future sections");
            tab.Load(document, original);
            Assert.Equal("Plan", tab.Title);
            var copy = Path.Combine(folder.FullName, "Plan-compatible.d2cad");

            Assert.True(await tab.SaveCompatibleCopyForToolAsync(copy, new(), default));

            Assert.Equal("Plan-compatible", tab.Title);
            Assert.Equal("Plan-compatible", (await storage.LoadAsync(copy)).Name);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task TypedNameThatMatchesTheFileIsKeptOnTheNextSaveAs()
    {
        // Renamed to "Bracket", saved as the suggested Bracket.d2cad, then saved as Bracket-rev2.d2cad: the typed name
        // looked like one taken from the file and silently became "Bracket-rev2".
        using var context = new CadToolboxTestContext();
        var writer = new RecordingDocumentWriter();
        using var tab = context.CreateEditorTab(new RecordingDialogService(), new RecordingFileDialogs(), writer);
        Assert.True(tab.TryRenameDocument("Bracket"));
        Assert.True(await tab.SaveToFileForWorkspaceToolAsync("Bracket.d2cad", default));

        Assert.True(await tab.SaveToFileForWorkspaceToolAsync("Bracket-rev2.d2cad", default));

        Assert.Equal("Bracket", tab.Title);
        Assert.Equal(["Bracket", "Bracket"], writer.StoredNames);
    }

    [Fact]
    public async Task NameGivenToATemplateDrawingIsKeptOnSaveAs()
    {
        using var context = new MainWindowTestContext();
        var tab = context.ViewModel.CreateTemplateDocument("A4", "Bracket");
        Assert.True(await tab.SaveToFileForWorkspaceToolAsync("Bracket.d2cad", default));

        Assert.True(await tab.SaveToFileForWorkspaceToolAsync("Bracket-rev2.d2cad", default));

        Assert.Equal("Bracket", tab.Title);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("ja-JP")]
    [InlineData("zh-CN")]
    public void SampleAndRecoveredNamesAreAutomaticWhateverTheLanguageNow(string uiCulture)
    {
        // A sample drawing saved under the Japanese UI and reopened under the English one kept "サンプル図面".
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(uiCulture);
            foreach (var name in new[] { "Sample drawing", "サンプル図面", "示例图纸", "Bracket · Recovered", "Bracket · 復元", "Bracket · 恢复" })
                Assert.True(CadDocumentNames.IsAutomatic(name), name);
            Assert.False(CadDocumentNames.IsAutomatic("Bracket 復元"));
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DrawingImportedFromDxfTakesTheNameOfTheDrawingFile(bool throughAssistantTool)
    {
        var folder = Directory.CreateTempSubdirectory("d2cad-names-");
        try
        {
            var dxf = Path.Combine(folder.FullName, "site.dxf");
            await File.WriteAllTextAsync(dxf,
                "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1018\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n0\nSECTION\n2\nENTITIES\n0\nENDSEC\n0\nEOF\n");
            using var main = new MainWindowTestContext();
            using var workspace = new ToolExecutionWorkspace();
            EditorTabViewModel tab;
            if (throughAssistantTool)
            {
                await ToolExecutionWorkspace.Execute(new CadWorkspaceToolExecutor(workspace), "open_dxf", new { file_path = dxf });
                tab = (EditorTabViewModel)workspace.GetActiveDocument()!.Host;
            }
            else
            {
                await main.ViewModel.ImportDxfFileAsync(dxf);
                tab = Assert.IsType<EditorTabViewModel>(main.ViewModel.CurrentEditorTabViewModel);
            }
            Assert.Equal("site", tab.Title);

            Assert.True(await tab.SaveToFileForWorkspaceToolAsync(Path.Combine(folder.FullName, "plan.d2cad"), default));

            Assert.Equal("plan", tab.Title);
        }
        finally { folder.Delete(true); }
    }
}
