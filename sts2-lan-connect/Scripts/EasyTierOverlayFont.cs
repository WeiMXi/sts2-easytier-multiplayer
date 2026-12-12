using Godot;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierOverlayFont
{
    // Match the game's Latin menu lettering, but use its bundled CJK sans
    // for the Mod's Chinese UI instead of the serif previously forced for all text.
    internal const string GameLatinPath = "res://themes/kreon_regular_shared.tres";
    internal const string GameMenuTitlePath = "res://themes/kreon_bold_glyph_space_one.tres";
    internal const string GameChinesePath = "res://themes/fonts/zhs/noto_sans_mono_cjksc_regular_shared.tres";
    private static Font? _regular, _emphasis, _chinese;

    internal static Font Regular => _regular ??= WithChinese(LoadGameFont(GameLatinPath));
    internal static Font Emphasis => _emphasis ??= WithChinese(LoadGameFont(GameMenuTitlePath));
    private static Font Chinese => _chinese ??= LoadGameFont(GameChinesePath) ?? new SystemFont
    {
        FontNames = ["Noto Sans CJK SC", "Noto Sans SC", "Microsoft YaHei", "PingFang SC", "Noto Sans"],
        FontWeight = 400,
        FontItalic = false,
        AllowSystemFallback = true
    };

    private static Font WithChinese(Font? latin) => latin is null ? Chinese : new FontVariation
    {
        BaseFont = latin,
        Fallbacks = new Godot.Collections.Array<Font> { Chinese }
    };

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
                    "mono_font" => Chinese,
                    _ => Regular
                });
        else if (root is Label or BaseButton or LineEdit or TextEdit)
            root.AddThemeFontOverride("font", Regular);
        foreach (Node child in root.GetChildren())
            if (child is Control control) Apply(control);
    }
}
