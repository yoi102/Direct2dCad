using System.Diagnostics;
using System.Text;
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
}
