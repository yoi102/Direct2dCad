using Direct2dCad.Db.Cad;

namespace Direct2dCad.IO;

public interface ICadDocumentWriter
{
    Task SaveAsync(CadDocument document, string filePath, CadSnapshotCaptureOptions capture,
        CancellationToken cancellationToken = default);
}

/// <summary>Callbacks run on the document owner thread, never on the serializer worker.</summary>
public sealed record CadSnapshotCaptureOptions(
    Func<bool> IsCurrent,
    Func<CancellationToken, ValueTask> YieldAsync)
{
    public TimeSpan MaximumSliceDuration { get; init; } = TimeSpan.FromMilliseconds(4);
    public CadFileRevision? ExpectedDestination { get; init; }
    public bool AllowCompatibilityCopy { get; init; }
    public bool UpdateOrigin { get; init; } = true;
    /// <summary>The name the file stores instead of the document's own, so a save that renames the drawing can
    /// rename it in memory only once the file is written. The file records it as chosen by the program.</summary>
    public string? DocumentName { get; init; }
}

public sealed class CadSnapshotChangedException() : InvalidOperationException(
    "The document changed while preparing its save snapshot. Please retry saving.");
