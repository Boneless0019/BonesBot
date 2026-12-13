using PKHeX.Core;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace SysBot.Pokemon.Giveaway;

/// <summary>What goes on a card besides the Pokémon itself.</summary>
public sealed record GiveawayCardInfo(
    string Title,
    string Description,
    string Footer,
    string? LinkCode,
    int TradeNumber,
    DateTime? Start,
    DateTime? End);

/// <summary>
/// FORK ADDITION: Draws a 1200x675 summary card for one Pokémon (species, shiny, level, nature, ability,
/// types, Tera type, ball, origin game, OT/ID, IVs with hyper training, moves, and a short description).
/// Uses SkiaSharp so it renders the same on Windows and Linux.
/// </summary>
public static class GiveawayCard
{
    public const int Width = 1200;
    public const int Height = 675;

    private static readonly SKColor Background = new(0x14, 0x12, 0x1C);
    private static readonly SKColor Panel = new(0x1F, 0x1C, 0x2B);
    private static readonly SKColor TextMain = new(0xF4, 0xF2, 0xF8);
    private static readonly SKColor TextDim = new(0xA8, 0xA3, 0xB8);
    private static readonly SKColor Gold = new(0xF5, 0xC5, 0x42);

    // Main-series type colours, indexed by PKHeX type id (Normal = 0 ... Fairy = 17, Stellar = 18).
    private static readonly SKColor[] TypeColors =
    [
        new(0x9F, 0xA1, 0x9F), new(0xFF, 0x80, 0x00), new(0x81, 0xB9, 0xEF), new(0x91, 0x41, 0xCB),
        new(0x91, 0x51, 0x21), new(0xAF, 0xA9, 0x81), new(0x91, 0xA1, 0x19), new(0x70, 0x41, 0x70),
        new(0x60, 0xA1, 0xB8), new(0xE6, 0x28, 0x29), new(0x29, 0x80, 0xEF), new(0x3F, 0xA1, 0x29),
        new(0xFA, 0xC0, 0x00), new(0xEF, 0x41, 0x79), new(0x3D, 0xCE, 0xF3), new(0x50, 0x60, 0xE1),
        new(0x62, 0x4D, 0x4E), new(0xEF, 0x71, 0xEF), new(0x40, 0xB5, 0xA5),
    ];

    private static readonly string[] StatNames = ["HP", "Atk", "Def", "SpA", "SpD", "Spe"];

    /// <summary>Lightens dark colours (like Dark or Ghost) so text in that colour is easy to read on the dark card.</summary>
    private static SKColor Readable(SKColor color)
    {
        color.ToHsl(out var h, out var sat, out var l);
        return l >= 62 ? color : SKColor.FromHsl(h, Math.Max(sat, 35), 68);
    }

    public static SKColor TypeColor(int type) => (uint)type < TypeColors.Length ? TypeColors[type] : TypeColors[0];

