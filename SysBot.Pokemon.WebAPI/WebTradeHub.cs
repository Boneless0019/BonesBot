using PKHeX.Core;
using SysBot.Base;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;

namespace SysBot.Pokemon.WebAPI;

public record WebSessionData(
    ulong UserId, string Status, string Message, int Position, int TradeCode,
    string? AppUserId, string SpeciesName, bool IsShiny, int Level, string RequestedAtUtc);

public record WebTradeSubmitResult(bool Success, string? SessionId, int TradeCode, int Position, string Message);

public record CatalogEntry(string FileName, string DisplayName, string Species, bool IsShiny, int DexNumber);

public record MoveDetail(string Name, int Pp);

// HP/Atk/Def/SpA/SpD/Spe order throughout — matches the in-game summary
// screen and DetailsExtractor's display order elsewhere in this codebase.
public record CatalogDetail(
    string FileName, string Species, int DexNumber, string Form, bool IsShiny,
    string Game, int Level, string Nickname, string Gender, string Nature, string Ability,
    MoveDetail[] Moves, int[] Stats, int[] Evs, int[] Ivs,
    // OriginGame is the Pokémon's own origin (e.g. "Ruby"), independent of
    // Game (whatever game is currently hosting it) — they differ whenever a
    // Pokémon has passed through HOME. HasHomeTracker mirrors the same
    // IHomeTrack check WebTradeHub's DisallowTracked trade policy already
    // uses, surfaced here just for display.
    string OriginGame, bool HasHomeTracker);

public record LegalityCheckResult(bool Legal, string Message, string? SpeciesName);

public interface IWebTradeHub
{
    bool CanQueue { get; }
    int TradeQueueCount { get; }
    int BotCount { get; }
    string GameVersion { get; }
    WebTradeSubmitResult SubmitShowdownTrade(string trainerName, string showdownSet, string? appUserId);
    WebTradeSubmitResult SubmitFileTrade(string trainerName, string fileName, string? appUserId);
    LegalityCheckResult CheckShowdownLegality(string showdownSet);
    CatalogEntry[] GetCatalog();
    CatalogDetail? GetDetail(string fileName);
    bool RemoveTrade(string sessionId, out string message);
    WebSessionData GetStatus(string sessionId);
    string[] GetQueueList();
}

public class WebTradeHub<T> : IWebTradeHub where T : PKM, new()
{
    private readonly PokeTradeHub<T> _hub;
    private readonly ConcurrentDictionary<string, WebSessionData> _sessions = new();
    private static long _sessionCounter = 0;
    private static long _userIdBase = 9_000_000_000_000_000L;

    public static string CatalogFolder => Path.Combine(AppContext.BaseDirectory, "pokemon-catalog");

    public WebTradeHub(PokeTradeHub<T> hub) => _hub = hub;

    public bool CanQueue => _hub.Queues.Info.GetCanQueue();
    public int TradeQueueCount => _hub.Queues.Info.Count;
    public int BotCount => _hub.Bots.Count;
    public string GameVersion => typeof(T).Name switch
    {
        "PK8" => "SWSH",
        "PA8" => "PLA",
        "PB8" => "BDSP",
        "PK9" => "SV",
        "PA9" => "PLZA",
        "PB7" => "LGPE",
        _ => "Unknown",
    };

    public CatalogEntry[] GetCatalog()
    {
        if (!Directory.Exists(CatalogFolder))
            return [];

        return Directory.GetFiles(CatalogFolder)
            .Select(f =>
            {
                try
                {
                    var bytes = File.ReadAllBytes(f);
                    var prefer = EntityFileExtension.GetContextFromExtension(f);
                    var pkm = EntityFormat.GetFromBytes(bytes, prefer);
                    if (pkm == null) return null;

                    // The catalog folder is shared across every game the
                    // owner might host (.pk8/.pk9/.pb8/.pa8/.pa9/.pb7 side by
                    // side) — only surface files whose native format matches
                    // whatever game is actually running right now.
                    // EntityFormat.GetFromBytes already parses each file as
                    // its own native type, so a plain type check is enough.
                    if (pkm is not T) return null;

                    var speciesName = GameInfo.Strings.Species[pkm.Species];
                    var displayName = !string.IsNullOrWhiteSpace(pkm.Nickname) && pkm.Nickname != speciesName
                        ? $"{pkm.Nickname} ({speciesName})"
                        : speciesName;
                    if (pkm.IsShiny) displayName += " ★";
                    return new CatalogEntry(Path.GetFileName(f), displayName, speciesName, pkm.IsShiny, pkm.Species);
                }
                catch { return null; }
            })
            .OfType<CatalogEntry>()
            .OrderBy(e => e.DexNumber)
            .ThenBy(e => e.DisplayName)
            .ToArray();
    }

