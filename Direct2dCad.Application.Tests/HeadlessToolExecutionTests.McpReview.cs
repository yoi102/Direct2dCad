using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Direct2dCad.Application.Platform;
using Direct2dCad.Application.Tools;
using Direct2dCad.IO;
using Direct2dCad.Mcp;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Direct2dCad.Application.Tests;

/// <summary>Review fixes: local-only tool paths, file work off the UI thread, and the MCP client checks.</summary>
public sealed partial class HeadlessToolExecutionTests
{
    public static TheoryData<string> NetworkAndDevicePaths() => new()
    {
        @"\\localhost\d2cad-review-share\a.d2cad",
        "//localhost/d2cad-review-share/a.d2cad",
        @"\/localhost\d2cad-review-share\a.d2cad",
        @"\\?\C:\d2cad-review\a.d2cad",
        @"\\?\UNC\localhost\d2cad-review-share\a.d2cad",
        @"\\.\C:\d2cad-review\a.d2cad",
        @"\\.\pipe\d2cad-review",
        @"C:\d2cad-review\NUL",
        @"C:\d2cad-review\com1.d2cad",
    };

    // Every tool that takes a file path, with the other arguments it needs to reach that path.
    private static readonly (string Tool, Func<string, object> Arguments)[] PathTools =
    [
        ("open_document", path => new { file_path = path }),
        ("open_dxf", path => new { file_path = path }),
        ("export_dxf", path => new { file_path = path }),
        ("export_svg", path => new { file_path = path }),
        ("export_pdf", path => new { file_path = path }),
        ("export_png", path => new { file_path = path }),
        ("save_document", path => new { file_path = path, interactive = false }),
        ("close_document", path => new { on_unsaved = "save", file_path = path }),
        ("save_compatible_copy", path => new { file_path = path, allow_loss = true }),
        ("insert_image_from_file", path => new { file_path = path, bounds = new { min_x = 0, min_y = 0, max_x = 10, max_y = 10 } }),
        ("get_file_revision", path => new { file_path = path }),
    ];

    [Fact]
    public void EveryPathTakingToolIsCoveredByThePathReviewTests()
    {
        var withPaths = CadWorkspaceToolExecutor.ToolDefinitions
            .Where(definition => definition.Parameters.GetRawText().Contains("\"file_path\"", StringComparison.Ordinal))
            .Select(definition => definition.Name).Order().ToArray();
        Assert.Equal(PathTools.Select(item => item.Tool).Order().ToArray(), withPaths);
    }

    [Theory]
    [MemberData(nameof(NetworkAndDevicePaths))]
    public async Task PathToolsRefuseNetworkAndDevicePathsBeforeTouchingThem(string path)
    {
        using var workspace = new HeadlessWorkspace();
        workspace.CreateDocument("Paths");
        var images = new RecordingImages();
        var executor = new CadWorkspaceToolExecutor(workspace, images);
        foreach (var (tool, arguments) in PathTools)
        {
            var refused = await Execute(executor, tool, arguments(path), success: false);
            var error = refused.GetProperty("error").GetString()!;
            Assert.True(error.Contains("file_path must be a local path", StringComparison.Ordinal), $"{tool}: {error}");
        }
        Assert.Equal(0, images.Loads);
        Assert.Single(workspace.GetDocuments());
    }

