using Avalonia;
#if SMOKE_TESTS
using Avalonia.Headless;
#endif

namespace Direct2dCad.Avalonia;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
#if SMOKE_TESTS
        IsolateSmokeRun(args);
#endif
        Services.AppCrashLog.Install();
        try
        {
#if SMOKE_TESTS
            if (args is ["--gpu-test-offscreen", var report]) return OffscreenGpuProbe.Run(Path.GetFullPath(report));
#endif
            // The windowless MCP stdio bridge forwards to the desktop instance; it never starts Avalonia.
            if (Mcp.Stdio.CadMcpStdioBridge.IsRequested(args)) return Mcp.Stdio.CadMcpStdioBridge.Run(args);
            Services.AppCrashLog.InstallRunningLog();
#if SMOKE_TESTS
            if (args.Contains("--smoke-test-headless")) return BuildAvaloniaApp(headless: true).StartWithClassicDesktopLifetime(args);
#endif
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Services.AppCrashLog.Write(ex, "Main");
            return 1;
        }
    }

#if SMOKE_TESTS
    /// <summary>
    /// A smoke run saves settings, drawings and recovery copies. Unless the caller chose folders, it gets its own next
    /// to the report, so it never reads or changes the user's real settings or recovery copies (real recovery copies
    /// also open the recovery panel at startup and change what the checks see).
    /// </summary>
    private static void IsolateSmokeRun(string[] args)
    {
        var index = Array.FindIndex(args, a => a is "--smoke-test" or "--smoke-test-headless");
        if (index < 0) return;
        var report = Path.GetFullPath(args.Length > index + 1 ? args[index + 1] : Path.Combine(AppContext.BaseDirectory, "native-smoke.json"));
        var root = Path.Combine(Path.GetDirectoryName(report)!, "smoke-profile");
        foreach (var (variable, folder) in new[] { ("DIRECT2DCAD_SETTINGS_DIRECTORY", "settings"), ("DIRECT2DCAD_RECOVERY_DIRECTORY", "recovery") })
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
                Environment.SetEnvironmentVariable(variable, Path.Combine(root, folder));
    }
#endif

    public static AppBuilder BuildAvaloniaApp(bool headless = false)
    {
        var builder = AppBuilder.Configure<App>().UseSkia().UseHarfBuzz()
            .With(new global::Avalonia.Media.FontManagerOptions
            {
                DefaultFamilyName = "Microsoft YaHei UI",
                FontFallbacks = [
                    new global::Avalonia.Media.FontFallback { FontFamily = new("Microsoft YaHei UI") },
                    new global::Avalonia.Media.FontFallback { FontFamily = new("Yu Gothic UI") }
                ]
            });
#if SMOKE_TESTS
        if (headless) return builder.UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
#endif
        return builder.UseWin32();
    }
}

