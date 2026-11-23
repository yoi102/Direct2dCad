namespace Direct2dCad.Application.Platform;

public enum CadMcpState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Failed
}

public static class CadMcpAccessToken
{
    public const int MaximumLength = 512;

    /// <summary>A token travels in an HTTP header, so it must be visible ASCII without spaces.</summary>
    public static bool IsValid(string? token) =>
        !string.IsNullOrEmpty(token) && token.Length <= MaximumLength &&
        token.All(character => character is > ' ' and <= '~');

    /// <summary>Creates a 256-bit random token that is safe to paste into a header or a config file.</summary>
    public static string Generate() =>
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed record CadMcpStatus(CadMcpState State, Uri? Endpoint = null, string? Error = null);

public interface ICadMcpService
{
    CadMcpStatus Status { get; }
    event EventHandler? StatusChanged;
    /// <param name="accessToken">When not empty, requests must carry <c>Authorization: Bearer &lt;token&gt;</c>.</param>
    /// <remarks>
    /// A new port is bound before the running listener stops. If it cannot be bound, the running listener
    /// keeps serving and <see cref="Status"/> reports the error, so a bad port never locks clients out.
    /// </remarks>
    Task ConfigureAsync(bool enabled, int port, string? accessToken = null);

    /// <summary>
    /// Binds the listener for changed settings next to the running one, without stopping anything, so a
    /// caller can refuse settings that cannot be served before saving them. Returns null when the settings
    /// can be applied, otherwise the reason. The next <see cref="ConfigureAsync"/> with the same values
    /// switches to the listener bound here.
    /// </summary>
    Task<string?> PrepareAsync(bool enabled, int port, string? accessToken = null) => Task.FromResult<string?>(null);
}
