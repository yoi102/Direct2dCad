using Direct2dCad.IO;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.ViewModels.Services.Tests;

public sealed class HostPlatformReviewTests
{
    private static readonly CadScreenWorkArea Primary = new(new(0, 0, 1920, 1040), true);
    private static readonly CadScreenWorkArea RightOfPrimary = new(new(1920, -200, 2560, 1400), false);

    [Fact]
    public void ImageBudgetMatchesTheDocumentLoader()
    {
        Assert.Equal(new CadDocumentLoadLimits().MaximumImagePixels, CadImageImportLimits.MaximumPixels);
        Assert.Equal((12, 24), CadImageImportLimits.EnsureWithinBudget(3, 2));
        Assert.Equal((32768, 32768 * 2048), CadImageImportLimits.EnsureWithinBudget(8192, 2048));
    }

    [Theory]
    [InlineData(30000, 30000)]       // a 900M-pixel PNG header
    [InlineData(9000, 8000)]         // just over 64M pixels
    [InlineData(int.MaxValue, 2)]    // stride * height would wrap a 32-bit int
    [InlineData(0, 10)]
    [InlineData(10, -1)]
    public void ImagesOutsideTheBudgetAreRejectedBeforeAllocating(int width, int height)
    {
        var error = Assert.Throws<InvalidDataException>(() => CadImageImportLimits.EnsureWithinBudget(width, height));
        Assert.Contains("image", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WindowOnAConnectedScreenIsLeftAlone()
    {
        var onSecondary = new CadWindowBounds(2500, -100, 400, 300);
        Assert.Equal(onSecondary, CadFloatingWindowPlacement.EnsureReachable(onSecondary, [Primary, RightOfPrimary]));
        var partlyOff = new CadWindowBounds(-250, 500, 400, 300); // 150 units of title bar still visible
        Assert.Equal(partlyOff, CadFloatingWindowPlacement.EnsureReachable(partlyOff, [Primary]));
    }

    [Fact]
    public void WindowOnADisconnectedScreenMovesOntoThePrimaryScreen()
    {
        var placed = CadFloatingWindowPlacement.EnsureReachable(new(2500, -100, 400, 300), [Primary]);
        Assert.Equal(new CadWindowBounds(1520, 0, 400, 300), placed);
        Assert.True(CadFloatingWindowPlacement.IsReachable(placed, [Primary]));
    }

    [Fact]
    public void WindowWhoseTitleBarIsOffScreenIsMovedEvenIfItsBodyShows()
    {
        // Only the bottom of the window is visible: the title bar is above the top edge.
        var placed = CadFloatingWindowPlacement.EnsureReachable(new(200, -280, 400, 300), [Primary]);
        Assert.Equal(new CadWindowBounds(200, 0, 400, 300), placed);
        // A sliver along the right edge cannot be grabbed either.
        Assert.False(CadFloatingWindowPlacement.IsReachable(new(1915, 100, 400, 300), [Primary]));
    }

    [Fact]
    public void WindowInAGapBetweenScreensIsMovedAndOversizedWindowsShrink()
    {
        // Inside the bounding box of both screens, but on neither of them.
        var gap = new CadWindowBounds(100, 1100, 300, 200);
        Assert.False(CadFloatingWindowPlacement.IsReachable(gap, [Primary, RightOfPrimary]));
        Assert.Equal(new CadWindowBounds(100, 840, 300, 200), CadFloatingWindowPlacement.EnsureReachable(gap, [RightOfPrimary, Primary]));

        var huge = CadFloatingWindowPlacement.EnsureReachable(new(-9000, -9000, 4000, 3000), [Primary]);
        Assert.Equal(new CadWindowBounds(0, 0, 1920, 1040), huge);
    }

    [Fact]
    public void NoScreensOrInvalidBoundsLeaveTheWindowUnchanged()
    {
        var far = new CadWindowBounds(-9000, -9000, 400, 300);
        Assert.Equal(far, CadFloatingWindowPlacement.EnsureReachable(far, []));
        var invalid = new CadWindowBounds(double.NaN, 0, 400, 300);
        Assert.Equal(invalid, CadFloatingWindowPlacement.EnsureReachable(invalid, [Primary]));
    }
}
