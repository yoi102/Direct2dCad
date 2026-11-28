using System.Diagnostics;

namespace Direct2dCad.Agent.Codex.Tests;

public sealed partial class CodexAppServerClientTests
{
    /// <summary>
    /// A UI thread that started the process and then waits in Dispose must not sit out the 1 s stderr drain
    /// timeout. Wall-clock bound, so it runs with the Perf category (outside the PR run).
    /// </summary>
    [Fact]
    [Trait("Category", "Perf")]
    public async Task ProcessTransport_DisposeOnABusyUiThreadDoesNotWaitOutTheDrainTimeout()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var directory = Path.Combine(Path.GetTempPath(), $"Direct2dCad.CodexTransportTests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var scriptPath = Path.Combine(directory, "fake-codex.cmd");
        File.WriteAllText(scriptPath, "@echo off\r\necho codex: not logged in 1>&2\r\nexit /b 3\r\n");
        ProcessCodexAppServerTransport? transport = null;
        try
        {
            var original = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new NeverRunSynchronizationContext());
            try
            {
                transport = new ProcessCodexAppServerTransport(CreateOptions() with { ExecutablePath = scriptPath });
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(original);
            }

            Assert.Null(await transport.ReadLineAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
            var watch = Stopwatch.StartNew();
            transport.Dispose();
            transport = null;
            Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(900), $"Dispose took {watch.Elapsed}.");
        }
        finally
        {
            transport?.Dispose();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}
