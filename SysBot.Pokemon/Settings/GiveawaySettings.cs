using System;
using System.ComponentModel;

namespace SysBot.Pokemon;

// FORK ADDITION: Week-long giveaways. Uses the normal idle distribution (DistributeFolder + Distribution Trade Code)
// and adds a start/end window, a summary card per traded Pokémon, and an optional video clip of each trade.
public class GiveawaySettings
{
    private const string Giveaway = nameof(Giveaway);
    private const string Card = nameof(Card);
    private const string Recording = nameof(Recording);

    public override string ToString() => "Giveaway Settings";

    // ----- Giveaway -----

    [Category(Giveaway), Description("Turn the giveaway on. When on, idle distribution only runs between Start and End, and every finished distribution trade makes a summary card (and a clip, if recording is on)."), DisplayName("Giveaway On")]
    public bool Enabled { get; set; }

    [Category(Giveaway), Description("Name of the giveaway shown at the top of each card. Example: Shiny Darkrai Week"), DisplayName("Giveaway Name")]
    public string Title { get; set; } = "Giveaway";

    [Category(Giveaway), Description("A short description of the Pokémon, shown on each card. Keep it to one or two sentences."), DisplayName("Short Description")]
    public string Description { get; set; } = string.Empty;

    [Category(Giveaway), Description("When the giveaway starts, in this PC's local time. Leave empty to start right away."), DisplayName("Start")]
    public DateTime? Start { get; set; }

    [Category(Giveaway), Description("When the giveaway ends, in this PC's local time. After this the bot stops handing out Pokémon. Leave empty to run until you turn it off."), DisplayName("End")]
    public DateTime? End { get; set; }

    [Category(Giveaway), Description("Show the Link Trade code on the card so people know how to join."), DisplayName("Show Code On Card")]
    public bool ShowCodeOnCard { get; set; } = true;

    [Category(Giveaway), Description("Server or channel name shown at the bottom of each card."), DisplayName("Footer Text")]
    public string FooterText { get; set; } = "Boneless Pizza Planet";

    // ----- Card -----

    [Category(Card), Description("Folder where summary cards are saved. Leave empty to use a 'giveaway/cards' folder next to the bot."), DisplayName("Card Folder")]
    public string CardFolder { get; set; } = string.Empty;

    [Category(Card), Description("Discord webhook link for the channel where cards are posted (Channel settings > Integrations > Webhooks > Copy Webhook URL). Leave empty to only save cards on this PC."), DisplayName("Discord Webhook For Cards")]
    public string DiscordWebhookUrl { get; set; } = string.Empty;

    [Category(Card), Description("Post one card per trade. When off, the card is only posted once (for the first trade) and saved for the rest."), DisplayName("Post Every Trade")]
    public bool PostEveryTrade { get; set; } = true;

    // ----- Recording -----

    [Category(Recording), Description("Record a clip of each trade from SysDVR. Needs SysDVR on the Switch (Simple network mode) and ffmpeg on this PC."), DisplayName("Recording On")]
    public bool RecordingEnabled { get; set; }

    [Category(Recording), Description("The SysDVR stream address. Open SysDVR Settings on the Switch, pick Simple network mode, and use rtsp://<Switch IP>:6666/"), DisplayName("SysDVR Address")]
    public string SysDvrUrl { get; set; } = "rtsp://192.168.1.50:6666/";

    [Category(Recording), Description("Full path to ffmpeg.exe. Leave as 'ffmpeg' if ffmpeg is on your PATH."), DisplayName("ffmpeg Path")]
    public string FfmpegPath { get; set; } = "ffmpeg";

    [Category(Recording), Description("How many seconds before the trade finished to keep in each clip."), DisplayName("Clip Length (seconds)")]
    public int ClipSeconds { get; set; } = 60;

    [Category(Recording), Description("Folder where trade clips are saved. Leave empty to use a 'giveaway/clips' folder next to the bot."), DisplayName("Clip Folder")]
    public string ClipFolder { get; set; } = string.Empty;

    /// <summary>True when a giveaway is on and the current time is inside its window.</summary>
    public bool IsLiveNow(DateTime now) => Enabled && (Start is null || now >= Start) && (End is null || now < End);
}
