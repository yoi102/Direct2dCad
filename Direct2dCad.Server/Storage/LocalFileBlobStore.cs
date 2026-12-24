using System.Security.Cryptography;
using Direct2dCad.Server.Configuration;
using Microsoft.Extensions.Options;

namespace Direct2dCad.Server.Storage;

public sealed class LocalFileBlobStore : ICadBlobStore
{
    private readonly string _blobsRoot;
    private readonly string _cacheRoot;

    public LocalFileBlobStore(IOptions<CloudServerOptions> options, IHostEnvironment environment)
    {
        var configured = options.Value.BlobStorageRoot;
        var root = Path.IsPathRooted(configured)
            ? configured
            : Path.GetFullPath(Path.Combine(environment.ContentRootPath, configured));
        _blobsRoot = Path.Combine(root, "sha256");
        _cacheRoot = Path.Combine(root, "cache");
        Directory.CreateDirectory(_blobsRoot);
        Directory.CreateDirectory(_cacheRoot);
    }

    public async Task<string> PutBlobAsync(byte[] content, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        var target = ResolveBlobPath(sha256);
        if (File.Exists(target))
            return sha256;

        await WriteAtomicallyAsync(target, content, ct);
        return sha256;
    }

    public async Task<byte[]?> TryReadBlobAsync(string sha256, CancellationToken ct = default)
    {
        if (!IsValidSha256(sha256))
            return null;
        var path = ResolveBlobPath(sha256.ToLowerInvariant());
        return File.Exists(path) ? await File.ReadAllBytesAsync(path, ct) : null;
    }

    public async Task PutCacheAsync(string cacheKey, byte[] content, CancellationToken ct = default)
    {
        var path = ResolveCachePath(cacheKey);
        if (File.Exists(path))
            return;
        await WriteAtomicallyAsync(path, content, ct);
    }

    public async Task<byte[]?> TryReadCacheAsync(string cacheKey, CancellationToken ct = default)
    {
        var path = ResolveCachePath(cacheKey);
        return File.Exists(path) ? await File.ReadAllBytesAsync(path, ct) : null;
    }

    private string ResolveBlobPath(string sha256)
    {
        var shard = sha256[..2];
        var folder = Path.Combine(_blobsRoot, shard);
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, sha256 + ".d2cad");
    }

    private string ResolveCachePath(string cacheKey)
    {
        var safe = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(cacheKey)));
        var shard = safe[..2];
        var folder = Path.Combine(_cacheRoot, shard);
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, safe + ".bin");
    }

    private static async Task WriteAtomicallyAsync(string target, byte[] content, CancellationToken ct)
    {
        var temp = target + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, content, ct);
            try
            {
                File.Move(temp, target, overwrite: false);
            }
            catch (IOException) when (File.Exists(target))
            {
                // Another concurrent writer committed the identical content-addressed blob.
            }
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch { /* Best-effort cleanup. */ }
            }
        }
    }

    private static bool IsValidSha256(string sha256) =>
        sha256.Length == 64 && sha256.All(Uri.IsHexDigit);
}
