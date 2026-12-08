using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;

namespace Direct2dCad.ViewModels.Services.Platform.Diagnostics;

/// <summary>
/// The application's running log, <c>app-yyyyMMdd.log</c> in the logs folder
/// (<see cref="CadSettingsLocation.ResolveLogsDirectory(string)"/>). It receives what the
/// program already reports through <see cref="Trace"/> (settings repairs, MCP problems, Direct2D failures and device
/// recovery, failed operations shown to the user) and the start and exit of each process, so a support request has
/// more to go on than the crash-*.log files, which still record unhandled exceptions separately. Writing never
/// throws. A message repeated within <see cref="RepeatWindow"/> is written once and then counted, and at most
/// <see cref="MaximumEntriesPerMinute"/> warnings and other non-error entries a minute are written, so a failure
/// reported on every frame or connection cannot use up the day. A day's file stops taking those at its size limit
/// less an eighth kept for errors, and stops growing at <see cref="MaximumBytesPerDay"/>. Files older than
/// <see cref="RetentionDays"/> days are deleted when the log is installed and when the day changes. Instances of the
/// program that share the folder take turns appending.
/// </summary>
public sealed class CadDiagnosticLog : TraceListener
{
    public const long MaximumBytesPerDay = 8L * 1024 * 1024;
    public const int RetentionDays = 14;
    public const int MaximumEntriesPerMinute = 60;
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(1);
    private const string FilePrefix = "app-";
    private const string LimitNotice = "The log reached its daily size limit; further entries today are dropped.";
    private const string ErrorsOnlyNotice =
        "The log reached its daily size limit for warnings and messages; only errors are recorded for the rest of the day.";
    private const int MaximumTrackedMessages = 32;
    private const int SummaryLength = 160;
    private static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(1);
    // Short: logging must not hold up the program behind another instance's write.
    private static readonly TimeSpan FileLockTimeout = TimeSpan.FromMilliseconds(100);
    // The timestamp has a fixed width, so a notice always takes the same number of bytes.
    private static readonly int LimitNoticeBytes = Encoding.UTF8.GetByteCount(Format(DateTimeOffset.UnixEpoch, TraceEventType.Warning, LimitNotice));
    private static readonly int ErrorsOnlyNoticeBytes = Encoding.UTF8.GetByteCount(Format(DateTimeOffset.UnixEpoch, TraceEventType.Warning, ErrorsOnlyNotice));
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly long _maximumBytesPerDay;
    private readonly long _errorReserveBytes;
    private readonly Dictionary<string, RepeatedMessage> _recent = new(StringComparer.Ordinal);
    private Mutex? _fileLock;
    private bool _fileLockBusy;
    private DateTime _day;
    private DateTime _limitReachedOn;
    private DateTime _errorsOnlyOn;
    private DateTimeOffset _rateWindowStart;
    private DateTimeOffset _rateWindowEnd;
    private int _rateWindowEntries;
    private int _rateLimited;

