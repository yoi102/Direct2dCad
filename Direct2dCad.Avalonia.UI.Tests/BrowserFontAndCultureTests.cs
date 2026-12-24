using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.Lang;

namespace Direct2dCad.Avalonia.UI.Tests;

[Collection(AvaloniaUiCollection.Name)]
public sealed class BrowserFontAndCultureTests(AvaloniaHeadlessFixture headless)
{
    [Fact]
    public Task CjkFallbackFontCollectionResolvesChineseJapaneseAndRendersInHeadlessUi() =>
        headless.DispatchAsync(() =>
        {
            var interFamily = new FontFamily("fonts:Inter#Inter");

            // Every Chinese, Japanese, and UI arrow character from menus, language switcher, and ribbons must match a valid glyph.
            foreach (var ch in new[] { '中', '文', '日', '本', '語', '件', '视', '图', 'フ', 'ァ', 'イ', 'ル', '図', '面', '▲', '▼' })
            {
                var matched = FontManager.Current.TryMatchCharacter(
                    ch,
                    FontStyle.Normal,
                    FontWeight.Normal,
                    FontStretch.Normal,
                    interFamily,
                    CultureInfo.InvariantCulture,
                    out var typeface);
                Assert.True(matched, $"FontManager failed to match CJK character '{ch}' (U+{(int)ch:X4}).");
                Assert.True(FontManager.Current.TryGetGlyphTypeface(typeface, out var glyphTypeface) && glyphTypeface is not null);
                Assert.True(glyphTypeface.CharacterToGlyphMap.TryGetGlyph(ch, out var glyphId) && glyphId != 0,
                    $"Resolved typeface '{typeface.FontFamily.Name}' returned missing glyph 0 for '{ch}'.");
            }

            // Render a real Avalonia window showing English + 日本語 + 中文 and assert non-background pixels appear.
            var window = new Window
            {
                Width = 360,
                Height = 120,
                Background = Brushes.Black,
                Content = new TextBlock
                {
                    Text = "English · 日本語 · 中文",
                    Foreground = Brushes.White,
                    FontSize = 24,
                    Margin = new global::Avalonia.Thickness(16)
                }
            };
            window.Show();
            try
            {
                window.UpdateLayout();
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);

                var litPixels = 0;
                using (var locked = frame!.Lock())
                {
                    var rowBytes = frame.PixelSize.Width * 4;
                    var buffer = new byte[rowBytes];
                    for (var y = 0; y < frame.PixelSize.Height; y++)
                    {
                        System.Runtime.InteropServices.Marshal.Copy(locked.Address + y * locked.RowBytes, buffer, 0, rowBytes);
                        for (var x = 0; x < rowBytes; x += 4)
                        {
                            if (buffer[x] > 32 || buffer[x + 1] > 32 || buffer[x + 2] > 32)
                                litPixels++;
                        }
                    }
                }
                Assert.True(litPixels > 300, $"Expected crisp rendered multilingual text pixels, got {litPixels}.");
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task CultureServiceSwitchesBetweenEnglishJapaneseAndChineseAndRefreshesTrackedControls() =>
        headless.DispatchAsync(() =>
        {
            var previousCulture = CultureInfo.CurrentCulture;
            var previousUiCulture = CultureInfo.CurrentUICulture;
            try
            {
                var panelRefreshes = 0;
                var stubHost = new CountingHostAccessor(() => panelRefreshes++);
                var service = new CultureService(stubHost);
                var label = new TextBlock();
                Loc.Track(label, TextBlock.TextProperty, LangKeys.KeysMenuFile);

                service.ChangeCulture(2052);
                Assert.Equal(2052, service.GetCurrentCultureLCID());
                Assert.Equal("zh-CN", CultureInfo.CurrentUICulture.Name);
                Assert.Equal(CadUiText.Get(LangKeys.KeysMenuFile), label.Text);
                Assert.Contains('文', label.Text!);

                service.ChangeCulture(1041);
                Assert.Equal(1041, service.GetCurrentCultureLCID());
                Assert.Equal("ja-JP", CultureInfo.CurrentUICulture.Name);
                Assert.Equal(CadUiText.Get(LangKeys.KeysMenuFile), label.Text);
                Assert.Contains('フ', label.Text!);

                service.ChangeCulture(1033);
                Assert.Equal(1033, service.GetCurrentCultureLCID());
                Assert.Equal("en-US", CultureInfo.CurrentUICulture.Name);
                Assert.Equal(CadUiText.Get(LangKeys.KeysMenuFile), label.Text);
                Assert.Contains("File", label.Text!, StringComparison.Ordinal);

                service.ChangeCulture("zh-CN");
                Assert.Equal(2052, service.GetCurrentCultureLCID());
                Assert.Equal(4, panelRefreshes);
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
                CultureInfo.CurrentUICulture = previousUiCulture;
                CultureInfo.DefaultThreadCurrentCulture = previousCulture;
                CultureInfo.DefaultThreadCurrentUICulture = previousUiCulture;
                Loc.Refresh();
            }
        });

    private sealed class CountingHostAccessor(Action onRefresh) : ICadHostAccessor
    {
        public Direct2dCad.Avalonia.MainView? MainView => null;
        public Window? Window => null;
        public TopLevel? TopLevel => null;
        public DialogHostAvalonia.DialogHost? RootDialog => null;
        public bool SupportsSecondaryWindows => false;
        public void ShowNotification(string message) { }
        public void FocusCanvas() { }
        public void RefreshLocalizedPanels() => onRefresh();
    }
}
