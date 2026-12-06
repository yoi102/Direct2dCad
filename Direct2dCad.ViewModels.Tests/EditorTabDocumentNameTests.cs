using Direct2dCad.Db.Cad;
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
}
