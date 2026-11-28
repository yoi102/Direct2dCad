using System.Reflection;
using Direct2dCad.Application.Platform;
using Direct2dCad.Mcp;

namespace Direct2dCad.Application.Tests;

public sealed partial class HeadlessToolExecutionTests
{
    // The desktop hosts call the synchronous Dispose from their exit handlers. It used to block until the
    // listener stopped, so a stop that never finished hung the application on exit.
    [Fact]
    public async Task McpServiceSynchronousDisposeIsBoundedWhenStoppingHangs()
    {
        using var workspace = new HeadlessWorkspace();
        using var ui = new McpUiContext();
        var service = new CadMcpService(ui, workspace) { SynchronousDisposeTimeout = TimeSpan.FromMilliseconds(200) };
        // A configuration change that never finishes holds the gate that stopping waits for.
        var gate = (SemaphoreSlim)typeof(CadMcpService)
            .GetField("_configuration", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(service)!;
        await gate.WaitAsync();
        try
        {
            var dispose = Task.Run(service.Dispose);

            Assert.Same(dispose, await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(10))));
            await dispose;

            // A repeated synchronous Dispose (as when DI disposes the service after DisposeServices) does not wait again.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            service.Dispose();
            watch.Stop();
            Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(100), $"Second Dispose waited {watch.Elapsed}.");
        }
        finally
        {
            gate.Release();
        }

        // The stop that was given up on still completes once the gate opens.
        await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(CadMcpState.Stopped, service.Status.State);
    }
}
