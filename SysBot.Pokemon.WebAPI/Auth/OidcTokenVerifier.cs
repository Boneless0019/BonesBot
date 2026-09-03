using Microsoft.IdentityModel.Tokens;
using System;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace SysBot.Pokemon.WebAPI.Auth;

public record VerifiedIdentity(string Subject, string? Email, string? DisplayName);

// Verifies a provider's identity token (Sign in with Apple / Google Sign-In)
// server-side against that provider's published JWKS, rather than trusting
// whatever the client claims. Apple and Google both publish standard OIDC
// JWKS endpoints, so one implementation covers both providers.
public abstract class OidcTokenVerifier(string jwksUrl, string issuer, string audience)
{
    private static readonly HttpClient Http = new();
    private static readonly TimeSpan KeyCacheLifetime = TimeSpan.FromHours(6);

    private JsonWebKeySet? _cachedKeys;
    private DateTime _cachedAtUtc;

    private async Task<JsonWebKeySet> GetKeysAsync(CancellationToken ct)
    {
        if (_cachedKeys is not null && DateTime.UtcNow - _cachedAtUtc < KeyCacheLifetime)
            return _cachedKeys;

        var json = await Http.GetStringAsync(jwksUrl, ct);
        _cachedKeys = new JsonWebKeySet(json);
        _cachedAtUtc = DateTime.UtcNow;
        return _cachedKeys;
    }

    public async Task<VerifiedIdentity?> VerifyAsync(string identityToken, CancellationToken ct = default)
    {
        try
        {
            var keys = await GetKeysAsync(ct);
            var handler = new JwtSecurityTokenHandler();
            var parameters = new TokenValidationParameters
            {
                ValidIssuer = issuer,
                ValidAudience = audience,
                IssuerSigningKeys = keys.Keys,
                ValidateIssuerSigningKey = true,
                ValidateLifetime = true,
            };
            var principal = handler.ValidateToken(identityToken, parameters, out _);
            var subject = principal.FindFirst("sub")?.Value;
            if (string.IsNullOrEmpty(subject))
                return null;

            var email = principal.FindFirst("email")?.Value;
            var name = principal.FindFirst("name")?.Value;
            return new VerifiedIdentity(subject, email, name);
        }
        catch
        {
            // Expired, malformed, wrong audience, bad signature, etc. — all
            // treated as "not a valid login" rather than surfacing details.
            return null;
        }
    }
}

// Audience for Sign in with Apple is the app's bundle identifier.
public sealed class AppleTokenVerifier(string bundleId) : OidcTokenVerifier(
    jwksUrl: "https://appleid.apple.com/auth/keys",
    issuer: "https://appleid.apple.com",
    audience: bundleId);

// Audience for Google Sign-In is the iOS OAuth Client ID from Google Cloud
// Console (see README prerequisites) — read from google-client-id.txt at
// startup, same flat-file convention as member-keys.txt.
public sealed class GoogleTokenVerifier(string clientId) : OidcTokenVerifier(
    jwksUrl: "https://www.googleapis.com/oauth2/v3/certs",
    issuer: "https://accounts.google.com",
    audience: clientId);
