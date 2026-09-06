using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SysBot.Base;
using SysBot.Pokemon.WebAPI.Auth;
using SysBot.Pokemon.WebAPI.Data;
using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SysBot.Pokemon.WebAPI;

public static class WebApiServer
{
    private static IWebTradeHub? _hub;
    private static bool _started;

    // Bundle id for Sign in with Apple's audience check — must match
    // App/project.yml's PRODUCT_BUNDLE_IDENTIFIER in BonesBotTrade.
    // Overridable via apple-bundle-id.txt for forks/other apps.
    private static readonly AppleTokenVerifier AppleVerifier = new(
        ReadFirstLine("apple-bundle-id.txt") ?? "xyz.decima.bonesbottrade");

    // Google Sign-In has no fixed default — the iOS OAuth Client ID comes
    // from Google Cloud Console and must be dropped in google-client-id.txt
    // next to the bot binary before /api/auth/google will work.
    private static readonly GoogleTokenVerifier? GoogleVerifier =
        ReadFirstLine("google-client-id.txt") is { } clientId ? new GoogleTokenVerifier(clientId) : null;

    public static void Start(IWebTradeHub hub, int port = 5000, CancellationToken token = default)
    {
        _hub = hub;
        if (_started)
            return; // Kestrel is already bound; just update which hub future requests use.
        _started = true;
        AppDb.Initialize();
        Task.Run(() => RunAsync(port, token), token);
    }

    private static bool IsAdminAuthorized(HttpRequest request)
    {
        var adminKey = ReadFirstLine("admin-key.txt");
        var provided = request.Query["key"].ToString();
        return !string.IsNullOrEmpty(adminKey) && provided == adminKey;
    }

    private static string AdminDashboardHtml(string key)
    {
        var encodedKey = Uri.EscapeDataString(key);
        return $$"""
            <!DOCTYPE html>
            <html>
            <head>
            <meta charset="utf-8">
            <title>BonesBot Trade — Admin</title>
            <style>
                body { font-family: -apple-system, sans-serif; margin: 2rem; background: #111; color: #eee; }
                h1 { font-size: 1.3rem; }
                .cards { display: flex; gap: 1rem; margin-bottom: 2rem; flex-wrap: wrap; }
                .card { background: #1c1c1e; border-radius: 10px; padding: 1rem 1.5rem; min-width: 140px; }
                .card .num { font-size: 1.8rem; font-weight: 700; }
                .card .label { color: #999; font-size: 0.85rem; }
                table { border-collapse: collapse; width: 100%; margin-bottom: 2rem; font-size: 0.9rem; }
                th, td { text-align: left; padding: 0.4rem 0.6rem; border-bottom: 1px solid #333; }
                th { color: #999; font-weight: 600; }
                .yes { color: #4caf50; } .no { color: #666; }
                .shiny { color: #ffd54f; }
            </style>
            </head>
            <body>
            <h1>BonesBot Trade — Admin Dashboard</h1>
            <div class="cards" id="cards">Loading…</div>
            <h2>Users</h2>
            <table id="users"><thead><tr>
                <th>Email</th><th>Name</th><th>Sign-in</th><th>Marketing OK</th><th>Trades</th><th>Joined</th><th>Last Seen</th>
            </tr></thead><tbody></tbody></table>
            <h2>Trades</h2>
            <table id="trades"><thead><tr>
                <th>User</th><th>Gave</th><th>For</th><th>Level</th><th>Code</th><th>Requested</th><th>Completed</th>
            </tr></thead><tbody></tbody></table>
            <script>
                fetch('/api/admin/stats?key={{encodedKey}}').then(r => r.json()).then(d => {
                    document.getElementById('cards').innerHTML = `
                        <div class="card"><div class="num">${d.totalUsers}</div><div class="label">Total Users</div></div>
                        <div class="card"><div class="num">${d.totalTrades}</div><div class="label">Total Trades</div></div>
                        <div class="card"><div class="num">${d.marketingOptInCount}</div><div class="label">Marketing Opt-In</div></div>
                    `;
                    const usersBody = document.querySelector('#users tbody');
                    d.users.forEach(u => {
                        usersBody.innerHTML += `<tr>
                            <td>${u.email}</td><td>${u.displayName}</td><td>${u.provider}</td>
                            <td class="${u.marketingOptIn ? 'yes' : 'no'}">${u.marketingOptIn ? 'Yes' : 'No'}</td>
                            <td>${u.tradeCount}</td><td>${u.createdAtUtc}</td><td>${u.lastSeenAtUtc}</td>
                        </tr>`;
                    });
                    const tradesBody = document.querySelector('#trades tbody');
                    d.trades.forEach(t => {
                        const gave = t.gaveSpeciesName + (t.isShiny ? ' ★' : '');
                        tradesBody.innerHTML += `<tr>
                            <td>${t.userDisplayName || t.userEmail}</td>
                            <td class="${t.isShiny ? 'shiny' : ''}">${gave}</td>
                            <td>${t.requestedSpeciesName || '—'}</td>
                            <td>${t.level}</td><td>${String(t.tradeCode).padStart(8,'0')}</td>
                            <td>${t.requestedAtUtc}</td><td>${t.completedAtUtc || 'pending'}</td>
                        </tr>`;
                    });
                }).catch(e => {
                    document.getElementById('cards').textContent = 'Failed to load: ' + e;
                });
            </script>
            </body>
            </html>
            """;
    }

