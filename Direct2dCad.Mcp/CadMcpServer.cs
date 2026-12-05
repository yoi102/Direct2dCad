using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Application.Platform;
using Direct2dCad.Application.Tools;
using MessagePipe;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;

namespace Direct2dCad.Mcp;

/// <summary>Hosts the live desktop workspace over loopback MCP Streamable HTTP.</summary>
public sealed class CadMcpServer : IAsyncDisposable
{
    public const int DefaultPort = 5277;
    public const string AccessTokenEnvironmentVariable = "DIRECT2DCAD_MCP_TOKEN";

    private readonly ICadToolWorkspace _workspace;
    private readonly SynchronizationContext _uiContext;
    private readonly IImageImportService? _imageImportService;
    private readonly IAsyncPublisher<CadToolActivityMessage>? _activityPublisher;
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly WebApplication _application;
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _toolResponses = new();
    private readonly byte[]? _accessTokenHash;
    private Task _activeUiExecution = Task.CompletedTask;

    private CadMcpServer(
        int port,
        SynchronizationContext uiContext,
        ICadToolWorkspace workspace,
        IImageImportService? imageImportService,
        IAsyncPublisher<CadToolActivityMessage>? activityPublisher,
        string? accessToken,
        Func<EndPoint?, EndPoint?, CadMcpPeerCheck> verifyPeer,
        Action<string> log)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        _uiContext = uiContext ?? throw new ArgumentNullException(nameof(uiContext));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _imageImportService = imageImportService;
        _activityPublisher = activityPublisher;
        if (!string.IsNullOrEmpty(accessToken))
        {
            if (!CadMcpAccessToken.IsValid(accessToken))
                throw new ArgumentException("The MCP access token must be 1-512 visible ASCII characters without spaces.", nameof(accessToken));
            AccessToken = accessToken;
            _accessTokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(accessToken));
        }

        var tools = CadMcpToolCatalog.CreateTools();

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        CadMcpPeerCheck CheckPeer(EndPoint? remote, EndPoint? local)
        {
            var check = verifyPeer(remote, local);
            if (!check.Allowed)
                log($"Direct2dCad MCP refused the loopback client {remote} (process " +
                    $"{check.ProcessId?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}): {check.Reason}.");
            return check;
        }
        // Loopback is shared by every Windows session on the machine. The client of each connection is checked
        // once, when it is accepted, and every request on it is refused unless it runs as this Windows user.
        // Bind IPv6 loopback alongside IPv4 for fixed ports when available so localhost cannot be hijacked on ::1.
        var listensOnIpv6 = false;
        builder.WebHost.ConfigureKestrel(options =>
        {
            void ConfigureLoopback(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions listen) =>
                listen.Use(next => connection =>
                {
                    connection.Features.Set(new PeerFeature(CheckPeer(connection.RemoteEndPoint, connection.LocalEndPoint)));
                    return next(connection);
                });
            options.Listen(IPAddress.Loopback, port, ConfigureLoopback);
            if (port > 0 && System.Net.Sockets.Socket.OSSupportsIPv6)
            {
                options.Listen(IPAddress.IPv6Loopback, port, ConfigureLoopback);
                listensOnIpv6 = true;
            }
        });
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddMcpServer(options =>
        {
            options.ServerInfo = new() { Name = CadMcpToolCatalog.ServerName, Version = CadMcpToolCatalog.ServerVersion };
            options.ServerInstructions = CadMcpToolCatalog.ServerInstructions;
        })
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.StatefulForInitializeClients)
            .WithListToolsHandler((request, _) => ValueTask.FromResult(CadMcpToolCatalog.List(tools, request.Params)))
            .WithCallToolHandler(async (request, token) =>
            {
                var disconnect = request.Services!.GetRequiredService<IHttpContextAccessor>().HttpContext?.RequestAborted
                    ?? CancellationToken.None;
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, disconnect);
                return await CallToolAsync(request.Params!, cancellation.Token);
            });

        _application = builder.Build();
        _application.Use(async (context, next) =>
        {
            // This applies with or without an access token. A connection the listener did not check is checked here.
            var peer = context.Features.Get<PeerFeature>()?.Check ?? CheckPeer(
                context.Connection.RemoteIpAddress is { } remoteAddress ? new IPEndPoint(remoteAddress, context.Connection.RemotePort) : null,
                context.Connection.LocalIpAddress is { } localAddress ? new IPEndPoint(localAddress, context.Connection.LocalPort) : null);
            if (!peer.Allowed || (peer.RequiresAccessToken && _accessTokenHash is null))
            {
                if (peer.Allowed && peer.RequiresAccessToken)
                    log($"Direct2dCad MCP refused an unverified loopback client (process " +
                        $"{peer.ProcessId?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}): configure an MCP access token to allow elevated clients.");
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var host = context.Request.Host.Host;
            var origin = context.Request.Headers.Origin.ToString();
            var validHost = host == "127.0.0.1" ||
                (listensOnIpv6 && (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host is "::1" or "[::1]"));
            // /mcp serves no HTML pages, so any browser Origin header is rejected to block cross-origin loopback requests.
            var validOrigin = string.IsNullOrEmpty(origin);
            if (!validHost || !validOrigin)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (_accessTokenHash is not null && !HasValidBearerToken(context.Request.Headers.Authorization.ToString()))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Bearer realm=\"Direct2dCad MCP\"";
                return;
            }
            if (HttpMethods.IsPost(context.Request.Method) &&
                context.Request.Path.StartsWithSegments("/mcp", StringComparison.OrdinalIgnoreCase))
            {
                // Validate the raw body before the SDK converts arguments to a dictionary and loses duplicate keys.
                context.Request.EnableBuffering(bufferThreshold: 64 * 1024, bufferLimit: 32 * 1024 * 1024);
                try
                {
                    using var requestDocument = await JsonDocument.ParseAsync(context.Request.Body,
                        new JsonDocumentOptions { AllowDuplicateProperties = false }, context.RequestAborted);
                    if (requestDocument.RootElement.ValueKind == JsonValueKind.Object &&
                        requestDocument.RootElement.TryGetProperty("method", out var method) &&
                        method.ValueKind == JsonValueKind.String && method.GetString() == "tools/call")
                    {
                        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _toolResponses[context.TraceIdentifier] = completed;
                        void CompleteResponse()
                        {
                            _toolResponses.TryRemove(context.TraceIdentifier, out _);
                            completed.TrySetResult();
                        }
                        var aborted = context.RequestAborted.Register(CompleteResponse);
                        context.Response.OnCompleted(() =>
                        {
                            CompleteResponse();
                            aborted.Dispose();
                            return Task.CompletedTask;
                        });
                    }
                }
                catch (JsonException)
                {
                    context.Request.Body.Position = 0;
                    var (id, duplicate) = await DescribeRejectedRequestAsync(context.Request.Body, context.RequestAborted);
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(RejectedRequestResponse(id, duplicate), context.RequestAborted);
                    return;
                }
                context.Request.Body.Position = 0;
            }
            await next(context);
        });
        _application.MapMcp("/mcp");
    }

    /// <summary>
    /// For a body refused for duplicate property names, finds the request id and the first repeated
    /// property. A response with id null cannot be matched to its request by the client, and a message
    /// that does not name the property leaves the caller guessing which argument was sent twice. Both
    /// stay null when the body is not JSON at all.
    /// </summary>
    internal static async Task<(string? Id, string? Duplicate)> DescribeRejectedRequestAsync(Stream body, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(body,
                new JsonDocumentOptions { AllowDuplicateProperties = true }, cancellationToken).ConfigureAwait(false);
            var root = document.RootElement;
            var id = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("id", out var value) &&
                     value.ValueKind is JsonValueKind.Number or JsonValueKind.String
                ? value.GetRawText()
                : null;
            return (id, FindDuplicateProperty(root, "$"));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static string? FindDuplicateProperty(JsonElement value, string path)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
                if (!names.Add(property.Name)) return path + "." + property.Name;
            foreach (var property in value.EnumerateObject())
                if (FindDuplicateProperty(property.Value, path + "." + property.Name) is { } nested) return nested;
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
                if (FindDuplicateProperty(item, $"{path}[{index++}]") is { } nested) return nested;
        }
        return null;
    }

    internal static string RejectedRequestResponse(string? id, string? duplicate)
    {
        var message = duplicate is null
            ? "Request JSON must be valid and contain unique property names."
            : $"Request JSON must contain unique property names: {duplicate} appears more than once.";
        return "{\"jsonrpc\":\"2.0\",\"id\":" + (id ?? "null") + ",\"error\":{\"code\":-32700,\"message\":\"" +
               JsonEncodedText.Encode(message).ToString() + "\"}}";
    }

    public Uri Endpoint => new(new Uri(_application.Urls.First(url => new Uri(url).Host == "127.0.0.1")), "/mcp");

    /// <summary>The port the listener is bound to: the one requested, or the one the OS assigned for port 0.</summary>
    public int Port => Endpoint.Port;

    /// <summary>The bearer token clients must present, or null when the loopback checks alone apply.</summary>
    public string? AccessToken { get; }

    private bool HasValidBearerToken(string authorization)
    {
        const string scheme = "Bearer ";
        if (!authorization.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            return false;
        // Hashing first gives equal-length inputs, so the comparison time reveals neither content nor length.
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(authorization[scheme.Length..].Trim()));
        return CryptographicOperations.FixedTimeEquals(presented, _accessTokenHash);
    }

    internal async Task DrainToolResponsesAsync(CancellationToken cancellationToken)
    {
        var responses = _toolResponses.Values.Select(response => response.Task).ToArray();
        try
        {
            await Task.WhenAll(responses).WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A stalled client cannot indefinitely prevent a UI-requested stop or port change.
        }
    }

    /// <summary>Returns null when MCP was not requested. --mcp uses the default port.</summary>
    public static int? GetRequestedPort(IReadOnlyList<string> arguments)
    {
        int? port = null;
        for (var index = 0; index < arguments.Count; index++)
        {
            if (arguments[index] == "--mcp-token")
            {
                index++;
                continue;
            }
            if (arguments[index] == "--mcp")
                port ??= DefaultPort;
            if (arguments[index] != "--mcp-port")
                continue;
            if (++index >= arguments.Count ||
                !int.TryParse(arguments[index], NumberStyles.None, CultureInfo.InvariantCulture, out var requested) ||
                requested is < 1 or > 65535)
                throw new ArgumentException("--mcp-port requires a port between 1 and 65535.");
            port = requested;
        }
        return port;
    }

    /// <summary>
    /// Returns the token from --mcp-token, else from the DIRECT2DCAD_MCP_TOKEN environment variable,
    /// else null. The environment variable keeps the secret out of the visible process command line.
    /// </summary>
    public static string? GetRequestedAccessToken(
        IReadOnlyList<string> arguments,
        Func<string, string?>? readEnvironment = null)
    {
        string? token = null;
        for (var index = 0; index < arguments.Count; index++)
        {
            if (arguments[index] == "--mcp-port")
            {
                index++;
                continue;
            }
            if (arguments[index] != "--mcp-token")
                continue;
            if (++index >= arguments.Count ||
                !CadMcpAccessToken.IsValid(arguments[index]))
                throw new ArgumentException("--mcp-token requires 1-512 visible ASCII characters without spaces.");
            token = arguments[index];
        }
        if (token is not null)
            return token;
        var fromEnvironment = (readEnvironment ?? Environment.GetEnvironmentVariable)(AccessTokenEnvironmentVariable)?.Trim();
        return string.IsNullOrEmpty(fromEnvironment) ? null :
            CadMcpAccessToken.IsValid(fromEnvironment) ? fromEnvironment :
            throw new ArgumentException($"{AccessTokenEnvironmentVariable} must be 1-512 visible ASCII characters without spaces.");
    }

    public static Task<CadMcpServer> StartAsync(
        int port,
        SynchronizationContext uiContext,
        ICadToolWorkspace workspace,
        IImageImportService? imageImportService = null,
        IAsyncPublisher<CadToolActivityMessage>? activityPublisher = null,
        string? accessToken = null,
        CancellationToken cancellationToken = default) =>
        StartAsync(port, uiContext, workspace, CadMcpLoopbackPeer.Verify, message => Trace.TraceWarning(message),
            imageImportService, activityPublisher, accessToken, cancellationToken);

    /// <summary>Starts a listener with its own client check, so tests can simulate another Windows user.</summary>
    internal static async Task<CadMcpServer> StartAsync(
        int port,
        SynchronizationContext uiContext,
        ICadToolWorkspace workspace,
        Func<EndPoint?, EndPoint?, CadMcpPeerCheck> verifyPeer,
        Action<string> log,
        IImageImportService? imageImportService = null,
        IAsyncPublisher<CadToolActivityMessage>? activityPublisher = null,
        string? accessToken = null,
        CancellationToken cancellationToken = default)
    {
        var server = new CadMcpServer(port, uiContext, workspace, imageImportService, activityPublisher, accessToken, verifyPeer, log);
        try
        {
            await server._application.StartAsync(cancellationToken).ConfigureAwait(false);
            return server;
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<CallToolResult> CallToolAsync(CallToolRequestParams request, CancellationToken token)
    {
        CadMcpToolCatalog.ThrowIfUnknown(request.Name);
        try
        {
            return await CallToolCoreAsync(request, token).ConfigureAwait(false);
        }
        catch (ShutdownCancellationException exception) when (!token.IsCancellationRequested)
        {
            // Stopping the server cancels calls that are queued or still running on the UI thread. A cancelled
            // request gets no reply, so the client would wait for one until its own timeout; answer instead,
            // and never claim an already-dispatched tool did not commit.
            var text = exception.WasDispatched
                ? $"The Direct2dCad MCP server is stopping while {request.Name} was running; it may or may not have completed. Inspect the drawing before retrying."
                : $"The Direct2dCad MCP server is stopping; {request.Name} was not started.";
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = text }]
            };
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = $"The Direct2dCad MCP server is stopping; {request.Name} was not started." }]
            };
        }
    }

    internal Action<string>? OnToolCallQueued { get; set; }

    private async Task<CallToolResult> CallToolCoreAsync(CallToolRequestParams request, CancellationToken token)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        var semaphoreAcquired = false;
        var dispatchState = 0;
        var releaseOnUiCompletion = false;
        TaskCompletionSource? uiExecution = null;
        try
        {
            OnToolCallQueued?.Invoke(request.Name);
            await _commands.WaitAsync(linked.Token).ConfigureAwait(false);
            semaphoreAcquired = true;
            var arguments = new JsonObject();
            foreach (var argument in request.Arguments?.AsEnumerable() ?? [])
                arguments[argument.Key] = JsonNode.Parse(argument.Value.GetRawText());
            var call = new AiToolCall(Guid.NewGuid().ToString("N"), request.Name, arguments.ToJsonString());
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancellationToken = linked.Token;
            using var pendingCancellation = cancellationToken.Register(() =>
            {
                if (Interlocked.CompareExchange(ref dispatchState, 2, 0) == 0)
                    completion.TrySetCanceled(cancellationToken);
            });
            using var shutdownCancellation = _shutdown.Token.Register(() =>
            {
                var wasDispatched = Interlocked.CompareExchange(ref dispatchState, 2, 0) == 1;
                completion.TrySetException(new ShutdownCancellationException(wasDispatched));
            });
            uiExecution = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _activeUiExecution, uiExecution.Task);
            var activeUi = uiExecution;
            _uiContext.Post(async _ =>
            {
                if (Interlocked.CompareExchange(ref dispatchState, 1, 0) != 0)
                    return;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // A new executor resolves the current active document for this tool call.
                    var executor = new CadWorkspaceToolExecutor(_workspace, _imageImportService, _activityPublisher);
                    completion.TrySetResult(await executor.ExecuteAsync(call, cancellationToken));
                }
                catch (OperationCanceledException)
                {
                    if (_shutdown.IsCancellationRequested && !token.IsCancellationRequested)
                        completion.TrySetException(new ShutdownCancellationException(wasDispatched: true));
                    else
                        completion.TrySetCanceled(cancellationToken);
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
                finally
                {
                    linked.Dispose();
                    _commands.Release();
                    activeUi.TrySetResult();
                }
            }, null);
            releaseOnUiCompletion = true;

            var result = AiToolResultContent.Parse(await completion.Task.ConfigureAwait(false));
            using var document = JsonDocument.Parse(result.Text);
            var content = new List<ContentBlock> { new TextContentBlock { Text = result.Text } };
            foreach (var image in result.Images)
            {
                var dataUrl = image.DataUrl!;
                var separator = dataUrl.IndexOf(';');
                content.Add(new ImageContentBlock
                {
                    MimeType = dataUrl[5..separator],
                    Data = Encoding.UTF8.GetBytes(dataUrl[(dataUrl.IndexOf(',') + 1)..])
                });
            }
            return new CallToolResult
            {
                Content = content,
                StructuredContent = document.RootElement.Clone(),
                IsError = document.RootElement.TryGetProperty("success", out var success) &&
                          success.ValueKind == JsonValueKind.False
            };
        }
        finally
        {
            if (!releaseOnUiCompletion || Interlocked.CompareExchange(ref dispatchState, 2, 0) != 1 && Volatile.Read(ref dispatchState) != 1)
            {
                linked.Dispose();
                if (semaphoreAcquired)
                    _commands.Release();
                uiExecution?.TrySetResult();
            }
        }
    }

    private sealed class ShutdownCancellationException(bool wasDispatched) : OperationCanceledException
    {
        public bool WasDispatched { get; } = wasDispatched;
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await _application.StopAsync(timeout.Token).ConfigureAwait(false);
            var activeUi = Volatile.Read(ref _activeUiExecution);
            if (!activeUi.IsCompleted)
                await activeUi.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
        }
        finally
        {
            await _application.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The client check of one connection, made when Kestrel accepted it.</summary>
    private sealed record PeerFeature(CadMcpPeerCheck Check);
}
