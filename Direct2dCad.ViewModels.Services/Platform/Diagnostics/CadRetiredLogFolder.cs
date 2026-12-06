using System.Diagnostics;
using System.Globalization;

namespace Direct2dCad.ViewModels.Services.Platform.Diagnostics;

/// <summary>
/// Prunes a logs folder the program no longer writes to, such as the WPF edition's logs in the roaming settings folder
/// before they moved to %LOCALAPPDATA%: nothing else deletes what is left there. Only the running logs
/// (<c>app-yyyyMMdd.log</c>, aged by the day in the name) and crash logs (<c>crash-*.log</c>, aged by when they were
/// written) older than <see cref="CadDiagnosticLog.RetentionDays"/> days are deleted, then the folder if that left it
/// empty; any other file keeps the folder. Newer logs stay and are pruned by a later start.
/// </summary>
public static class CadRetiredLogFolder
{
    private const string RunningLogPrefix = "app-";
    private const string CrashLogPrefix = "crash-";
    private const string Extension = ".log";
    private const string DayFormat = "yyyyMMdd";

    /// <summary>Prunes <paramref name="directory"/> on the thread pool; never blocks the caller and never throws.</summary>
    public static Task DeleteExpiredInBackground(string directory, Func<DateTimeOffset>? clock = null) =>
        Task.Run(() => DeleteExpired(directory, clock ?? (() => DateTimeOffset.Now)));

    /// <summary>
    /// Deletes the logs in <paramref name="directory"/> that have expired by <paramref name="clock"/>'s time, and the
    /// folder once empty. Never throws: a file or folder that cannot be deleted now is tried again at the next start.
    /// </summary>
    public static void DeleteExpired(string directory, Func<DateTimeOffset> clock)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            var now = clock();
            var oldestDay = now.Date.AddDays(-CadDiagnosticLog.RetentionDays);
            var oldestWrite = now.UtcDateTime.AddDays(-CadDiagnosticLog.RetentionDays);
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (!IsExpired(file, oldestDay, oldestWrite)) continue;
                try { File.Delete(file); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
            if (!Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
        catch (Exception exception)
        {
            // Cleanup must never disturb the start of the program; it is retried at the next start.
            Trace.TraceWarning($"Could not delete old logs in {directory}: {exception.Message}");
        }
    }

    private static bool IsExpired(string file, DateTime oldestDay, DateTime oldestWrite)
    {
        var name = Path.GetFileName(file);
        if (!name.EndsWith(Extension, StringComparison.Ordinal)) return false;
        if (name.StartsWith(RunningLogPrefix, StringComparison.Ordinal))
        {
            // Exactly app-yyyyMMdd.log, as CadDiagnosticLog names its files.
            var stamp = name.AsSpan(RunningLogPrefix.Length, name.Length - RunningLogPrefix.Length - Extension.Length);
            return stamp.Length == DayFormat.Length &&
                DateTime.TryParseExact(stamp, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) &&
                day < oldestDay;
        }
        return name.StartsWith(CrashLogPrefix, StringComparison.Ordinal) && File.GetLastWriteTimeUtc(file) < oldestWrite;
    }
}
