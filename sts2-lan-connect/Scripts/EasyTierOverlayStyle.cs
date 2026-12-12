using Godot;

namespace Sts2LanConnect.Scripts;

// Private theme for the mod's own controls. No stock theme or art files are
// replaced. The stone and banner art are loaded from the installed game.
internal static class EasyTierOverlayStyle
{
    internal static readonly Color Ink = new("#fff6e2"), Muted = new("#bbc9d4");
    internal static readonly Color Gold = new("#efc951"), Frame = new("#647c8f");
    internal static readonly Color Hairline = new("#607587");
    internal static readonly Color Surface = new("#314452fc"), Recess = new("#192530");
    internal static readonly Color Leaf = new("#b3ddbf"), Blue = new("#b4d4eb"), Violet = new("#c5b9df");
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
            box.ShadowColor = new Color("#060a10a8");
            box.ShadowSize = 5;
            box.ShadowOffset = new Vector2(0, 3);
        }
        return box;
    }

    private const string GameArt = "res://images/packed/common_ui/";
    private const string GameSprites = "res://images/atlases/ui_atlas.sprites/";
    private static Texture2D? _stone, _banner, _cancelBanner;
    private static bool _triedArt;
    private static void LoadArt()
    {
        if (_triedArt) return;
        _triedArt = true;
        _stone = Rasterize("popup_vertical", 0.5f, stone: true);
        _banner = Rasterize("popup_confirm_button", 0.50f, stone: false);
    }

    // One small, cached render resource per skin, sampled from the player's game.
    // Downsampling keeps the nine-slice corners the same size at every panel size.
    private static Texture2D? Rasterize(string asset, float scale, bool stone)
    {
        string resource = GameArt + asset + ".png";
        try
        {
            Image? pixels = null;
            if (ResourceLoader.Exists(resource))
                pixels = ResourceLoader.Load<Texture2D>(resource)?.GetImage();
            else if (ResourceLoader.Exists(GameSprites + asset + ".tres") &&
                ResourceLoader.Load<AtlasTexture>(GameSprites + asset + ".tres") is { } atlas)
            {
                using var source = atlas.Atlas.GetImage();
                if (source.IsCompressed() && source.Decompress() != Error.Ok) return null;
                pixels = source.GetRegion((Rect2I)atlas.Region);
            }

            if (pixels is null) return null;
            using (pixels)
            {
                if (pixels.IsEmpty() || (pixels.IsCompressed() && pixels.Decompress() != Error.Ok)) return null;
                pixels.Convert(Image.Format.Rgba8);
                pixels.Resize(Math.Max(1, (int)(pixels.GetWidth() * scale)),
                    Math.Max(1, (int)(pixels.GetHeight() * scale)), Image.Interpolation.Lanczos);
                if (!stone) return ImageTexture.CreateFromImage(pixels);
                // Cool slate tint close to the vanilla disconnect popup.
                byte[] rgba = pixels.GetData();
                for (int i = 0; i < rgba.Length; i += 4)
                {
                    rgba[i] = (byte)Math.Min(255, rgba[i] * 0.51f);
                    rgba[i + 1] = (byte)Math.Min(255, rgba[i + 1] * 1.00f);
                    rgba[i + 2] = (byte)Math.Min(255, rgba[i + 2] * 1.46f);
                }
                using var tinted = Image.CreateFromData(pixels.GetWidth(), pixels.GetHeight(),
                    false, Image.Format.Rgba8, rgba);
                return ImageTexture.CreateFromImage(tinted);
            }
        }
        catch
        {
            // A game update or missing art must never make the interface unusable.
            return null;
        }
    }

    private static StyleBoxTexture Slice(Texture2D texture, int edgeX, int edgeY, int x, int y, Color tint)
    {
        var box = new StyleBoxTexture
        {
            Texture = texture, ModulateColor = tint,
            ContentMarginLeft = x, ContentMarginRight = x,
            ContentMarginTop = y, ContentMarginBottom = y
        };
        box.SetTextureMargin(Side.Left, edgeX);
        box.SetTextureMargin(Side.Right, edgeX);
        box.SetTextureMargin(Side.Top, edgeY);
        box.SetTextureMargin(Side.Bottom, edgeY);
        return box;
    }

    internal static StyleBoxFlat Panel(int padding = 12) => Box(Surface, Frame, 5, padding, shadow: true);

    internal static StyleBox StonePanel(int padding = 12)
    {
        LoadArt();
        if (_stone is null) return Panel(padding);
        return Slice(_stone, 40, 19, padding + 8, padding + 4, Colors.White);
    }

    private static StyleBox Banner(Color tint, Color fallback, Color border)
    {
        LoadArt();
        return _banner is null ? Box(fallback, border, 4, 6)
            : Slice(_banner, 15, 8, 9, 7, tint);
    }

    internal static void StylePopupCancel(Button button)
    {
        // Lazily use the original red cancel art only for this picker, without
        // changing the normal button visuals shared by the HUD and settings.
        _cancelBanner ??= Rasterize("popup_cancel_button", 0.50f, stone: false);
        if (_cancelBanner is null) return;
        button.AddThemeStyleboxOverride("normal", Slice(_cancelBanner, 15, 8, 9, 7, new Color("#b8adad")));
        button.AddThemeStyleboxOverride("hover", Slice(_cancelBanner, 15, 8, 9, 7, Colors.White));
        button.AddThemeStyleboxOverride("pressed", Slice(_cancelBanner, 15, 8, 9, 7, new Color("#d3bbac")));
        button.AddThemeStyleboxOverride("hover_pressed", button.GetThemeStylebox("pressed"));
    }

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
        var normal = Banner(new Color("#c6d6e3"), new Color("#304954"), Hairline);
        var hover = Banner(Colors.White, new Color("#416070"), Gold);
        var selected = Banner(new Color(1.18f, 1.15f, 1.04f), new Color("#43566e"), Gold);
        t.SetStylebox("normal", button, normal);
        t.SetStylebox("hover", button, hover);
        t.SetStylebox("pressed", button, selected);
        t.SetStylebox("hover_pressed", button, selected);
        t.SetStylebox("disabled", button, Banner(new Color("#87939da4"), new Color("#222f3a"), Hairline));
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
            t.SetStylebox(state, "CheckBox", Box(new Color("#334755"), Colors.Transparent, 3, 0));
        const string edit = "LineEdit";
        t.SetStylebox("normal", edit, Box(Recess, Hairline, 4, 6));
        t.SetStylebox("read_only", edit, Box(Recess, Hairline, 4, 6));
        t.SetStylebox("focus", edit, focus);
        t.SetColor("font_color", edit, Ink);
        t.SetColor("font_placeholder_color", edit, Muted);
        t.SetColor("caret_color", edit, Gold);
        t.SetColor("font_color", "Label", Ink);
        t.SetColor("default_color", "RichTextLabel", Ink);
        var dialog = Box(Recess, Hairline, 4, 0);
        dialog.ExpandMarginTop = 29;
        t.SetStylebox("embedded_border", "Window", dialog);
        t.SetStylebox("embedded_unfocused_border", "Window", dialog);
        t.SetStylebox("panel", "AcceptDialog", StonePanel());
        t.SetColor("title_color", "Window", Gold);
        t.SetFont("title_font", "Window", EasyTierOverlayFont.Regular);
        t.SetFontSize("title_font_size", "Window", 19);
        return t;
    }
}
