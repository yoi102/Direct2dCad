using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Direct2dCad.Server.Configuration;
using Direct2dCad.Server.Data;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Direct2dCad.Server.Security;

public sealed class JwtTokenService
{
    private readonly CloudServerOptions _options;
    private readonly SymmetricSecurityKey _signingKey;

    public JwtTokenService(IOptions<CloudServerOptions> options, IHostEnvironment environment)
    {
        _options = options.Value;
        _signingKey = new SymmetricSecurityKey(ResolveKeyBytes(_options, environment));
    }

    public TokenValidationParameters CreateValidationParameters() => new()
    {
        ValidateIssuer = true,
        ValidIssuer = _options.JwtIssuer,
        ValidateAudience = true,
        ValidAudience = _options.JwtAudience,
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = _signingKey,
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromMinutes(1)
    };

    public (string Token, DateTimeOffset ExpiresAtUtc) IssueToken(CloudUserEntity user)
    {
        var now = DateTimeOffset.UtcNow;
        var expires = now.AddMinutes(Math.Clamp(_options.JwtExpirationMinutes, 5, 60 * 24 * 30));

        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString("D")),
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
            new Claim(JwtRegisteredClaimNames.Email, user.Email),
            new Claim(ClaimTypes.Email, user.Email),
            new Claim(ClaimTypes.Name, user.DisplayName),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
        };

        var credentials = new SigningCredentials(_signingKey, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: _options.JwtIssuer,
            audience: _options.JwtAudience,
            claims: claims,
            notBefore: now.UtcDateTime,
            expires: expires.UtcDateTime,
            signingCredentials: credentials);

        return (new JwtSecurityTokenHandler().WriteToken(token), expires);
    }

    private static byte[] ResolveKeyBytes(CloudServerOptions options, IHostEnvironment environment)
    {
        if (!string.IsNullOrWhiteSpace(options.JwtSigningKey))
        {
            var raw = Encoding.UTF8.GetBytes(options.JwtSigningKey.Trim());
            return raw.Length >= 32 ? raw : SHA256.HashData(raw);
        }

        var blobRoot = Path.IsPathRooted(options.BlobStorageRoot)
            ? options.BlobStorageRoot
            : Path.GetFullPath(Path.Combine(environment.ContentRootPath, options.BlobStorageRoot));
        var dataDir = Path.GetDirectoryName(blobRoot) ?? environment.ContentRootPath;
        Directory.CreateDirectory(dataDir);
        var keyFile = Path.Combine(dataDir, ".jwt-signing-key");
        if (File.Exists(keyFile))
        {
            try
            {
                var persisted = Convert.FromBase64String(File.ReadAllText(keyFile).Trim());
                if (persisted.Length >= 32)
                    return persisted;
            }
            catch
            {
                // Regenerate below if corrupted.
            }
        }

        var generated = RandomNumberGenerator.GetBytes(32);
        try
        {
            File.WriteAllText(keyFile, Convert.ToBase64String(generated));
        }
        catch
        {
            // In read-only containers, keep the ephemeral key in memory and log via startup.
        }
        return generated;
    }
}

public static class ClaimsPrincipalExtensions
{
    public static Guid GetUserId(this ClaimsPrincipal principal)
    {
        var raw = principal.FindFirstValue(ClaimTypes.NameIdentifier)
                  ?? principal.FindFirstValue(JwtRegisteredClaimNames.Sub);
        return Guid.TryParse(raw, out var id)
            ? id
            : throw new InvalidOperationException("Authenticated principal is missing a valid user ID claim.");
    }

    public static string GetDisplayName(this ClaimsPrincipal principal) =>
        principal.FindFirstValue(ClaimTypes.Name) ?? "User";

    public static string GetEmail(this ClaimsPrincipal principal) =>
        principal.FindFirstValue(ClaimTypes.Email)
        ?? principal.FindFirstValue(JwtRegisteredClaimNames.Email)
        ?? string.Empty;
}
