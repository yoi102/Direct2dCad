using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Direct2dCad.Browser.E2E.Tests;

internal sealed class BrowserE2EFixture : IAsyncDisposable
{
    private static readonly Regex AppUrlRegex = new(@"App url:\s*(http://127\.0\.0\.1:\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private readonly string _tempRoot;
    private readonly ConcurrentQueue<string> _serverLogs = new();
    private readonly ConcurrentQueue<string> _browserLogs = new();
    private Process? _serverProcess;
    private Process? _browserHostProcess;
    private IPlaywright? _playwright;
    private IBrowser? _browser;

    public string ServerUrl { get; private set; } = string.Empty;
    public string BrowserUrl { get; private set; } = string.Empty;
    public IBrowser Browser => _browser ?? throw new InvalidOperationException("Browser has not been started.");

    public BrowserE2EFixture()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "d2dcad-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    private static string BuildConfiguration =>
#if DEBUG
        "Debug";
#else
        "Release";
#endif

    public async Task StartAsync()
    {
        var repoRoot = FindRepoRoot();
        var configuration = BuildConfiguration;
        var serverPort = AllocateFreePort();
        ServerUrl = $"http://127.0.0.1:{serverPort}";

        var serverBuiltDll = Path.Combine(repoRoot, "Direct2dCad.Server", "bin", configuration, "net11.0", "Direct2dCad.Server.dll");
        var serverNoBuild = File.Exists(serverBuiltDll) ? " --no-build" : string.Empty;

        _serverProcess = StartProcess(
            repoRoot,
            $"run --project \"Direct2dCad.Server/Direct2dCad.Server.csproj\" -c {configuration}{serverNoBuild} --no-launch-profile --urls {ServerUrl}",
            new Dictionary<string, string>
            {
                ["CadCloud__DatabaseProvider"] = "Sqlite",
                ["CadCloud__ConnectionString"] = $"Data Source={Path.Combine(_tempRoot, "e2e-cloud.db")}",
                ["CadCloud__BlobStorageRoot"] = Path.Combine(_tempRoot, "blobs"),
                ["CadCloud__JwtSigningKey"] = "Direct2dCad-Playwright-E2E-Test-Signing-Key-2026-32BytesMin!",
                ["CadCloud__AllowSelfRegistration"] = "true"
            },
            _serverLogs,
            onLine: null);

        var browserRuntimeConfig = Path.Combine(repoRoot, "Direct2dCad.Browser", "bin", configuration, "net11.0-browser", "Direct2dCad.Browser.runtimeconfig.json");
        var browserNoBuild = File.Exists(browserRuntimeConfig) ? " --no-build" : string.Empty;
        var browserUrlReady = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _browserHostProcess = StartProcess(
            repoRoot,
            $"run --project \"Direct2dCad.Browser/Direct2dCad.Browser.csproj\" -c {configuration}{browserNoBuild} --no-launch-profile",
            extraEnv: null,
            _browserLogs,
            onLine: line =>
            {
                var m = AppUrlRegex.Match(line);
                if (m.Success)
                    browserUrlReady.TrySetResult(m.Groups[1].Value.TrimEnd('/'));
            });
        _browserHostProcess.EnableRaisingEvents = true;
        _browserHostProcess.Exited += (_, _) =>
        {
            browserUrlReady.TrySetException(new InvalidOperationException(
                $"Direct2dCad.Browser exited unexpectedly with code {_browserHostProcess.ExitCode}.\n{string.Join('\n', _browserLogs.TakeLast(25))}"));
        };
        if (_browserHostProcess.HasExited)
        {
            throw new InvalidOperationException(
                $"Direct2dCad.Browser exited unexpectedly with code {_browserHostProcess.ExitCode}.\n{string.Join('\n', _browserLogs.TakeLast(25))}");
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        await WaitUntilHealthyAsync(http, $"{ServerUrl}/healthz", _serverProcess, "Direct2dCad.Server", _serverLogs);

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            BrowserUrl = await browserUrlReady.Task.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for Direct2dCad.Browser App url.\n{string.Join('\n', _browserLogs.TakeLast(25))}",
                ex);
        }
        await WaitUntilHealthyAsync(http, $"{BrowserUrl}/", _browserHostProcess, "Direct2dCad.Browser", _browserLogs);

        _playwright = await Playwright.CreateAsync();
        _browser = await LaunchChromiumAsync(_playwright);
    }

    private static async Task<IBrowser> LaunchChromiumAsync(IPlaywright playwright)
    {
        string?[] channels = ["chrome", "msedge", null];
        Exception? lastError = null;
        foreach (var channel in channels)
        {
            try
            {
                var options = new BrowserTypeLaunchOptions
                {
                    Headless = true,
                    Channel = channel,
                    Args =
                    [
                        "--window-size=1300,900",
                        "--force-device-scale-factor=1.5",
                        "--use-gl=angle",
                        "--use-angle=swiftshader-webgl",
                        "--enable-webgl",
                        "--enable-unsafe-swiftshader",
                        "--ignore-gpu-blocklist"
                    ]
                };
                return await playwright.Chromium.LaunchAsync(options);
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }
        throw new InvalidOperationException("Failed to launch Chromium/Chrome/Edge via Playwright.", lastError);
    }

    private static Process StartProcess(
        string repoRoot,
        string arguments,
        Dictionary<string, string>? extraEnv,
        ConcurrentQueue<string> logSink,
        Action<string>? onLine)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = arguments,
            WorkingDirectory = repoRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (extraEnv is not null)
        {
            foreach (var (key, value) in extraEnv)
                psi.Environment[key] = value;
        }
        var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start dotnet {arguments}.");
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            logSink.Enqueue(e.Data);
            onLine?.Invoke(e.Data);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            logSink.Enqueue("[ERR] " + e.Data);
            onLine?.Invoke(e.Data);
        };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        return proc;
    }

    private static async Task WaitUntilHealthyAsync(
        HttpClient http,
        string url,
        Process proc,
        string label,
        ConcurrentQueue<string> logs)
    {
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (DateTime.UtcNow < deadline)
        {
            if (proc.HasExited)
                throw new InvalidOperationException($"{label} exited unexpectedly with code {proc.ExitCode}.\n{string.Join('\n', logs.TakeLast(25))}");
            try
            {
                using var resp = await http.GetAsync(url);
                if (resp.IsSuccessStatusCode)
                    return;
            }
            catch
            {
                // Still starting up.
            }
            await Task.Delay(250);
        }
        throw new TimeoutException($"Timed out waiting for {label} at {url}.\n{string.Join('\n', logs.TakeLast(25))}");
    }

    private static int AllocateFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Direct2dCad.slnx")))
                return dir.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate Direct2dCad repository root.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_browser is not null)
            await _browser.DisposeAsync();
        _playwright?.Dispose();

        KillProcess(_browserHostProcess);
        KillProcess(_serverProcess);

        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static void KillProcess(Process? process)
    {
        if (process is null)
            return;
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Already exited.
        }
        process.Dispose();
    }
}
