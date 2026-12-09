using Godot;

namespace Sts2LanConnect.Scripts;

// Private theme for the mod's own controls. No stock theme or art files are
// replaced. Ivory copy and tarnished brass frame the warm charcoal surfaces.
internal static class EasyTierOverlayStyle
{
    internal static readonly Color Ink = new("#f5e6cc"), Muted = new("#c9b89d");
    internal static readonly Color Gold = new("#dfbc7d"), Frame = new("#816542");
    internal static readonly Color Hairline = new("#5e4935");
    internal static readonly Color Surface = new("#241c19f8"), Recess = new("#181211");
    internal static readonly Color Leaf = new("#add4b3"), Blue = new("#b0c6d1"), Violet = new("#d6afd5");
    private static Theme? _controls;
    internal static Theme Controls => _controls ??= MakeControls();

    internal static StyleBoxFlat Box(Color bg, Color border, int radius, int padding, bool shadow = false)
    {
        var box = new StyleBoxFlat
        {
            BgColor = bg, BorderColor = border,
            ContentMarginLeft = padding, ContentMarginRight = padding,
            ContentMarginTop = padding, ContentMarginBottom = padding
        };
        box.SetCornerRadiusAll(radius);
        box.SetBorderWidthAll(1);
        if (shadow)
        {
            box.ShadowColor = new Color("#090503a8");
            box.ShadowSize = 5;
            box.ShadowOffset = new Vector2(0, 3);
        }
        return box;
    }

    internal static StyleBoxFlat Panel(int padding = 12) => Box(Surface, Frame, 6, padding, shadow: true);

    internal static HSeparator Divider()
    {
        var rule = new HSeparator { MouseFilter = Control.MouseFilterEnum.Ignore };
        rule.AddThemeStyleboxOverride("separator", new StyleBoxLine { Color = Hairline, Thickness = 1 });
        return rule;
    }

    private static Theme MakeControls()
    {
        var t = new Theme { DefaultFont = EasyTierOverlayFont.Regular, DefaultFontSize = 17 };
        const string button = "Button";
        var normal = Box(new Color("#352820"), Hairline, 4, 6);
        var hover = Box(new Color("#493626"), Gold, 4, 6);
        var selected = Box(new Color("#51392a"), Gold, 4, 6);
        t.SetStylebox("normal", button, normal);
        t.SetStylebox("hover", button, hover);
        t.SetStylebox("pressed", button, selected);
        t.SetStylebox("hover_pressed", button, selected);
        t.SetStylebox("disabled", button, Box(new Color("#28201b"), Hairline, 4, 6));
        var focus = Box(Colors.Transparent, Gold, 4, 6);
        focus.DrawCenter = false;
        t.SetStylebox("focus", button, focus);
        t.SetColor("font_color", button, Ink);
        t.SetColor("font_hover_color", button, Ink);
        t.SetColor("font_focus_color", button, Ink);
        t.SetColor("font_pressed_color", button, Gold);
        t.SetColor("font_hover_pressed_color", button, Gold);
        t.SetColor("font_disabled_color", button, Muted);
        // Keep checkbox rows flat so the mark, not a filled button, shows state.
        foreach (string state in new[] { "normal", "pressed", "disabled" })
            t.SetStylebox(state, "CheckBox", new StyleBoxEmpty());
        foreach (string state in new[] { "hover", "hover_pressed" })
            t.SetStylebox(state, "CheckBox", Box(new Color("#31241c"), Colors.Transparent, 3, 0));
        const string edit = "LineEdit";
        t.SetStylebox("normal", edit, Box(Recess, Hairline, 4, 6));
        t.SetStylebox("read_only", edit, Box(Recess, Hairline, 4, 6));
        t.SetStylebox("focus", edit, focus);
        t.SetColor("font_color", edit, Ink);
        t.SetColor("font_placeholder_color", edit, Muted);
        t.SetColor("caret_color", edit, Gold);
        t.SetColor("font_color", "Label", Ink);
        t.SetColor("default_color", "RichTextLabel", Ink);
        var dialog = Panel();
        dialog.ExpandMarginTop = 25;
        t.SetStylebox("embedded_border", "Window", dialog);
        t.SetStylebox("embedded_unfocused_border", "Window", dialog);
        t.SetStylebox("panel", "AcceptDialog", Panel());
        t.SetColor("title_color", "Window", Ink);
        t.SetFont("title_font", "Window", EasyTierOverlayFont.Regular);
        t.SetFontSize("title_font_size", "Window", 19);
        return t;
    }
}
