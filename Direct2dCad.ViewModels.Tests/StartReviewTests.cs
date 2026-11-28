using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.IO;
using Direct2dCad.Lang.Strings;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.ViewModels.Start;
using MessagePipe;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>The first run: recent files, the sample drawing, files from the command line and from drag and drop.</summary>
public sealed class StartReviewTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cad-start-review-" + Guid.NewGuid().ToString("N"));

    public StartReviewTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private string PathOf(string name) => Path.Combine(_directory, name);

    // Recent files

    [Fact]
    public void RecentFilesPutTheNewestFirstAndKeepTenWithoutCaseDuplicates()
    {
        var store = new InMemoryRecentFilesStore();
        var list = new RecentFileList(store);
        for (var index = 0; index < 12; index++)
            Assert.True(list.Add(PathOf($"drawing{index}.d2cad")));

        Assert.Equal(RecentFileList.Capacity, list.Paths.Count);
        Assert.Equal(PathOf("drawing11.d2cad"), list.Paths[0]);
        Assert.DoesNotContain(PathOf("drawing0.d2cad"), list.Paths);

        Assert.True(list.Add(PathOf("DRAWING5.D2CAD")));
        Assert.Equal(PathOf("DRAWING5.D2CAD"), list.Paths[0]);
        Assert.Single(list.Paths, path => string.Equals(path, PathOf("drawing5.d2cad"), StringComparison.OrdinalIgnoreCase));
        Assert.Equal(RecentFileList.Capacity, list.Paths.Count);
        Assert.False(list.Add(PathOf("DRAWING5.D2CAD")));
        Assert.Equal(list.Paths, store.Load());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative.d2cad")]
    [InlineData(@"\\server\share\remote.d2cad")]
    [InlineData(@"C:\drawings\picture.png")]
    public void RecentFilesIgnoreWhatTheApplicationCannotOpen(string? path)
    {
        var list = new RecentFileList(new InMemoryRecentFilesStore());
        Assert.False(list.Add(path));
        Assert.Empty(list.Paths);
    }

    [Fact]
    public void RecentFilesRemoveAndClear()
    {
        var store = new InMemoryRecentFilesStore();
        var list = new RecentFileList(store);
        list.Add(PathOf("a.d2cad"));
        list.Add(PathOf("b.dxf"));

        Assert.True(list.Remove(PathOf("A.d2cad")));
        Assert.Equal([PathOf("b.dxf")], list.Paths);
        Assert.False(list.Remove(PathOf("a.d2cad")));
        Assert.True(list.Clear());
        Assert.Empty(list.Paths);
        Assert.Empty(store.Load());
        Assert.False(list.Clear());
    }

    [Fact]
    public void RecentFilesSurviveARestartBesideTheUserSettings()
    {
        var path = PathOf(JsonRecentFilesStore.FileName);
        new RecentFileList(new JsonRecentFilesStore(path)).Add(PathOf("kept.d2cad"));

        var reloaded = new RecentFileList(new JsonRecentFilesStore(path));

        Assert.Equal([PathOf("kept.d2cad")], reloaded.Paths);
    }

    [Fact]
    public void AStoredListIsCleanedOnLoad()
    {
        var store = new InMemoryRecentFilesStore();
        store.Save([.. Enumerable.Range(0, 14).Select(index => PathOf($"d{index}.d2cad")), "relative.d2cad", PathOf("D0.D2CAD")]);

        var list = new RecentFileList(store);

        Assert.Equal(RecentFileList.Capacity, list.Paths.Count);
        Assert.Equal(PathOf("d0.d2cad"), list.Paths[0]);
        Assert.DoesNotContain("relative.d2cad", list.Paths);
    }

    // Command line and drag and drop

    [Fact]
    public void TheCommandLineOpensOnlyFullyQualifiedDrawingsAndKeepsItsOptions()
    {
        var drawing = PathOf("plan.d2cad");
        var dxf = PathOf("site.DXF");

        var files = CadStartFiles.ParseCommandLine(
        [
            "--mcp", "--mcp-port", "5300", drawing, "relative.d2cad", "--mcp-token", PathOf("token.dxf"),
            @"\\server\share\remote.dxf", PathOf("notes.txt"), dxf, drawing.ToUpperInvariant()
        ]);

        Assert.Equal([drawing, dxf], files);
    }

    [Theory]
    [InlineData("--smoke-test")]
    [InlineData("--smoke-test-headless")]
    [InlineData("--mcp-stdio")]
    public void DiagnosticRunsOpenNoDrawing(string option)
    {
        Assert.Empty(CadStartFiles.ParseCommandLine([option, PathOf("report.d2cad"), PathOf("plan.d2cad")]));
    }

    [Fact]
    public void DroppedFilesKeepDrawingsAndDxfOnly()
    {
        var files = CadStartFiles.FilterDroppedFiles(
            [PathOf("a.d2cad"), PathOf("b.png"), null, PathOf("c.dxf"), PathOf("A.D2CAD"), "relative.dxf", PathOf("folder")]);

        Assert.Equal([PathOf("a.d2cad"), PathOf("c.dxf")], files);
        Assert.Equal(CadStartFileKind.Dxf, CadStartFiles.GetKind(files[1]));
        Assert.Equal(CadStartFileKind.Drawing, CadStartFiles.GetKind(files[0]));
    }

    // Sample drawing

    [Fact]
    public async Task TheSampleDrawingHasLayersWithContentAndSavesAsAnOrdinaryDrawing()
    {
        var document = CadSampleDrawing.Create("Sample");

        foreach (var name in new[]
                 {
                     CadSampleDrawing.OutlineLayer, CadSampleDrawing.HolesLayer, CadSampleDrawing.CenterLinesLayer,
                     CadSampleDrawing.AnnotationLayer
                 })
        {
            var layer = Assert.Single(document.Layers.Values, layer => layer.Name == name);
            Assert.Contains(document.Entities.Values, entity => entity.LayerId == layer.Id);
        }
        Assert.Equal(5, document.Entities.Values.OfType<CadCircle>().Count());
        Assert.Equal(2, document.Entities.Values.OfType<CadText>().Count());

        var path = PathOf("sample.d2cad");
        await new CadDocumentStorage().SaveAsync(document, path);
        var reloaded = await new CadDocumentStorage().LoadAsync(path);
        Assert.Equal(document.Entities.Count, reloaded.Entities.Count);
    }

    [Fact]
    public void OpenSampleShowsANewUnsavedDrawing()
    {
        using var context = new MainWindowTestContext();
        using var welcome = CreateWelcome(context);

        welcome.OpenSampleCommand.Execute(null);

        var tab = Assert.IsType<EditorTabViewModel>(Assert.Single(context.Layout.Documents));
        Assert.Same(tab, context.ViewModel.CurrentEditorTabViewModel);
        Assert.Equal(Strings.StartSampleDrawingName, tab.DocumentName);
        Assert.Equal(string.Empty, tab.CurrentFilePath);
        Assert.False(tab.CadDocumentViewModel.CadEditor.DocumentCommands.CanUndo); // Built as the document, not drawn into it.
        Assert.NotEmpty(tab.CadDocumentViewModel.CadEditor.Document.Entities);
        Assert.Empty(welcome.RecentFiles);
    }

    // Welcome page

    [Fact]
    public async Task FilesFromOutsideOpenThroughTheirFlowAndBecomeRecent()
    {
        var drawing = PathOf("plan.d2cad");
        var source = CadDocument.Create("Plan");
        source.AddCircle(new Direct2dCad.Db.Geometry.CadPointD(1, 1), 1);
        await new CadDocumentStorage().SaveAsync(source, drawing);
        var dxf = PathOf("site.dxf");
        await File.WriteAllTextAsync(dxf, Dxf(withUnits: true));
        using var context = new MainWindowTestContext();
        using var welcome = CreateWelcome(context);

        await context.ViewModel.OpenFilesAsync(CadStartFiles.FilterDroppedFiles([drawing, PathOf("ignored.png"), dxf]));

        var tabs = context.Layout.Documents.OfType<EditorTabViewModel>().ToArray();
        Assert.Equal(2, tabs.Length);
        Assert.Equal(drawing, tabs[0].CurrentFilePath);
        Assert.Equal(string.Empty, tabs[1].CurrentFilePath); // A DXF import is a new, unsaved drawing.
        Assert.IsType<CadLine>(Assert.Single(tabs[1].CadDocumentViewModel.CadEditor.Document.Entities.Values));
        Assert.Equal([dxf, drawing], welcome.RecentFiles.Select(item => item.Path));
        Assert.Empty(context.Dialogs.Errors);
    }

    [Fact]
    public async Task OpenFileAtAsyncTrimsSurroundingWhitespace()
    {
        var drawing = PathOf("trimmed.d2cad");
        await new CadDocumentStorage().SaveAsync(CadDocument.Create("Trimmed"), drawing);
        using var context = new MainWindowTestContext();

        await context.ViewModel.OpenFileAtAsync($"  {drawing}  ");

        var tab = Assert.IsType<EditorTabViewModel>(Assert.Single(context.Layout.Documents));
        Assert.Equal(drawing, tab.CurrentFilePath);
        Assert.Empty(context.Dialogs.Errors);
    }

    [Fact]
    public async Task ADxfWithoutUnitsGoesThroughTheUnitQuestion()
    {
        var dxf = PathOf("unitless.dxf");
        await File.WriteAllTextAsync(dxf, Dxf(withUnits: false));
        using var context = new MainWindowTestContext();

        // The test dialog declines the unit question, which cancels the import without an error.
        await context.ViewModel.OpenFileAtAsync(dxf);

        Assert.Empty(context.Layout.Documents);
        Assert.Empty(context.Dialogs.Errors);
    }

    [Fact]
    public async Task ChoosingAMissingRecentFileRemovesItAndSaysSo()
    {
        var store = new InMemoryRecentFilesStore();
        var kept = PathOf("kept.d2cad");
        await new CadDocumentStorage().SaveAsync(CadDocument.Create("Kept"), kept);
        store.Save([PathOf("gone.d2cad"), kept]);
        using var context = new MainWindowTestContext();
        using var welcome = CreateWelcome(context, store);

        await welcome.OpenRecentCommand.ExecuteAsync(welcome.RecentFiles[0]);

        Assert.Empty(context.Layout.Documents);
        Assert.Equal([kept], welcome.RecentFiles.Select(item => item.Path));
        Assert.Equal([kept], store.Load());
        var (content, level) = Assert.Single(context.Context.Platform.SnackbarMessages);
        Assert.Equal(CadMessageLevel.Warning, level);
        Assert.Contains("gone.d2cad", content.ToString(), StringComparison.Ordinal);

        await welcome.OpenRecentCommand.ExecuteAsync(welcome.RecentFiles[0]);
        Assert.Equal(kept, Assert.IsType<EditorTabViewModel>(Assert.Single(context.Layout.Documents)).CurrentFilePath);
    }

    [Fact]
    public void ClearRecentEmptiesTheListAndDisablesItself()
    {
        var store = new InMemoryRecentFilesStore();
        store.Save([PathOf("a.d2cad")]);
        using var context = new MainWindowTestContext();
        using var welcome = CreateWelcome(context, store);
        Assert.True(welcome.HasRecentFiles);
        Assert.True(welcome.ClearRecentCommand.CanExecute(null));

        welcome.ClearRecentCommand.Execute(null);

        Assert.False(welcome.HasRecentFiles);
        Assert.Empty(store.Load());
        Assert.False(welcome.ClearRecentCommand.CanExecute(null));
    }

    [Fact]
    public void ATabThatGainsAPathBecomesRecentButEditsDoNotReorderTheList()
    {
        using var context = new MainWindowTestContext();
        using var welcome = CreateWelcome(context);
        var writer = new RecordingDocumentWriter();
        var first = context.Context.CreateEditorTab(context.Dialogs, context.Files, writer);
        var other = PathOf("other.d2cad");

        first.Load(CadDocument.Create("First"), PathOf("first.d2cad"));
        welcome.RecentFileList.Add(other);
        first.CadDocumentViewModel.CadEditor.AddLine(new(0, 0), new(1, 1), first.CadDocumentViewModel.DrawingLayerId);

        Assert.Equal([other, PathOf("first.d2cad")], welcome.RecentFiles.Select(item => item.Path));
        first.Dispose();
    }

    [Fact]
    public void TheWelcomePageStartsNewAndOpenThroughTheMainCommands()
    {
        using var context = new MainWindowTestContext();
        using var welcome = CreateWelcome(context);

        welcome.NewDrawingCommand.Execute(null);

        Assert.IsType<EditorTabViewModel>(Assert.Single(context.Layout.Documents));
    }

    private static WelcomeViewModel CreateWelcome(MainWindowTestContext context, IRecentFilesStore? store = null) =>
        new(context.ViewModel, context.Context.Platform,
            context.Context.GetService<ISubscriber<EditorTabDocumentSummaryChangedMessage>>(), store ?? new InMemoryRecentFilesStore());

    private static string Dxf(bool withUnits) =>
        "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1015\n" + (withUnits ? "9\n$INSUNITS\n70\n4\n" : "") + "0\nENDSEC\n" +
        "0\nSECTION\n2\nENTITIES\n0\nLINE\n8\n0\n10\n0\n20\n0\n30\n0\n11\n10\n21\n10\n31\n0\n0\nENDSEC\n0\nEOF\n";
}
