using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Xps.Packaging;
using WpfPath = System.Windows.Shapes.Path;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>What one printed XPS page holds: its vector paths, glyph runs and image-filled paths, and its pixels.</summary>
internal sealed record XpsPageContents(double Width, double Height, int Paths, int Glyphs, int Images, byte[] Pixels, int PixelWidth, int PixelHeight);

internal static class XpsPageInspector
{
    /// <summary>Reads the first page of an XPS file through WPF's XPS reader, on an STA thread of its own.</summary>
    public static Task<XpsPageContents> ReadAsync(string path) => StaThread.RunAsync(() => Read(path));

    private static XpsPageContents Read(string path)
    {
        using var document = new XpsDocument(path, FileAccess.Read);
        var page = document.GetFixedDocumentSequence().DocumentPaginator.GetPage(0);
        var fixedPage = (FixedPage)page.Visual;
        var size = page.Size;
        fixedPage.Measure(size);
        fixedPage.Arrange(new Rect(size));
        fixedPage.UpdateLayout();
        int paths = 0, glyphs = 0, images = 0;
        foreach (UIElement child in fixedPage.Children)
            Walk(child);

        // XPS stores sizes in micrometres, so a page may come back a hair larger than it was written.
        var width = Math.Max(1, (int)Math.Round(size.Width));
        var height = Math.Max(1, (int)Math.Round(size.Height));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var paper = new DrawingVisual();
        using (var context = paper.RenderOpen())
            context.DrawRectangle(Brushes.White, null, new Rect(size));
        bitmap.Render(paper);
        bitmap.Render(fixedPage);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        return new(size.Width, size.Height, paths, glyphs, images, pixels, width, height);

        void Walk(UIElement element)
        {
            if (element is WpfPath path)
            {
                paths++;
                if (path.Fill is ImageBrush)
                    images++;
            }
            else if (element is Glyphs)
                glyphs++;
            else if (element is Panel panel)
                foreach (UIElement child in panel.Children)
                    Walk(child);
        }
    }

    /// <summary>The share of pixels with a channel more than <paramref name="channelTolerance"/> away from every
    /// pixel within <paramref name="shift"/> pixels of it on the other page, either way round (anti-aliasing and
    /// sub-pixel placement differ between the two outputs).</summary>
    public static double DifferentPixelShare(XpsPageContents first, XpsPageContents second, int channelTolerance, int shift)
    {
        Assert.Equal(first.PixelWidth, second.PixelWidth);
        Assert.Equal(first.PixelHeight, second.PixelHeight);
        var width = first.PixelWidth;
        var height = first.PixelHeight;
        var different = 0;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            if (!Matches(first.Pixels, second.Pixels, x, y) || !Matches(second.Pixels, first.Pixels, x, y))
                different++;
        }
        return different / (double)(width * height);

        bool Matches(byte[] source, byte[] target, int x, int y)
        {
            var offset = (y * width + x) * 4;
            for (var dy = -shift; dy <= shift; dy++)
            for (var dx = -shift; dx <= shift; dx++)
            {
                var tx = x + dx;
                var ty = y + dy;
                if (tx < 0 || ty < 0 || tx >= width || ty >= height)
                    continue;
                var other = (ty * width + tx) * 4;
                if (Math.Abs(source[offset] - target[other]) <= channelTolerance &&
                    Math.Abs(source[offset + 1] - target[other + 1]) <= channelTolerance &&
                    Math.Abs(source[offset + 2] - target[other + 2]) <= channelTolerance)
                    return true;
            }
            return false;
        }
    }
}

internal static class StaThread
{
    public static Task<T> RunAsync<T>(Func<T> operation)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(operation()); }
            catch (Exception exception) { completion.SetException(exception); }
        }) { IsBackground = true, Name = "Direct2dCad print test" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
}
