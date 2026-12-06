using System.IO;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.wpf.Services.Application;

internal static class ApplicationSettingsPathResolver
{
    internal const string SettingsDirectoryEnvironmentVariable = CadSettingsLocation.DirectoryEnvironmentVariable;

    /// <summary>%APPDATA%\Direct2dCad unless <see cref="SettingsDirectoryEnvironmentVariable"/> overrides it.</summary>
    public static CadSettingsLocation Location => CadSettingsLocation.Resolve(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Direct2dCad"));

    public static string Resolve(string fileName) => Location.GetPath(fileName);

    /// <summary>
    /// Crash logs and the running log: %LOCALAPPDATA%\Direct2dCad\logs, as they are diagnostics for this machine and
    /// need not roam with the settings; logs in the settings directory when <see cref="SettingsDirectoryEnvironmentVariable"/>
    /// overrides it.
    /// </summary>
    public static string LogsDirectory => CadSettingsLocation.ResolveLogsDirectory(DefaultLogsDirectory);

    internal static string DefaultLogsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Direct2dCad", "logs");
}
