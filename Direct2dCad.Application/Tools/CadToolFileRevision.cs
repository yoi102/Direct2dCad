using System.Buffers;
using System.Security.Cryptography;
using Direct2dCad.IO;

namespace Direct2dCad.Application.Tools;

/// <summary>
/// Captures a <see cref="CadFileRevision"/> for a tool. Tools run on the UI thread, and hashing reads the whole
/// file, so a large file or a slow drive would freeze the application. The capture runs on the thread pool,
/// stops reading when the call is cancelled, and the caller's await resumes on its own (UI) context.
/// </summary>
internal static class CadToolFileRevision
{
    private const int BufferSize = 1 << 16;

    /// <remarks>
    /// <see cref="Task.WaitAsync(CancellationToken)"/> returns on cancellation even while an open is blocked in
    /// the operating system; the abandoned read then ends at its next buffer.
    /// </remarks>
    public static Task<CadFileRevision> CaptureAsync(string path, CancellationToken cancellationToken)
    {
        var captureTask = Task.Run(() => Capture(path, cancellationToken), cancellationToken);
        _ = captureTask.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return captureTask.WaitAsync(cancellationToken);
    }

    /// <summary>The same revision as <see cref="CadFileRevision.Capture"/>, reading in buffers that check cancellation.</summary>
    public static CadFileRevision Capture(string path, CancellationToken cancellationToken)
    {
        path = Path.GetFullPath(path);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
            var length = stream.Length;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                int read;
                while ((read = stream.Read(buffer, 0, BufferSize)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, read);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            return new(path, true, length, Convert.ToHexString(hash.GetHashAndReset()));
        }
        catch (FileNotFoundException) { return new(path, false, 0, ""); }
        catch (DirectoryNotFoundException) { return new(path, false, 0, ""); }
    }
}
