using SysBot.Pokemon.WebAPI.Data;
using System;
using System.Security.Cryptography;

namespace SysBot.Pokemon.WebAPI.Auth;

public record AppUser(string Id, string Email, string DisplayName);

// Issues and validates the app's own opaque bearer session tokens, backed by
// the Users/Sessions tables in AppDb. A verified provider identity (Apple or
// Google) is exchanged for one of these tokens once, then the iOS app just
// sends it back on every request — no need to re-verify with Apple/Google
// each time.
public static class SessionAuth
{
    public static (string Token, AppUser User) SignIn(string provider, VerifiedIdentity identity)
    {
        using var conn = AppDb.OpenConnection();
        using var tx = conn.BeginTransaction();
        var now = DateTime.UtcNow.ToString("o");

        string userId;
        string? existingName;
        using (var find = conn.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText = "SELECT Id, DisplayName FROM Users WHERE Provider = $p AND ProviderSubject = $s";
            find.Parameters.AddWithValue("$p", provider);
            find.Parameters.AddWithValue("$s", identity.Subject);
            using var reader = find.ExecuteReader();
            if (reader.Read())
            {
                userId = reader.GetString(0);
                existingName = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
            else
            {
                userId = Guid.NewGuid().ToString("N");
                existingName = null;
            }
        }

        if (existingName is null)
        {
            using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO Users (Id, Provider, ProviderSubject, Email, DisplayName, CreatedAtUtc, LastSeenAtUtc)
                VALUES ($id, $p, $s, $email, $name, $now, $now)
                """;
            insert.Parameters.AddWithValue("$id", userId);
            insert.Parameters.AddWithValue("$p", provider);
            insert.Parameters.AddWithValue("$s", identity.Subject);
            insert.Parameters.AddWithValue("$email", (object?)identity.Email ?? DBNull.Value);
            insert.Parameters.AddWithValue("$name", (object?)identity.DisplayName ?? DBNull.Value);
            insert.Parameters.AddWithValue("$now", now);
            insert.ExecuteNonQuery();
        }
        else
        {
            using var touch = conn.CreateCommand();
            touch.Transaction = tx;
            touch.CommandText = "UPDATE Users SET LastSeenAtUtc = $now WHERE Id = $id";
            touch.Parameters.AddWithValue("$now", now);
            touch.Parameters.AddWithValue("$id", userId);
            touch.ExecuteNonQuery();
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using (var session = conn.CreateCommand())
        {
            session.Transaction = tx;
            session.CommandText = "INSERT INTO Sessions (Token, UserId, CreatedAtUtc) VALUES ($t, $u, $now)";
            session.Parameters.AddWithValue("$t", token);
            session.Parameters.AddWithValue("$u", userId);
            session.Parameters.AddWithValue("$now", now);
            session.ExecuteNonQuery();
        }

        tx.Commit();

        var displayName = existingName ?? identity.DisplayName ?? "";
        return (token, new AppUser(userId, identity.Email ?? "", displayName));
    }

    public static AppUser? Validate(string? bearerToken)
    {
        if (string.IsNullOrWhiteSpace(bearerToken))
            return null;

        using var conn = AppDb.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT u.Id, u.Email, u.DisplayName FROM Sessions s
            JOIN Users u ON u.Id = s.UserId
            WHERE s.Token = $t
            """;
        cmd.Parameters.AddWithValue("$t", bearerToken);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;

        return new AppUser(
            reader.GetString(0),
            reader.IsDBNull(1) ? "" : reader.GetString(1),
            reader.IsDBNull(2) ? "" : reader.GetString(2));
    }

    public static (bool Success, string? Error, string? Token, AppUser? User) RegisterWithPassword(string email, string password, string displayName, bool marketingOptIn = false)
    {
        email = email.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@') || email.Contains(' '))
            return (false, "Enter a valid email address.", null, null);
        if (password.Length < 8)
            return (false, "Password must be at least 8 characters.", null, null);

        var effectiveName = string.IsNullOrWhiteSpace(displayName) ? email : displayName;

        using var conn = AppDb.OpenConnection();
        using var tx = conn.BeginTransaction();
        var now = DateTime.UtcNow.ToString("o");

        using (var find = conn.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText = "SELECT 1 FROM Users WHERE Provider = 'email' AND ProviderSubject = $e";
            find.Parameters.AddWithValue("$e", email);
            if (find.ExecuteScalar() is not null)
                return (false, "An account with that email already exists.", null, null);
        }

        var userId = Guid.NewGuid().ToString("N");
        var hash = PasswordHasher.Hash(password);

        using (var insert = conn.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO Users (Id, Provider, ProviderSubject, Email, DisplayName, PasswordHash, MarketingOptIn, CreatedAtUtc, LastSeenAtUtc)
                VALUES ($id, 'email', $e, $e, $name, $hash, $optIn, $now, $now)
                """;
            insert.Parameters.AddWithValue("$id", userId);
            insert.Parameters.AddWithValue("$e", email);
            insert.Parameters.AddWithValue("$name", effectiveName);
            insert.Parameters.AddWithValue("$hash", hash);
            insert.Parameters.AddWithValue("$optIn", marketingOptIn ? 1 : 0);
            insert.Parameters.AddWithValue("$now", now);
            insert.ExecuteNonQuery();
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using (var session = conn.CreateCommand())
        {
            session.Transaction = tx;
            session.CommandText = "INSERT INTO Sessions (Token, UserId, CreatedAtUtc) VALUES ($t, $u, $now)";
            session.Parameters.AddWithValue("$t", token);
            session.Parameters.AddWithValue("$u", userId);
            session.Parameters.AddWithValue("$now", now);
            session.ExecuteNonQuery();
        }

        tx.Commit();
        return (true, null, token, new AppUser(userId, email, effectiveName));
    }

    public static (bool Success, string? Error, string? Token, AppUser? User) SignInWithPassword(string email, string password)
    {
        email = email.Trim().ToLowerInvariant();

        using var conn = AppDb.OpenConnection();

        string userId;
        string displayName;
        string? hash;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, DisplayName, PasswordHash FROM Users WHERE Provider = 'email' AND ProviderSubject = $e";
            cmd.Parameters.AddWithValue("$e", email);
            using var reader = cmd.ExecuteReader();
            // Same generic message whether the email is unknown or the
            // password is wrong — don't let this endpoint reveal which
            // emails have accounts.
            if (!reader.Read())
                return (false, "Incorrect email or password.", null, null);

            userId = reader.GetString(0);
            displayName = reader.IsDBNull(1) ? email : reader.GetString(1);
            hash = reader.IsDBNull(2) ? null : reader.GetString(2);
        }

        if (hash is null || !PasswordHasher.Verify(password, hash))
            return (false, "Incorrect email or password.", null, null);

        var now = DateTime.UtcNow.ToString("o");
        using (var touch = conn.CreateCommand())
        {
            touch.CommandText = "UPDATE Users SET LastSeenAtUtc = $now WHERE Id = $id";
            touch.Parameters.AddWithValue("$now", now);
            touch.Parameters.AddWithValue("$id", userId);
            touch.ExecuteNonQuery();
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using (var session = conn.CreateCommand())
        {
            session.CommandText = "INSERT INTO Sessions (Token, UserId, CreatedAtUtc) VALUES ($t, $u, $now)";
            session.Parameters.AddWithValue("$t", token);
            session.Parameters.AddWithValue("$u", userId);
            session.Parameters.AddWithValue("$now", now);
            session.ExecuteNonQuery();
        }

        return (true, null, token, new AppUser(userId, email, displayName));
    }

    public static bool GetMarketingOptIn(string userId)
    {
        using var conn = AppDb.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT MarketingOptIn FROM Users WHERE Id = $id";
        cmd.Parameters.AddWithValue("$id", userId);
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L) != 0;
    }

    public static void SetMarketingOptIn(string userId, bool optIn)
    {
        using var conn = AppDb.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET MarketingOptIn = $optIn WHERE Id = $id";
        cmd.Parameters.AddWithValue("$optIn", optIn ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", userId);
        cmd.ExecuteNonQuery();
    }

    public static void SignOut(string? bearerToken)
    {
        if (string.IsNullOrWhiteSpace(bearerToken))
            return;

        using var conn = AppDb.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Sessions WHERE Token = $t";
        cmd.Parameters.AddWithValue("$t", bearerToken);
        cmd.ExecuteNonQuery();
    }

    public static int CountUsers()
    {
        using var conn = AppDb.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Users";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public static string? ExtractBearerToken(string? authorizationHeader)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader))
            return null;
        const string prefix = "Bearer ";
        if (!authorizationHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        return authorizationHeader[prefix.Length..].Trim();
    }
}
