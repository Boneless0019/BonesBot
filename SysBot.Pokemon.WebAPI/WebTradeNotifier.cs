using PKHeX.Core;
using SysBot.Base;
using SysBot.Pokemon.Helpers;
using SysBot.Pokemon.WebAPI.Data;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;

namespace SysBot.Pokemon.WebAPI;

public class WebTradeNotifier<T> : IPokeTradeNotifier<T> where T : PKM, new()
{
    private readonly string _sessionId;
    private readonly ConcurrentDictionary<string, WebSessionData> _sessions;

    public Action<PokeRoutineExecutor<T>>? OnFinish { get; set; }

    public WebTradeNotifier(string sessionId, ConcurrentDictionary<string, WebSessionData> sessions)
    {
        _sessionId = sessionId;
        _sessions = sessions;
    }

    // Web trades have no DM/channel to post an initial queue message into,
    // and the app doesn't submit batch trades — both are no-ops here,
    // matching PokeTradeLogNotifier's minimal implementation.
    public Task SendInitialQueueUpdate() => Task.CompletedTask;

    public void UpdateBatchProgress(int currentBatchNumber, T currentPokemon, int uniqueTradeID)
    {
    }

    public void TradeInitialize(PokeRoutineExecutor<T> routine, PokeTradeDetail<T> info)
        => SetStatus("Initializing", "Bot is initializing your trade...", info.Code);

    public void TradeSearching(PokeRoutineExecutor<T> routine, PokeTradeDetail<T> info)
        => SetStatus("Searching", $"Enter trade code: {info.Code:0000 0000}", info.Code);

    public void TradeCanceled(PokeRoutineExecutor<T> routine, PokeTradeDetail<T> info, PokeTradeResult msg)
        => SetStatus("Canceled", $"Trade canceled: {msg}", info.Code);

    public void TradeFinished(PokeRoutineExecutor<T> routine, PokeTradeDetail<T> info, T result)
    {
        SetStatus("Finished", "Trade complete! Check your game.", info.Code);
        PersistHistoryIfOwned(result);
    }

    public void SendNotification(PokeRoutineExecutor<T> routine, PokeTradeDetail<T> info, string message)
    {
        // Prefix "RETRY:" signals the bot retried with a new code — show a distinct status.
        if (message.StartsWith("RETRY:", StringComparison.Ordinal))
            SetStatus("Retrying", message["RETRY:".Length..].Trim(), info.Code);
        else
            SetStatus("Active", message, info.Code);
    }

    public void SendNotification(PokeRoutineExecutor<T> routine, PokeTradeDetail<T> info, PokeTradeSummary message)
        => SetStatus("Active", message.Summary, info.Code);

    public void SendNotification(PokeRoutineExecutor<T> routine, PokeTradeDetail<T> info, T result, string message)
        => SetStatus("Active", message, info.Code);

    private void SetStatus(string status, string message, int code)
    {
        if (_sessions.TryGetValue(_sessionId, out var existing))
            _sessions[_sessionId] = existing with { Status = status, Message = message, TradeCode = code, Position = 0 };
    }

    // Saves the completed .pk* file and a TradeHistory row for the app
    // account that requested this trade. Trades from the anonymous web
    // frontend (no bearer token) have no AppUserId and are skipped — there's
    // no account to attach the history to.
    //
    // `result` here is what the bot actually received from the human's own
    // game in the trade — e.g. a throwaway Bulbasaur offered up to get a
    // requested Giratina — matching what SysBot's Discord flow already
    // hands back as a receipt. That's what gets saved as the history file,
    // so the row's species/shiny/level must describe `result`, not the
    // originally-requested Pokémon (session.SpeciesName etc., kept
    // separately as RequestedSpeciesName for context — "gave a Bulbasaur
    // for a Giratina" needs both halves).
    private void PersistHistoryIfOwned(T result)
    {
        if (!_sessions.TryGetValue(_sessionId, out var session) || session.AppUserId is null)
            return;

        try
        {
            var folder = Path.Combine(AppContext.BaseDirectory, "trade-history", session.AppUserId);
            Directory.CreateDirectory(folder);
            var fileName = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{PathUtil.CleanFileName(result.FileName)}";
            var filePath = Path.Combine(folder, fileName);
            File.WriteAllBytes(filePath, result.DecryptedPartyData);

            var givenSpeciesName = GameInfo.Strings.Species[result.Species];

            using var conn = AppDb.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO TradeHistory (Id, UserId, SpeciesName, IsShiny, Level, RequestedSpeciesName, TradeCode, RequestedAtUtc, CompletedAtUtc, FilePath)
                VALUES ($id, $u, $species, $shiny, $level, $reqSpecies, $code, $req, $done, $file)
                """;
            cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
            cmd.Parameters.AddWithValue("$u", session.AppUserId);
            cmd.Parameters.AddWithValue("$species", givenSpeciesName);
            cmd.Parameters.AddWithValue("$shiny", result.IsShiny ? 1 : 0);
            cmd.Parameters.AddWithValue("$level", result.CurrentLevel);
            cmd.Parameters.AddWithValue("$reqSpecies", session.SpeciesName);
            cmd.Parameters.AddWithValue("$code", session.TradeCode);
            cmd.Parameters.AddWithValue("$req", session.RequestedAtUtc);
            cmd.Parameters.AddWithValue("$done", DateTime.UtcNow.ToString("o"));
            cmd.Parameters.AddWithValue("$file", filePath);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            LogUtil.LogSafe(ex, "WebTradeNotifier");
        }
    }
}