    public CadDiagnosticLog(string directory, Func<DateTimeOffset>? clock = null, long maximumBytesPerDay = MaximumBytesPerDay)
        : base("Direct2dCad")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytesPerDay);
        Directory = directory;
        _clock = clock ?? (() => DateTimeOffset.Now);
        _maximumBytesPerDay = maximumBytesPerDay;
        _errorReserveBytes = maximumBytesPerDay / 8;
        _fileLock = CreateFileLock(directory);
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
            $"Start: {edition} {version}, process {Environment.ProcessId}, {RuntimeInformation.OSDescription}, {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.ProcessArchitecture}, culture {CultureInfo.CurrentUICulture.Name}"),
            limitRate: false);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            log.Flush();
            log.Record(TraceEventType.Information, "Exit", limitRate: false);
        };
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
    public void Record(TraceEventType level, string? message) => Record(level, message, limitRate: true);

    /// <summary>Writes how often repeated entries recurred, and how many entries over the rate were not written.</summary>
    public override void Flush()
    {
        try
        {
            lock (_gate)
            {
                var now = _clock();
                StartDay(now);
                WriteRepeatCounts(now);
                WriteRateLimitedCount();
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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Flush();
            lock (_gate)
            {
                _fileLock?.Dispose();
                _fileLock = null;
            }
        }
        base.Dispose(disposing);
    }

    private void Record(TraceEventType level, string? message, bool limitRate)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        try
        {
            lock (_gate)
            {
                var now = _clock();
                StartDay(now);
                var error = IsError(level);
                if (_limitReachedOn == now.Date || (!error && _errorsOnlyOn == now.Date)) return;
                var text = message.Trim().ReplaceLineEndings(Environment.NewLine + "    ");
                var key = string.Concat(Label(level), "|", text);
                if (_recent.TryGetValue(key, out var repeated) && now < repeated.WindowEnd)
                {
                    repeated.Count++;
                    repeated.LastAt = now;
                    return;
                }
                if (limitRate && !error && IsOverRate(now)) return;
                // The log moves on: the counts of repeats come first, so they stay next to what they repeat.
                WriteRepeatCounts(now);
                if (Append(now, level, text))
                    Remember(key, level, text, now);
            }
        }
        catch
        {
            // A log must never break the program, whatever happens to the disk.
        }
    }

    /// <summary>A new day starts a new file; a process that runs for days still keeps only <see cref="RetentionDays"/>.</summary>
    private void StartDay(DateTimeOffset now)
    {
        if (_day == now.Date) return;
        var firstEntry = _day == default;
        _day = now.Date;
        if (!firstEntry) DeleteExpired();
    }

    private bool IsOverRate(DateTimeOffset now)
    {
        if (now >= _rateWindowEnd)
        {
            WriteRateLimitedCount();
            _rateWindowStart = now;
            _rateWindowEnd = now + RateWindow;
            _rateWindowEntries = 0;
        }
        if (_rateWindowEntries >= MaximumEntriesPerMinute)
        {
            _rateLimited++;
            return true;
        }
        _rateWindowEntries++;
        return false;
    }

    private void WriteRateLimitedCount()
    {
        if (_rateLimited == 0) return;
        var now = _clock();
        Append(now, TraceEventType.Warning, string.Create(CultureInfo.InvariantCulture,
            $"{_rateLimited} more warning(s) and message(s) from {_rateWindowStart:HH:mm:ss} on were not recorded: more than {MaximumEntriesPerMinute} a minute were reported."));
        _rateLimited = 0;
    }

    /// <summary>Writes the pending repeat counts and forgets the messages whose window has ended.</summary>
    private void WriteRepeatCounts(DateTimeOffset now)
    {
        List<string>? ended = null;
        foreach (var (key, repeated) in _recent)
        {
            if (repeated.Count > 0)
            {
                Append(now, repeated.Level, string.Create(CultureInfo.InvariantCulture,
                    $"Repeated {repeated.Count} more time(s) until {repeated.LastAt:HH:mm:ss}: {Summarize(repeated.Text)}"));
                repeated.Count = 0;
            }
            if (now >= repeated.WindowEnd)
                (ended ??= []).Add(key);
        }
        if (ended is not null)
            foreach (var key in ended)
                _recent.Remove(key);
    }

    private void Remember(string key, TraceEventType level, string text, DateTimeOffset now)
    {
        // The counts were all just written, so the message forgotten first loses nothing.
        if (_recent.Count >= MaximumTrackedMessages)
            _recent.Remove(_recent.MinBy(pair => pair.Value.WindowEnd).Key);
        _recent[key] = new RepeatedMessage(level, text, now + RepeatWindow);
    }

    /// <summary>
    /// Appends an entry to the day's file if the share of the day's budget its level may use has room; returns whether
    /// it was written. Another instance may append to the same file: the file lock makes the writes take turns, and the
    /// size comes from the file's current end, so no separate check of the file is needed. Without the lock (it timed
    /// out) the entry is still appended whole; only the size check may then be off by the other instance's entry.
    /// </summary>
    private bool Append(DateTimeOffset now, TraceEventType level, string text)
    {
        var error = IsError(level);
        if (_limitReachedOn == now.Date || (!error && _errorsOnlyOn == now.Date)) return false;
        var entry = Encoding.UTF8.GetBytes(Format(now, level, text));
        var limit = error ? _maximumBytesPerDay : _maximumBytesPerDay - _errorReserveBytes;
        var noticeBytes = error ? LimitNoticeBytes : ErrorsOnlyNoticeBytes;
        var locked = EnterFileLock();
        try
        {
            using var stream = OpenDayFile(now);
            var length = stream.Seek(0, SeekOrigin.End);
            // Room is kept for the notice, so the file ends by saying why it stops.
            if (length + entry.Length + noticeBytes <= limit)
            {
                stream.Write(entry);
                return true;
            }
            if (error) _limitReachedOn = now.Date;
            _errorsOnlyOn = now.Date;
            if (length + noticeBytes <= limit)
                stream.Write(Encoding.UTF8.GetBytes(Format(now, TraceEventType.Warning, error ? LimitNotice : ErrorsOnlyNotice)));
            return false;
        }
        finally
        {
            if (locked) _fileLock?.ReleaseMutex();
        }
    }

    private FileStream OpenDayFile(DateTimeOffset now)
    {
        var path = PathFor(now);
        try
        {
            return Open(path);
        }
        catch (DirectoryNotFoundException)
        {
            System.IO.Directory.CreateDirectory(Directory);
            return Open(path);
        }

        // On Windows the file is opened for appending only (FILE_APPEND_DATA without FILE_WRITE_DATA): the system then
        // writes each entry at the file's current end in one piece, whatever position the stream writes at, so an
        // instance that went on without the file lock cannot overwrite another's entry. Reading the attributes lets the
        // stream find the file's length; FileMode.Append would refuse them, and it is not needed.
        static FileStream Open(string path) => OperatingSystem.IsWindows()
            ? new FileInfo(path).Create(FileMode.OpenOrCreate,
                FileSystemRights.AppendData | FileSystemRights.ReadAttributes | FileSystemRights.Synchronize,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.None, fileSecurity: null)
            : new(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
    }

    private bool EnterFileLock()
    {
        if (_fileLock is null) return false;
        try
        {
            // After a timeout the entry is written anyway, and later ones do not wait again until the lock is free.
            var acquired = _fileLock.WaitOne(_fileLockBusy ? TimeSpan.Zero : FileLockTimeout);
            _fileLockBusy = !acquired;
            return acquired;
        }
        catch (AbandonedMutexException)
        {
            // An instance ended while writing; this one holds the lock now.
            _fileLockBusy = false;
            return true;
        }
    }

    /// <summary>One lock per log folder for this Windows session, shared by every instance writing to it.</summary>
    private static Mutex? CreateFileLock(string directory)
    {
        try
        {
            return new Mutex(initiallyOwned: false, FileLockName(directory));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                              WaitHandleCannotBeOpenedException or ArgumentException or NotSupportedException)
        {
            // Without the lock, entries are still appended at the file's end, just not in turns.
            return null;
        }
    }

    internal static string FileLockName(string directory)
    {
        var path = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return @"Local\Direct2dCad.Log." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
    }

    private static string Format(DateTimeOffset now, TraceEventType level, string text) =>
        string.Create(CultureInfo.InvariantCulture, $"{now:yyyy-MM-dd HH:mm:ss.fff zzz} [{Label(level)}] {text}{Environment.NewLine}");

    private static string Summarize(string text)
    {
        var end = text.IndexOf(Environment.NewLine, StringComparison.Ordinal);
        var firstLine = end < 0 ? text : text[..end];
        return firstLine.Length <= SummaryLength ? firstLine : string.Concat(firstLine.AsSpan(0, SummaryLength), "...");
    }

    private static bool IsError(TraceEventType level) => level is TraceEventType.Critical or TraceEventType.Error;

    private static string Label(TraceEventType level) => level switch
    {
        TraceEventType.Critical => "Critical",
        TraceEventType.Error => "Error",
        TraceEventType.Warning => "Warning",
        TraceEventType.Information => "Info",
        _ => "Debug",
    };

    private sealed class RepeatedMessage(TraceEventType level, string text, DateTimeOffset windowEnd)
    {
        public TraceEventType Level { get; } = level;
        public string Text { get; } = text;
        public DateTimeOffset WindowEnd { get; } = windowEnd;
        public int Count { get; set; }
        public DateTimeOffset LastAt { get; set; }
    }
}
