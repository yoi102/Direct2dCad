using System.Security.Claims;
using System.Text.Encodings.Web;
using Direct2dCad.Cloud.Contracts;
using Direct2dCad.Server.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Direct2dCad.Server.Security;

public static class ApiKeyAuthDefaults
{
    public const string Scheme = "ApiKey";
    public const string HeaderName = "X-Api-Key";
    public const string WorkspaceIdClaim = "api_key_workspace_id";
    public const string WorkspaceRoleClaim = "api_key_role";
    public const string ApiKeyIdClaim = "api_key_id";
}

public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    CadCloudDbContext db)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(ApiKeyAuthDefaults.HeaderName, out var values))
            return AuthenticateResult.NoResult();

        var rawKey = values.FirstOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(rawKey))
            return AuthenticateResult.Fail("API key header is empty.");

        var hash = JwtTokenService.HashToken(rawKey);
        var entity = await db.WorkspaceApiKeys
            .FirstOrDefaultAsync(k => k.KeyHash == hash && k.RevokedAtUtc == null, Context.RequestAborted);
        if (entity is null)
            return AuthenticateResult.Fail("Invalid or revoked API key.");

        var now = DateTimeOffset.UtcNow;
        if (entity.ExpiresAtUtc is { } exp && exp <= now)
            return AuthenticateResult.Fail("API key has expired.");

        entity.LastUsedAtUtc = now;
        await db.SaveChangesAsync(Context.RequestAborted);

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, entity.CreatedByUserId.ToString("D")),
            new Claim(ClaimTypes.Name, $"{entity.Name} (API Key)"),
            new Claim(ClaimTypes.Email, $"apikey:{entity.KeyPrefix}"),
            new Claim(ApiKeyAuthDefaults.ApiKeyIdClaim, entity.Id.ToString("D")),
            new Claim(ApiKeyAuthDefaults.WorkspaceIdClaim, entity.WorkspaceId.ToString("D")),
            new Claim(ApiKeyAuthDefaults.WorkspaceRoleClaim, entity.Role.ToString())
        };
        var identity = new ClaimsIdentity(claims, ApiKeyAuthDefaults.Scheme);
        var principal = new ClaimsPrincipal(identity);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, ApiKeyAuthDefaults.Scheme));
    }
}

public static class ApiKeyClaimsExtensions
{
    public static bool TryGetScopedWorkspaceRole(
        this ClaimsPrincipal principal,
        Guid workspaceId,
        out WorkspaceRole? scopedRole)
    {
        var wsClaim = principal.FindFirstValue(ApiKeyAuthDefaults.WorkspaceIdClaim);
        if (string.IsNullOrEmpty(wsClaim))
        {
            scopedRole = null;
            return false;
        }

        if (Guid.TryParse(wsClaim, out var keyWorkspaceId) &&
            keyWorkspaceId == workspaceId &&
            Enum.TryParse<WorkspaceRole>(principal.FindFirstValue(ApiKeyAuthDefaults.WorkspaceRoleClaim), out var role))
        {
            scopedRole = role;
            return true;
        }

        // Key is scoped to a different workspace -> deny access.
        scopedRole = null;
        return true;
    }

    public static bool IsApiKeyPrincipal(this ClaimsPrincipal principal) =>
        !string.IsNullOrEmpty(principal.FindFirstValue(ApiKeyAuthDefaults.WorkspaceIdClaim));
}
