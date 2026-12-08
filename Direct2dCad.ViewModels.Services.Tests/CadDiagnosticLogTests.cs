using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Diagnostics;

namespace Direct2dCad.ViewModels.Services.Tests;

public sealed class CadDiagnosticLogTests : IDisposable
{
    private static readonly DateTimeOffset Day = new(2026, 12, 6, 18, 30, 15, TimeSpan.FromHours(9));
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "Direct2dCad.LogTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void TraceWarningsAndErrorsBecomeTimestampedEntriesInTheDaysFile()
    {
        var log = new CadDiagnosticLog(_directory, () => Day);

        log.TraceEvent(null, "Direct2dCad", TraceEventType.Warning, 0, "Settings file is malformed; kept a copy.");
        log.TraceEvent(null, "Direct2dCad", TraceEventType.Error, 0, "SaveDrawing failed: {0}", "disk full");

        var lines = File.ReadAllLines(Path.Combine(_directory, "app-20261206.log"));
        Assert.Equal(2, lines.Length);
        Assert.Equal("2026-12-06 18:30:15.000 +09:00 [Warning] Settings file is malformed; kept a copy.", lines[0]);
        Assert.EndsWith("[Error] SaveDrawing failed: disk full", lines[1]);
    }

    [Fact]
    public void ContinuationLinesAreIndentedSoEveryEntryStartsWithItsTimestamp()
    {
        var log = new CadDiagnosticLog(_directory, () => Day);

        log.Record(TraceEventType.Error, "OpenDrawing failed: System.IO.InvalidDataException: bad section\n   at Reader.Read()\r\n   at Open()");

        var lines = File.ReadAllLines(log.PathFor(Day));
        Assert.Equal(3, lines.Length);
        Assert.StartsWith("2026-12-06", lines[0]);
        Assert.All(lines.Skip(1), line => Assert.StartsWith("    ", line));
    }

    [Fact]
    public void BlankMessagesAreIgnored()
    {
        var log = new CadDiagnosticLog(_directory, () => Day);
        log.Record(TraceEventType.Warning, "   ");
        log.WriteLine(null);
        Assert.False(File.Exists(log.PathFor(Day)));
    }

    [Fact]
    public void ADaysFileStopsGrowingAtItsLimitWithOneNotice()
    {
        var log = new CadDiagnosticLog(_directory, () => Day, maximumBytesPerDay: 300);

        for (var index = 0; index < 20; index++) log.Record(TraceEventType.Warning, $"Direct2D draw failed: attempt {index}");

        var path = log.PathFor(Day);
        Assert.True(new FileInfo(path).Length <= 300);
        var lines = File.ReadAllLines(path);
        Assert.Contains("daily size limit", lines[^1]);
        Assert.Single(lines, line => line.Contains("daily size limit", StringComparison.Ordinal));

        var nextDay = new CadDiagnosticLog(_directory, () => Day.AddDays(1), maximumBytesPerDay: 300);
        nextDay.Record(TraceEventType.Warning, "A new day starts a new file.");
        Assert.Single(File.ReadAllLines(nextDay.PathFor(Day.AddDays(1))));
    }

