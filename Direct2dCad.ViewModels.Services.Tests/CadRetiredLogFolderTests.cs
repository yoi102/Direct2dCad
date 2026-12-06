using Direct2dCad.ViewModels.Services.Platform.Diagnostics;

namespace Direct2dCad.ViewModels.Services.Tests;

/// <summary>
/// The WPF edition kept its logs in the roaming settings folder before they moved to %LOCALAPPDATA%; nothing pruned
/// what was left there. Each start now deletes the expired running and crash logs there, then the folder once empty.
/// </summary>
public sealed class CadRetiredLogFolderTests : IDisposable
{
    private static readonly DateTimeOffset Day = new(2026, 12, 6, 18, 30, 15, TimeSpan.FromHours(9));
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "Direct2dCad.RetiredLogTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void ExpiredRunningAndCrashLogsAreDeletedAndThenTheEmptyFolder()
    {
        Write("app-20261121.log", Day);
        Write("crash-20261120-101500-0000000-42.log", Day.AddDays(-14).AddMinutes(-1));

        CadRetiredLogFolder.DeleteExpired(_directory, () => Day);

        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public void RecentLogsAndEveryOtherFileStayAndKeepTheFolder()
    {
        var expired = new[] { Write("app-20261101.log", Day), Write("crash-20261101-000000-0000000-7.log", Day.AddDays(-30)) };
        var kept = new[]
        {
            // Within the 14 days: pruned by a later start.
            Write("app-20261122.log", Day.AddDays(-30)),
            Write("crash-20261123-000000-0000000-7.log", Day.AddDays(-14).AddMinutes(1)),
            // Only app-yyyyMMdd.log and crash-*.log are the program's logs.
            Write("app-notes.log", Day.AddDays(-30)),
            Write("app-202611010.log", Day.AddDays(-30)),
            Write("app-2026110.log", Day.AddDays(-30)),
            Write("app-20261101.log.bak", Day.AddDays(-30)),
            Write("crash.log", Day.AddDays(-30)),
            Write("crash-20261101.txt", Day.AddDays(-30)),
            Write("user-settings.json", Day.AddDays(-30)),
        };

        CadRetiredLogFolder.DeleteExpired(_directory, () => Day);

        Assert.All(expired, file => Assert.False(File.Exists(file), file));
        Assert.All(kept, file => Assert.True(File.Exists(file), file));
    }

    [Fact]
    public void AFolderWithASubfolderIsKept()
    {
        Write("app-20261101.log", Day);
        Directory.CreateDirectory(Path.Combine(_directory, "archive"));

        CadRetiredLogFolder.DeleteExpired(_directory, () => Day);

        Assert.True(Directory.Exists(Path.Combine(_directory, "archive")));
        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public void AMissingFolderIsLeftMissing()
    {
        CadRetiredLogFolder.DeleteExpired(_directory, () => Day);

        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public void ALogInUseStaysWithItsFolderAndNothingThrows()
    {
        var inUse = Write("crash-20261101-000000-0000000-7.log", Day.AddDays(-30));
        var expired = Write("app-20261101.log", Day);

        using (new FileStream(inUse, FileMode.Open, FileAccess.Read, FileShare.None))
            CadRetiredLogFolder.DeleteExpired(_directory, () => Day);

        Assert.True(File.Exists(inUse));
        Assert.False(File.Exists(expired));
    }

    [Fact]
    public async Task TheBackgroundCleanupPrunesAndNeverFaults()
    {
        Write("app-20261101.log", Day);

        await CadRetiredLogFolder.DeleteExpiredInBackground(_directory, () => Day);

        Assert.False(Directory.Exists(_directory));
        Write("app-20261101.log", Day);
        var failing = CadRetiredLogFolder.DeleteExpiredInBackground(_directory, () => throw new InvalidOperationException("clock"));
        await failing;
        Assert.True(failing.IsCompletedSuccessfully);
    }

    private string Write(string name, DateTimeOffset written)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(path, written.UtcDateTime);
        return path;
    }
}
