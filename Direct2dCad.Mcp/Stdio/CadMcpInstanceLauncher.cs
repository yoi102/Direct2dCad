using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Direct2dCad.Mcp.Stdio;

/// <summary>Finds or starts the desktop instance that the stdio bridge forwards to.</summary>
internal interface ICadMcpInstanceLauncher
{
    /// <summary>True when a desktop window of this application is already open.</summary>
    bool IsInstanceRunning();

    /// <summary>Serializes launches across bridge processes, so two clients do not open two windows.</summary>
    Task<IDisposable> AcquireLaunchLockAsync(int port, CancellationToken cancellationToken);

    ICadLaunchedInstance Launch(int port, string? accessToken);
}

internal interface ICadLaunchedInstance : IDisposable
{
    int ProcessId { get; }
    bool HasExited { get; }
    int ExitCode { get; }
}

internal sealed partial class CadMcpInstanceLauncher(string executablePath, TimeSpan? launchLockTimeout = null) : ICadMcpInstanceLauncher
{
    /// <summary>
    /// How long a bridge waits for another one that is starting the app. The holder keeps the lock while it
    /// waits up to the launch timeout for the app to answer, so the wait allows that plus a margin.
    /// </summary>
    internal static readonly TimeSpan DefaultLaunchLockTimeout = CadMcpStdioOptions.DefaultLaunchTimeout + TimeSpan.FromSeconds(30);

    private static readonly SemaphoreSlim LocalLaunchLock = new(1, 1);
    private static readonly TimeSpan LockPollInterval = TimeSpan.FromMilliseconds(200);

    public string ExecutablePath { get; } = executablePath;

    public TimeSpan LaunchLockTimeout { get; } = launchLockTimeout ?? DefaultLaunchLockTimeout;