    public CatalogDetail? GetDetail(string fileName)
    {
        try
        {
            var safeName = Path.GetFileName(fileName);
            var filePath = Path.Combine(CatalogFolder, safeName);
            if (!File.Exists(filePath))
                return null;

            var bytes = File.ReadAllBytes(filePath);
            var prefer = EntityFileExtension.GetContextFromExtension(filePath);
            var pkm = EntityFormat.GetFromBytes(bytes, prefer);
            if (pkm == null)
                return null;

            pkm.ResetPartyStats();
            var strings = GameInfo.Strings;

            Span<ushort> moveIds = stackalloc ushort[4];
            pkm.GetMoves(moveIds);
            int[] pps = [pkm.Move1_PP, pkm.Move2_PP, pkm.Move3_PP, pkm.Move4_PP];
            var moves = new System.Collections.Generic.List<MoveDetail>();
            for (var i = 0; i < moveIds.Length; i++)
            {
                if (moveIds[i] == 0) continue;
                moves.Add(new MoveDetail(strings.movelist[moveIds[i]], pps[i]));
            }

            Span<int> evs = stackalloc int[6];
            pkm.GetEVs(evs);
            Span<int> ivs = stackalloc int[6];
            pkm.GetIVs(ivs);
            // Raw PKHeX order is HP/Atk/Def/Spe/SpA/SpD — reorder to the
            // conventional HP/Atk/Def/SpA/SpD/Spe display order.
            int[] Reorder(Span<int> raw) => [raw[0], raw[1], raw[2], raw[4], raw[5], raw[3]];

            var speciesName = strings.Species[pkm.Species];
            var gameName = typeof(T).Name switch
            {
                "PK8" => "SWSH",
                "PA8" => "PLA",
                "PB8" => "BDSP",
                "PK9" => "SV",
                "PA9" => "PLZA",
                "PB7" => "LGPE",
                _ => "Unknown",
            };

            return new CatalogDetail(
                FileName: safeName,
                Species: speciesName,
                DexNumber: pkm.Species,
                Form: ShowdownParsing.GetStringFromForm(pkm.Form, strings, pkm.Species, pkm.Context),
                IsShiny: pkm.IsShiny,
                Game: gameName,
                Level: pkm.CurrentLevel,
                Nickname: pkm.IsNicknamed ? pkm.Nickname : speciesName,
                Gender: GameInfo.GenderSymbolASCII[pkm.Gender],
                Nature: strings.natures[(int)pkm.Nature],
                Ability: strings.abilitylist[pkm.Ability],
                Moves: [.. moves],
                Stats: [pkm.Stat_HPMax, pkm.Stat_ATK, pkm.Stat_DEF, pkm.Stat_SPA, pkm.Stat_SPD, pkm.Stat_SPE],
                Evs: Reorder(evs),
                Ivs: Reorder(ivs),
                OriginGame: GameInfo.GetVersionName(pkm.Version),
                HasHomeTracker: pkm is IHomeTrack { HasTracker: true });
        }
        catch
        {
            return null;
        }
    }

