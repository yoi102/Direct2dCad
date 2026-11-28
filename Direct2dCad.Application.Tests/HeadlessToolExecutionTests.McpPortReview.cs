using System.Net;
using System.Net.Sockets;
using Direct2dCad.Mcp;

namespace Direct2dCad.Application.Tests;

/// <summary>
/// Ports in the MCP tests: the server binds port 0 itself and reports the port it got, and a port the tests need
/// with nothing listening on it stays reserved for the whole test instead of being released before use.
/// </summary>
public sealed partial class HeadlessToolExecutionTests
{
    [Fact]
    public async Task McpServerOnPortZeroReportsThePortItListensOn()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var workspace = new HeadlessWorkspace();
        using var ui = new McpUiContext();
        await using var server = await CadMcpServer.StartAsync(0, ui, workspace, cancellationToken: timeout.Token);

        Assert.InRange(server.Port, 1, 65535);
        Assert.Equal(server.Endpoint.Port, server.Port);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
        Assert.True(client.Connected);
    }

    [Fact]
    public async Task FreePortStaysReservedAndRefusesConnectionsUntilTheTestEnds()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var port = FreePort();

        // Nobody else can bind it in the meantime...
        using (var other = new TcpListener(IPAddress.Loopback, port))
            Assert.Equal(SocketError.AddressAlreadyInUse, Assert.Throws<SocketException>(() => other.Start()).SocketErrorCode);
        // ...and a client finds nothing listening, as the bridge tests expect.
        using (var client = new TcpClient())
        {
            var refused = await Assert.ThrowsAsync<SocketException>(() => client.ConnectAsync(IPAddress.Loopback, port, timeout.Token).AsTask());
            Assert.Equal(SocketError.ConnectionRefused, refused.SocketErrorCode);
        }
    }
}
