using System.Globalization;
using Direct2dCad.Client.Common.Settings;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.ViewModels.Services.Tests;

public sealed class LocalizationReviewTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "d2cad-l10n-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static T InCulture<T>(string culture, Func<T> action)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            return action();
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Fact]
    public void FileDialogFiltersUseTheUiLanguageInBothHostFormats()
    {
        var wpf = InCulture("zh-CN", () => CadFileDialogFilters.ToWpfFilter(CadFileDialogFilters.Drawing, CadFileDialogFilters.AllFiles));
        Assert.Equal("Direct2dCad 图纸 (*.d2cad)|*.d2cad|所有文件 (*.*)|*.*", wpf);

        var win32 = InCulture("ja-JP", () => CadFileDialogFilters.ToWin32Filter(CadFileDialogFilters.CadFiles, CadFileDialogFilters.Images));
        Assert.Equal("CAD ファイル (*.d2cad;*.dxf)\0*.d2cad;*.dxf\0画像ファイル\0*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp\0", win32);

        Assert.Equal("DXF files (*.dxf)|*.dxf", InCulture("en-US", () => CadFileDialogFilters.ToWpfFilter(CadFileDialogFilters.Dxf)));
    }

    [Fact]
    public void TheFrameCounterIsOffForNewSettingsAndASavedChoiceIsKept()
    {
        Assert.False(CadUserSettings.CreateDefault().Rendering.ShowFramesPerSecond);
        Assert.False(new CadRenderingUserSettings().ShowFramesPerSecond);

        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "settings.json");
        Assert.False(new JsonUserSettingsStore(path).Load().Rendering.ShowFramesPerSecond);

        // A file saved by an earlier version, where the counter was on by default, keeps it on.
        File.WriteAllText(path, """{ "Rendering": { "ShowFramesPerSecond": true } }""");
        Assert.True(new JsonUserSettingsStore(path).Load().Rendering.ShowFramesPerSecond);
        File.WriteAllText(path, """{ "Rendering": { "ShowFramesPerSecond": false } }""");
        Assert.False(new JsonUserSettingsStore(path).Load().Rendering.ShowFramesPerSecond);
    }
}