    public WebTradeSubmitResult SubmitFileTrade(string trainerName, string fileName, string? appUserId)
    {
        try
        {
            // Sanitize: strip any path components to prevent traversal
            var safeName = Path.GetFileName(fileName);
            var filePath = Path.Combine(CatalogFolder, safeName);

            if (!File.Exists(filePath))
                return Fail("Pokémon file not found in catalog.");

            var bytes = File.ReadAllBytes(filePath);
            var prefer = EntityFileExtension.GetContextFromExtension(filePath);
            var pkm = EntityFormat.GetFromBytes(bytes, prefer);
            if (pkm == null)
                return Fail("Could not read Pokémon file.");

            var converted = EntityConverter.ConvertToType(pkm, typeof(T), out _);
            if (converted is not T pk)
                return Fail("Could not convert this Pokémon to the correct game format.");

            var la = new LegalityAnalysis(pk);
            if (!la.Valid)
                return Fail($"This Pokémon file is not legal: {la.Report()}");

            var enc = la.EncounterOriginal;
            if (!pk.CanBeTraded())
                return Fail("This Pokémon cannot be traded.");

            var legality = _hub.Config.Legality;
            if (legality.DisallowNonNatives && (enc.Context != pk.Context || pk.GO))
                return Fail($"{typeof(T).Name} is not native to this game.");
            if (legality.DisallowTracked && pk is IHomeTrack { HasTracker: true })
                return Fail("This Pokémon already has a HOME Tracker and cannot be traded.");

            pk.ResetPartyStats();

            return EnqueuePokemon(pk, trainerName, appUserId);
        }
        catch (Exception ex)
        {
            LogUtil.LogSafe(ex, "WebTradeHub");
            return Fail($"Error: {ex.Message}");
        }
    }

    // Shared by SubmitShowdownTrade and CheckShowdownLegality so the
    // "does this Showdown Set produce something tradeable" logic lives in
    // exactly one place. A non-null FailReason means Pk/La should be
    // ignored (La may still be set, for callers that want the report).
    private (T? Pk, LegalityAnalysis? La, string SpeciesName, string? FailReason) TryBuildLegalShowdown(string showdownSet)
    {
        var set = new ShowdownSet(showdownSet);
        if (set.Species is 0)
            return (null, null, "", "Could not identify Pokémon species. Check your Showdown Set.");

        if (set.InvalidLines.Count > 0)
        {
            var lines = string.Join(", ", set.InvalidLines.Take(3).Select(l => l.ToString()));
            return (null, null, "", $"Invalid lines in Showdown Set: {lines}");
        }

        var template = AutoLegalityWrapper.GetTemplate(set);
        var sav = AutoLegalityWrapper.GetTrainerInfo<T>();
        var pkm = sav.GetLegal(template, out var result);
        var specName = GameInfo.Strings.Species[template.Species];

        var la = new LegalityAnalysis(pkm);
        var converted = EntityConverter.ConvertToType(pkm, typeof(T), out _) ?? pkm;

        if (converted is not T pk || !la.Valid)
        {
            var reason = result switch
            {
                "Timeout" => $"That {specName} set took too long to generate.",
                "VersionMismatch" => "PKHeX and Auto-Legality Mod version mismatch.",
                _ => $"Could not create a legal {specName} from that set.",
            };
            if (result == "Failed")
                reason += " " + AutoLegalityWrapper.GetLegalizationHint(template, sav, pkm);
            return (null, la, specName, reason);
        }

        var enc = la.EncounterOriginal;
        if (!pk.CanBeTraded())
            return (null, la, specName, "This Pokémon cannot be traded.");

        var legality = _hub.Config.Legality;
        if (legality.DisallowNonNatives && (enc.Context != pk.Context || pk.GO))
            return (null, la, specName, $"{typeof(T).Name} is not native to this game.");
        if (legality.DisallowTracked && pk is IHomeTrack { HasTracker: true })
            return (null, la, specName, "This Pokémon already has a HOME Tracker and cannot be traded.");

        return (pk, la, specName, null);
    }

    public LegalityCheckResult CheckShowdownLegality(string showdownSet)
    {
        try
        {
            var (pk, _, specName, failReason) = TryBuildLegalShowdown(showdownSet);
            if (failReason is not null || pk is null)
                return new LegalityCheckResult(false, failReason ?? "Could not build a legal Pokémon from that set.", specName);

            var shinyText = pk.IsShiny ? "Shiny " : "";
            return new LegalityCheckResult(true, $"Legal! Ready to trade: {shinyText}{specName} (Lv. {pk.CurrentLevel}).", specName);
        }
        catch (Exception ex)
        {
            LogUtil.LogSafe(ex, "WebTradeHub");
            return new LegalityCheckResult(false, $"Error: {ex.Message}", null);
        }
    }

