using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Browser;
using Avalonia.Media;
using Direct2dCad.Browser.Services;

namespace Direct2dCad.Browser;

[SupportedOSPlatform("browser")]
internal static class Program
{
    private static Task Main(string[] args)
    {
        var cjkBytes = BrowserInterop.GetCjkFontBytes();
        var builder = BuildAvaloniaApp().WithInterFont();

        if (cjkBytes is { Length: > 0 })
        {
            var cjkFamilyName = BrowserCjkFontCollection.DetectFamilyName(cjkBytes);
            builder = builder
                .ConfigureFonts(fontManager =>
                {
                    var cjkCollection = new BrowserCjkFontCollection(cjkBytes);
                    cjkCollection.Load();
                    fontManager.AddFontCollection(cjkCollection);
                })
                .With(new FontManagerOptions
                {
                    DefaultFamilyName = "fonts:Inter#Inter",
                    FontFallbacks =
                    [
                        new FontFallback
                        {
                            FontFamily = new FontFamily($"{BrowserCjkFontCollection.CollectionKey.AbsoluteUri}#{cjkFamilyName}")
                        }
                    ]
                });
        }

        return builder.StartBrowserAppAsync("out", new BrowserPlatformOptions
        {
            RenderingMode =
            [
                BrowserRenderingMode.WebGL2,
                BrowserRenderingMode.WebGL1,
                BrowserRenderingMode.Software2D
            ]
        });
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>();
}
