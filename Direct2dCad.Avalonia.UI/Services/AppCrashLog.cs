using System.Runtime.CompilerServices;
using Avalonia.Threading;

namespace Direct2dCad.Avalonia.Services;

internal static class AppCrashLog
{
    private static int _installed;

    public static void Install()
    {
        if (Interlocked.Exchange(ref _installed, 1) != 0)
            return;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Write(e.ExceptionObject, "Unhandled");
        Dispatcher.UIThread.UnhandledException += (_, e) => Write(e.Exception, "Dispatcher");
        TaskScheduler.UnobservedTaskException += (_, e) => Write(e.Exception, "UnobservedTask");
    }
    /// <summary>
    /// Where crash logs and the running log (app-yyyyMMdd.log) go: %LOCALAPPDATA%\Direct2dCad\Avalonia\logs, or logs in
    /// the settings directory that DIRECT2DCAD_SETTINGS_DIRECTORY names (as for the WPF edition).
    /// </summary>
    public static string LogsDirectory => ViewModels.Services.Platform.CadSettingsLocation.ResolveLogsDirectory(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Direct2dCad", "Avalonia", "logs"));

    /// <summary>Starts the running log; see <see cref="ViewModels.Services.Platform.Diagnostics.CadDiagnosticLog"/>.</summary>
    public static void InstallRunningLog() =>
        ViewModels.Services.Platform.Diagnostics.CadDiagnosticLog.Install(LogsDirectory, "Avalonia");

    public static void Write(object error, string source)
    {
        if (OperatingSystem.IsBrowser())
        {
            Console.Error.WriteLine($"[Direct2dCad:{source}] {error}");
            return;
        }
        try
        {
            var directory = LogsDirectory;
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, $"crash-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}-{Environment.ProcessId}.log"),
                $"{DateTimeOffset.UtcNow:o}\nSource: {source}\nExecutable: {Environment.ProcessPath}\nNativeAOT: {!RuntimeFeature.IsDynamicCodeSupported}\n{error}");
        }
        catch { /* Logging must not replace the original exception. */ }
    }
}
