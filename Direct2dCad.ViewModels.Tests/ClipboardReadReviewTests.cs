using System.Runtime.InteropServices;
using Direct2dCad.ViewModels.Services.Platform.Notifications;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// Clipboard paste used to drop every exception from the platform reads, so a busy clipboard gave no
/// feedback and a coding defect looked like an empty clipboard. A read failure is now reported once and
/// the next format is still tried; any other exception reaches the caller.
/// </summary>
public sealed class ClipboardReadReviewTests
{
    [Fact]
    public void ABusyClipboardIsReportedOnceAndPasteFallsBack()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        context.Platform.ClipboardFailure = new COMException("OpenClipboard failed", unchecked((int)0x800401D0));

        Assert.False(vm.BeginClipboardPastePreview().Handled);

        var (content, level) = Assert.Single(context.Platform.SnackbarMessages);
        Assert.Equal(CadMessageLevel.Warning, level);
        Assert.Contains("OpenClipboard failed", content.ToString());
        Assert.False(vm.IsPastePreviewActive);
    }

    [Fact]
    public void DamagedClipboardContentIsReportedAndTheCopiedSelectionIsStillPasted()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        var line = vm.CadEditor.Document.AddLine(new(0, 0), new(20, 0));
        vm.SelectEntities([line.Id]);
        context.Platform.ClipboardFailure = new InvalidDataException("Invalid OLE storage payload.");

        Assert.True(vm.BeginClipboardPastePreview().Handled);

        Assert.True(vm.IsPastePreviewActive);
        Assert.Contains("Invalid OLE storage payload.", Assert.Single(context.Platform.SnackbarMessages).Content.ToString());
    }

    [Fact]
    public void ADefectInAClipboardReaderIsNotMistakenForAnEmptyClipboard()
    {
        using var context = new CadToolboxTestContext();
        var vm = Prepare(context);
        context.Platform.ClipboardFailure = new NullReferenceException("reader defect");

        Assert.Throws<NullReferenceException>(() => vm.BeginClipboardPastePreview());
        Assert.Empty(context.Platform.SnackbarMessages);
    }

    private static CadDocumentViewModel Prepare(CadToolboxTestContext context)
    {
        var vm = context.Document;
        vm.SetViewportSize(800, 600);
        return vm;
    }
}
