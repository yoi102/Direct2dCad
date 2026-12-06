using System.IO;
using System.Printing;
using System.Runtime.InteropServices;
using System.Windows.Media;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Desktop.Printing;
using Direct2dCad.ViewModels.Services.Platform.Printing;
using Direct2dCad.Windows.Interop;
using Direct2dCad.wpf.Services.Printing;
using Direct2dCad.wpf.Views.Dialogs;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// WPF printing on the shared Direct2D print path: the print job records the shared page and hands it, with the
/// DEVMODE of the PrintTicket the preview dialog validated, to the Direct2D print control. The tests stand in for
/// the final hand-over (VectorPrinting.Submit) and write the page to an XPS file instead: no job is ever sent to a
/// print queue. The ticket is validated against Microsoft Print to PDF, which is only asked for its settings.
/// </summary>
[Trait("Category", "WindowsIntegration")]
public sealed class WpfPrintJobTests
{
    private const string PdfQueue = "Microsoft Print to PDF";

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task PrintJobHandsTheSharedPageAndTheValidatedTicketsDevModeToThePrintControl()
    {
        var request = Sheet();
        var selection = await ValidateAsync(request, PageOrientation.Landscape, copies: 3);
        using var ticketStream = new MemoryStream(selection.ValidatedTicket!);
        var ticket = new PrintTicket(ticketStream);
        CadPrintJobSettings? job = null;
        byte[]? devMode = null;
        string? jobName = null;
        (double Width, double Height) size = default;
        var directory = Path.Combine(Path.GetTempPath(), $"Direct2dCad-WpfPrintJob-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var xps = Path.Combine(directory, "job.xps");
            var submission = await CadPrintService.StartPrintJobAsync(request, selection, CancellationToken.None, (page, settings, name, mode, width, height, onSubmitted, _) =>
            {
                (job, jobName, size) = (settings, name, (width, height));
                devMode = new byte[(ushort)Marshal.ReadInt16(mode, 68) + (ushort)Marshal.ReadInt16(mode, 70)];
                Marshal.Copy(mode, devMode, 0, devMode.Length);
                VectorPrinting.ExportXps(page.DevicePointer, page.CommandListPointer, xps, (float)width, (float)height);
                onSubmitted();
                return new CadPrintCompletion(CadPrintCompletionStatus.Completed);
            });
            var result = await submission.Completion!;
            var printed = await XpsPageInspector.ReadAsync(xps);

            Assert.Equal(CadPrintCompletionStatus.Completed, result.Status);
            Assert.NotNull(job);
            using (var server = new LocalPrintServer())
            using (var queue = server.GetPrintQueue(PdfQueue))
                Assert.Equal(queue.FullName, job.PrinterName);
            Assert.Equal(request.DocumentName, jobName);
            // The ticket's own resolution (the driver may not offer the one asked for).
            Assert.Equal(Math.Clamp(Math.Max(ticket.PageResolution?.X ?? 0, ticket.PageResolution?.Y ?? 0) is > 0 and var dpi ? dpi : 300, 72, 1200), job.Dpi);
            // The DEVMODE carries the ticket's orientation, paper and copies to the job (dmOrientation, dmPaperSize,
            // dmCopies; DMORIENT_LANDSCAPE = 2, DMPAPER_A4 = 9).
            Assert.NotNull(devMode);
            Assert.Equal(PageOrientation.Landscape, ticket.PageOrientation);
            Assert.Equal(2, BitConverter.ToInt16(devMode, 76));
            Assert.Equal(9, BitConverter.ToInt16(devMode, 78));
            Assert.Equal(ticket.CopyCount ?? 1, BitConverter.ToInt16(devMode, 86));
            // The landscape A4 page, the sheet on it as vectors.
            Assert.Equal((selection.PageWidth, selection.PageHeight), size);
            Assert.True(size.Width > size.Height);
            Assert.Equal(size.Width, printed.Width, 1);
            Assert.Equal(size.Height, printed.Height, 1);
            Assert.InRange(printed.Paths, 2, int.MaxValue);
            Assert.InRange(printed.Glyphs, 1, int.MaxValue);
            Assert.Equal(0, printed.Images);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // A job that fails or is canceled after its page was handed over must still be reported, not lost.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task PrintJobReportsAFailedOrCanceledJobAfterItWasSubmitted(bool canceled)
    {
        var request = Sheet();
        var selection = await ValidateAsync(request, PageOrientation.Portrait, copies: 1);

        var submission = await CadPrintService.StartPrintJobAsync(request, selection, CancellationToken.None, (_, _, _, _, _, _, onSubmitted, _) =>
        {
            onSubmitted();
            throw canceled ? new OperationCanceledException("The print job was canceled.") : new IOException("The printer is out of paper.");
        });
        var result = await submission.Completion!;

        Assert.Equal(canceled ? CadPrintCompletionStatus.Cancelled : CadPrintCompletionStatus.Failed, result.Status);
        if (!canceled)
            Assert.Equal("The printer is out of paper.", result.Error);
    }

    // A job that fails before its page is handed over fails the print command itself, which shows the error.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task PrintJobThatFailsBeforeSubmittingFailsThePrintCommand()
    {
        var request = Sheet();
        var selection = await ValidateAsync(request, PageOrientation.Portrait, copies: 1);

        var error = await Assert.ThrowsAsync<IOException>(() => CadPrintService.StartPrintJobAsync(
            request, selection, CancellationToken.None, (_, _, _, _, _, _, _, _) => throw new IOException("The printer is offline.")));

        Assert.Equal("The printer is offline.", error.Message);
    }

    // A job canceled before its page is handed over (a driver's save prompt the user closed) cancels the command: it
    // faulted it, and the tab showed the cancel in an error dialog.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task PrintJobCanceledBeforeSubmittingCancelsThePrintCommand()
    {
        var request = Sheet();
        var selection = await ValidateAsync(request, PageOrientation.Portrait, copies: 1);

        var started = CadPrintService.StartPrintJobAsync(
            request, selection, CancellationToken.None, (_, _, _, _, _, _, _, _) => throw new OperationCanceledException("The operation was canceled by the user."));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => started);

        Assert.True(started.IsCanceled, $"The print command ended {started.Status}, not canceled.");
    }

    // The print command ends when the page is handed over (Avalonia kept its modal busy overlay up while it waited
    // for the job's final status); the job's outcome follows in the result's completion, whatever it is.
    [Theory]
    [InlineData(CadPrintCompletionStatus.Completed)]
    [InlineData(CadPrintCompletionStatus.Cancelled)]
    [InlineData(CadPrintCompletionStatus.Unknown)]
    public async Task PrintJobsReportTheHandOverBeforeTheJobsOutcome(CadPrintCompletionStatus outcome)
    {
        using var release = new ManualResetEventSlim();
        var started = CadPrintJobs.StartAsync(onSubmitted =>
        {
            onSubmitted();
            // The job waits for its final status after the hand-over, at most until released here.
            release.Wait(TimeSpan.FromSeconds(10));
            return new CadPrintCompletion(outcome);
        }, CancellationToken.None);
        try
        {
            var result = await started.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(result.IsSubmitted);
            Assert.False(result.Completion!.IsCompleted);
            release.Set();
            Assert.Equal(outcome, (await result.Completion.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        }
        finally { release.Set(); }
    }

    // A pending cancel stops the job before anything is recorded or submitted.
    [Fact]
    public async Task PrintJobsCanceledBeforeTheyStartSubmitNothing()
    {
        var ran = false;
        var started = CadPrintJobs.StartAsync(_ => { ran = true; return new CadPrintCompletion(CadPrintCompletionStatus.Completed); },
            new CancellationToken(true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => started);
        Assert.True(started.IsCanceled);
        Assert.False(ran);
    }

    // The WPF preview drew the page again for every change, copies and the print resolution included, although the
    // preview has its own resolution: those now keep the drawn preview, while a change of the page draws it again.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task ChangingOnlyCopiesOrResolutionKeepsTheDrawnPreview()
    {
        var request = Sheet();
        var selection = (await ValidateAsync(request, PageOrientation.Landscape, copies: 1)) with { ValidatedTicket = null };
        var renders = 0;
        ImageSource Render(CadPrintRequest r, CadRectD range, CadPrintPreviewSelection s)
        {
            renders++;
            return CadPrintService.CreatePagePreview(r, range, s);
        }

        var first = await CadPrintService.ValidatePreviewAsync(request, selection, renderPreview: Render);
        var copies = await CadPrintService.ValidatePreviewAsync(request, selection with { Copies = 4, RenderDpi = 600 }, first, Render);
        var turned = await CadPrintService.ValidatePreviewAsync(request, selection with { Orientation = PageOrientation.Portrait }, copies, Render);

        Assert.Same(first.Image, copies.Image);
        Assert.Equal(4, copies.Selection.Copies);
        Assert.NotSame(copies.Image, turned.Image);
        Assert.Equal(2, renders);
    }

    // In WPF the preview is drawn as part of validating the settings, so a preview that failed (a device that cannot
    // rasterize a page that large) left the Print button disabled. The settings still validate and print; the dialog
    // shows the preview's error instead of the image.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task APreviewThatCannotBeDrawnStillValidatesTheSettings()
    {
        var request = Sheet();
        var selection = (await ValidateAsync(request, PageOrientation.Portrait, copies: 1)) with { ValidatedTicket = null };

        var result = await CadPrintService.ValidatePreviewAsync(request, selection,
            renderPreview: (_, _, _) => throw new ArgumentOutOfRangeException("pixelScale", "The page is larger than the device can rasterize."));

        Assert.NotEmpty(result.Selection.ValidatedTicket!);
        Assert.NotNull(result.Selection.Placement);
        Assert.Null(result.Image);
        Assert.Contains("larger than the device can rasterize", result.PreviewError);
    }

    // The ticket started from the queue's defaults before the user's own printing preferences (UserPrintTicket), so
    // the preferences a user set for the printer were ignored; the driver's own dialog, once used, comes first.
    [Fact]
    public void PrinterSettingsStartFromTheDriverDialogElseTheUsersPreferences()
    {
        var user = new PrintTicket { CopyCount = 2 };
        var queueDefault = new PrintTicket { CopyCount = 5 };
        var driver = new PrintTicket { CopyCount = 7 };
        using var driverXml = new MemoryStream();
        driver.GetXmlStream().CopyTo(driverXml);

        Assert.Equal(2, CadPrintService.ResolveBaselineTicket(null, user, queueDefault).CopyCount);
        Assert.Equal(5, CadPrintService.ResolveBaselineTicket(null, null, queueDefault).CopyCount);
        Assert.Equal(7, CadPrintService.ResolveBaselineTicket(driverXml.ToArray(), user, queueDefault).CopyCount);
    }

    // The WPF dialog had no button for the printer driver's own settings (the Avalonia preview has one). The driver's
    // dialog edits the DEVMODE of the selection's validated ticket; what the user confirms becomes the next ticket's
    // baseline and reaches the job's DEVMODE through PrintTicketConverter. A stand-in plays the driver's dialog here.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task DriverSettingsReachTheJobsDevMode()
    {
        var request = Sheet();
        var selection = (await ValidateAsync(request, PageOrientation.Portrait, copies: 1)) with { ValidatedTicket = null };
        string? shownFor = null;
        byte[]? shown = null;

        var choice = await CadPrintService.RunOnStaThreadAsync(() => CadPrintService.EditDriverSettings(selection, 0, (owner, printer, devMode) =>
        {
            (shownFor, shown) = (printer, devMode.ToArray());
            // The user picks landscape in the driver's dialog (dmOrientation, DMORIENT_LANDSCAPE = 2).
            BitConverter.GetBytes((short)2).CopyTo(devMode, 76);
            return devMode;
        }));
        var canceled = await CadPrintService.RunOnStaThreadAsync(() => CadPrintService.EditDriverSettings(selection, 0, (_, _, _) => null));

        Assert.Null(canceled);
        Assert.NotNull(choice);
        using (var server = new LocalPrintServer())
        using (var queue = server.GetPrintQueue(PdfQueue))
            Assert.Equal(queue.FullName, shownFor);
        // The dialog starts from the selection: portrait A4 (DMPAPER_A4 = 9).
        Assert.Equal(1, BitConverter.ToInt16(shown!, 76));
        Assert.Equal(9, BitConverter.ToInt16(shown!, 78));
        Assert.Equal(PageOrientation.Landscape, choice.Orientation);

        var chosen = CadPrintService.ApplyDriverChoice(selection, choice);
        Assert.Equal(PageOrientation.Landscape, chosen.Orientation);
        Assert.Same(choice.Ticket, chosen.DriverTicket);
        var validated = (await CadPrintService.ValidatePreviewAsync(request, chosen)).Selection;
        var job = await CadPrintService.RunOnStaThreadAsync(() => CadPrintService.CreateJobSettings(validated));

        Assert.Equal(2, BitConverter.ToInt16(job.DevMode, 76));
        Assert.True(validated.PageWidth > validated.PageHeight);
    }

    // Landscape turns a tall sheet on its side (and leaves one the driver already reported turned); portrait prints the
    // paper as given. A wide custom paper in portrait used to be turned upright, so the page was laid out the wrong way.
    [Theory]
    [InlineData(793.7, 1122.5, PageOrientation.Portrait, 793.7, 1122.5)]
    [InlineData(793.7, 1122.5, PageOrientation.Landscape, 1122.5, 793.7)]
    [InlineData(793.7, 1122.5, PageOrientation.ReverseLandscape, 1122.5, 793.7)]
    [InlineData(1122.5, 793.7, PageOrientation.Landscape, 1122.5, 793.7)]
    [InlineData(1920, 480, PageOrientation.Portrait, 1920, 480)]
    [InlineData(1920, 480, null, 1920, 480)]
    public void ThePageFollowsTheOrientationWithoutTurningAWidePortraitPaper(
        double width, double height, PageOrientation? orientation, double expectedWidth, double expectedHeight)
    {
        Assert.Equal((expectedWidth, expectedHeight), CadPrintService.OrientPage(width, height, orientation));
    }

    // A custom paper chosen in the driver's dialog printed, but the paper list kept showing the previous paper, and
    // choosing that paper again changed nothing. The list now shows and selects the custom size as its own entry, the
    // only one that keeps the driver's size (the dialog's PreserveDriverMediaSize): a printer paper chosen afterwards
    // prints that paper.
    [Fact]
    public void ACustomDriverPaperIsListedAndSelectedAsItsOwnEntry()
    {
        var a4 = new CadPaperSizeChoice(new PageMediaSize(PageMediaSizeName.ISOA4, 793.7, 1122.5), "A4", 793.7, 1122.5, IsDefault: true);
        var letter = new CadPaperSizeChoice(new PageMediaSize(PageMediaSizeName.NorthAmericaLetter, 816, 1056), "Letter", 816, 1056, IsDefault: false);
        CadPaperSizeChoice[] papers = [a4, letter];
        var banner = new PageMediaSize(480, 1920);

        var (listed, selected) = CadPrintService.ListDriverPaper(papers, banner);

        Assert.Equal(new[] { a4, letter, selected }, listed);
        Assert.Same(selected, Assert.Single(listed, paper => paper.IsDriverCustom));
        Assert.Same(banner, selected.MediaSize);
        Assert.Equal($"{Direct2dCad.Lang.Strings.Strings.CustomPaperSize}  ({127.0:0.#} × {508.0:0.#} mm)", selected.DisplayName);

        // A size the printer lists selects that paper and adds nothing.
        var (same, matched) = CadPrintService.ListDriverPaper(papers, new PageMediaSize(PageMediaSizeName.NorthAmericaLetter));
        Assert.Same(papers, same);
        Assert.Same(letter, matched);
    }

    [Theory]
    [InlineData(600, 600, 300, 600)]
    [InlineData(300, 600, 1200, 600)]
    [InlineData(null, null, 450, 450)]
    [InlineData(2400, 2400, 300, 1200)]
    public void PrintResolutionIsTheTicketsElseTheOneAskedFor(int? x, int? y, int requested, int expected)
    {
        var ticket = new PrintTicket();
        if (x is not null)
            ticket.PageResolution = new PageResolution(x.Value, y!.Value);

        Assert.Equal(expected, CadPrintService.ResolvePrintDpi(ticket, requested));
    }

    private static async Task<CadPrintPreviewSelection> ValidateAsync(CadPrintRequest request, PageOrientation orientation, int copies)
    {
        string queueName;
        using (var server = new LocalPrintServer())
        using (var queue = server.GetPrintQueue(PdfQueue))
            queueName = queue.Name;
        var candidate = new CadPrintPreviewSelection(queueName, new PageMediaSize(PageMediaSizeName.ISOA4), orientation, copies, 300)
        {
            Scaling = CadPaperScaling.Fit
        };
        return (await CadPrintService.ValidatePreviewAsync(request, candidate)).Selection;
    }

    private static CadPrintRequest Sheet()
    {
        var document = CadDocument.Create("WPF print job");
        var layoutId = document.CreateLayout("Sheet", 297, 210, createDefaultViewport: false);
        var layout = document.GetLayout(layoutId);
        document.MoveEntityToBlock(document.AddPolyline([new(5, 5), new(292, 5), new(292, 205), new(5, 205)], true).Id, layout.PaperSpaceBlockId);
        document.MoveEntityToBlock(document.AddLine(new CadPointD(20, 20), new CadPointD(120, 20)).Id, layout.PaperSpaceBlockId);
        var text = document.AddText("100 mm", new CadPointD(20, 24), 5);
        document.MoveEntityToBlock(text.Id, layout.PaperSpaceBlockId);
        // The application measures text before it is shown or printed; do the same here.
        using (var writeFactory = Vortice.DirectWrite.DWrite.DWriteCreateFactory<Vortice.DirectWrite.IDWriteFactory>())
            if (Direct2dCad.Rendering.Direct2D.Resources.Direct2DTextServices.TryMeasureTextBounds(writeFactory, document, text, out var bounds))
                text.SetLocalBounds(bounds);
        return new CadPrintRequest(document.Name, document, layout.PaperBounds, layout.Id);
    }
}
