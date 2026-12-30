using System;
using Godot;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierOverlayFont
{
    // Match the game's Latin menu lettering, but use its bundled CJK sans
    // for the Mod's Chinese UI instead of the serif previously forced for all text.
    // Append bundled Twemoji COLR (plus OS emoji fallback) at the end of every
    // fallback chain so ASCII/CJK stay native while emojis render in full color.
    internal const string GameLatinPath = "res://themes/kreon_regular_shared.tres";
    internal const string GameMenuTitlePath = "res://themes/kreon_bold_glyph_space_one.tres";
    internal const string GameChinesePath = "res://themes/fonts/zhs/noto_sans_mono_cjksc_regular_shared.tres";
    internal const string BundledEmojiAssetName = "twemoji-colr.ttf";
    private static Font? _regular, _emphasis, _chinese, _mono, _bundledEmoji, _systemEmoji;
    private static bool _triedBundledEmoji;

    internal static Font Regular => _regular ??= WithChineseAndEmoji(LoadGameFont(GameLatinPath));
    internal static Font Emphasis => _emphasis ??= WithChineseAndEmoji(LoadGameFont(GameMenuTitlePath));
    internal static Font Mono => _mono ??= WithEmojiOnly(Chinese);
    private static Font Chinese => _chinese ??= LoadGameFont(GameChinesePath) ?? new SystemFont
    {
        FontNames = ["Noto Sans CJK SC", "Noto Sans SC", "Microsoft YaHei", "PingFang SC", "Noto Sans"],
        FontWeight = 400,
        FontItalic = false,
        AllowSystemFallback = true
    };

    private static Font? BundledEmoji
    {
        get
        {
            if (_triedBundledEmoji) return _bundledEmoji;
            _triedBundledEmoji = true;
            _bundledEmoji = LoadBundledEmoji();
            return _bundledEmoji;
        }
    }

    private static Font SystemEmoji => _systemEmoji ??= new SystemFont
    {
        FontNames = ["Twemoji Mozilla", "Noto Color Emoji", "Segoe UI Emoji", "Apple Color Emoji", "Noto Emoji", "Symbola"],
        FontWeight = 400,
        FontItalic = false,
        AllowSystemFallback = true
    };

    private static Font WithChineseAndEmoji(Font? latin)
    {
        var fallbacks = new Godot.Collections.Array<Font>();
        if (latin is not null) fallbacks.Add(Chinese);
        AppendEmojiFallbacks(fallbacks);
        return new FontVariation
        {
            BaseFont = latin ?? Chinese,
            Fallbacks = fallbacks
        };
    }

    private static Font WithEmojiOnly(Font baseFont)
    {
        var fallbacks = new Godot.Collections.Array<Font>();
        AppendEmojiFallbacks(fallbacks);
        return new FontVariation
        {
            BaseFont = baseFont,
            Fallbacks = fallbacks
        };
    }

    private static void AppendEmojiFallbacks(Godot.Collections.Array<Font> fallbacks)
    {
        if (BundledEmoji is { } bundled) fallbacks.Add(bundled);
        fallbacks.Add(SystemEmoji);
    }

    private static FontFile? LoadBundledEmoji()
    {
        try
        {
            if (!WorkshopStorage.Data.PackFileExists(BundledEmojiAssetName)) return null;
            if (WorkshopStorage.Data.ReadPackBytes(BundledEmojiAssetName) is not { } bytes ||
                !IsValidOpenTypeFont(bytes))
                return null;
            return new FontFile
            {
                Data = bytes,
                MultichannelSignedDistanceField = false,
                GenerateMipmaps = true
            };
        }
        catch (System.IO.IOException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (ArgumentException) { return null; }
    }

    internal static bool IsValidOpenTypeFont(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12) return false;
        // TrueType (00 01 00 00), OpenType CFF ("OTTO"), Apple TrueType ("true"), or TTC ("ttcf").
        return (bytes[0] == 0x00 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00)
            || (bytes[0] == (byte)'O' && bytes[1] == (byte)'T' && bytes[2] == (byte)'T' && bytes[3] == (byte)'O')
            || (bytes[0] == (byte)'t' && bytes[1] == (byte)'r' && bytes[2] == (byte)'u' && bytes[3] == (byte)'e')
            || (bytes[0] == (byte)'t' && bytes[1] == (byte)'t' && bytes[2] == (byte)'c' && bytes[3] == (byte)'f');
    }

    private static Font? LoadGameFont(string path) =>
        ResourceLoader.Exists(path) ? ResourceLoader.Load<Font>(path) : null;

    internal static void Apply(AcceptDialog dialog)
    {
        // AcceptDialog lives in its own Window; styles applied to the main HUD
        // or its Controls do not reach the built-in dialog title, body or buttons.
        dialog.Theme = EasyTierOverlayStyle.Controls;
        Apply(dialog.GetLabel());
        Apply(dialog.GetOkButton());
        foreach (Node child in dialog.GetChildren(includeInternal: true))
            if (child is Control control) Apply(control);
    }

    internal static void Apply(Control root)
    {
        if (root is RichTextLabel)
            foreach (string key in new[] { "normal_font", "bold_font", "italics_font", "bold_italics_font", "mono_font" })
                root.AddThemeFontOverride(key, key switch
                {
                    "bold_font" or "bold_italics_font" => Emphasis,
                    "mono_font" => Mono,
                    _ => Regular
                });
        else if (root is Label or BaseButton or LineEdit or TextEdit)
            root.AddThemeFontOverride("font", Regular);
        foreach (Node child in root.GetChildren())
            if (child is Control control) Apply(control);
    }
}
