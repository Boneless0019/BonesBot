using PKHeX.Core;
using SkiaSharp;
using SysBot.Base;
using SysBot.Pokemon.Helpers;
using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;

namespace SysBot.Pokemon.Giveaway;

/// <summary>
/// FORK ADDITION: Downloads the HOME-style picture for a Pokémon (the same pictures the Discord trade embeds use)
/// and keeps a copy on disk, so each picture is only downloaded once.
/// </summary>
public static class SpriteCache
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public static async Task<SKBitmap?> GetAsync(PKM pk, string cacheFolder)
    {
        try
        {
            var url = TradeExtensions<PK9>.PokeImg(pk.Clone(), false, true);
            Directory.CreateDirectory(cacheFolder);
            var file = Path.Combine(cacheFolder, Path.GetFileName(new Uri(url).AbsolutePath));
            if (!File.Exists(file))
            {
                var bytes = await Http.GetByteArrayAsync(url).ConfigureAwait(false);
                await File.WriteAllBytesAsync(file, bytes).ConfigureAwait(false);
            }
            return SKBitmap.Decode(file);
        }
        catch (Exception ex)
        {
            LogUtil.LogError($"Could not load the Pokémon picture for the giveaway card: {ex.Message}", "Giveaway");
            return null;
        }
    }
}
