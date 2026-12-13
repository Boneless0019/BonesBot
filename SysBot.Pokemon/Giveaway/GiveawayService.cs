using PKHeX.Core;
using SysBot.Base;
using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SysBot.Pokemon.Giveaway;

/// <summary>
/// FORK ADDITION: Glue for week-long giveaways. The normal idle distribution does the trading;
/// this decides whether distribution may run right now (giveaway window), and after each finished
/// distribution trade it saves a clip, draws a summary card and posts the card to a Discord webhook.
/// </summary>
public static class GiveawayService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private static readonly SemaphoreSlim Lock = new(1, 1);
    private static readonly object AttachGate = new();
    private static PokeTradeHubConfig? Config;
    private static ClipRecorder? Recorder;
    private static bool LoggedEnded;

    private static GiveawaySettings? Settings => Config?.Giveaway;

    private static string Root => Path.Combine(AppContext.BaseDirectory, "giveaway");
    private static string CardFolder => string.IsNullOrWhiteSpace(Settings?.CardFolder) ? Path.Combine(Root, "cards") : Settings!.CardFolder;
    private static string ClipFolder => string.IsNullOrWhiteSpace(Settings?.ClipFolder) ? Path.Combine(Root, "clips") : Settings!.ClipFolder;
    private static string CountFile => Path.Combine(Root, "trade-count.json");

    /// <summary>Lets the service read the bot's settings. Safe to call many times.</summary>
    public static void Attach(PokeTradeHubConfig config)
    {
        lock (AttachGate)
        {
            if (Config != null)
                return;
            Config = config;
            Recorder = new ClipRecorder(config.Giveaway, Path.Combine(Root, "buffer"));
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Recorder?.Dispose();
        }
    }

    /// <summary>
    /// False when a giveaway is on but hasn't started yet or has ended, so the bot stops handing out Pokémon.
    /// Always true when the giveaway feature is off (normal distribution behaviour).
    /// </summary>
    public static bool AllowDistribution(PokeTradeHubConfig config)
    {
        Attach(config);
        var g = config.Giveaway;
        if (!g.Enabled)
            return true;

        var now = DateTime.Now;
        if (g.IsLiveNow(now))
        {
            LoggedEnded = false;
            Recorder?.EnsureRunning();
            return true;
        }

        if (!LoggedEnded)
        {
            LoggedEnded = true;
            var why = g.End is { } end && now >= end ? $"ended at {end:g}" : $"starts at {g.Start:g}";
            LogUtil.LogInfo($"Giveaway '{g.Title}' {why}. Not handing out Pokémon right now.", "Giveaway");
        }
        return false;
    }

    /// <summary>Called when a distribution trade finishes. Runs in the background so the bot can move on.</summary>
    public static void OnDistributionTradeFinished(PKM given, int linkCode)
    {
        var g = Settings;
        if (g is not { Enabled: true })
            return;
        var copy = given.Clone();
        _ = Task.Run(() => HandleAsync(copy, linkCode));
    }

    private static async Task HandleAsync(PKM pk, int linkCode)
    {
        await Lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var g = Settings!;
            var number = NextTradeNumber();
            var species = GameInfo.GetStrings("en").Species[pk.Species];
            var stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            var baseName = $"{stamp}_trade{number:D4}_{species}";

            // 1) Clip (if recording is on).
            var clip = await (Recorder?.SaveClipAsync(Path.Combine(ClipFolder, baseName + ".mp4")) ?? Task.FromResult<string?>(null)).ConfigureAwait(false);
            if (clip != null)
                LogUtil.LogInfo($"Saved trade clip: {clip}", "Giveaway");

            // 2) Card.
            var info = new GiveawayCardInfo(g.Title, g.Description, g.FooterText,
                g.ShowCodeOnCard && Config!.Distribution is { NoCodeDistribution: false, RandomCode: false } ? GiveawayCard.FormatCode(linkCode) : null,
                number, g.Start, g.End);
            using var sprite = await SpriteCache.GetAsync(pk, Path.Combine(Root, "sprites")).ConfigureAwait(false);
            var png = GiveawayCard.RenderPng(pk, info, sprite);
            Directory.CreateDirectory(CardFolder);
            var cardFile = Path.Combine(CardFolder, baseName + ".png");
            await File.WriteAllBytesAsync(cardFile, png).ConfigureAwait(false);
            LogUtil.LogInfo($"Saved giveaway card: {cardFile}", "Giveaway");

            // 3) Post the card to Discord.
            if (!string.IsNullOrWhiteSpace(g.DiscordWebhookUrl) && (g.PostEveryTrade || number == 1))
                await PostCardAsync(g.DiscordWebhookUrl, $"**{g.Title}** · Trade #{number}: {(pk.IsShiny ? "shiny " : "")}{species} sent!", png, baseName + ".png").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogUtil.LogError($"Giveaway card or clip failed: {ex.Message}", "Giveaway");
        }
        finally
        {
            Lock.Release();
        }
    }

    /// <summary>Renders a card without trading, e.g. to preview how it looks before the giveaway starts.</summary>
    public static async Task<byte[]> RenderPreviewAsync(PKM pk, GiveawaySettings g, int linkCode, string spriteFolder)
    {
        using var sprite = await SpriteCache.GetAsync(pk, spriteFolder).ConfigureAwait(false);
        var info = new GiveawayCardInfo(g.Title, g.Description, g.FooterText, g.ShowCodeOnCard ? GiveawayCard.FormatCode(linkCode) : null, 1, g.Start, g.End);
        return GiveawayCard.RenderPng(pk, info, sprite);
    }

    private static async Task PostCardAsync(string webhook, string message, byte[] png, string fileName)
    {
        using var form = new MultipartFormDataContent();
        var payload = JsonSerializer.Serialize(new { content = message, allowed_mentions = new { parse = Array.Empty<string>() } });
        form.Add(new StringContent(payload), "payload_json");
        var file = new ByteArrayContent(png);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "files[0]", fileName);
        using var resp = await Http.PostAsync(webhook, form).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            LogUtil.LogError($"Discord didn't accept the card (HTTP {(int)resp.StatusCode}). Check the webhook link.", "Giveaway");
    }

    private static int NextTradeNumber()
    {
        Directory.CreateDirectory(Root);
        var count = 0;
        try
        {
            if (File.Exists(CountFile))
                count = JsonSerializer.Deserialize<TradeCount>(File.ReadAllText(CountFile))?.Count ?? 0;
        }
        catch { /* start again from 0 if the file is damaged */ }
        count++;
        File.WriteAllText(CountFile, JsonSerializer.Serialize(new TradeCount(count)));
        return count;
    }

    private sealed record TradeCount(int Count);
}
