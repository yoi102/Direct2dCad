using System.Diagnostics;
using System.Text;

namespace Direct2dCad.Agent.Codex;

internal interface ICodexAppServerTransport : IDisposable
{
    Task<string?> ReadLineAsync(CancellationToken cancellationToken);
    Task WriteLineAsync(string line, CancellationToken cancellationToken);
    string GetErrorSummary();
}

internal interface ICodexAppServerTransportFactory
{
    ICodexAppServerTransport Start(CodexAgentOptions options);
}

internal sealed class CodexAppServerTransportFactory : ICodexAppServerTransportFactory
{
    public ICodexAppServerTransport Start(CodexAgentOptions options) =>
        new ProcessCodexAppServerTransport(options);
}

internal sealed class ProcessCodexAppServerTransport : ICodexAppServerTransport
{
    private const int MaximumErrorLines = 20;
    private static readonly TimeSpan ErrorDrainTimeout = TimeSpan.FromSeconds(1);

    private readonly Process _process;
    private readonly Task _errorPump;
    private readonly Queue<string> _errorLines = [];
    private readonly object _errorGate = new();

    public ProcessCodexAppServerTransport(CodexAgentOptions options)
    {
        var executable = ResolveExecutable(options.ExecutablePath);
        var startInfo = CreateStartInfo(executable, NormalizeServiceTier(options.ServiceTier));
        _process = Process.Start(startInfo) ??
                   throw new InvalidOperationException("Unable to start the Codex app-server process.");
        _errorPump = PumpErrorsAsync(_process.StandardError);
    }

    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        var line = await _process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        if (line is null)
        {
            // stdout closed, usually because the process exited. Let stderr drain first, so the
            // failure reported next includes what the process printed before it went away.
            await WaitForErrorOutputAsync(cancellationToken).ConfigureAwait(false);
        }
        return line;
    }

    public async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        try
        {
            await _process.StandardInput.WriteLineAsync(
                line.AsMemory(),
                cancellationToken).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException exception)
        {
            if (_process.HasExited)
                await WaitForErrorOutputAsync(cancellationToken).ConfigureAwait(false);

            var details = GetErrorSummary();
            var exitCode = _process.HasExited ? _process.ExitCode.ToString() : "running";
            throw new InvalidOperationException(
                $"Unable to write to Codex app-server (exit code: {exitCode}). " +
                details,
                exception);
        }
    }

    public string GetErrorSummary()
    {
        lock (_errorGate)
            return string.Join(Environment.NewLine, _errorLines);
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
        }
        try
        {
            _process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
        {
        }
        finally
        {
            _process.Dispose();
        }
    }

    private async Task WaitForErrorOutputAsync(CancellationToken cancellationToken)
    {
        try { await _errorPump.WaitAsync(ErrorDrainTimeout, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { /* Report whatever has been read so far. */ }
    }

    private async Task PumpErrorsAsync(StreamReader reader)
    {
        try
        {
            // Runs off the thread that started the process: Dispose waits for this pump, and a UI
            // thread blocked in Dispose could never run a continuation queued back to it.
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                lock (_errorGate)
                {
                    _errorLines.Enqueue(line);
                    while (_errorLines.Count > MaximumErrorLines)
                        _errorLines.Dequeue();
                }
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (IOException)
        {
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string executable, string serviceTier)
    {
        var utf8WithoutBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var useFastServiceTier = string.Equals(serviceTier, "fast", StringComparison.Ordinal);
        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = utf8WithoutBom,
            StandardOutputEncoding = utf8WithoutBom,
            StandardErrorEncoding = utf8WithoutBom
        };

        var extension = Path.GetExtension(executable);
        if (OperatingSystem.IsWindows() &&
            (string.Equals(extension, ".cmd", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(extension, ".bat", StringComparison.OrdinalIgnoreCase)))
        {
            if (executable.Any(static c => c is '%' or '"' or '\r' or '\n' || char.IsControl(c)))
                throw new ArgumentException($"Codex batch executable path contains unsupported characters: {executable}", nameof(executable));
            var systemDirectory = Environment.SystemDirectory;
            startInfo.FileName = string.IsNullOrWhiteSpace(systemDirectory)
                ? "cmd.exe"
                : Path.Combine(systemDirectory, "cmd.exe");
            // cmd.exe does not understand the backslash-escaped quotes produced when a whole
            // batch command is placed in ArgumentList. Build its /s /c command line directly.
            var serviceTierArgument = useFastServiceTier
                ? " -c service_tier=\\\"fast\\\""
                : string.Empty;
            startInfo.Arguments =
                $"/d /s /c \"\"{executable}\"{serviceTierArgument} " +
                "app-server --listen stdio://\"";
            return startInfo;
        }

        startInfo.FileName = executable;
        if (useFastServiceTier)
        {
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("service_tier=\"fast\"");
        }

        startInfo.ArgumentList.Add("app-server");
        startInfo.ArgumentList.Add("--listen");
        startInfo.ArgumentList.Add("stdio://");
        return startInfo;
    }

    private static string ResolveExecutable(string configuredPath)
    {
        var value = string.IsNullOrWhiteSpace(configuredPath) ? "codex" : configuredPath.Trim().Trim('"');
        if (Path.IsPathFullyQualified(value) ||
            value.Contains(Path.DirectorySeparatorChar) ||
            value.Contains(Path.AltDirectorySeparatorChar))
        {
            var fullPath = Path.GetFullPath(value);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Codex executable was not found: {value}", fullPath);
            return fullPath;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var extensions = OperatingSystem.IsWindows()
            ? new[] { ".exe", ".cmd", ".bat", string.Empty }
            : new[] { string.Empty };
        foreach (var rawDirectory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = rawDirectory.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(directory))
                continue;
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory, value + extension);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
        }

        throw new FileNotFoundException(
            $"Codex executable '{value}' was not found. Install Codex CLI or set its executable path.");
    }

    private static string NormalizeServiceTier(string value) =>
        string.Equals(value, "fast", StringComparison.OrdinalIgnoreCase) ? "fast" : "default";
}