    [Fact]
    public async Task McpToolCallsRefuseNetworkAndDevicePaths()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var workspace = new HeadlessWorkspace();
        workspace.CreateDocument("Paths over MCP");
        var images = new RecordingImages();
        using var uiContext = new McpUiContext();
        await using var server = await CadMcpServer.StartAsync(0, uiContext, workspace, images, cancellationToken: timeout.Token);
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new()
        {
            Endpoint = server.Endpoint,
            TransportMode = HttpTransportMode.StreamableHttp
        }), cancellationToken: timeout.Token);

        foreach (var path in new[] { @"\\localhost\d2cad-review-share\a.d2cad", @"\\?\C:\d2cad-review\a.d2cad", @"\\.\C:\d2cad-review\a.d2cad" })
            foreach (var (tool, arguments) in PathTools)
            {
                var values = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments(path)));
                var result = await client.CallToolAsync(tool, values, cancellationToken: timeout.Token);
                var text = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
                Assert.True(result.IsError, $"{tool} {path}: {text}");
                Assert.True(text.Contains("file_path must be a local path", StringComparison.Ordinal), $"{tool} {path}: {text}");
            }
        Assert.Equal(0, images.Loads);
        Assert.Single(workspace.GetDocuments());
    }

    [Fact]
    public void LocalDrivePathsStayAllowedAndAreNormalized()
    {
        Assert.Equal(@"C:\Drawings\plan.d2cad", CadToolPathPolicy.RequireLocalAbsolutePath(@"C:\Drawings\plan.d2cad", "file_path"));
        Assert.Equal(@"c:\plan.d2cad", CadToolPathPolicy.RequireLocalAbsolutePath("c:/Drawings/../plan.d2cad", "file_path"));
        Assert.Equal(@"Z:\console.d2cad", CadToolPathPolicy.RequireLocalAbsolutePath(@"Z:\console.d2cad", "file_path"));
        foreach (var relative in new[] { "plan.d2cad", @"C:plan.d2cad", @"\plan.d2cad" })
            Assert.Contains("must be an absolute path", Assert.Throws<ArgumentException>(() =>
                CadToolPathPolicy.RequireLocalAbsolutePath(relative, "file_path")).Message);
    }

    [Fact]
    public async Task GetFileRevisionLeavesTheUiThreadFreeWhileItHashes()
    {
        var folder = Directory.CreateTempSubdirectory("d2cad-revision-");
        try
        {
            var path = Path.Combine(folder.FullName, "large.bin");
            // A sparse-looking 256 MB file: hashing it takes far longer than the UI thread needs to run the probe.
            using (var stream = File.Create(path)) stream.SetLength(256L << 20);
            using var workspace = new HeadlessWorkspace();
            using var uiContext = new McpUiContext();
            var executor = new CadWorkspaceToolExecutor(workspace);
            var completed = 0;
            var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            uiContext.Post(async _ =>
            {
                try
                {
                    var text = await executor.ExecuteAsync(new(Guid.NewGuid().ToString(), "get_file_revision",
                        JsonSerializer.Serialize(new { file_path = path })), CancellationToken.None);
                    Volatile.Write(ref completed, 1);
                    result.SetResult(text);
                }
                catch (Exception exception) { result.SetException(exception); }
            }, null);
            var probe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            uiContext.Post(_ => probe.SetResult(Volatile.Read(ref completed) == 1), null);

            Assert.False(await probe.Task.WaitAsync(TimeSpan.FromSeconds(60)), "The UI thread was blocked until hashing finished.");
            using var json = JsonDocument.Parse(await result.Task.WaitAsync(TimeSpan.FromSeconds(60)));
            var revision = json.RootElement.GetProperty("result");
            Assert.Equal(256L << 20, revision.GetProperty("length").GetInt64());
            Assert.Equal(CadFileRevision.Capture(path).Hash, revision.GetProperty("sha256").GetString());
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task ToolFileRevisionsMatchTheStorageRevisionAndStopWhenCancelled()
    {
        var folder = Directory.CreateTempSubdirectory("d2cad-revision-");
        try
        {
            var path = Path.Combine(folder.FullName, "small.bin");
            var bytes = RandomNumberGenerator.GetBytes(200_000);
            File.WriteAllBytes(path, bytes);
            Assert.Equal(CadFileRevision.Capture(path), CadToolFileRevision.Capture(path, CancellationToken.None));
            Assert.Equal(CadFileRevision.Capture(path), await CadToolFileRevision.CaptureAsync(path, CancellationToken.None));
            var missing = Path.Combine(folder.FullName, "missing", "file.bin");
            Assert.Equal(CadFileRevision.Capture(missing), CadToolFileRevision.Capture(missing, CancellationToken.None));

            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            Assert.ThrowsAny<OperationCanceledException>(() => CadToolFileRevision.Capture(path, cancelled.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CadToolFileRevision.CaptureAsync(path, cancelled.Token));
            using var workspace = new HeadlessWorkspace();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new CadWorkspaceToolExecutor(workspace).ExecuteAsync(
                new(Guid.NewGuid().ToString(), "get_file_revision", JsonSerializer.Serialize(new { file_path = path })), cancelled.Token));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task InsertImageFromFileDecodesOffTheUiThreadAndEditsOnIt()
    {
        using var workspace = new HeadlessWorkspace();
        var document = workspace.CreateDocument("Image");
        var images = new RecordingImages();
        using var uiContext = new McpUiContext();
        var executor = new CadWorkspaceToolExecutor(workspace, images);
        var uiThread = new TaskCompletionSource<int>();
        uiContext.Post(_ => uiThread.SetResult(Environment.CurrentManagedThreadId), null);
        var result = new TaskCompletionSource<(string Text, int Thread)>(TaskCreationOptions.RunContinuationsAsynchronously);
        uiContext.Post(async _ =>
        {
            try
            {
                var text = await executor.ExecuteAsync(new(Guid.NewGuid().ToString(), "insert_image_from_file", JsonSerializer.Serialize(new
                {
                    file_path = Path.Combine(Path.GetTempPath(), "picture.png"),
                    bounds = new { min_x = 0, min_y = 0, max_x = 10, max_y = 10 }
                })), CancellationToken.None);
                result.SetResult((text, Environment.CurrentManagedThreadId));
            }
            catch (Exception exception) { result.SetException(exception); }
        }, null);

        var (text, resumedOn) = await result.Task.WaitAsync(TimeSpan.FromSeconds(30));
        using var json = JsonDocument.Parse(text);
        Assert.True(json.RootElement.GetProperty("success").GetBoolean(), text);
        Assert.Equal(1, images.Loads);
        Assert.NotEqual(await uiThread.Task, images.LoadThread);
        Assert.Equal(await uiThread.Task, resumedOn);
        Assert.Single(document.Session.CadEditor.Document.Entities.Values, entity => !entity.IsErased);
    }

    [Fact]
    public async Task LoopbackClientsOfThisProcessAreTheSameWindowsUser()
    {
        foreach (var address in Socket.OSSupportsIPv6 ? new[] { IPAddress.Loopback, IPAddress.IPv6Loopback } : new[] { IPAddress.Loopback })
        {
            using var listener = new TcpListener(address, 0);
            listener.Start();
            using var client = new TcpClient(address.AddressFamily);
            await client.ConnectAsync(address, ((IPEndPoint)listener.LocalEndpoint).Port);
            using var accepted = await listener.AcceptTcpClientAsync();

            var check = CadMcpLoopbackPeer.Verify(accepted.Client.RemoteEndPoint, accepted.Client.LocalEndPoint);

            Assert.True(check.Allowed, $"{address}: {check.Reason}");
            Assert.Equal(Environment.ProcessId, check.ProcessId);
        }
        Assert.False(CadMcpLoopbackPeer.Verify(null, null).Allowed);
        Assert.False(CadMcpLoopbackPeer.Verify(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 5000), new IPEndPoint(IPAddress.Loopback, 5277)).Allowed);
    }

    [Fact]
    public void PeerDecisionsRefuseOtherUsersAndAnyFailure()
    {
        byte[] user = [1, 5, 0, 0, 0, 0, 0, 5, 21, 0, 0, 0, 7];
        byte[] other = [1, 5, 0, 0, 0, 0, 0, 5, 21, 0, 0, 0, 8];
        Assert.True(CadMcpPeerCheck.Decide(42, user, [.. user], null).Allowed);
        Assert.False(CadMcpPeerCheck.Decide(42, other, user, null).Allowed);
        Assert.False(CadMcpPeerCheck.Decide(42, user, user[..^1], null).Allowed);
        Assert.False(CadMcpPeerCheck.Decide(42, user, user, "access denied").Allowed);
        Assert.False(CadMcpPeerCheck.Decide(42, [], user, null).Allowed);
        Assert.False(CadMcpPeerCheck.Decide(42, user, [], null).Allowed);
        Assert.False(CadMcpPeerCheck.Decide(null, [], [], "no process owns the client endpoint").Allowed);
        Assert.Equal(42, CadMcpPeerCheck.Decide(42, other, user, null).ProcessId);
    }

    [Fact]
    public void ClientsWhoseUserCannotBeReadAreAllowedOnlyFromThisInteractiveSession()
    {
        // An elevated client of the same user: its token cannot be opened, but it shares the session.
        Assert.True(CadMcpPeerCheck.DecideUnreadable(42, "access denied", 3, 3).Allowed);
        // Another Remote Desktop user, a service (session 0), or an unknown session is refused.
        Assert.False(CadMcpPeerCheck.DecideUnreadable(42, "access denied", 4, 3).Allowed);
        Assert.False(CadMcpPeerCheck.DecideUnreadable(42, "access denied", 0, 0).Allowed);
        Assert.False(CadMcpPeerCheck.DecideUnreadable(42, "access denied", null, 3).Allowed);
        Assert.False(CadMcpPeerCheck.DecideUnreadable(42, "access denied", 3, null).Allowed);
        Assert.Equal("access denied", CadMcpPeerCheck.DecideUnreadable(42, "access denied", 4, 3).Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("secret-token")]
    public async Task McpRefusesClientsOfAnotherWindowsUserWithOrWithoutAToken(string? token)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var workspace = new HeadlessWorkspace();
        using var uiContext = new McpUiContext();
        var log = new List<string>();
        await using var server = await CadMcpServer.StartAsync(0, uiContext, workspace,
            (_, _) => CadMcpPeerCheck.Decide(4242, [1, 2, 3], [1, 2, 4], null), message => { lock (log) log.Add(message); },
            accessToken: token, cancellationToken: timeout.Token);

        using var response = await PostInitializeAsync(server.Endpoint, token is null ? null : "Bearer " + token, timeout.Token);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        lock (log) Assert.Contains(log, line => line.Contains("4242", StringComparison.Ordinal) &&
            line.Contains("different Windows user", StringComparison.Ordinal));
        Assert.Empty(workspace.GetDocuments());
    }

    [Fact]
    public async Task McpChecksTheClientOncePerConnection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var workspace = new HeadlessWorkspace();
        using var uiContext = new McpUiContext();
        var checks = 0;
        await using var server = await CadMcpServer.StartAsync(0, uiContext, workspace, (remote, local) =>
        {
            Interlocked.Increment(ref checks);
            return CadMcpLoopbackPeer.Verify(remote, local);
        }, _ => { }, cancellationToken: timeout.Token);
        using var http = new HttpClient();
        for (var request = 0; request < 3; request++)
        {
            using var content = new StringContent(InitializeRequest, System.Text.Encoding.UTF8, "application/json");
            using var message = new HttpRequestMessage(HttpMethod.Post, server.Endpoint) { Content = content };
            message.Headers.Accept.ParseAdd("application/json");
            message.Headers.Accept.ParseAdd("text/event-stream");
            using var response = await http.SendAsync(message, timeout.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        Assert.Equal(1, Volatile.Read(ref checks));
    }

    [Theory]
    [InlineData("evil.example")]
    [InlineData("evil.example:5277")]
    [InlineData("127.0.0.1.evil.example")]
    [InlineData("localhost.evil.example")]
    public async Task McpRejectsForeignHostHeaders(string host)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var workspace = new HeadlessWorkspace();
        using var uiContext = new McpUiContext();
        await using var server = await CadMcpServer.StartAsync(0, uiContext, workspace, cancellationToken: timeout.Token);
        Assert.Equal("127.0.0.1", server.Endpoint.Host);
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, server.Endpoint)
        {
            Content = new StringContent(InitializeRequest, System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Host = host;

        using var response = await http.SendAsync(request, timeout.Token);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(workspace.GetDocuments());
    }

    private sealed class RecordingImages : IImageImportService
    {
        private int _loads;
        public int Loads => Volatile.Read(ref _loads);
        public int? LoadThread { get; private set; }

        public CadImageImportData LoadFromFile(string filePath)
        {
            LoadThread = Environment.CurrentManagedThreadId;
            Interlocked.Increment(ref _loads);
            return new(2, 2, 8, new byte[16], "image/bgra32", Path.GetFileName(filePath));
        }

        public CadImageImportData? LoadFromClipboard() => null;
        public string CreatePngDataUrl(CadImageImportData image) => "data:image/png;base64,";
    }
}
