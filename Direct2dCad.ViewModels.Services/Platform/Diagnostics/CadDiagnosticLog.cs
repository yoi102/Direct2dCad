using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace Direct2dCad.ViewModels.Services.Platform.Diagnostics;

/// <summary>
/// The application's running log, <c>logs/app-yyyyMMdd.log</c> beside the user settings. It receives what the
/// program already reports through <see cref="Trace"/> (settings repairs, MCP problems, Direct2D failures and device
/// recovery, failed operations shown to the user) and the start and exit of each process, so a support request has
/// more to go on than the crash-*.log files, which still record unhandled exceptions separately. Writing never
/// throws. A day's file stops growing at <see cref="MaximumBytesPerDay"/>, and files older than
/// <see cref="RetentionDays"/> days are deleted when the log is installed.
/// </summary>
public sealed class CadDiagnosticLog : TraceListener
{
    public const long MaximumBytesPerDay = 8L * 1024 * 1024;
    public const int RetentionDays = 14;
    private const string FilePrefix = "app-";
    private const string LimitNotice = "The log reached its daily size limit; further entries today are dropped.";
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly long _maximumBytesPerDay;
    private DateTime _limitReachedOn;

    public CadDiagnosticLog(string directory, Func<DateTimeOffset>? clock = null, long maximumBytesPerDay = MaximumBytesPerDay)
        : base("Direct2dCad")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytesPerDay);
        Directory = directory;
        _clock = clock ?? (() => DateTimeOffset.Now);
        _maximumBytesPerDay = maximumBytesPerDay;
    }

    public string Directory { get; }

    public string PathFor(DateTimeOffset day) => Path.Combine(Directory, $"{FilePrefix}{day:yyyyMMdd}.log");

    /// <summary>
    /// Adds the log to <see cref="Trace.Listeners"/>, deletes expired files and records this process's start and,
    /// later, its exit. Command-line arguments are not recorded: they can hold an MCP access token.
    /// </summary>
    public static CadDiagnosticLog Install(string directory, string edition)
    {
        var log = new CadDiagnosticLog(directory);
        log.DeleteExpired();
        Trace.Listeners.Add(log);
        var version = typeof(CadDiagnosticLog).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        log.Record(TraceEventType.Information, string.Create(CultureInfo.InvariantCulture,
            $"Start: {edition} {version}, process {Environment.ProcessId}, {RuntimeInformation.OSDescription}, {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.ProcessArchitecture}, culture {CultureInfo.CurrentUICulture.Name}"));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => log.Record(TraceEventType.Information, "Exit");
        return log;
    }

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message)
    {
        if (Filter is null || Filter.ShouldTrace(eventCache, source, eventType, id, message, null, null, null))
            Record(eventType, message);
    }

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id,
        [System.Diagnostics.CodeAnalysis.StringSyntax(System.Diagnostics.CodeAnalysis.StringSyntaxAttribute.CompositeFormat)] string? format,
        params object?[]? args)
    {
        if (Filter is not null && !Filter.ShouldTrace(eventCache, source, eventType, id, format, args, null, null)) return;
        string? message;
        try { message = args is { Length: > 0 } && format is not null ? string.Format(CultureInfo.InvariantCulture, format, args) : format; }
        catch (FormatException) { message = format; }
        Record(eventType, message);
    }

    public override void Write(string? message) => Record(TraceEventType.Verbose, message);

    public override void WriteLine(string? message) => Record(TraceEventType.Verbose, message);

    /// <summary>Appends one entry; continuation lines are indented so each entry starts with its timestamp.</summary>
    public void Record(TraceEventType level, string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        try
        {
            lock (_gate)
            {
                var now = _clock();
                if (_limitReachedOn == now.Date) return;
                var path = PathFor(now);
                System.IO.Directory.CreateDirectory(Directory);
                var length = File.Exists(path) ? new FileInfo(path).Length : 0;
                var text = message.Trim().ReplaceLineEndings(Environment.NewLine + "    ");
                var entry = string.Create(CultureInfo.InvariantCulture, $"{now:yyyy-MM-dd HH:mm:ss.fff zzz} [{Label(level)}] {text}{Environment.NewLine}");
                var notice = string.Create(CultureInfo.InvariantCulture, $"{now:yyyy-MM-dd HH:mm:ss.fff zzz} [Warning] {LimitNotice}{Environment.NewLine}");
                // Room is kept for the notice, so the file ends by saying why it stops.
                if (length + Encoding.UTF8.GetByteCount(entry) + Encoding.UTF8.GetByteCount(notice) > _maximumBytesPerDay)
                {
                    _limitReachedOn = now.Date;
                    if (length + Encoding.UTF8.GetByteCount(notice) > _maximumBytesPerDay) return;
                    entry = notice;
                }
                // Another instance of the program may append to the same file.
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                var bytes = Encoding.UTF8.GetBytes(entry);
                stream.Write(bytes, 0, bytes.Length);
            }
        }
        catch
        {
            // A log must never break the program, whatever happens to the disk.
        }
    }

    /// <summary>Deletes this log's files older than <see cref="RetentionDays"/> days; other files are left alone.</summary>
    public void DeleteExpired()
    {
        try
        {
            if (!System.IO.Directory.Exists(Directory)) return;
            var oldest = _clock().Date.AddDays(-RetentionDays);
            foreach (var file in System.IO.Directory.EnumerateFiles(Directory, FilePrefix + "*.log"))
            {
                var stamp = Path.GetFileNameWithoutExtension(file)[FilePrefix.Length..];
                if (DateTime.TryParseExact(stamp, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && day < oldest)
                {
                    try { File.Delete(file); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static string Label(TraceEventType level) => level switch
    {
        TraceEventType.Critical => "Critical",
        TraceEventType.Error => "Error",
        TraceEventType.Warning => "Warning",
        TraceEventType.Information => "Info",
        _ => "Debug",
    };
}