    private static string? ReadFirstLine(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, fileName);
        if (!File.Exists(path))
            return null;
        var line = File.ReadLines(path).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));
        return line?.Trim();
    }

    private static async Task RunAsync(int port, CancellationToken token)
    {
        try
        {
            var opts = new WebApplicationOptions { Args = [$"--urls=http://localhost:{port}"] };
            var builder = WebApplication.CreateBuilder(opts);
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            builder.Services.AddCors(options =>
                options.AddDefaultPolicy(p =>
                    p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));

            var app = builder.Build();
            app.UseCors();

            // POST /api/validate-key
            app.MapPost("/api/validate-key", async (HttpRequest request) =>
            {
                string body;
                using (var reader = new StreamReader(request.Body))
                    body = await reader.ReadToEndAsync();

                JsonElement root;
                try { root = JsonDocument.Parse(body).RootElement; }
                catch { return Results.Json(new { valid = false }); }

                var key = root.TryGetProperty("key", out var k) ? k.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(key))
                    return Results.Json(new { valid = false });

                var keysFile = Path.Combine(AppContext.BaseDirectory, "member-keys.txt");
                if (!File.Exists(keysFile))
                    return Results.Json(new { valid = false });

                var keys = await File.ReadAllLinesAsync(keysFile);
                var valid = keys.Any(l => l.Trim().Equals(key, StringComparison.OrdinalIgnoreCase));
                return Results.Json(new { valid });
            });

            // GET /api/catalog
            app.MapGet("/api/catalog", () =>
            {
                if (_hub is null) return Results.Json(Array.Empty<object>());
                return Results.Json(_hub.GetCatalog());
            });

            // GET /api/catalog/{fileName}/detail
            app.MapGet("/api/catalog/{fileName}/detail", (string fileName) =>
            {
                if (_hub is null)
                    return Results.Json(new { error = "Bot server not ready." }, statusCode: 503);
                var detail = _hub.GetDetail(fileName);
                if (detail is null)
                    return Results.Json(new { error = "Not found." }, statusCode: 404);
                return Results.Json(detail);
            });

            // GET /api/status
            app.MapGet("/api/status", () =>
            {
                if (_hub is null)
                    return Results.Json(new { online = false, canQueue = false, queueCount = 0, botCount = 0 });
                return Results.Json(new
                {
                    online = true,
                    canQueue = _hub.CanQueue,
                    queueCount = _hub.TradeQueueCount,
                    botCount = _hub.BotCount,
                    game = _hub.GameVersion,
                });
            });

            // POST /api/legality-check  { showdownSet }
            // Same PKHeX legality logic SubmitShowdownTrade runs, without
            // enqueueing — lets a client show pass/fail before Submit.
            app.MapPost("/api/legality-check", async (HttpRequest request) =>
            {
                if (_hub is null)
                    return Results.Json(new { legal = false, message = "Bot server not ready." }, statusCode: 503);

                string body;
                using (var reader = new StreamReader(request.Body))
                    body = await reader.ReadToEndAsync();

                JsonElement root;
                try { root = JsonDocument.Parse(body).RootElement; }
                catch { return Results.Json(new { legal = false, message = "Invalid JSON." }, statusCode: 400); }

                var showdownSet = root.TryGetProperty("showdownSet", out var el) ? el.GetString() : null;
                if (string.IsNullOrWhiteSpace(showdownSet))
                    return Results.Json(new { legal = false, message = "showdownSet is required." }, statusCode: 400);

                var result = _hub.CheckShowdownLegality(showdownSet.Trim());
                return Results.Json(result);
            });

            // POST /api/trade  { trainerName, showdownSet }
            app.MapPost("/api/trade", async (HttpRequest request) =>
            {
                if (_hub is null)
                    return Results.Json(new { success = false, message = "Bot server not ready." }, statusCode: 503);

                if (!_hub.CanQueue)
                    return Results.Json(new { success = false, message = "Queue is currently closed." }, statusCode: 503);

                string body;
                using (var reader = new StreamReader(request.Body))
                    body = await reader.ReadToEndAsync();

                JsonElement root;
                try { root = JsonDocument.Parse(body).RootElement; }
                catch { return Results.Json(new { success = false, message = "Invalid JSON." }, statusCode: 400); }

                var trainerName = root.TryGetProperty("trainerName", out var tn) ? tn.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(trainerName))
                    trainerName = "WebUser";

                // Requests from the iOS app carry a bearer session token so the
                // resulting trade can be tied to an account for history; the
                // open web frontend has none, and that's fine — anonymous trades
                // just don't show up in anyone's history.
                var bearer = SessionAuth.ExtractBearerToken(request.Headers.Authorization);
                var user = SessionAuth.Validate(bearer);

                // Support both catalog file trades and custom showdown set trades
                var fileName = root.TryGetProperty("fileName", out var fn) ? fn.GetString() : null;
                var showdownSet = root.TryGetProperty("showdownSet", out var el) ? el.GetString() : null;

                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    var result2 = _hub.SubmitFileTrade(trainerName, fileName.Trim(), user?.Id);
                    return Results.Json(new
                    {
                        success = result2.Success,
                        sessionId = result2.SessionId,
                        tradeCode = result2.TradeCode,
                        position = result2.Position,
                        message = result2.Message,
                    });
                }

                if (string.IsNullOrWhiteSpace(showdownSet))
                    return Results.Json(new { success = false, message = "Either fileName or showdownSet is required." }, statusCode: 400);

                var result = _hub.SubmitShowdownTrade(trainerName, showdownSet.Trim(), user?.Id);
                return Results.Json(new
                {
                    success = result.Success,
                    sessionId = result.SessionId,
                    tradeCode = result.TradeCode,
                    position = result.Position,
                    message = result.Message,
                });
            });

            // GET /api/trade/{sessionId}
            app.MapGet("/api/trade/{sessionId}", (string sessionId) =>
            {
                if (_hub is null)
                    return Results.Json(new { status = "Error", message = "Bot server not ready.", position = 0, tradeCode = 0 });
                var s = _hub.GetStatus(sessionId);
                return Results.Json(new
                {
                    status = s.Status,
                    message = s.Message,
                    position = s.Position,
                    tradeCode = s.TradeCode,
                });
            });

            // DELETE /api/trade/{sessionId}
            app.MapDelete("/api/trade/{sessionId}", (string sessionId) =>
            {
                if (_hub is null)
                    return Results.Json(new { success = false, message = "Bot server not ready." });
                var ok = _hub.RemoveTrade(sessionId, out var msg);
                return Results.Json(new { success = ok, message = msg });
            });

            // GET /api/queue
            app.MapGet("/api/queue", () =>
            {
                if (_hub is null) return Results.Json(Array.Empty<string>());
                return Results.Json(_hub.GetQueueList());
            });

            // ---- Accounts (iOS app only — the routes above stay open for the
            // existing web frontend) ----

            // POST /api/auth/apple  { identityToken }
            app.MapPost("/api/auth/apple", async (HttpRequest request) =>
            {
                var token = await ReadTokenField(request);
                if (token is null)
                    return Results.Json(new { success = false, message = "identityToken is required." }, statusCode: 400);

                var identity = await AppleVerifier.VerifyAsync(token);
                if (identity is null)
                    return Results.Json(new { success = false, message = "Could not verify Apple identity token." }, statusCode: 401);

                var (sessionToken, user) = SessionAuth.SignIn("apple", identity);
                return Results.Json(new { success = true, token = sessionToken, userId = user.Id, email = user.Email, displayName = user.DisplayName });
            });

            // POST /api/auth/google  { identityToken }
            app.MapPost("/api/auth/google", async (HttpRequest request) =>
            {
                if (GoogleVerifier is null)
                    return Results.Json(new { success = false, message = "Google Sign-In is not configured on this server (missing google-client-id.txt)." }, statusCode: 503);

                var token = await ReadTokenField(request);
                if (token is null)
                    return Results.Json(new { success = false, message = "identityToken is required." }, statusCode: 400);

                var identity = await GoogleVerifier.VerifyAsync(token);
                if (identity is null)
                    return Results.Json(new { success = false, message = "Could not verify Google identity token." }, statusCode: 401);

                var (sessionToken, user) = SessionAuth.SignIn("google", identity);
                return Results.Json(new { success = true, token = sessionToken, userId = user.Id, email = user.Email, displayName = user.DisplayName });
            });

            // POST /api/auth/register  { email, password, displayName? }
            app.MapPost("/api/auth/register", async (HttpRequest request) =>
            {
                var (email, password, displayName, marketingOptIn) = await ReadEmailPasswordFields(request);
                if (email is null || password is null)
                    return Results.Json(new { success = false, message = "email and password are required." }, statusCode: 400);

                var (success, error, token, user) = SessionAuth.RegisterWithPassword(email, password, displayName ?? "", marketingOptIn);
                if (!success || user is null)
                    return Results.Json(new { success = false, message = error }, statusCode: 400);

                return Results.Json(new { success = true, token, userId = user.Id, email = user.Email, displayName = user.DisplayName });
            });

            // POST /api/auth/login  { email, password }
            app.MapPost("/api/auth/login", async (HttpRequest request) =>
            {
                var (email, password, _, _) = await ReadEmailPasswordFields(request);
                if (email is null || password is null)
                    return Results.Json(new { success = false, message = "email and password are required." }, statusCode: 400);

                var (success, error, token, user) = SessionAuth.SignInWithPassword(email, password);
                if (!success || user is null)
                    return Results.Json(new { success = false, message = error }, statusCode: 401);

                return Results.Json(new { success = true, token, userId = user.Id, email = user.Email, displayName = user.DisplayName });
            });

            // GET /api/me
            app.MapGet("/api/me", (HttpRequest request) =>
            {
                var bearer = SessionAuth.ExtractBearerToken(request.Headers.Authorization);
                var user = SessionAuth.Validate(bearer);
                if (user is null)
                    return Results.Json(new { error = "Not signed in." }, statusCode: 401);
                return Results.Json(new { userId = user.Id, email = user.Email, displayName = user.DisplayName, marketingOptIn = SessionAuth.GetMarketingOptIn(user.Id) });
            });

            // POST /api/me/marketing-opt-in  { optIn: bool }
            app.MapPost("/api/me/marketing-opt-in", async (HttpRequest request) =>
            {
                var bearer = SessionAuth.ExtractBearerToken(request.Headers.Authorization);
                var user = SessionAuth.Validate(bearer);
                if (user is null)
                    return Results.Json(new { error = "Not signed in." }, statusCode: 401);

                string body;
                using (var reader = new StreamReader(request.Body))
                    body = await reader.ReadToEndAsync();

                bool optIn;
                try
                {
                    var root = JsonDocument.Parse(body).RootElement;
                    optIn = root.TryGetProperty("optIn", out var o) && o.ValueKind == JsonValueKind.True;
                }
                catch
                {
                    return Results.Json(new { success = false, message = "Invalid JSON." }, statusCode: 400);
                }

                SessionAuth.SetMarketingOptIn(user.Id, optIn);
                return Results.Json(new { success = true, optIn });
            });

            // POST /api/auth/logout
            app.MapPost("/api/auth/logout", (HttpRequest request) =>
            {
                var bearer = SessionAuth.ExtractBearerToken(request.Headers.Authorization);
                SessionAuth.SignOut(bearer);
                return Results.Json(new { success = true });
            });

            // GET /api/trades/mine
            app.MapGet("/api/trades/mine", (HttpRequest request) =>
            {
                var bearer = SessionAuth.ExtractBearerToken(request.Headers.Authorization);
                var user = SessionAuth.Validate(bearer);
                if (user is null)
                    return Results.Json(new { error = "Not signed in." }, statusCode: 401);

                using var conn = AppDb.OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT Id, SpeciesName, IsShiny, Level, TradeCode, RequestedAtUtc, CompletedAtUtc, FilePath, RequestedSpeciesName
                    FROM TradeHistory WHERE UserId = $u ORDER BY RequestedAtUtc DESC
                    """;
                cmd.Parameters.AddWithValue("$u", user.Id);
                using var reader = cmd.ExecuteReader();

                var rows = new System.Collections.Generic.List<object>();
                while (reader.Read())
                {
                    rows.Add(new
                    {
                        id = reader.GetString(0),
                        speciesName = reader.GetString(1),
                        isShiny = reader.GetInt64(2) != 0,
                        level = reader.GetInt64(3),
                        tradeCode = reader.GetInt64(4),
                        requestedAtUtc = reader.GetString(5),
                        completedAtUtc = reader.IsDBNull(6) ? null : reader.GetString(6),
                        hasFile = !reader.IsDBNull(7),
                        requestedSpeciesName = reader.IsDBNull(8) ? null : reader.GetString(8),
                    });
                }
                return Results.Json(rows);
            });

            // GET /api/trades/{id}/file
            app.MapGet("/api/trades/{id}/file", (string id, HttpRequest request) =>
            {
                var bearer = SessionAuth.ExtractBearerToken(request.Headers.Authorization);
                var user = SessionAuth.Validate(bearer);
                if (user is null)
                    return Results.Json(new { error = "Not signed in." }, statusCode: 401);

                using var conn = AppDb.OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT FilePath FROM TradeHistory WHERE Id = $id AND UserId = $u";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$u", user.Id);
                var filePath = cmd.ExecuteScalar() as string;

                if (filePath is null || !File.Exists(filePath))
                    return Results.Json(new { error = "File not found." }, statusCode: 404);

                return Results.File(filePath, "application/octet-stream", Path.GetFileName(filePath));
            });

            // GET /api/admin/stats?key=...
            // Full dashboard data: per-user summary (trade count, marketing
            // opt-in) and the full trade list. Gated by admin-key.txt, same
            // convention as member-keys.txt — create that file with one
            // secret line to enable. Emails are visible here for normal
            // account administration; MarketingOptIn is what actually governs
            // who it's okay to send promotional email to.
            app.MapGet("/api/admin/stats", (HttpRequest request) =>
            {
                if (!IsAdminAuthorized(request))
                    return Results.Json(new { error = "Not authorized." }, statusCode: 401);

                using var conn = AppDb.OpenConnection();

                var users = new System.Collections.Generic.List<object>();
                var marketingOptInCount = 0;
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = """
                        SELECT u.Id, u.Email, u.DisplayName, u.Provider, u.MarketingOptIn, u.CreatedAtUtc, u.LastSeenAtUtc,
                               (SELECT COUNT(*) FROM TradeHistory t WHERE t.UserId = u.Id) AS TradeCount
                        FROM Users u ORDER BY u.CreatedAtUtc DESC
                        """;
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var optedIn = reader.GetInt64(4) != 0;
                        if (optedIn) marketingOptInCount++;
                        users.Add(new
                        {
                            id = reader.GetString(0),
                            email = reader.IsDBNull(1) ? "" : reader.GetString(1),
                            displayName = reader.IsDBNull(2) ? "" : reader.GetString(2),
                            provider = reader.GetString(3),
                            marketingOptIn = optedIn,
                            createdAtUtc = reader.GetString(5),
                            lastSeenAtUtc = reader.GetString(6),
                            tradeCount = reader.GetInt64(7),
                        });
                    }
                }

                var trades = new System.Collections.Generic.List<object>();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = """
                        SELECT u.Email, u.DisplayName, t.SpeciesName, t.RequestedSpeciesName, t.IsShiny, t.Level,
                               t.TradeCode, t.RequestedAtUtc, t.CompletedAtUtc
                        FROM TradeHistory t JOIN Users u ON u.Id = t.UserId
                        ORDER BY t.RequestedAtUtc DESC
                        """;
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        trades.Add(new
                        {
                            userEmail = reader.IsDBNull(0) ? "" : reader.GetString(0),
                            userDisplayName = reader.IsDBNull(1) ? "" : reader.GetString(1),
                            gaveSpeciesName = reader.GetString(2),
                            requestedSpeciesName = reader.IsDBNull(3) ? null : reader.GetString(3),
                            isShiny = reader.GetInt64(4) != 0,
                            level = reader.GetInt64(5),
                            tradeCode = reader.GetInt64(6),
                            requestedAtUtc = reader.GetString(7),
                            completedAtUtc = reader.IsDBNull(8) ? null : reader.GetString(8),
                        });
                    }
                }

                return Results.Json(new
                {
                    totalUsers = users.Count,
                    totalTrades = trades.Count,
                    marketingOptInCount,
                    users,
                    trades,
                });
            });

            // GET /admin?key=...  — simple HTML dashboard, fetches /api/admin/stats itself.
            app.MapGet("/admin", (HttpRequest request) =>
            {
                if (!IsAdminAuthorized(request))
                    return Results.Text("Not authorized. Append ?key=<your admin-key.txt value>.", "text/plain", statusCode: 401);

                return Results.Content(AdminDashboardHtml(request.Query["key"].ToString()), "text/html");
            });

            LogUtil.LogInfo($"Web API available at http://localhost:{port}", "WebAPI");
            await app.StartAsync(token);
            await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnCanceled);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogUtil.LogSafe(ex, "WebAPI");
        }
    }

    private static async Task<(string? Email, string? Password, string? DisplayName, bool MarketingOptIn)> ReadEmailPasswordFields(HttpRequest request)
    {
        string body;
        using (var reader = new StreamReader(request.Body))
            body = await reader.ReadToEndAsync();

        try
        {
            var root = JsonDocument.Parse(body).RootElement;
            var email = root.TryGetProperty("email", out var e) ? e.GetString()?.Trim() : null;
            var password = root.TryGetProperty("password", out var p) ? p.GetString() : null;
            var displayName = root.TryGetProperty("displayName", out var n) ? n.GetString()?.Trim() : null;
            var marketingOptIn = root.TryGetProperty("marketingOptIn", out var m) && m.ValueKind == JsonValueKind.True;
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
                return (null, null, null, false);
            return (email, password, displayName, marketingOptIn);
        }
        catch
        {
            return (null, null, null, false);
        }
    }

    private static async Task<string?> ReadTokenField(HttpRequest request)
    {
        string body;
        using (var reader = new StreamReader(request.Body))
            body = await reader.ReadToEndAsync();

        try
        {
            var root = JsonDocument.Parse(body).RootElement;
            var value = root.TryGetProperty("identityToken", out var el) ? el.GetString() : null;
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        catch
        {
            return null;
        }
    }
}
