using System.Runtime.ExceptionServices;
using System.Windows;
using Direct2dCad.wpf;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>What the WPF window opens from a drop: only local drawings and DXF files, in Explorer's order.</summary>
public sealed class StartDropReviewTests
{
    [Fact]
    public void ADropOfFilesKeepsDrawingsAndDxfOnly()
    {
        RunSta(() =>
        {
            var folder = Path.GetTempPath();
            var drawing = Path.Combine(folder, "plan.d2cad");
            var dxf = Path.Combine(folder, "site.dxf");
            var data = new DataObject(DataFormats.FileDrop, new[] { Path.Combine(folder, "photo.png"), drawing, dxf, drawing.ToUpperInvariant() });

            Assert.Equal([drawing, dxf], MainWindow.GetDroppedFiles(data));
        });
    }

    [Fact]
    public void TextOrNothingOpensNothing()
    {
        RunSta(() =>
        {
            Assert.Empty(MainWindow.GetDroppedFiles(new DataObject(DataFormats.UnicodeText, @"C:\drawings\plan.d2cad")));
            Assert.Empty(MainWindow.GetDroppedFiles(null));
        });
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Drop test timed out.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
