using System.Diagnostics;
using Direct2dCad.Mcp.Stdio;

namespace Direct2dCad.Application.Tests;

/// <summary>
/// The launcher's real process path, run against Direct2dCad.Mcp.LaunchProbe instead of the desktop app:
/// an app that exits during startup, one that never answers, and a launch lock left by a killed process.
/// </summary>
public sealed partial class HeadlessToolExecutionTests
{
    [Fact]
    public async Task LaunchedAppThatExitsAtOnceIsReportedWithItsExitCode()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var probe = LaunchProbe.Copy("exit-7");
        var launcher = new CadMcpInstanceLauncher(probe.ExecutablePath, TimeSpan.FromSeconds(5));

        using (var instance = launcher.Launch(FreePort(), accessToken: null))
        {
            Assert.True(instance.ProcessId > 0);
            await probe.WaitForExitAsync(instance, timeout.Token);
            Assert.True(instance.HasExited);
            Assert.Equal(7, instance.ExitCode);
        }

        await using var bridge = await StdioBridge.StartAsync(Options(FreePort()), launcher, timeout.Token);
        var result = await bridge.Client.CallToolAsync("list_documents", cancellationToken: timeout.Token);
        Assert.True(result.IsError);
        Assert.Contains("exited during startup (exit code 7)", Text(result));
    }

    [Fact]
    public async Task LaunchedAppThatNeverAnswersTimesOutAndTheLockIsReleased()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var probe = LaunchProbe.Copy("linger");
        var launcher = new CadMcpInstanceLauncher(probe.ExecutablePath, TimeSpan.FromSeconds(5));
        var port = FreePort();
        var options = new CadMcpStdioOptions(port, null, true, TimeSpan.FromSeconds(1));

        var watch = Stopwatch.StartNew();
        await using (var bridge = await StdioBridge.StartAsync(options, launcher, timeout.Token))
        {
            var result = await bridge.Client.CallToolAsync("list_documents", cancellationToken: timeout.Token);
            Assert.True(result.IsError);
            Assert.Contains("did not answer", Text(result));
            Assert.Contains("within 1 s", Text(result));
        }
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"Took {watch.Elapsed}.");
        // The started app is left running for the user; it simply never answered.
        Assert.NotEmpty(probe.RunningProcesses());
        // The bridge gave the launch lock back, so the next bridge does not wait for it.
        using var next = await launcher.AcquireLaunchLockAsync(port, timeout.Token).WaitAsync(TimeSpan.FromSeconds(2), timeout.Token);
    }

    [Fact]
    public async Task LaunchLockHeldByAProcessThatWasKilledPassesToTheNextBridge()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var probe = LaunchProbe.Copy("holder");
        var port = FreePort();
        var launcher = new CadMcpInstanceLauncher(probe.ExecutablePath, TimeSpan.FromSeconds(5));
        using var holder = Process.Start(new ProcessStartInfo(probe.ExecutablePath)
        {
            ArgumentList = { "--hold-mutex", CadMcpInstanceLauncher.LaunchLockName(port) },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        })!;
        Assert.Equal("held", await holder.StandardOutput.ReadLineAsync(timeout.Token));

        // While the holder lives, a bridge with a short wait gives up.
        var shortWait = new CadMcpInstanceLauncher(probe.ExecutablePath, TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAsync<TimeoutException>(() => shortWait.AcquireLaunchLockAsync(port, timeout.Token));

        holder.Kill(entireProcessTree: true);
        await holder.WaitForExitAsync(timeout.Token);

        var watch = Stopwatch.StartNew();
        using var acquired = await launcher.AcquireLaunchLockAsync(port, timeout.Token).WaitAsync(timeout.Token);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"Took {watch.Elapsed}.");
    }

    /// <summary>
    /// A private copy of the probe whose executable name selects its behaviour. Disposing it stops any
    /// copy still running and deletes the files.
    /// </summary>
    private sealed class LaunchProbe : IDisposable
    {
        private const string ProbeName = "Direct2dCad.Mcp.LaunchProbe";
        private readonly string _directory;
        private readonly string _processName;

        private LaunchProbe(string directory, string processName)
        {
            _directory = directory;
            _processName = processName;
        }

        public string ExecutablePath => Path.Combine(_directory, _processName + ".exe");

        public static LaunchProbe Copy(string mode)
        {
            var source = FindBuiltProbe();
            var directory = Path.Combine(Path.GetTempPath(), "d2cad-launch-probe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(source)!, ProbeName + ".*"))
                File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
            // The app host finds its assembly by the name built into it, so the renamed copy still runs.
            var processName = $"probe-{Guid.NewGuid():N}"[..14] + "-" + mode;
            File.Move(Path.Combine(directory, ProbeName + ".exe"), Path.Combine(directory, processName + ".exe"));
            return new LaunchProbe(directory, processName);
        }

        public Process[] RunningProcesses() => Process.GetProcessesByName(_processName);

        public async Task WaitForExitAsync(ICadLaunchedInstance instance, CancellationToken cancellationToken)
        {
            while (!instance.HasExited)
                await Task.Delay(20, cancellationToken);
        }

        public void Dispose()
        {
            foreach (var process in RunningProcesses())
            {
                using (process)
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(5000);
                    }
                    catch (InvalidOperationException)
                    {
                        // It ended on its own in the meantime.
                    }
                }
            }
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
                // A process that is still shutting down may hold a file for a moment; the folder is in Temp.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        // The probe is built next to this project (see the project reference); use the same configuration.
        private static string FindBuiltProbe()
        {
            var baseDirectory = AppContext.BaseDirectory;
            var root = Path.GetFullPath(Path.Combine(baseDirectory, "..", "..", "..", ".."));
            while (!Directory.Exists(Path.Combine(root, ProbeName)) && Path.GetDirectoryName(root) is { } parent)
                root = parent;
            var candidates = Directory.EnumerateFiles(Path.Combine(root, ProbeName, "bin"), ProbeName + ".exe", SearchOption.AllDirectories)
                .Select(path => new FileInfo(path))
                .OrderByDescending(file => baseDirectory.Contains(Path.DirectorySeparatorChar + "Release" + Path.DirectorySeparatorChar) ==
                                           file.FullName.Contains(Path.DirectorySeparatorChar + "Release" + Path.DirectorySeparatorChar))
                .ThenByDescending(file => file.LastWriteTimeUtc)
                .ToArray();
            return candidates.Length > 0
                ? candidates[0].FullName
                : throw new FileNotFoundException($"Build {ProbeName} before running the launcher tests.");
        }
    }
}
