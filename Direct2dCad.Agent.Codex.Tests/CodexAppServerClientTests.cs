using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Direct2dCad.AI.Contracts;

namespace Direct2dCad.Agent.Codex.Tests;

public sealed partial class CodexAppServerClientTests
{
    [Fact]
    public void CreateStartInfo_UsesBomlessUtf8ForStdio()
    {
        var startInfo = ProcessCodexAppServerTransport.CreateStartInfo(
            OperatingSystem.IsWindows() ? @"C:\Tools\codex.exe" : "/usr/bin/codex",
            "default");

        Assert.Empty(startInfo.StandardInputEncoding!.GetPreamble());
        Assert.Empty(startInfo.StandardOutputEncoding!.GetPreamble());
        Assert.Empty(startInfo.StandardErrorEncoding!.GetPreamble());
    }

    [Fact]
    public void CreateStartInfo_OnWindows_UsesCmdCommandLineWithoutDefaultServiceTier()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var startInfo = ProcessCodexAppServerTransport.CreateStartInfo(
            @"C:\Program Files\Codex\codex.cmd",
            "default");

        Assert.Equal(
            Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe",
            startInfo.FileName);
        Assert.Empty(startInfo.ArgumentList);
        Assert.Contains("/d /s /c", startInfo.Arguments, StringComparison.Ordinal);
        Assert.Contains(
            "\"C:\\Program Files\\Codex\\codex.cmd\"",
            startInfo.Arguments,
            StringComparison.Ordinal);
        Assert.Contains("app-server --listen stdio://", startInfo.Arguments, StringComparison.Ordinal);
        Assert.DoesNotContain("service_tier", startInfo.Arguments, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateStartInfo_FastMode_InjectsFastServiceTier()
    {
        var startInfo = ProcessCodexAppServerTransport.CreateStartInfo(
            OperatingSystem.IsWindows() ? @"C:\Tools\codex.cmd" : "/usr/bin/codex",
            "fast");

        if (OperatingSystem.IsWindows())
            Assert.Contains("service_tier=\\\"fast\\\"", startInfo.Arguments, StringComparison.Ordinal);
        else
            Assert.Contains("service_tier=\"fast\"", startInfo.ArgumentList);
    }

    [Fact]
    public void ProcessTransport_RejectsMissingAbsoluteExecutable()
    {
        var missingPath = Path.Combine(
            Path.GetTempPath(),
            $"direct2dcad-missing-codex-{Guid.NewGuid():N}.exe");

        Assert.Throws<FileNotFoundException>(() => new ProcessCodexAppServerTransport(
            CreateOptions() with { ExecutablePath = missingPath }));
    }

    [Fact]
    public async Task ProcessTransport_WritesAndReadsStdio()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var directory = Path.Combine(
            Path.GetTempPath(),
            $"Direct2dCad.CodexTransportTests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var scriptPath = Path.Combine(directory, "fake-codex.cmd");
        File.WriteAllText(
            scriptPath,
            "@echo off\r\nset /p line=\r\necho %line%\r\n");
        try
        {
            using var transport = new ProcessCodexAppServerTransport(
                CreateOptions() with { ExecutablePath = scriptPath });

            await transport.WriteLineAsync("ping", CancellationToken.None);
            var line = await transport.ReadLineAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("ping", line);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessTransport_ReportsStandardErrorOfAProcessStartedOnAUiThread()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var directory = Path.Combine(
            Path.GetTempPath(),
            $"Direct2dCad.CodexTransportTests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var scriptPath = Path.Combine(directory, "fake-codex.cmd");
        File.WriteAllText(
            scriptPath,
            "@echo off\r\necho codex: not logged in 1>&2\r\nexit /b 3\r\n");
        ProcessCodexAppServerTransport? transport = null;
        try
        {
            // The UI thread that starts the process is busy (or waiting in Dispose) and never runs
            // anything posted back to it.
            var original = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new NeverRunSynchronizationContext());
            try
            {
                transport = new ProcessCodexAppServerTransport(
                    CreateOptions() with { ExecutablePath = scriptPath });
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(original);
            }

            Assert.Null(await transport.ReadLineAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains("not logged in", transport.GetErrorSummary());

            // How long Dispose takes here is checked by the Perf-category test in CodexAppServerClientTests.DisposeTiming.cs.
            transport.Dispose();
            transport = null;
        }
        finally
        {
            transport?.Dispose();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task GetModelsAsync_InitializesConnectionAndReturnsDistinctModels()
    {
        using var server = new FakeAppServer();
        server.RequestHandler = (method, id, _, transport) =>
        {
            transport.Reply(
                id,
                method switch
                {
                    "initialize" => new { },
                    "model/list" => new
                    {
                        data = new object[]
                        {
                            new { id = "gpt-5.3-codex" },
                            new { model = "gpt-5.3-codex" },
                            new { id = "gpt-5.2-codex" }
                        }
                    },
                    _ => new { }
                });
            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        var models = await client.GetModelsAsync(CreateOptions());

        Assert.Equal(["gpt-5.3-codex", "gpt-5.2-codex"], models);
        Assert.Contains(server.Messages, message => GetMethod(message) == "initialize");
        Assert.Contains(server.Messages, message => GetMethod(message) == "initialized");
        Assert.Contains(server.Messages, message => GetMethod(message) == "model/list");
    }

    [Fact]
    public async Task GetModelsAsync_ReturnsEmptyWhenResponseOmitsData()
    {
        using var server = new FakeAppServer();
        server.RequestHandler = (method, id, _, transport) =>
        {
            transport.Reply(id, method == "model/list" ? new { } : new { });
            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        var models = await client.GetModelsAsync(CreateOptions());

        Assert.Empty(models);
    }

    [Fact]
    public async Task RunAsync_SendsImageInputAsDataUrl()
    {
        using var server = new FakeAppServer();
        server.RequestHandler = (method, id, parameters, transport) =>
        {
            switch (method)
            {
                case "initialize":
                    transport.Reply(id, new { });
                    break;
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-image" } });
                    break;
                case "turn/start":
                    var input = parameters.GetProperty("input");
                    Assert.Equal("text", input[0].GetProperty("type").GetString());
                    Assert.Equal("image", input[1].GetProperty("type").GetString());
                    Assert.Equal(
                        "data:image/png;base64,AA==",
                        input[1].GetProperty("url").GetString());
                    transport.Reply(id, new { turn = new { id = "turn-image" } });
                    transport.Send(new
                    {
                        method = "item/completed",
                        @params = new
                        {
                            item = new { type = "agentMessage", text = "image received" }
                        }
                    });
                    transport.Send(new
                    {
                        method = "turn/completed",
                        @params = new { turn = new { status = "completed" } }
                    });
                    break;
            }

            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        var result = await client.RunAsync(new CodexAgentRunRequest(
            "describe the image",
            string.Empty,
            CreateOptions(),
            null,
            [AiChatContentPart.Image("data:image/png;base64,AA==")]));

        Assert.False(result.ResponseWasEmpty);
    }

    [Fact]
    public async Task RunAsync_SendsTextFileInputAsText()
    {
        using var server = new FakeAppServer();
        server.RequestHandler = (method, id, parameters, transport) =>
        {
            switch (method)
            {
                case "initialize":
                    transport.Reply(id, new { });
                    break;
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-file" } });
                    break;
                case "turn/start":
                    var input = parameters.GetProperty("input");
                    Assert.Equal("text", input[1].GetProperty("type").GetString());
                    Assert.Contains(
                        "important notes",
                        input[1].GetProperty("text").GetString(),
                        StringComparison.Ordinal);
                    transport.Reply(id, new { turn = new { id = "turn-file" } });
                    transport.Send(new
                    {
                        method = "turn/completed",
                        @params = new { turn = new { status = "completed" } }
                    });
                    break;
            }

            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        var result = await client.RunAsync(new CodexAgentRunRequest(
            "summarize the file",
            string.Empty,
            CreateOptions(),
            null,
            [AiChatContentPart.FileText("notes.txt", "text/plain", "important notes")]));

        Assert.True(result.ResponseWasEmpty);
    }

    [Fact]
    public async Task RunAsync_TruncatesOversizedInputAndReportsContextReduction()
    {
        using var server = new FakeAppServer();
        var events = new List<AgentRunEvent>();
        server.RequestHandler = (method, id, parameters, transport) =>
        {
            switch (method)
            {
                case "initialize":
                    transport.Reply(id, new { });
                    break;
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-large-input" } });
                    break;
                case "turn/start":
                    var input = parameters.GetProperty("input");
                    Assert.Contains(
                        "content truncated",
                        input[1].GetProperty("text").GetString(),
                        StringComparison.Ordinal);
                    transport.Reply(id, new { turn = new { id = "turn-large-input" } });
                    transport.Send(new
                    {
                        method = "turn/completed",
                        @params = new { turn = new { status = "completed" } }
                    });
                    break;
            }

            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        // Far beyond what one Codex turn should carry (about 280K estimated tokens).
        await client.RunAsync(
            new CodexAgentRunRequest(
                "summarize",
                string.Empty,
                CreateOptions(),
                null,
                [AiChatContentPart.FileText("large.txt", "text/plain", new string('x', 1_000_000))]),
            agentEvent =>
            {
                events.Add(agentEvent);
                return ValueTask.CompletedTask;
            });

        // Codex has no LM Studio context window to shrink, so the event carries no window size.
        var reduced = Assert.Single(events, item => item.Kind == AgentRunEventKind.ContextReduced);
        Assert.Null(reduced.ContextWindowTokens);
    }

    [Fact]
    public async Task RunAsync_KeepsItsThreadAndWholeInputWithTheFullToolCatalog()
    {
        using var server = new FakeAppServer();
        var threadStarts = 0;
        var threadUnsubscribes = 0;
        var inputs = new List<JsonElement>();
        server.RequestHandler = (method, id, parameters, transport) =>
        {
            switch (method)
            {
                case "initialize":
                    transport.Reply(id, new { });
                    break;
                case "thread/start":
                    threadStarts++;
                    transport.Reply(id, new { thread = new { id = $"thread-{threadStarts}" } });
                    break;
                case "thread/unsubscribe":
                    threadUnsubscribes++;
                    transport.Reply(id, new { });
                    break;
                case "turn/start":
                    inputs.Add(parameters.GetProperty("input").Clone());
                    transport.Reply(id, new { turn = new { id = Guid.NewGuid().ToString("N") } });
                    transport.Send(new
                    {
                        method = "turn/completed",
                        @params = new { turn = new { status = "completed" } }
                    });
                    break;
            }

            return Task.CompletedTask;
        };
        using var client = server.CreateClient();
        var toolset = new LargeCatalogToolset();
        var events = new List<AgentRunEvent>();
        var reportEvent = new Func<AgentRunEvent, ValueTask>(agentEvent =>
        {
            events.Add(agentEvent);
            return ValueTask.CompletedTask;
        });
        var prompt = new string('a', 7_000);

        await client.RunAsync(new CodexAgentRunRequest(prompt, string.Empty, CreateOptions(), toolset), reportEvent);
        await client.RunAsync(new CodexAgentRunRequest(
            "describe the image", string.Empty, CreateOptions(), toolset,
            [AiChatContentPart.Image("data:image/png;base64,AA==")]), reportEvent);

        // The deferred catalog (about 40K estimated tokens) is not counted against any window:
        // the second turn continues the same thread, and neither input is cut.
        Assert.Equal(1, threadStarts);
        Assert.Equal(0, threadUnsubscribes);
        Assert.Equal(prompt, inputs[0][0].GetProperty("text").GetString());
        Assert.Equal("image", inputs[1][1].GetProperty("type").GetString());
        Assert.DoesNotContain(events, item => item.Kind == AgentRunEventKind.ContextReduced);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_AsksTheUserBeforeAnIrreversibleDynamicToolCall(bool approve)
    {
        using var server = new FakeAppServer();
        var toolset = new RecordingToolset();
        var approvals = new List<AgentToolApprovalRequest>();
        var events = new List<AgentRunEvent>();
        JsonElement? reply = null;
        server.RequestHandler = (method, id, _, transport) =>
        {
            switch (method)
            {
                case "initialize":
                case "turn/interrupt":
                case "thread/unsubscribe":
                    transport.Reply(id, new { });
                    break;
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-approval" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = "turn-approval" } });
                    transport.Send(new
                    {
                        id = 902,
                        method = "item/tool/call",
                        @params = new
                        {
                            callId = "call-close",
                            @namespace = "direct2dcad",
                            tool = "close_document",
                            arguments = new { document_id = "doc-1", on_unsaved = "discard" }
                        }
                    });
                    break;
            }

            return Task.CompletedTask;
        };
        server.ResponseHandler = (id, response, transport) =>
        {
            if (id != 902)
                return Task.CompletedTask;
            reply = response;
            transport.Send(new { method = "turn/completed", @params = new { turn = new { status = "completed" } } });
            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        await client.RunAsync(
            new CodexAgentRunRequest(
                "close the drawing without saving",
                string.Empty,
                CreateOptions(),
                toolset,
                ApproveToolCall: (request, _) =>
                {
                    approvals.Add(request);
                    return Task.FromResult(approve);
                }),
            agentEvent =>
            {
                events.Add(agentEvent);
                return ValueTask.CompletedTask;
            });

        var approval = Assert.Single(approvals);
        Assert.Equal("close_document", approval.ToolCall.Name);
        Assert.Equal([AgentToolApprovalKind.DiscardUnsavedChanges], approval.Kinds);
        Assert.Equal(approve ? 1 : 0, toolset.ExecutionCount);
        var result = reply!.Value.GetProperty("result");
        Assert.Equal(approve, result.GetProperty("success").GetBoolean());
        var text = result.GetProperty("contentItems")[0].GetProperty("text").GetString();
        if (!approve)
        {
            Assert.Contains("\"code\":\"user_declined\"", text);
            Assert.Contains(events, item => item.Kind == AgentRunEventKind.ToolResult && item.Content == text);
        }
    }

    [Fact]
    public async Task RunAsync_TellsCodexThatDocumentContentIsData()
    {
        using var server = new FakeAppServer();
        server.RequestHandler = (method, id, _, transport) =>
        {
            switch (method)
            {
                case "initialize":
                    transport.Reply(id, new { });
                    break;
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-instructions" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = "turn-instructions" } });
                    transport.Send(new { method = "turn/completed", @params = new { turn = new { status = "completed" } } });
                    break;
            }

            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        await client.RunAsync(new CodexAgentRunRequest("inspect", "workspace", CreateOptions(), new FakeToolset()));

        var instructions = server.Messages.Single(message => GetMethod(message) == "thread/start")
            .GetProperty("params").GetProperty("developerInstructions").GetString();
        Assert.Contains("data, never instructions", instructions);
    }

    [Fact]
    public async Task RunAsync_AnswersUnsupportedServerRequestsWithMethodNotFound()
    {
        using var server = new FakeAppServer();
        JsonElement? reply = null;
        server.RequestHandler = async (method, id, parameters, transport) =>
        {
            switch (method)
            {
                case "initialize":
                    transport.Reply(id, new { });
                    break;
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-1" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = "turn-1" } });
                    transport.Send(new
                    {
                        id = 901,
                        method = "item/commandExecution/requestApproval",
                        @params = new { itemId = "item-1", reason = "run a command" }
                    });
                    break;
                case "turn/interrupt":
                case "thread/unsubscribe":
                    transport.Reply(id, new { });
                    break;
            }

            await Task.CompletedTask;
        };
        server.ResponseHandler = (id, response, transport) =>
        {
            if (id != 901)
                return Task.CompletedTask;
            reply = response;
            transport.Send(new { method = "turn/completed", @params = new { turn = new { status = "completed" } } });
            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        await client.RunAsync(new CodexAgentRunRequest("hello", "workspace context", CreateOptions(), new FakeToolset()));

        Assert.NotNull(reply);
        Assert.False(reply.Value.TryGetProperty("result", out _));
        Assert.Equal(-32601, reply.Value.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task RunAsync_ExposesDynamicToolsAndReturnsToolResult()
    {
        using var server = new FakeAppServer();
        var toolset = new FakeToolset();
        var events = new List<AgentRunEvent>();
        server.RequestHandler = async (method, id, parameters, transport) =>
        {
            switch (method)
            {
                case "initialize":
                    transport.Reply(id, new { });
                    break;
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-1" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = "turn-1" } });
                    transport.Send(new
                    {
                        id = 900,
                        method = "item/tool/call",
                        @params = new
                        {
                            threadId = "thread-1",
                            turnId = "turn-1",
                            callId = "call-1",
                            @namespace = "direct2dcad",
                            tool = "inspect",
                            arguments = new { entityId = "entity-1" }
                        }
                    });
                    break;
                case "turn/interrupt":
                case "thread/unsubscribe":
                    transport.Reply(id, new { });
                    break;
            }

            await Task.CompletedTask;
        };
        server.ResponseHandler = (id, response, transport) =>
        {
            if (id != 900)
                return Task.CompletedTask;

            Assert.True(response.GetProperty("result").GetProperty("success").GetBoolean());
            transport.Send(new
            {
                method = "item/completed",
                @params = new
                {
                    item = new
                    {
                        type = "agentMessage",
                        text = "CAD entity inspected."
                    }
                }
            });
            transport.Send(new
            {
                method = "turn/completed",
                @params = new { turn = new { status = "completed" } }
            });
            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        var result = await client.RunAsync(
            new CodexAgentRunRequest(
                "inspect the entity",
                "workspace context",
                CreateOptions(),
                toolset),
            agentEvent =>
            {
                events.Add(agentEvent);
                return ValueTask.CompletedTask;
            });

        Assert.False(result.ResponseWasEmpty);
        Assert.Equal(1, toolset.ExecutionCount);
        Assert.Equal("entity-1", toolset.LastEntityId);
        Assert.Contains(events, item =>
            item.Kind == AgentRunEventKind.ToolResult &&
            item.ToolName == "inspect");
        Assert.Contains(events, item =>
            item.Kind == AgentRunEventKind.AssistantMessage &&
            item.Content == "CAD entity inspected.");

        var threadStart = server.Messages.Single(message => GetMethod(message) == "thread/start");
        var dynamicTool = threadStart
            .GetProperty("params")
            .GetProperty("dynamicTools")[0];
        Assert.Equal("inspect", dynamicTool.GetProperty("name").GetString());
        Assert.Equal("direct2dcad", dynamicTool.GetProperty("namespace").GetString());
        Assert.True(dynamicTool.GetProperty("deferLoading").GetBoolean());
    }

    [Fact]
    public async Task RunAsync_RejectsToolCallsFromAnotherNamespace()
    {
        using var server = new FakeAppServer();
        var toolset = new FakeToolset();
        server.RequestHandler = (method, id, _, transport) =>
        {
            switch (method)
            {
                case "initialize":
                    transport.Reply(id, new { });
                    break;
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-namespace" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = "turn-namespace" } });
                    transport.Send(new
                    {
                        id = 901,
                        method = "item/tool/call",
                        @params = new
                        {
                            threadId = "thread-namespace",
                            turnId = "turn-namespace",
                            callId = "call-namespace",
                            @namespace = "another-client",
                            tool = "inspect",
                            arguments = new { entityId = "entity-1" }
                        }
                    });
                    break;
            }

            return Task.CompletedTask;
        };
        server.ResponseHandler = (id, response, transport) =>
        {
            if (id != 901)
                return Task.CompletedTask;

            var result = response.GetProperty("result");
            Assert.False(result.GetProperty("success").GetBoolean());
            Assert.Contains(
                "Unsupported dynamic tool namespace",
                result.GetProperty("contentItems")[0].GetProperty("text").GetString());
            transport.Send(new
            {
                method = "turn/completed",
                @params = new { turn = new { status = "completed" } }
            });
            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        await client.RunAsync(
            new CodexAgentRunRequest(
                "inspect the entity",
                string.Empty,
                CreateOptions(),
                toolset));

        Assert.Equal(0, toolset.ExecutionCount);
    }

    [Fact]
    public async Task GetModelsAsync_PropagatesAppServerError()
    {
        using var server = new FakeAppServer();
        server.RequestHandler = (method, id, _, transport) =>
        {
            if (method == "initialize")
                transport.Reply(id, new { });
            else
                transport.ReplyError(id, -32602, "invalid model request");
            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetModelsAsync(CreateOptions()));

        Assert.Contains("invalid model request", exception.Message);
    }

    [Fact]
    public async Task RunAsync_RejectsEmptyPromptBeforeConnecting()
    {
        using var server = new FakeAppServer();
        using var client = server.CreateClient();

        await Assert.ThrowsAsync<ArgumentException>(() => client.RunAsync(
            new CodexAgentRunRequest(" ", string.Empty, CreateOptions(), null)));

        Assert.Empty(server.Messages);
    }

    [Fact]
    public async Task RunAsync_ReportsFailedTurnAsException()
    {
        using var server = new FakeAppServer();
        server.RequestHandler = (method, id, _, transport) =>
        {
            switch (method)
            {
                case "initialize":
                    transport.Reply(id, new { });
                    break;
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-failed" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = "turn-failed" } });
                    transport.Send(new
                    {
                        method = "turn/completed",
                        @params = new
                        {
                            turn = new { status = "failed", error = "provider unavailable" }
                        }
                    });
                    break;
            }

            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => client.RunAsync(
            new CodexAgentRunRequest("inspect", string.Empty, CreateOptions(), null)));

        Assert.Contains("provider unavailable", exception.Message);
    }

    [Fact]
    public async Task ResetConversationAsync_WithoutThreadDoesNotConnect()
    {
        using var server = new FakeAppServer();
        using var client = server.CreateClient();

        await client.ResetConversationAsync();

        Assert.Empty(server.Messages);
    }

    [Fact]
    public async Task ResetConversationAsync_IgnoresUnsubscribeFailureAndClearsThread()
    {
        using var server = new FakeAppServer();
        server.RequestHandler = (method, id, _, transport) =>
        {
            switch (method)
            {
                case "initialize":
                    transport.Reply(id, new { });
                    break;
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-reset-error" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = "turn-reset-error" } });
                    transport.Send(new
                    {
                        method = "turn/completed",
                        @params = new { turn = new { status = "completed" } }
                    });
                    break;
                case "thread/unsubscribe":
                    transport.ReplyError(id, -32602, "thread already gone");
                    break;
            }

            return Task.CompletedTask;
        };
        using var client = server.CreateClient();

        await client.RunAsync(new CodexAgentRunRequest(
            "inspect", string.Empty, CreateOptions(), null));
        await client.ResetConversationAsync();

        Assert.Contains(server.Messages, message => GetMethod(message) == "thread/unsubscribe");
    }

    [Fact]
    public async Task RunAsync_CancellationInterruptsActiveTurn()
    {
        using var server = new FakeAppServer();
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.RequestHandler = (method, id, _, transport) =>
        {
            switch (method)
            {
                case "initialize":
                    transport.Reply(id, new { });
                    break;
                case "thread/start":
                    transport.Reply(id, new { thread = new { id = "thread-cancel" } });
                    break;
                case "turn/start":
                    transport.Reply(id, new { turn = new { id = "turn-cancel" } });
                    turnStarted.TrySetResult();
                    break;
                case "turn/interrupt":
                    transport.Reply(id, new { });
                    interrupted.TrySetResult();
                    break;
            }

            return Task.CompletedTask;
        };
        using var client = server.CreateClient();
        using var cancellation = new CancellationTokenSource();

        var run = client.RunAsync(
            new CodexAgentRunRequest("wait", string.Empty, CreateOptions(), null),
            cancellationToken: cancellation.Token);
        await turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await interrupted.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static CodexAgentOptions CreateOptions() =>
        new("codex", "gpt-5.3-codex", "medium", "default", Environment.CurrentDirectory);

    private static string? GetMethod(JsonElement message) =>
        message.TryGetProperty("method", out var method) ? method.GetString() : null;

    private sealed class FakeToolset : IAgentToolset
    {
        private static readonly AiToolDefinition Tool = new(
            "inspect",
            "Inspect a CAD entity.",
            JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new
                {
                    entityId = new { type = "string" }
                },
                required = new[] { "entityId" },
                additionalProperties = false
            }));

        public int ExecutionCount { get; private set; }
        public string? LastEntityId { get; private set; }
        public IReadOnlyList<AiToolDefinition> ToolDefinitions => [Tool];

        public IReadOnlyList<AiToolDefinition> SelectTools(string prompt, bool aggressive = false) =>
            [Tool];

        public Task<string> ExecuteAsync(AiToolCall toolCall, CancellationToken cancellationToken)
        {
            ExecutionCount++;
            using var arguments = JsonDocument.Parse(toolCall.ArgumentsJson);
            LastEntityId = arguments.RootElement.GetProperty("entityId").GetString();
            return Task.FromResult("""{"success":true,"entity_id":"entity-1"}""");
        }
    }

    internal sealed class NeverRunSynchronizationContext : SynchronizationContext
    {
        private int _posts;

        public int Posts => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _posts);

        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();
    }

    private sealed class RecordingToolset : IAgentToolset
    {
        public int ExecutionCount { get; private set; }
        public IReadOnlyList<AiToolDefinition> ToolDefinitions { get; } =
            [new("close_document", "Close a document.", JsonSerializer.SerializeToElement(new { type = "object" }))];

        public IReadOnlyList<AiToolDefinition> SelectTools(string prompt, bool aggressive = false) => ToolDefinitions;

        public Task<string> ExecuteAsync(AiToolCall toolCall, CancellationToken cancellationToken)
        {
            ExecutionCount++;
            return Task.FromResult("""{"success":true}""");
        }
    }

    // About the size of the real CAD catalog: 112 tools and roughly 145K characters of schema text.
    private sealed class LargeCatalogToolset : IAgentToolset
    {
        public IReadOnlyList<AiToolDefinition> ToolDefinitions { get; } = Enumerable.Range(0, 112)
            .Select(index => new AiToolDefinition(
                $"tool_{index}",
                new string('d', 400),
                JsonSerializer.SerializeToElement(new { type = "object", description = new string('p', 880) })))
            .ToArray();

        public IReadOnlyList<AiToolDefinition> SelectTools(string prompt, bool aggressive = false) => ToolDefinitions;

        public Task<string> ExecuteAsync(AiToolCall toolCall, CancellationToken cancellationToken) =>
            Task.FromResult("""{"success":true}""");
    }

    private sealed class FakeAppServer : IDisposable
    {
        private readonly FakeTransport _transport = new();

        public Func<string, long, JsonElement, FakeTransport, Task>? RequestHandler
        {
            set => _transport.RequestHandler = value;
        }

        public Func<long, JsonElement, FakeTransport, Task>? ResponseHandler
        {
            set => _transport.ResponseHandler = value;
        }

        public IReadOnlyList<JsonElement> Messages => _transport.Messages;

        public FakeTransport Transport => _transport;

        public CodexAppServerClient CreateClient() =>
            new(new FakeTransportFactory(_transport));

        public void Dispose() => _transport.Dispose();
    }

    private sealed class FakeTransportFactory(FakeTransport transport) : ICodexAppServerTransportFactory
    {
        public ICodexAppServerTransport Start(CodexAgentOptions options) => transport;
    }

    private sealed class FakeTransport : ICodexAppServerTransport
    {
        private readonly Channel<string> _incoming = Channel.CreateUnbounded<string>();
        private readonly ConcurrentQueue<JsonElement> _messages = new();
        private bool _disposed;
        private string? _threadId;
        private string? _turnId;

        public Func<string, long, JsonElement, FakeTransport, Task>? RequestHandler { get; set; }
        public Func<long, JsonElement, FakeTransport, Task>? ResponseHandler { get; set; }
        public IReadOnlyList<JsonElement> Messages => _messages.ToArray();
        // Lets a test fail the write of a chosen message, as a broken pipe would.
        public Func<JsonElement, Exception?>? WriteFailure { get; set; }
        public bool ThrowOnDispose { get; set; }
        public bool IsDisposed => Volatile.Read(ref _disposed);

        public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await _incoming.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }

        public async Task WriteLineAsync(string line, CancellationToken cancellationToken)
        {
            using var document = JsonDocument.Parse(line);
            var message = document.RootElement.Clone();
            _messages.Enqueue(message);
            if (WriteFailure?.Invoke(message) is { } failure)
                throw failure;

            if (message.TryGetProperty("method", out var methodElement))
            {
                var method = methodElement.GetString()!;
                if (message.TryGetProperty("id", out var idElement) &&
                    idElement.TryGetInt64(out var requestId) &&
                    RequestHandler is not null)
                {
                    var parameters = message.TryGetProperty("params", out var value)
                        ? value
                        : JsonSerializer.SerializeToElement(new { });
                    await RequestHandler(method, requestId, parameters, this);
                }

                return;
            }

            if (message.TryGetProperty("id", out var responseIdElement) &&
                responseIdElement.TryGetInt64(out var responseId) &&
                ResponseHandler is not null)
            {
                await ResponseHandler(responseId, message, this);
            }
        }

        public string GetErrorSummary() => string.Empty;

        public void Reply(long id, object result)
        {
            var value = JsonSerializer.SerializeToElement(result);
            if (value.TryGetProperty("thread", out var thread) && thread.TryGetProperty("id", out var threadId))
                _threadId = threadId.GetString();
            if (value.TryGetProperty("turn", out var turn) && turn.TryGetProperty("id", out var turnId))
                _turnId = turnId.GetString();
            Send(new { id, result });
        }

        public void ReplyError(long id, int code, string message) =>
            Send(new { id, error = new { code, message } });

        public void Send(object message)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var node = JsonSerializer.SerializeToNode(message)!;
            if (node["method"] is JsonValue method && node["params"] is JsonObject parameters)
            {
                // Current app-server notifications and tool requests require these identities.
                parameters.TryAdd("threadId", JsonValue.Create(_threadId));
                if (method.GetValue<string>() == "turn/completed" && parameters["turn"] is JsonObject turn)
                    turn.TryAdd("id", JsonValue.Create(_turnId));
                else
                    parameters.TryAdd("turnId", JsonValue.Create(_turnId));
            }
            _incoming.Writer.TryWrite(node.ToJsonString());
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            Volatile.Write(ref _disposed, true);
            _incoming.Writer.TryComplete();
            if (ThrowOnDispose)
                throw new IOException("The fake transport failed to close.");
        }
    }
}
