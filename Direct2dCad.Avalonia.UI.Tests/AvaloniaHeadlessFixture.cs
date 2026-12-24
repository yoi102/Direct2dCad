using Avalonia;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.DependencyInjection;
using Material.Styles.Themes;
using SkiaSharp;

namespace Direct2dCad.Avalonia.UI.Tests;

internal static class TestIoc
{
    private static readonly SwitchingServiceProvider Proxy = Register();

    private static SwitchingServiceProvider Register()
    {
        var proxy = new SwitchingServiceProvider();
        Ioc.Default.ConfigureServices(proxy);
        return proxy;
    }

    public static void Use(IServiceProvider provider) => Proxy.Current = provider;

    private sealed class SwitchingServiceProvider : IServiceProvider
    {
        public IServiceProvider? Current { get; set; }
        public object? GetService(Type serviceType) => Current?.GetService(serviceType);
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AvaloniaUiCollection : ICollectionFixture<AvaloniaHeadlessFixture>
{
    public const string Name = "AvaloniaHeadlessUI";
}

/// <summary>
/// Shared Avalonia 12 Headless + Skia + HarfBuzz + Inter + NotoSansCJK test session mirroring the
/// <c>Direct2dCad.Browser</c> font and rendering pipeline on CPU/offscreen Skia without Win32 or Direct2D.
/// </summary>
public sealed class AvaloniaHeadlessFixture : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _uiThread;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public AvaloniaHeadlessFixture()
    {
        _uiThread = new Thread(RunUiLoop)
        {
            Name = "AvaloniaHeadlessUiTestThread",
            IsBackground = true
        };
        _uiThread.Start();
        _ready.Task.GetAwaiter().GetResult();
    }

    private void RunUiLoop()
    {
        try
        {
            BrowserLikeTestApp.BuildAvaloniaApp().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext());
            _ready.TrySetResult();
            Dispatcher.UIThread.MainLoop(_cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Expected on fixture shutdown.
        }
        catch (Exception ex)
        {
            _ready.TrySetException(ex);
        }
    }

    public Task DispatchAsync(Action action) =>
        Task.Run(async () => await Dispatcher.UIThread.InvokeAsync(action).GetTask().ConfigureAwait(false));

    public Task DispatchAsync(Func<Task> action) =>
        Task.Run(async () => await Dispatcher.UIThread.InvokeAsync(action).ConfigureAwait(false));

    public Task<T> DispatchAsync<T>(Func<Task<T>> action) =>
        Task.Run(async () => await Dispatcher.UIThread.InvokeAsync(action).ConfigureAwait(false));

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            Dispatcher.UIThread.Post(static () => { });
        }
        catch
        {
            // Best-effort wakeup on shutdown.
        }
        _uiThread.Join(TimeSpan.FromSeconds(3));
        _cts.Dispose();
    }
}

internal sealed class TestCjkFontCollection : FontCollectionBase
{
    public static readonly Uri CollectionKey = new("fonts:TestCadCjk", UriKind.Absolute);
    private byte[]? _fontBytes;

    public TestCjkFontCollection(byte[] fontBytes)
    {
        _fontBytes = fontBytes;
        FamilyName = DetectFamilyName(fontBytes) ?? "Noto Sans CJK JP";
    }

    public override Uri Key => CollectionKey;
    public string FamilyName { get; private set; }

    public void Load()
    {
        var bytes = _fontBytes;
        _fontBytes = null;
        if (bytes is null || bytes.Length == 0)
            return;

        using var stream = new MemoryStream(bytes, writable: false);
        if (TryAddGlyphTypeface(stream, out var glyphTypeface) && glyphTypeface is not null &&
            !string.IsNullOrWhiteSpace(glyphTypeface.FamilyName))
        {
            FamilyName = glyphTypeface.FamilyName;
        }
    }

    public static string DetectFamilyName(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var typeface = SKTypeface.FromData(data);
        return string.IsNullOrWhiteSpace(typeface?.FamilyName) ? "Noto Sans CJK JP" : typeface.FamilyName;
    }
}

public sealed class BrowserLikeTestApp : global::Avalonia.Application
{
    public static AppBuilder BuildAvaloniaApp()
    {
        var fontPath = Path.Combine(AppContext.BaseDirectory, "Fonts", "NotoSansCJK-Regular.otf");
        var cjkBytes = File.Exists(fontPath) ? File.ReadAllBytes(fontPath) : [];

        var builder = AppBuilder.Configure<BrowserLikeTestApp>()
            .UseSkia()
            .UseHarfBuzz()
            .WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = false
            });

        if (cjkBytes.Length > 0)
        {
            var cjkFamilyName = TestCjkFontCollection.DetectFamilyName(cjkBytes);
            builder = builder
                .ConfigureFonts(fm =>
                {
                    var cjkCollection = new TestCjkFontCollection(cjkBytes);
                    cjkCollection.Load();
                    fm.AddFontCollection(cjkCollection);
                })
                .With(new FontManagerOptions
                {
                    DefaultFamilyName = "fonts:Inter#Inter",
                    FontFallbacks =
                    [
                        new FontFallback
                        {
                            FontFamily = new FontFamily($"{TestCjkFontCollection.CollectionKey.AbsoluteUri}#{cjkFamilyName}")
                        }
                    ]
                });
        }

        return builder;
    }

    public override void Initialize()
    {
        Resources["DockTargetIndicatorBrush"] = new SolidColorBrush(Color.Parse("#3879B8"));
        Resources["DockTargetSelectorSize"] = 34d;
        Resources["DockTargetSelectorGridMaxSize"] = 122d;

        Styles.Add(new FluentTheme());
        Styles.Add(new StyleInclude(new Uri("avares://Direct2dCad.Avalonia.UI/"))
        {
            Source = new Uri("avares://Dock.Avalonia.Themes.Fluent/DockFluentTheme.axaml")
        });
        Styles.Add(new CustomMaterialTheme(null!)
        {
            BaseTheme = Material.Styles.Themes.Base.BaseThemeMode.Inherit,
            PrimaryColor = Color.Parse("#673AB7"),
            SecondaryColor = Color.Parse("#9C27B0")
        });
        Styles.Add(new StyleInclude(new Uri("avares://Direct2dCad.Avalonia.UI/"))
        {
            Source = new Uri("avares://Direct2dCad.Avalonia.UI/AppStyles.axaml")
        });
    }
}
