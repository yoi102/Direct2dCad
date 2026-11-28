using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Direct2dCad.Mcp;

namespace Direct2dCad.Application.Tests.ToolFuzzing;

/// <summary>
/// Shares one seeded workspace and one loopback MCP server between the fuzz tests of a class. The
/// tests of one class run one after another, and each resets the workspace before it starts.
/// </summary>
/// <summary>
/// The fuzz classes start and stop loopback MCP listeners and keep the CPU busy. Run in parallel with the
/// MCP lifecycle tests, a freed port could be taken by a fuzz listener before a test rebinds it, so this
/// collection runs on its own.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ToolFuzzCollection
{
    public const string Name = "Tool fuzzing";
}

public sealed class ToolFuzzFixture : IAsyncLifetime
{
    private readonly FuzzUiContext _uiContext = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private CadMcpServer? _server;
    private int _requestId;

    internal FuzzWorkspace Workspace { get; private set; } = null!;

    /// <summary>D2CAD_TOOL_FUZZ=long multiplies the cases per tool and adds more seeds.</summary>
    internal static bool LongRun => string.Equals(Environment.GetEnvironmentVariable("D2CAD_TOOL_FUZZ"), "long", StringComparison.OrdinalIgnoreCase);

    internal static int RunSeed => int.TryParse(Environment.GetEnvironmentVariable("D2CAD_TOOL_FUZZ_SEED"), NumberStyles.Integer,
        CultureInfo.InvariantCulture, out var seed) ? seed : 20261122;

    internal static bool UseMcp => Environment.GetEnvironmentVariable("D2CAD_TOOL_FUZZ_MCP") != "0";

    public async ValueTask InitializeAsync()
    {
        Workspace = new FuzzWorkspace(FuzzSeed.Shared);
        if (!UseMcp) return;
        _server = await CadMcpServer.StartAsync(0, _uiContext, Workspace, imageImportService: Workspace);
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        _http.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
        _http.DefaultRequestHeaders.Add("MCP-Protocol-Version", "2025-11-25");
        // The listener keeps sessions for clients that initialize, so the fuzzer does the same handshake.
        using var initialize = new StringContent("""
            {"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"tool-fuzz","version":"1.0"}}}
            """, Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(_server.Endpoint, initialize);
        response.EnsureSuccessStatusCode();
        _http.DefaultRequestHeaders.Add("Mcp-Session-Id", response.Headers.GetValues("Mcp-Session-Id").Single());
        using var initialized = new StringContent("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", Encoding.UTF8, "application/json");
        (await _http.PostAsync(_server.Endpoint, initialized)).Dispose();
    }

    internal Func<string, string, Task<McpOutcome>>? Mcp => _server is null ? null : CallToolAsync;

    /// <summary>Sends tools/call as raw JSON-RPC, so the arguments reach the server exactly as generated.</summary>
    private async Task<McpOutcome> CallToolAsync(string tool, string arguments)
    {
        var id = Interlocked.Increment(ref _requestId);
        var body = "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"tools/call\",\"params\":{\"name\":" +
            JsonSerializer.Serialize(tool) + ",\"arguments\":" + arguments + "}}";
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(_server!.Endpoint, content);
        var text = await response.Content.ReadAsStringAsync();
        var json = text.TrimStart().StartsWith('{') ? text : string.Join("", text.Split('\n')
            .Where(line => line.StartsWith("data:", StringComparison.Ordinal)).Select(line => line[5..].Trim()));
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("result", out var result))
                return new(result.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True, json);
            var root = document.RootElement;
            var answers = root.TryGetProperty("id", out var answered) && answered.ValueKind == JsonValueKind.Number &&
                answered.TryGetInt32(out var answeredId) && answeredId == id;
            var message = root.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var messageText) ? messageText.GetString() : null;
            return new(null, json, answers, message);
        }
        catch (JsonException)
        {
            return new(null, $"{(int)response.StatusCode}: {text}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
        _http.Dispose();
        Workspace.Dispose();
        _uiContext.Dispose();
    }

    /// <summary>A single-threaded UI context, as the desktop hosts give the MCP server.</summary>
    private sealed class FuzzUiContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        private readonly Thread _thread;

        public FuzzUiContext()
        {
            _thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach (var (callback, state) in _queue.GetConsumingEnumerable()) callback(state);
            }) { IsBackground = true, Name = "Tool fuzz UI" };
            _thread.Start();
        }

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join();
            _queue.Dispose();
        }
    }
}