    public WebTradeSubmitResult SubmitShowdownTrade(string trainerName, string showdownSet, string? appUserId)
    {
        try
        {
            var (pk, _, _, failReason) = TryBuildLegalShowdown(showdownSet);
            if (failReason is not null || pk is null)
                return Fail(failReason ?? "Could not build a legal Pokémon from that set.");

            pk.ResetPartyStats();

            return EnqueuePokemon(pk, trainerName, appUserId);
        }
        catch (Exception ex)
        {
            LogUtil.LogSafe(ex, "WebTradeHub");
            return Fail($"Error: {ex.Message}");
        }
    }

    private WebTradeSubmitResult EnqueuePokemon(T pk, string trainerName, string? appUserId)
    {
        var uid = (ulong)Interlocked.Increment(ref _userIdBase);
        var sessionNum = Interlocked.Increment(ref _sessionCounter);
        var sessionId = $"web-{sessionNum:X8}";
        var code = _hub.Config.Trade.GetRandomTradeCode();

        var notifier = new WebTradeNotifier<T>(sessionId, _sessions);
        var trainer = new PokeTradeTrainerInfo(trainerName, uid);
        var detail = new PokeTradeDetail<T>(pk, trainer, notifier, PokeTradeType.Specific, code);
        var entry = new TradeEntry<T>(detail, uid, PokeRoutineType.LinkTrade, trainerName, detail.UniqueTradeID);

        var info = _hub.Queues.Info;
        var addResult = info.AddToTradeQueue(entry, uid);

        if (addResult == QueueResultAdd.AlreadyInQueue)
            return Fail("You are already in the queue.");

        var position = info.CheckPosition(uid, detail.UniqueTradeID, PokeRoutineType.LinkTrade);
        var posNum = position.InQueue ? position.Position : 1;
        var speciesName = GameInfo.Strings.Species[pk.Species];

        _sessions[sessionId] = new WebSessionData(uid, "Queued",
            $"In queue at position {posNum}. Your trade code is {code:0000 0000}.", posNum, code,
            appUserId, speciesName, pk.IsShiny, pk.CurrentLevel, DateTime.UtcNow.ToString("o"));

        return new WebTradeSubmitResult(true, sessionId, code, posNum,
            $"Added to queue at position {posNum}! Trade code: {code:0000 0000}");
    }

    public bool RemoveTrade(string sessionId, out string message)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            message = "Session not found.";
            return false;
        }

        var result = _hub.Queues.Info.ClearTrade(session.UserId);
        _sessions.TryRemove(sessionId, out _);

        message = result switch
        {
            QueueResultRemove.Removed => "Removed from queue.",
            QueueResultRemove.CurrentlyProcessing => "Trade is currently processing and cannot be removed.",
            QueueResultRemove.CurrentlyProcessingRemoved => "Removed while processing.",
            QueueResultRemove.NotInQueue => "Not currently in queue.",
            _ => "Unknown result.",
        };

        return result is QueueResultRemove.Removed or QueueResultRemove.CurrentlyProcessingRemoved;
    }

    public WebSessionData GetStatus(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            return new WebSessionData(0, "NotFound", "Session not found.", 0, 0, null, "", false, 0, "");

        if (session.Status == "Queued")
        {
            // Web trades never set a custom UniqueTradeID (PokeTradeDetail
            // defaults it to 0) — match that here so the lookup succeeds.
            var pos = _hub.Queues.Info.CheckPosition(session.UserId, 0, PokeRoutineType.LinkTrade);
            if (pos.InQueue && pos.Position != session.Position)
            {
                var updated = session with
                {
                    Position = pos.Position,
                    Message = $"In queue at position {pos.Position}. Your trade code is {session.TradeCode:0000 0000}.",
                };
                _sessions[sessionId] = updated;
                return updated;
            }
        }

        return session;
    }

    public string[] GetQueueList()
        => _hub.Queues.Info.GetUserList("{3} — {4} (#{0})")
            .Take(20)
            .ToArray();

    private static WebTradeSubmitResult Fail(string msg)
        => new(false, null, 0, 0, msg);
}