    /// <summary>Renders the card and returns PNG bytes.</summary>
    public static byte[] RenderPng(PKM pk, GiveawayCardInfo info, SKBitmap? sprite)
    {
        using var surface = SKSurface.Create(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        Draw(surface.Canvas, pk, info, sprite);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static void Draw(SKCanvas c, PKM pk, GiveawayCardInfo info, SKBitmap? sprite)
    {
        var s = GameInfo.GetStrings("en");
        var pi = pk.PersonalInfo;
        var type1 = pi.Type1;
        var type2 = pi.Type2;
        var accent = TypeColor(type1);

        c.Clear(Background);

        // Glow behind the Pokémon, in its main type colour.
        using (var glow = new SKPaint { IsAntialias = true })
        {
            glow.Shader = SKShader.CreateRadialGradient(new SKPoint(280, 350), 330,
                [accent.WithAlpha(150), accent.WithAlpha(40), Background.WithAlpha(0)], [0f, 0.6f, 1f], SKShaderTileMode.Clamp);
            c.DrawCircle(280, 350, 330, glow);
        }

        // Right-hand panel.
        using (var panel = new SKPaint { Color = Panel, IsAntialias = true })
            c.DrawRoundRect(new SKRoundRect(new SKRect(540, 96, 1168, 612), 22), panel);

        // Header: giveaway name, dates and trade number.
        DrawText(c, info.Title.ToUpperInvariant(), 36, 58, 30, TextMain, bold: true);
        var dates = FormatDates(info.Start, info.End);
        if (dates.Length > 0)
            DrawText(c, dates, 38, 86, 18, TextDim);
        if (info.TradeNumber > 0)
            DrawText(c, $"Trade #{info.TradeNumber}", Width - 36, 58, 24, Readable(accent), bold: true, align: SKTextAlign.Right);

        // Sprite (or a simple Poké Ball if the picture could not be loaded).
        var spriteRect = new SKRect(70, 130, 490, 540);
        if (sprite != null)
        {
            using var sp = new SKPaint { IsAntialias = true };
            c.DrawImage(SKImage.FromBitmap(sprite), FitInside(sprite.Width, sprite.Height, spriteRect), new SKSamplingOptions(SKCubicResampler.Mitchell), sp);
        }
        else
        {
            DrawPokeBall(c, spriteRect.MidX, spriteRect.MidY, 130);
        }

        if (pk.IsShiny)
            DrawShinyBadge(c, 60, 118);

        // Description under the Pokémon.
        if (!string.IsNullOrWhiteSpace(info.Description))
            DrawWrapped(c, info.Description, 40, 572, 470, 18, TextDim, maxLines: 3, italic: true);

        // Name, gender, level, nature, ability.
        float x = 572;
        var name = s.Species[pk.Species];
        if (pk.Form != 0)
        {
            var forms = FormConverter.GetFormList(pk.Species, s.types, s.forms, GameInfo.GenderSymbolASCII, pk.Context);
            if (pk.Form < forms.Length && !string.IsNullOrWhiteSpace(forms[pk.Form]))
                name += $" ({forms[pk.Form]})";
        }
        var nameWidth = DrawText(c, name, x, 160, 48, TextMain, bold: true);
        if (pk.Gender is 0 or 1)
            DrawGender(c, pk.Gender == 0, x + nameWidth + 30, 142);

        var ability = pk.Ability < s.Ability.Count ? s.Ability[pk.Ability] : "";
        DrawText(c, $"Lv. {pk.CurrentLevel}   ·   {s.Natures[(int)pk.Nature]}   ·   {ability}", x, 196, 22, TextDim);

        // Types and Tera type.
        float px = x;
        px += DrawPill(c, s.types[type1], px, 214, TypeColor(type1), SKColors.White, 18) + 8;
        if (type2 != type1)
            px += DrawPill(c, s.types[type2], px, 214, TypeColor(type2), SKColors.White, 18) + 8;
        if (pk is ITeraType tera)
        {
            var tt = (int)tera.TeraType;
            var teraName = tt == 99 ? "Stellar" : (uint)tt < s.types.Length ? s.types[tt] : "?";
            DrawPill(c, $"Tera {teraName}", px + 6, 214, Panel, Readable(TypeColor(tt == 99 ? 18 : tt)), 18, outline: Readable(TypeColor(tt == 99 ? 18 : tt)));
        }

        // Info grid.
        var ball = pk.Ball < s.balllist.Length ? s.balllist[pk.Ball] : "";
        var game = (int)pk.Version < s.gamelist.Length ? s.gamelist[(int)pk.Version] : pk.Version.ToString();
        DrawField(c, "Ball", ball, x, 272);
        DrawField(c, "Caught in", string.IsNullOrWhiteSpace(game) ? pk.Version.ToString() : $"Pokémon {game}", x + 300, 272);
        DrawField(c, "Trainer", pk.OriginalTrainerName, x, 326);
        DrawField(c, "ID", pk.DisplayTID.ToString(pk.TrainerIDDisplayFormat == TrainerIDFormat.SixDigit ? "D6" : "D5"), x + 300, 326);

        // IVs.
        Span<int> ivs = stackalloc int[6];
        pk.GetIVs(ivs);
        var ht = pk is IHyperTrain h ? new[] { h.HT_HP, h.HT_ATK, h.HT_DEF, h.HT_SPA, h.HT_SPD, h.HT_SPE } : new bool[6];
        // Display order HP, Atk, Def, SpA, SpD, Spe (PKHeX stores Speed 4th).
        int[] order = [0, 1, 2, 4, 5, 3];
        DrawText(c, "IVs", x, 392, 13, TextDim, bold: true);
        for (int i = 0; i < 6; i++)
        {
            int idx = order[i];
            int iv = ivs[idx];
            bool trained = ht[i];
            float y = 400 + (i * 21);
            DrawText(c, StatNames[i], x, y + 14, 16, TextDim);
            var bar = new SKRect(x + 52, y + 3, x + 52 + 320, y + 16);
            using (var bg = new SKPaint { Color = new SKColor(0x2E, 0x2A, 0x3D), IsAntialias = true })
                c.DrawRoundRect(new SKRoundRect(bar, 7), bg);
            var value = trained ? 31 : iv;
            var fill = new SKRect(bar.Left, bar.Top, bar.Left + (bar.Width * value / 31f), bar.Bottom);
            if (fill.Width > 0)
            {
                using var fg = new SKPaint { Color = value == 31 ? Gold : accent, IsAntialias = true };
                c.DrawRoundRect(new SKRoundRect(fill, 7), fg);
            }
            DrawText(c, trained ? $"{iv} → 31" : iv.ToString(), bar.Right + 12, y + 15, 16, TextMain, bold: value == 31);
            if (trained)
                DrawText(c, "Hyper Trained", bar.Right + 96, y + 15, 13, Gold);
        }

        // Moves.
        DrawText(c, "MOVES", x, 548, 13, TextDim, bold: true);
        var moves = new[] { pk.Move1, pk.Move2, pk.Move3, pk.Move4 }.Where(m => m != 0).ToArray();
        for (int i = 0; i < moves.Length; i++)
        {
            var mtype = MoveInfo.GetType(moves[i], pk.Context);
            float mx = x + ((i % 2) * 290);
            float my = 554 + ((i / 2) * 24);
            using var dot = new SKPaint { Color = TypeColor(mtype), IsAntialias = true };
            c.DrawCircle(mx + 6, my + 9, 6, dot);
            DrawText(c, s.Move[moves[i]], mx + 20, my + 15, 18, TextMain);
        }

        // Footer: server name and link code.
        using (var line = new SKPaint { Color = new SKColor(0x2E, 0x2A, 0x3D), StrokeWidth = 2 })
            c.DrawLine(36, 640, Width - 36, 640, line);
        DrawText(c, info.Footer, 36, 664, 18, TextDim, bold: true);
        if (!string.IsNullOrWhiteSpace(info.LinkCode))
            DrawText(c, $"Link Trade code  {info.LinkCode}", Width - 36, 664, 18, TextMain, bold: true, align: SKTextAlign.Right);
    }

    public static string FormatCode(int code)
    {
        var digits = code.ToString("D8");
        return $"{digits[..4]} {digits[4..]}";
    }

    private static string FormatDates(DateTime? start, DateTime? end)
    {
        if (start is null && end is null)
            return string.Empty;
        if (start is { } a && end is { } b)
            return $"{a:MMM d} – {b:MMM d, yyyy}";
        if (end is { } e)
            return $"Until {e:MMM d, yyyy}";
        return $"From {start:MMM d, yyyy}";
    }

    private static SKRect FitInside(int w, int h, SKRect box)
    {
        var scale = Math.Min(box.Width / w, box.Height / h);
        var dw = w * scale;
        var dh = h * scale;
        return SKRect.Create(box.MidX - (dw / 2), box.MidY - (dh / 2), dw, dh);
    }

    private static void DrawField(SKCanvas c, string label, string value, float x, float y)
    {
        DrawText(c, label.ToUpperInvariant(), x, y, 13, TextDim, bold: true);
        DrawText(c, value, x, y + 26, 22, TextMain);
    }

    private static float DrawPill(SKCanvas c, string text, float x, float top, SKColor fill, SKColor textColor, float size, SKColor? outline = null)
    {
        using var font = MakeFont(size, bold: true);
        var w = font.MeasureText(text) + (size * 1.2f);
        var rect = new SKRect(x, top, x + w, top + (size * 1.75f));
        using (var p = new SKPaint { Color = fill, IsAntialias = true })
            c.DrawRoundRect(new SKRoundRect(rect, rect.Height / 2), p);
        if (outline is { } o)
        {
            using var op = new SKPaint { Color = o, IsAntialias = true, IsStroke = true, StrokeWidth = 2 };
            c.DrawRoundRect(new SKRoundRect(rect, rect.Height / 2), op);
        }
        using var tp = new SKPaint { Color = textColor, IsAntialias = true };
        c.DrawText(text, rect.MidX, rect.MidY + (size * 0.36f), SKTextAlign.Center, font, tp);
        return w;
    }

    /// <summary>Draws ♂ or ♀ as shapes, so it looks the same whatever fonts the PC has.</summary>
    private static void DrawGender(SKCanvas c, bool male, float cx, float cy)
    {
        var color = male ? new SKColor(0x6A, 0xAE, 0xFF) : new SKColor(0xFF, 0x7E, 0xB6);
        using var p = new SKPaint { Color = color, IsAntialias = true, IsStroke = true, StrokeWidth = 4.5f, StrokeCap = SKStrokeCap.Round };
        const float r = 11;
        if (male)
        {
            c.DrawCircle(cx - 3, cy + 3, r, p);
            c.DrawLine(cx + 5, cy - 5, cx + 15, cy - 15, p);
            c.DrawLine(cx + 6, cy - 15, cx + 15, cy - 15, p);
            c.DrawLine(cx + 15, cy - 15, cx + 15, cy - 6, p);
        }
        else
        {
            c.DrawCircle(cx, cy - 4, r, p);
            c.DrawLine(cx, cy + 7, cx, cy + 22, p);
            c.DrawLine(cx - 7, cy + 15, cx + 7, cy + 15, p);
        }
    }

    /// <summary>Gold "SHINY" badge with a drawn star (no font needed for the star).</summary>
    private static void DrawShinyBadge(SKCanvas c, float x, float top)
    {
        const float size = 20;
        using var font = MakeFont(size, bold: true);
        const string label = "SHINY";
        var w = font.MeasureText(label) + 58;
        var rect = new SKRect(x, top, x + w, top + 36);
        using (var bg = new SKPaint { Color = Gold, IsAntialias = true })
            c.DrawRoundRect(new SKRoundRect(rect, 18), bg);
        var ink = new SKColor(0x2A, 0x20, 0x05);
        using (var star = new SKPaint { Color = ink, IsAntialias = true })
        using (var path = new SKPath())
        {
            float scx = x + 22, scy = rect.MidY, ro = 10, ri = 4.2f;
            for (int i = 0; i < 10; i++)
            {
                var ang = (Math.PI / 5 * i) - (Math.PI / 2);
                var rr = i % 2 == 0 ? ro : ri;
                var pt = new SKPoint(scx + (float)(rr * Math.Cos(ang)), scy + (float)(rr * Math.Sin(ang)));
                if (i == 0) path.MoveTo(pt); else path.LineTo(pt);
            }
            path.Close();
            c.DrawPath(path, star);
        }
        DrawText(c, label, x + 40, rect.MidY + 7, size, ink, bold: true);
    }

    private static void DrawPokeBall(SKCanvas c, float cx, float cy, float r)
    {
        using var top = new SKPaint { Color = new SKColor(0xE6, 0x3B, 0x3B), IsAntialias = true };
        using var bottom = new SKPaint { Color = new SKColor(0xEE, 0xEE, 0xEE), IsAntialias = true };
        using var dark = new SKPaint { Color = new SKColor(0x22, 0x22, 0x22), IsAntialias = true, IsStroke = true, StrokeWidth = r / 8 };
        c.DrawCircle(cx, cy, r, bottom);
        c.DrawArc(new SKRect(cx - r, cy - r, cx + r, cy + r), 180, 180, true, top);
        c.DrawLine(cx - r, cy, cx + r, cy, dark);
        c.DrawCircle(cx, cy, r, dark);
        c.DrawCircle(cx, cy, r / 4, bottom);
        c.DrawCircle(cx, cy, r / 4, dark);
    }

    private static float DrawText(SKCanvas c, string text, float x, float y, float size, SKColor color, bool bold = false, SKTextAlign align = SKTextAlign.Left, bool italic = false)
    {
        using var font = MakeFont(size, bold, italic);
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        c.DrawText(text, x, y, align, font, paint);
        return font.MeasureText(text);
    }

    private static void DrawWrapped(SKCanvas c, string text, float x, float y, float maxWidth, float size, SKColor color, int maxLines, bool italic)
    {
        using var font = MakeFont(size, false, italic);
        var lines = new List<string>();
        var current = string.Empty;
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var test = current.Length == 0 ? word : $"{current} {word}";
            if (font.MeasureText(test) > maxWidth && current.Length > 0)
            {
                lines.Add(current);
                current = word;
            }
            else
            {
                current = test;
            }
        }
        if (current.Length > 0)
            lines.Add(current);
        if (lines.Count > maxLines)
        {
            lines = lines.Take(maxLines).ToList();
            lines[^1] = lines[^1].TrimEnd('.', ',') + "…";
        }
        for (int i = 0; i < lines.Count; i++)
            DrawText(c, lines[i], x, y + (i * size * 1.35f), size, color, italic: italic);
    }

    private static readonly string[] FontFamilies = ["Segoe UI", "Inter", "Helvetica Neue", "Arial", "DejaVu Sans"];

    private static SKFont MakeFont(float size, bool bold, bool italic = false)
    {
        var style = new SKFontStyle(bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal, SKFontStyleWidth.Normal,
            italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
        foreach (var family in FontFamilies)
        {
            var tf = SKTypeface.FromFamilyName(family, style);
            if (tf != null && tf.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase))
                return new SKFont(tf, size) { Subpixel = true, Edging = SKFontEdging.SubpixelAntialias };
        }
        return new SKFont(SKTypeface.FromFamilyName(null, style), size);
    }
}
