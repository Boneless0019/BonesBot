using SysBot.Pokemon.WebAPI.Data;
using System;
using System.Security.Cryptography;

namespace SysBot.Pokemon.WebAPI.Auth;

public record AppUser(string Id, string Email, string DisplayName);

// Issues and validates the app's own opaque bearer session tokens, backed by
// the Users/Sessions tables in AppDb. A verified Firebase identity is
// exchanged for one of these tokens once, then the iOS app just sends it
// back on every request — no need to re-verify with Firebase each time.
public static class SessionAuth
{
    public static (string Token, AppUser User) SignIn(string provider, VerifiedIdentity identity, bool marketingOptIn = false)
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
                INSERT INTO Users (Id, Provider, ProviderSubject, Email, DisplayName, MarketingOptIn, CreatedAtUtc, LastSeenAtUtc)
                VALUES ($id, $p, $s, $email, $name, $optIn, $now, $now)
                """;
            insert.Parameters.AddWithValue("$id", userId);
            insert.Parameters.AddWithValue("$p", provider);
            insert.Parameters.AddWithValue("$s", identity.Subject);
            insert.Parameters.AddWithValue("$email", (object?)identity.Email ?? DBNull.Value);
            insert.Parameters.AddWithValue("$name", (object?)identity.DisplayName ?? DBNull.Value);
            insert.Parameters.AddWithValue("$optIn", marketingOptIn ? 1 : 0);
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
