# Giveaway mode

Runs one Pokémon on one Link Trade code for a set window (for example a week), on top of the normal idle distribution.

After each distribution trade it:
- renders a summary card (sprite, shiny badge, level, nature, ability, types, Tera type, IVs, moves, ball, origin game, description)
- posts the card to a Discord webhook (optional)
- saves the last minute of the Switch screen as an MP4 from a SysDVR RTSP stream using ffmpeg (optional)

## Setup
1. Install SysDVR on the Switch in Simple network mode (RTSP, `rtsp://<switch-ip>:6666/`). Hold Capture in the game to check it can be recorded.
2. Install ffmpeg on the bot PC and put it on the PATH (or set `FfmpegPath`).
3. Put the giveaway file in the distribution folder and set `Distribution.TradeCode`.
4. In `Giveaway` settings set Title, Description, Start, End, `SysDvrUrl`, and `DiscordWebhookUrl`.
5. Turn on `Enabled`, then `RecordingEnabled` once a test trade looks right.

Cards go to `giveaway/cards`, clips to `giveaway/clips`, and the trade count to `giveaway/trade-count.json` next to the bot.
Everything is off by default.
