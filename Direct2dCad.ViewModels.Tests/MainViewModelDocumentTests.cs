using System.IO;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO;
using Direct2dCad.ViewModels.Services.Platform.Notifications;

namespace Direct2dCad.ViewModels.Tests;

public sealed class MainViewModelDocumentTests
{
    [Fact]
    public async Task OpeningADrawingFileAddsAnActiveTabWithItsContent()
    {
        var path = Path.Combine(Path.GetTempPath(), "cad-main-open-" + Guid.NewGuid() + ".d2cad");
        var source = CadDocument.Create("From disk");
        source.AddCircle(new CadPointD(5, 5), 2);
        await new CadDocumentStorage().SaveAsync(source, path);
        try
        {
            using var context = new MainWindowTestContext();
            context.Files.OpenPath = path;

            await context.ViewModel.OpenFileCommand.ExecuteAsync(null);

            var tab = Assert.IsType<EditorTabViewModel>(Assert.Single(context.Layout.Documents));
            Assert.Same(tab, context.ViewModel.CurrentEditorTabViewModel);
            Assert.Equal(path, tab.CurrentFilePath);
            Assert.Equal("From disk", tab.DocumentName);
            Assert.False(tab.IsModified);
            Assert.IsType<CadCircle>(Assert.Single(tab.CadDocumentViewModel.CadEditor.Document.Entities.Values));
            Assert.Empty(context.Dialogs.Errors);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CancellingTheOpenDialogChangesNothing()
    {
        using var context = new MainWindowTestContext();
        context.Files.OpenPath = null;

        await context.ViewModel.OpenFileCommand.ExecuteAsync(null);

        Assert.Empty(context.Layout.Documents);
        Assert.Empty(context.Dialogs.Errors);
    }

    [Fact]
    public void NewDocumentsBecomeCurrentAndEachGetsItsOwnTab()
    {
        using var context = new MainWindowTestContext();

        context.ViewModel.NewCommand.Execute(null);
        var first = context.ViewModel.CurrentEditorTabViewModel;
        context.ViewModel.NewCommand.Execute(null);
        var second = context.ViewModel.CurrentEditorTabViewModel;

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotSame(first, second);
        Assert.Equal(2, context.Layout.Documents.Count());
    }

    [Fact]
    public void PastingAnImageWithoutADocumentOnlyWarns()
    {
        using var context = new MainWindowTestContext();
        var platform = context.Context.Platform;
        platform.ClipboardImage = new CadImageImportData(200, 100, 800, new byte[80000], "image/png", "clip.png");

        context.ViewModel.PasteImageFromClipboardCommand.Execute(null);

        // Nothing was inserted, so the user must not also be told the image was pasted.
        var message = Assert.Single(platform.SnackbarMessages);
        Assert.Equal(CadMessageLevel.Warning, message.Level);
    }

    [Fact]
    public void ASmallImageInATinyViewKeepsItsShape()
    {
        using var context = new MainWindowTestContext();
        var platform = context.Context.Platform;
        var (tab, _) = context.AddDocument("Pictures");
        // A view only a few millimetres across asks for an image smaller than the 1 mm minimum.
        tab.CadDocumentViewModel.SetViewportSize(2, 2);
        platform.ClipboardImage = new CadImageImportData(200, 100, 800, new byte[80000], "image/png", "clip.png");

        context.ViewModel.PasteImageFromClipboardCommand.Execute(null);

        var image = Assert.IsType<CadImage>(Assert.Single(tab.CadDocumentViewModel.CadEditor.Document.Entities.Values));
        Assert.Equal(2, image.FrameBounds.Width / image.FrameBounds.Height, 6);
        Assert.True(image.FrameBounds.Height >= 1);
    }

    [Fact]
    public void InsertingAnImageSelectsItAndReportsAFailedLoad()
    {
        using var context = new MainWindowTestContext();
        var platform = context.Context.Platform;
        platform.ClipboardImage = new CadImageImportData(200, 100, 800, new byte[80000], "image/png", "clip.png");

        var (tab, _) = context.AddDocument("Pictures");
        tab.CadDocumentViewModel.SetViewportSize(800, 600);
        context.ViewModel.PasteImageFromClipboardCommand.Execute(null);
        var image = Assert.IsType<CadImage>(Assert.Single(tab.CadDocumentViewModel.CadEditor.Document.Entities.Values));
        Assert.Equal("clip.png", image.SourceName);
        Assert.Equal([image.Id], tab.CadDocumentViewModel.CadEditor.Selection.EntityIds);
        Assert.Equal(2, image.FrameBounds.Width / image.FrameBounds.Height, 6);
        Assert.Equal(CadMessageLevel.Information, platform.SnackbarMessages[^1].Level);

        platform.ClipboardImage = null;
        context.ViewModel.PasteImageFromClipboardCommand.Execute(null);
        Assert.Equal(CadMessageLevel.Warning, platform.SnackbarMessages[^1].Level);
        Assert.Single(tab.CadDocumentViewModel.CadEditor.Document.Entities.Values);

        // The test platform cannot read files, so loading fails and is shown to the user.
        context.Files.ImagePath = Path.Combine(Path.GetTempPath(), "picture.png");
        context.ViewModel.InsertImageFromFileCommand.Execute(null);
        Assert.Single(context.Dialogs.Errors);
        Assert.Single(tab.CadDocumentViewModel.CadEditor.Document.Entities.Values);
    }
}
