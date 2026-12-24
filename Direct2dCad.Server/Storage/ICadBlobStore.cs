namespace Direct2dCad.Server.Storage;

/// <summary>
/// Content-addressed blob storage seam for immutable CAD revisions and rendered thumbnail caches.
/// Built-in implementation uses sharded local storage; swap for S3/R2/Azure Blob in multi-region SaaS.
/// </summary>
public interface ICadBlobStore
{
    Task<string> PutBlobAsync(byte[] content, CancellationToken ct = default);
    Task<byte[]?> TryReadBlobAsync(string sha256, CancellationToken ct = default);
    Task PutCacheAsync(string cacheKey, byte[] content, CancellationToken ct = default);
    Task<byte[]?> TryReadCacheAsync(string cacheKey, CancellationToken ct = default);
}