    [Fact]
    public void ExpiredLogsAreDeletedButRecentLogsAndOtherFilesStay()
    {
        Directory.CreateDirectory(_directory);
        var expired = Path.Combine(_directory, "app-20261121.log");
        var kept = Path.Combine(_directory, "app-20261122.log");
        var crash = Path.Combine(_directory, "crash-20260101-000000-0000000-1.log");
        var unrelated = Path.Combine(_directory, "app-notes.log");
        foreach (var file in new[] { expired, kept, crash, unrelated }) File.WriteAllText(file, "x");

        new CadDiagnosticLog(_directory, () => Day).DeleteExpired();

        Assert.False(File.Exists(expired));
        Assert.True(File.Exists(kept));
        Assert.True(File.Exists(crash));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public void ALogThatCannotBeWrittenNeverThrows()
    {
        // A file where the log directory should be: every write fails.
        Directory.CreateDirectory(Path.GetDirectoryName(_directory)!);
        File.WriteAllText(_directory, "not a directory");
        try
        {
            var log = new CadDiagnosticLog(_directory, () => Day);
            log.Record(TraceEventType.Error, "SaveDrawing failed.");
            log.DeleteExpired();
        }
        finally
        {
            File.Delete(_directory);
        }
    }

    [Fact]
    public void AnotherProcessCanAppendToTheSameFileWhileItIsOpen()
    {
        var log = new CadDiagnosticLog(_directory, () => Day);
        log.Record(TraceEventType.Information, "Start: WPF");
        using (var reader = new FileStream(log.PathFor(Day), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            log.Record(TraceEventType.Information, "Exit");
        }
        var text = File.ReadAllText(log.PathFor(Day), Encoding.UTF8);
        Assert.Contains("[Info] Start: WPF", text);
        Assert.Contains("[Info] Exit", text);
    }

    [Fact]
    public void ARepeatedMessageIsWrittenOnceAndCountedUntilTheLogMovesOn()
    {
        var now = Day;
        var log = new CadDiagnosticLog(_directory, () => now);

        for (var connection = 0; connection < 500; connection++)
        {
            log.Record(TraceEventType.Warning, "Direct2dCad MCP refused the loopback client: it runs as another Windows user.");
            now = now.AddMilliseconds(20);
        }
        log.Record(TraceEventType.Error, "SaveDrawing failed.");

        var lines = File.ReadAllLines(log.PathFor(Day));
        Assert.Equal(3, lines.Length);
        Assert.EndsWith("[Warning] Direct2dCad MCP refused the loopback client: it runs as another Windows user.", lines[0]);
        Assert.Contains("[Warning] Repeated 499 more time(s) until 18:30:24: Direct2dCad MCP refused the loopback client", lines[1]);
        Assert.EndsWith("[Error] SaveDrawing failed.", lines[2]);
    }

    [Fact]
    public void ARepeatedMessageIsWrittenAgainOnceItsWindowEnds()
    {
        var now = Day;
        var log = new CadDiagnosticLog(_directory, () => now);

        log.Record(TraceEventType.Warning, "Direct2D draw failed: device removed.");
        now = now.AddSeconds(30);
        log.Record(TraceEventType.Warning, "Direct2D draw failed: device removed.");
        log.Record(TraceEventType.Warning, "Direct2D draw failed: device removed.");
        now = Day + CadDiagnosticLog.RepeatWindow;
        log.Record(TraceEventType.Warning, "Direct2D draw failed: device removed.");
        log.Flush();

        var lines = File.ReadAllLines(log.PathFor(Day));
        Assert.Equal(3, lines.Length);
        Assert.EndsWith("] Direct2D draw failed: device removed.", lines[0]);
        Assert.Contains("Repeated 2 more time(s) until 18:30:45: Direct2D draw failed", lines[1]);
        Assert.StartsWith("2026-12-06 18:31:15.000", lines[2]);
        Assert.EndsWith("] Direct2D draw failed: device removed.", lines[2]);
    }

    [Fact]
    public void AlternatingRepeatsAreBothCountedAndFlushedAtExit()
    {
        var log = new CadDiagnosticLog(_directory, () => Day);

        for (var frame = 0; frame < 100; frame++)
        {
            log.Record(TraceEventType.Warning, "Direct2D EndDraw failed: the device hung.");
            log.Record(TraceEventType.Error, "Direct2D release failed with an unexpected error.");
        }
        Assert.Equal(2, File.ReadAllLines(log.PathFor(Day)).Length);
        log.Flush();

        var lines = File.ReadAllLines(log.PathFor(Day));
        Assert.Equal(4, lines.Length);
        Assert.Contains(lines, line => line.Contains("[Warning] Repeated 99 more time(s)", StringComparison.Ordinal) && line.EndsWith("EndDraw failed: the device hung.", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("[Error] Repeated 99 more time(s)", StringComparison.Ordinal) && line.EndsWith("release failed with an unexpected error.", StringComparison.Ordinal));
    }

    [Fact]
    public void WarningsBeyondTheRatePerMinuteAreCountedButErrorsAreNot()
    {
        var now = Day;
        var log = new CadDiagnosticLog(_directory, () => now);

        for (var connection = 0; connection < CadDiagnosticLog.MaximumEntriesPerMinute + 40; connection++)
            log.Record(TraceEventType.Warning, $"MCP refused the loopback client 127.0.0.1:{50000 + connection}.");
        log.Record(TraceEventType.Error, "SaveDrawing failed.");
        now = now.AddMinutes(1);
        log.Record(TraceEventType.Warning, "Settings file is malformed; kept a copy.");

        var lines = File.ReadAllLines(log.PathFor(Day));
        Assert.Equal(CadDiagnosticLog.MaximumEntriesPerMinute + 3, lines.Length);
        Assert.EndsWith($"127.0.0.1:{50000 + CadDiagnosticLog.MaximumEntriesPerMinute - 1}.", lines[CadDiagnosticLog.MaximumEntriesPerMinute - 1]);
        Assert.EndsWith("[Error] SaveDrawing failed.", lines[^3]);
        Assert.Contains("[Warning] 40 more warning(s) and message(s) from 18:30:15 on were not recorded", lines[^2]);
        Assert.EndsWith("Settings file is malformed; kept a copy.", lines[^1]);
    }

    [Fact]
    public void ErrorsStillFitAfterWarningsHaveUsedTheirShareOfTheDay()
    {
        const long limit = 4096;
        var now = Day;
        var log = new CadDiagnosticLog(_directory, () => now, maximumBytesPerDay: limit);
        var path = log.PathFor(Day);

        for (var index = 0; index < 50; index++)
        {
            log.Record(TraceEventType.Warning, $"Direct2D draw failed: attempt {index} ({new string('x', 60)}).");
            now = now.AddSeconds(2);
        }
        var warningsOnly = File.ReadAllLines(path);
        Assert.Contains("only errors are recorded", warningsOnly[^1]);
        Assert.True(new FileInfo(path).Length <= limit - limit / 8);

        log.Record(TraceEventType.Information, "Exit");
        log.Record(TraceEventType.Error, "SaveDrawing failed: disk full.");
        var afterError = File.ReadAllLines(path);
        Assert.Equal(warningsOnly.Length + 1, afterError.Length);
        Assert.EndsWith("[Error] SaveDrawing failed: disk full.", afterError[^1]);

        for (var index = 0; index < 50; index++)
            log.Record(TraceEventType.Error, $"OpenDrawing failed: attempt {index}.");
        var lines = File.ReadAllLines(path);
        Assert.True(new FileInfo(path).Length <= limit);
        Assert.Contains("further entries today are dropped", lines[^1]);
        Assert.Single(lines, line => line.Contains("further entries today are dropped", StringComparison.Ordinal));
    }

    [Fact]
    public void InstancesSharingAFileTakeTurnsSoNoEntryOverwritesAnother() => AssertConcurrentWritersKeepEveryEntry();

    [Fact]
    public void InstancesThatCannotGetTheFileLockStillDoNotOverwriteEachOther()
    {
        // While another instance holds the lock, both writers time out and append without it, as they do when the lock
        // is slow to come (a busy machine). Each entry must still land whole at the file's end.
        using var held = new Mutex(initiallyOwned: true, CadDiagnosticLog.FileLockName(_directory), out var created);
        Assert.True(created);
        try
        {
            AssertConcurrentWritersKeepEveryEntry();
        }
        finally
        {
            held.ReleaseMutex();
        }
    }

    private void AssertConcurrentWritersKeepEveryEntry()
    {
        const int entriesPerWriter = 1500;
        var writers = new[] { "first", "second" }.Select(name => (Name: name, Log: new CadDiagnosticLog(_directory, () => Day))).ToArray();
        using var start = new Barrier(writers.Length);

        var threads = writers.Select(writer => new Thread(() =>
        {
            start.SignalAndWait();
            for (var index = 0; index < entriesPerWriter; index++)
                writer.Log.Record(TraceEventType.Error, $"{writer.Name} writer, entry {index:D4}.");
        })).ToArray();
        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) thread.Join();
        foreach (var writer in writers) writer.Log.Dispose();

        var lines = File.ReadAllLines(writers[0].Log.PathFor(Day));
        var entry = new Regex(@"^2026-12-06 18:30:15\.000 \+09:00 \[Error\] (first|second) writer, entry \d{4}\.$", RegexOptions.CultureInvariant);
        Assert.All(lines, line => Assert.Matches(entry, line));
        Assert.Equal(2 * entriesPerWriter, lines.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(2 * entriesPerWriter, lines.Length);
    }

    [Fact]
    public void ExpiredLogsAreAlsoDeletedWhenTheDayChanges()
    {
        var now = Day;
        var log = new CadDiagnosticLog(_directory, () => now);
        log.Record(TraceEventType.Information, "Start: WPF");
        var expiresTomorrow = Path.Combine(_directory, $"app-{Day.AddDays(-CadDiagnosticLog.RetentionDays):yyyyMMdd}.log");
        File.WriteAllText(expiresTomorrow, "x");
        log.Record(TraceEventType.Warning, "Still today.");
        Assert.True(File.Exists(expiresTomorrow));

        now = Day.AddDays(1);
        log.Record(TraceEventType.Warning, "The program kept running past midnight.");

        Assert.False(File.Exists(expiresTomorrow));
        Assert.True(File.Exists(log.PathFor(Day)));
        Assert.Single(File.ReadAllLines(log.PathFor(now)));
    }

    [Fact]
    public void ALogFolderDeletedWhileTheProgramRunsIsCreatedAgain()
    {
        var log = new CadDiagnosticLog(_directory, () => Day);
        log.Record(TraceEventType.Information, "Start: WPF");
        Directory.Delete(_directory, recursive: true);

        log.Record(TraceEventType.Error, "SaveDrawing failed.");

        Assert.EndsWith("[Error] SaveDrawing failed.", Assert.Single(File.ReadAllLines(log.PathFor(Day))));
    }

    [Fact]
    public void LogsStayBesideTheSettingsOnlyWhenTheSettingsDirectoryIsOverridden()
    {
        var local = Path.Combine(Path.GetTempPath(), "LocalAppData", "Direct2dCad", "logs");
        var isolated = Path.Combine(Path.GetTempPath(), "oat-profile", "settings");

        Assert.Equal(local, CadSettingsLocation.ResolveLogsDirectory(local, null));
        Assert.Equal(local, CadSettingsLocation.ResolveLogsDirectory(local, "  "));
        Assert.Equal(Path.Combine(isolated, "logs"), CadSettingsLocation.ResolveLogsDirectory(local, isolated));
    }

    [Fact]
    public void ProductCodeReportsThroughTraceNotDebugWhichReleaseBuildsDrop()
    {
        var root = RepositoryRoot();
        var debugOutput = new Regex(@"\bDebug\.(Write|WriteLine|WriteIf|WriteLineIf|Print)\s*\(", RegexOptions.CultureInvariant);
        var offenders = Directory.EnumerateDirectories(root, "Direct2dCad.*")
            .Where(project => !Path.GetFileName(project).EndsWith("Tests", StringComparison.Ordinal) &&
                              !Path.GetFileName(project).Equals("Direct2dCad.Benchmarks", StringComparison.Ordinal))
            .SelectMany(project => Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                           !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Where(file => debugOutput.IsMatch(File.ReadAllText(file)))
            .Select(file => Path.GetRelativePath(root, file))
            .ToArray();

        Assert.Empty(offenders);
    }

    private static string RepositoryRoot()
    {
        var configuredRoot = Environment.GetEnvironmentVariable("DIRECT2DCAD_REPOSITORY_ROOT");
        if (!string.IsNullOrWhiteSpace(configuredRoot) && File.Exists(Path.Combine(configuredRoot, "Direct2dCad.slnx")))
            return Path.GetFullPath(configuredRoot);
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Direct2dCad.slnx")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Could not locate the Direct2dCad checkout.");
    }
}