    public bool IsInstanceRunning()
    {
        var current = Environment.ProcessId;
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExecutablePath));
        try
        {
            // Other stdio bridges run the same executable without a window; only a desktop instance counts.
            return processes.Any(process =>
            {
                try
                {
                    return process.Id != current && !process.HasExited &&
                           (!OperatingSystem.IsWindows() || process.MainWindowHandle != 0);
                }
                catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
                {
                    return false;
                }
            });
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    public async Task<IDisposable> AcquireLaunchLockAsync(int port, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
            return await AcquireNamedLockAsync(LaunchLockName(port), LaunchLockTimeout, cancellationToken).ConfigureAwait(false);

        if (!await LocalLaunchLock.WaitAsync(LaunchLockTimeout, cancellationToken).ConfigureAwait(false))
            throw LockTimeout(LaunchLockTimeout);
        return new Releaser(() => LocalLaunchLock.Release());
    }

    internal static string LaunchLockName(int port) => $@"Local\Direct2dCad.Mcp.Launch.{port}";

    /// <summary>
    /// Takes a named mutex shared by every bridge for the port. Windows passes a mutex whose owner ended
    /// without releasing it (a bridge that was killed while launching) to the next waiter as abandoned, so
    /// one dead bridge cannot block the others; a semaphore would stay taken for ever. The wait is still
    /// bounded in case the holder hangs. A mutex can only be released by the thread that owns it, and an
    /// await may resume on any thread, so a dedicated thread takes, holds and releases it.
    /// </summary>
    internal static Task<IDisposable> AcquireNamedLockAsync(string name, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var acquired = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var owned = false;
            try
            {
                using var mutex = new Mutex(false, name);
                var deadline = DateTime.UtcNow + timeout;
                while (!owned)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        acquired.TrySetCanceled(cancellationToken);
                        return;
                    }
                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                    {
                        acquired.TrySetException(LockTimeout(timeout));
                        return;
                    }
                    try
                    {
                        owned = mutex.WaitOne(remaining < LockPollInterval ? remaining : LockPollInterval);
                    }
                    catch (AbandonedMutexException)
                    {
                        // The previous holder ended without releasing; the wait succeeded and the lock is ours.
                        owned = true;
                    }
                }
                acquired.TrySetResult(new Releaser(() => released.TrySetResult()));
                released.Task.Wait();
                mutex.ReleaseMutex();
            }
            catch (Exception exception)
            {
                acquired.TrySetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "Direct2dCad MCP launch lock"
        };
        thread.Start();
        return acquired.Task;
    }

    private static TimeoutException LockTimeout(TimeSpan timeout) => new(
        $"Another Direct2dCad MCP bridge has been starting the app for more than {timeout.TotalSeconds:0} s. " +
        "Try again once it has finished, or end the bridge process that is stuck.");

    public ICadLaunchedInstance Launch(int port, string? accessToken)
    {
        // The token travels in the child process environment block, never on the visible command line
        // and without mutating the bridge's global process environment.
        var arguments = $"--mcp-port {port}";
        return OperatingSystem.IsWindows() ? LaunchDetached(arguments, accessToken) : LaunchPortable(arguments, accessToken);
    }

    private ICadLaunchedInstance LaunchPortable(string arguments, string? accessToken)
    {
        var start = new ProcessStartInfo(ExecutablePath, arguments)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(ExecutablePath) ?? Environment.CurrentDirectory,
            // Redirecting keeps the child off the bridge's protocol pipes.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (accessToken is not null)
            start.Environment[CadMcpServer.AccessTokenEnvironmentVariable] = accessToken;
        var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {ExecutablePath}.");
        process.StandardInput.Close();
        process.OutputDataReceived += static (_, _) => { };
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return new LaunchedProcess(process);
    }

    /// <summary>
    /// Starts the desktop app outside the client's job object. MCP clients built on Node/libuv put
    /// their children in a kill-on-close job; without breaking away, quitting the client would also
    /// close the drawing the user is working in. No handles are inherited, so the app never holds
    /// the bridge's stdio pipes open.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private unsafe ICadLaunchedInstance LaunchDetached(string arguments, string? accessToken)
    {
        const uint CreateNewProcessGroup = 0x00000200;
        const uint CreateUnicodeEnvironment = 0x00000400;
        const uint CreateBreakawayFromJob = 0x01000000;
        const uint CreateDefaultErrorMode = 0x04000000;
        const int ErrorAccessDenied = 5;

        var commandLine = $"\"{ExecutablePath}\" {arguments}\0".ToCharArray();
        var environmentBlock = accessToken is null ? null : BuildWindowsEnvironmentBlock(accessToken);
        var startup = new StartupInfo { Size = sizeof(StartupInfo) };
        var flags = CreateNewProcessGroup | CreateUnicodeEnvironment | CreateDefaultErrorMode;
        ProcessInformation information;
        fixed (char* line = commandLine)
        fixed (char* environment = environmentBlock)
        {
            var environmentPointer = environment is null ? (nint)0 : (nint)environment;
            var started = CreateProcess(ExecutablePath, line, 0, 0, false, flags | CreateBreakawayFromJob, environmentPointer,
                Path.GetDirectoryName(ExecutablePath), startup, out information);
            // A job that forbids breakaway refuses the flag; the app then shares the client's lifetime.
            if (!started && Marshal.GetLastPInvokeError() == ErrorAccessDenied)
                started = CreateProcess(ExecutablePath, line, 0, 0, false, flags, environmentPointer,
                    Path.GetDirectoryName(ExecutablePath), startup, out information);
            if (!started)
            {
                var error = Marshal.GetLastPInvokeError();
                // Keep the system's reason (for example "The system cannot find the file specified").
                throw new Win32Exception(error, $"Could not start {ExecutablePath}: {new Win32Exception(error).Message}");
            }
        }
        CloseHandle(information.Thread);
        // The creation handle stays open as long as the wrapper: it keeps the id from being reused, and it
        // is where the exit code comes from, because Process cannot report the exit code of a process it
        // did not start ("Process was not started by this object").
        var processHandle = new Microsoft.Win32.SafeHandles.SafeProcessHandle(information.Process, ownsHandle: true);
        try
        {
            return AttachToStartedProcess(information.ProcessId,
                () => GetExitCodeProcess(processHandle.DangerousGetHandle(), out var exitCode) ? unchecked((int)exitCode) : -1,
                processHandle);
        }
        catch
        {
            processHandle.Dispose();
            throw;
        }
    }

    private static char[] BuildWindowsEnvironmentBlock(string accessToken)
    {
        var entries = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value)
                entries[key] = value;
        }
        entries[CadMcpServer.AccessTokenEnvironmentVariable] = accessToken;

        var builder = new System.Text.StringBuilder();
        foreach (var pair in entries)
        {
            builder.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        }
        builder.Append('\0');
        var result = new char[builder.Length];
        builder.CopyTo(0, result, 0, builder.Length);
        return result;
    }

    /// <summary>
    /// Wraps a process the bridge just started. One that already exited is no longer listed, so Process
    /// cannot open it by id; it is reported as exited with the code read from its creation handle, and the
    /// caller explains the failed startup instead of failing with "process is not running".
    /// </summary>
    internal static ICadLaunchedInstance AttachToStartedProcess(int processId, Func<int> readExitCode, IDisposable? creationHandle = null)
    {
        try
        {
            return new LaunchedProcess(Process.GetProcessById(processId), readExitCode, creationHandle);
        }
        catch (ArgumentException)
        {
            try
            {
                return new ExitedProcess(processId, readExitCode());
            }
            finally
            {
                creationHandle?.Dispose();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved;
        public nint Desktop;
        public nint Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2Size;
        public nint Reserved2;
        public nint StandardInput;
        public nint StandardOutput;
        public nint StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process;
        public nint Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateProcess(
        string applicationName,
        char* commandLine,
        nint processAttributes,
        nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        nint environment,
        string? currentDirectory,
        in StartupInfo startupInfo,
        out ProcessInformation processInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(nint process, out uint exitCode);

    private sealed class LaunchedProcess(Process process, Func<int>? readExitCode = null, IDisposable? creationHandle = null)
        : ICadLaunchedInstance
    {
        public int ProcessId => process.Id;
        public bool HasExited => process.HasExited;
        // A process found by id has no exit code in Process; read it from the creation handle instead.
        public int ExitCode => readExitCode?.Invoke() ?? process.ExitCode;

        public void Dispose()
        {
            process.Dispose();
            creationHandle?.Dispose();
        }
    }

    private sealed class ExitedProcess(int processId, int exitCode) : ICadLaunchedInstance
    {
        public int ProcessId => processId;
        public bool HasExited => true;
        public int ExitCode => exitCode;
        public void Dispose() { }
    }

    private sealed class Releaser(Action release) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                release();
        }
    }
}
