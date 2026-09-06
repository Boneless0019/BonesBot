using Microsoft.IdentityModel.Tokens;
using System;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace SysBot.Pokemon.WebAPI.Auth;

public record VerifiedIdentity(string Subject, string? Email, string? DisplayName);

// Verifies a provider's identity token server-side against that provider's
// published JWKS, rather than trusting whatever the client claims.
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

// The app's one account system is Firebase Auth (client-side sign
// up/sign in — email/password today, and Google/Apple later would go
// through the same Firebase project with zero backend changes, since
// Firebase folds every provider into the same kind of ID token). This
// verifies that ID token the same way the old Apple/Google-specific
// verifiers worked, against Firebase's own published JWKS — no Firebase
// Admin SDK or service-account key needed on this server. Audience/issuer
// is the Firebase project id: visible in the console, and as PROJECT_ID
// inside the app's GoogleService-Info.plist. Read from
// firebase-project-id.txt at startup, same flat-file convention as
// member-keys.txt.
public sealed class FirebaseTokenVerifier(string projectId) : OidcTokenVerifier(
    jwksUrl: "https://www.googleapis.com/service_accounts/v1/jwk/securetoken@system.gserviceaccount.com",
    issuer: $"https://securetoken.google.com/{projectId}",
    audience: projectId);
