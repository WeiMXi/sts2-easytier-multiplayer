using Godot;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierOverlayFont
{
    // The Mod's UI copy is in Simplified Chinese. Prefer the actual game
    // face on every OS, instead of fontconfig/Flatpak choosing per glyph.
    internal const string GameBodyPath = "res://themes/fonts/zhs/source_han_serif_sc_medium_shared.tres";
    internal const string GameFallbackPath = "res://themes/fonts/zhs/noto_sans_mono_cjksc_regular_shared.tres";
    private static Font? _regular;
    private static Theme? _windowTheme;

    internal static Font Regular => _regular ??= LoadGameFont(GameBodyPath)
        ?? LoadGameFont(GameFallbackPath)
        ?? new SystemFont
        {
            FontNames = ["Noto Sans CJK SC", "Noto Sans SC", "Microsoft YaHei", "PingFang SC", "Noto Sans"],
            FontWeight = 400,
            FontItalic = false,
            AllowSystemFallback = true
        };

    private static Font? LoadGameFont(string path) =>
        ResourceLoader.Exists(path) ? ResourceLoader.Load<Font>(path) : null;

    internal static void Apply(AcceptDialog dialog)
    {
        // AcceptDialog lives in its own Window; styles applied to the main HUD
        // or its Controls do not reach the built-in dialog title, body or buttons.
        dialog.Theme = _windowTheme ??= MakeWindowTheme();
        Apply(dialog.GetLabel());
        Apply(dialog.GetOkButton());
        foreach (Node child in dialog.GetChildren(includeInternal: true))
            if (child is Control control) Apply(control);
    }

    private static Theme MakeWindowTheme()
    {
        var theme = new Theme { DefaultFont = Regular, DefaultFontSize = 17 };
        theme.SetFont("title_font", "Window", Regular);
        theme.SetFontSize("title_font_size", "Window", 19);
        theme.SetFont("font", "PopupMenu", Regular);
        return theme;
    }

    internal static void Apply(Control root)
    {
        if (root is RichTextLabel)
            foreach (string key in new[] { "normal_font", "bold_font", "italics_font", "bold_italics_font", "mono_font" })
                root.AddThemeFontOverride(key, Regular);
        else if (root is Label or BaseButton or LineEdit or TextEdit)
            root.AddThemeFontOverride("font", Regular);
        foreach (Node child in root.GetChildren())
            if (child is Control control) Apply(control);
    }
}
