using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Direct2dCad.Application.Platform;
using Direct2dCad.Mcp;
using Direct2dCad.Mcp.Stdio;
using ModelContextProtocol.Client;

namespace Direct2dCad.Application.Tests;

/// <summary>
/// The parts of the stdio bridge's app launcher that run without starting the real app, the bridge's
/// launch error reporting, its input size limit, and binding a new MCP port before the old one stops.
/// </summary>
public sealed partial class HeadlessToolExecutionTests
{
    [Fact]
    public async Task LaunchLockIsExclusiveAndAWaitingBridgeGivesUpAfterItsTimeout()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var name = $@"Local\Direct2dCad.Tests.Launch.{Guid.NewGuid():N}";
        var held = await CadMcpInstanceLauncher.AcquireNamedLockAsync(name, TimeSpan.FromSeconds(5), timeout.Token);

        // The waiter that gives up proves the lock stayed exclusive for its whole wait, during which the patient
        // waiter below was waiting too; no fixed delay decides whether it had a chance to take the lock.
        var next = CadMcpInstanceLauncher.AcquireNamedLockAsync(name, TimeSpan.FromSeconds(10), timeout.Token);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(5));
        var gaveUp = await Assert.ThrowsAsync<TimeoutException>(() =>
            CadMcpInstanceLauncher.AcquireNamedLockAsync(name, TimeSpan.FromMilliseconds(300), bounded.Token));
        Assert.Contains("Another Direct2dCad MCP bridge", gaveUp.Message);
        Assert.False(next.IsCompleted);
        held.Dispose();
        held.Dispose(); // Releasing twice is harmless.
        (await next.WaitAsync(timeout.Token)).Dispose();

        using var cancel = new CancellationTokenSource();
        var reacquired = await CadMcpInstanceLauncher.AcquireNamedLockAsync(name, TimeSpan.FromSeconds(5), timeout.Token);
        var cancelled = CadMcpInstanceLauncher.AcquireNamedLockAsync(name, TimeSpan.FromSeconds(10), cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(timeout.Token));
        reacquired.Dispose();
    }

    [Fact]
    public async Task LaunchLockPassesToTheNextBridgeWhenItsHolderDiedWithoutReleasingIt()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var launcher = new CadMcpInstanceLauncher("unused.exe", TimeSpan.FromSeconds(3));
        var port = FreePort();
        // A bridge that is killed while it holds the lock never releases it; its thread just ends.
        var holder = new Thread(() =>
        {
            var mutex = new Mutex(false, CadMcpInstanceLauncher.LaunchLockName(port));
            mutex.WaitOne();
        });
        holder.Start();
        holder.Join();

        using var acquired = await launcher.AcquireLaunchLockAsync(port, timeout.Token).WaitAsync(timeout.Token);
        Assert.NotNull(acquired);
    }

    [Fact]
    public void LauncherReportsAMissingExecutableAndAnAppThatAlreadyExited()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}", $"app-{Guid.NewGuid():N}.exe");
        var launcher = new CadMcpInstanceLauncher(missing);
        Assert.Equal(CadMcpInstanceLauncher.DefaultLaunchLockTimeout, launcher.LaunchLockTimeout);
        Assert.False(launcher.IsInstanceRunning());
        var failure = Assert.ThrowsAny<Exception>(() => launcher.Launch(FreePort(), null));
        Assert.Contains(missing, failure.Message);
        if (OperatingSystem.IsWindows())
            Assert.IsType<Win32Exception>(failure);

        using var running = CadMcpInstanceLauncher.AttachToStartedProcess(Environment.ProcessId,
            () => throw new InvalidOperationException("A running process has no exit code."));
        Assert.False(running.HasExited);
        Assert.Equal(Environment.ProcessId, running.ProcessId);
        // Windows process ids are multiples of four, so this one never exists.
        using var exited = CadMcpInstanceLauncher.AttachToStartedProcess(int.MaxValue, () => 7);
        Assert.True(exited.HasExited);
        Assert.Equal(7, exited.ExitCode);
        Assert.Equal(int.MaxValue, exited.ProcessId);
    }

    [Fact]
    public async Task McpStdioReportsWhyTheAppCouldNotBeStarted()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var missing = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}", $"app-{Guid.NewGuid():N}.exe");
        await using (var bridge = await StdioBridge.StartAsync(Options(FreePort()), new CadMcpInstanceLauncher(missing), timeout.Token))
        {
            var result = await bridge.Client.CallToolAsync("list_documents", cancellationToken: timeout.Token);
            Assert.True(result.IsError);
            Assert.Contains("Could not start", Text(result));
            Assert.Contains(missing, Text(result));
        }

        var stuck = new FakeLauncher { LockFailure = new TimeoutException("Another Direct2dCad MCP bridge is stuck.") };
        await using (var bridge = await StdioBridge.StartAsync(Options(FreePort()), stuck, timeout.Token))
        {
            var result = await bridge.Client.CallToolAsync("list_documents", cancellationToken: timeout.Token);
            Assert.True(result.IsError);
            Assert.Contains("Another Direct2dCad MCP bridge is stuck.", Text(result));
            Assert.Equal(0, stuck.LaunchCount);
        }
    }

    [Fact]
    public async Task McpStdioRefusesAnOverlongMessageWithoutBufferingItWhole()
    {
        var log = new List<string>();
        var overlong = """{"jsonrpc":"2.0","id":41,"method":"tools/call","params":{"name":"add_text","arguments":{"text":""" +
                       "\"" + new string('x', 4000) + "\"}}}";
        var noId = """{"jsonrpc":"2.0","method":"notifications/message","params":{"data":""" + "\"" + new string('y', 4000) + "\"}}";
        var ping = """{"jsonrpc":"2.0","id":42,"method":"ping"}""";
        var input = new MemoryStream(Encoding.UTF8.GetBytes(overlong + "\n" + noId + "\r\n" + ping + "\n"));
        using var filtered = new DuplicatePropertyRejectingStream(input, log.Add, maximumLineBytes: 256);
        using var reader = new StreamReader(filtered, Encoding.UTF8);

        var lines = (await reader.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(2, lines.Length);
        Assert.StartsWith("""{"id":41,""", lines[0]);
        Assert.True(lines[0].Length < 256);
        Assert.Equal(ping, lines[1]);
        Assert.Contains(log, message => message.Contains("41") && message.Contains("256"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DuplicatePropertyRejectingStream(Stream.Null, maximumLineBytes: 0));
    }

    [Fact]
    public async Task McpPreparesANewPortBeforeAnythingStopsAndReportsAnOccupiedOne()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var workspace = new HeadlessWorkspace();
        using var ui = new McpUiContext();
        await using var service = new CadMcpService(ui, workspace);
        ICadMcpService mcp = service;
        var first = AvailableMcpPort();
        await mcp.ConfigureAsync(true, first);
        Assert.Null(await mcp.PrepareAsync(true, first));
        Assert.Null(await mcp.PrepareAsync(false, first));

        using (var occupied = new TcpListener(IPAddress.Loopback, 0))
        {
            occupied.Start();
            var taken = ((IPEndPoint)occupied.LocalEndpoint).Port;
            Assert.False(string.IsNullOrEmpty(await mcp.PrepareAsync(true, taken)));
            Assert.Equal(CadMcpState.Running, mcp.Status.State);
            Assert.Equal(first, mcp.Status.Endpoint!.Port);
        }

        var next = AvailableMcpPort();
        Assert.Null(await mcp.PrepareAsync(true, next));
        // Both listeners answer until the change is applied.
        Assert.Equal(first, mcp.Status.Endpoint!.Port);
        await using (var early = await ConnectMcpAsync(new Uri($"http://127.0.0.1:{next}/mcp"), "2025-11-25", timeout.Token))
            Assert.NotEmpty(await early.ListToolsAsync(cancellationToken: timeout.Token));
        await mcp.ConfigureAsync(true, next);
        Assert.Equal(CadMcpState.Running, mcp.Status.State);
        Assert.Equal(next, mcp.Status.Endpoint!.Port);
        Assert.Null(mcp.Status.Error);
        using (var released = new TcpListener(IPAddress.Loopback, first))
            released.Start();

        // A prepared listener whose settings are never applied is closed by the next configuration.
        var abandoned = AvailableMcpPort();
        Assert.Null(await mcp.PrepareAsync(true, abandoned));
        await mcp.ConfigureAsync(true, next);
        using (var free = new TcpListener(IPAddress.Loopback, abandoned))
            free.Start();
        Assert.Equal(next, mcp.Status.Endpoint!.Port);
    }
}
