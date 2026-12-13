using Godot;

namespace Sts2LanConnect.Scripts;

// A separate compact surface, never an invisible copy of the large F9 panel.
internal sealed partial class EasyTierPlayerCards : ScrollContainer
{
    internal readonly record struct Row(string Key, string Name, string? Character, string Delay, string Loss,
        string Link, Color QualityColor);
    internal const int Width = 228;
    private const int Height = 44, Gap = 4, VisibleRows = 4;
    private VBoxContainer _rows = null!;
    private readonly List<(Row Value, TextureRect Icon, Label Name, Label Metrics)> _cards = [];
    private Font _font = null!;

    internal void Setup(Font font)
    {
        _font = font;
        Name = "EasyTierCompactPlayerCards";
        HorizontalScrollMode = ScrollMode.Disabled;
        VerticalScrollMode = ScrollMode.Auto;
        MouseFilter = MouseFilterEnum.Pass;
        MouseForcePassScrollEvents = true;
        ClipContents = true;
        var scrollbar = GetVScrollBar();
        var track = EasyTierOverlayStyle.Box(new Color("#1e2d39"), Colors.Transparent, 2, 1);
        var thumb = EasyTierOverlayStyle.Box(new Color("#5a7184"), Colors.Transparent, 2, 2);
        scrollbar.AddThemeStyleboxOverride("scroll", track);
        scrollbar.AddThemeStyleboxOverride("scroll_focus", track);
        foreach (string state in new[] { "grabber", "grabber_highlight", "grabber_pressed" })
            scrollbar.AddThemeStyleboxOverride(state, thumb);
        _rows = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        _rows.AddThemeConstantOverride("separation", Gap);
        AddChild(_rows);
    }

    internal void ShowRows(IReadOnlyList<Row> rows, float viewportHeight)
    {
        if (_rows is null) return;
        // Keep slots and scroll position when a peer leaves or returns.
        while (_cards.Count > rows.Count)
        {
            int index = _cards.Count - 1;
            var old = _rows.GetChild(index);
            _rows.RemoveChild(old);
            old.QueueFree();
            _cards.RemoveAt(index);
        }
        for (int i = 0; i < rows.Count; ++i)
        {
            var row = rows[i];
            if (i == _cards.Count) { _cards.Add(Create(row)); continue; }
            var card = _cards[i];
            if (card.Value == row) continue;
            Update(row, card.Icon, card.Name, card.Metrics);
            _cards[i] = (row, card.Icon, card.Name, card.Metrics);
        }
        if (rows.Count == 0) ScrollVertical = 0;
        Fit(viewportHeight);
    }

    internal void Fit(float viewportHeight)
    {
        int visible = Math.Min(_cards.Count, _cards.Count > 8 ? VisibleRows + 2 : VisibleRows);
        float height = Math.Min(visible * (Height + Gap) - Gap, Math.Max(Height, viewportHeight * 0.29f));
        Vector2 size = new(Width, Math.Max(0, height));
        if (Size != size) Size = size;
    }

    private (Row, TextureRect, Label, Label) Create(Row row)
    {
        var frame = new PanelContainer
        {
            CustomMinimumSize = new Vector2(0, Height),
            SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore
        };
        frame.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Box(
            new Color("#202f3ce8"), new Color("#5b7489"), 6, 3));
        var line = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        line.AddThemeConstantOverride("separation", 6);
        var iconSlot = new PanelContainer
        {
            CustomMinimumSize = new Vector2(28, 28), SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        iconSlot.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Box(
            new Color("#14202bb8"), new Color("#4a6073"), 4, 1));
        var icon = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore
        };
        iconSlot.AddChild(icon);
        var details = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        details.AddThemeConstantOverride("separation", 0);
        var name = EasyTierNetworkHud.MakeLabel(_font, "", 14, EasyTierOverlayStyle.Ink);
        var metrics = EasyTierNetworkHud.MakeLabel(_font, "", 12, EasyTierOverlayStyle.Muted);
        foreach (var label in new[] { name, metrics })
        {
            label.MouseFilter = MouseFilterEnum.Ignore;
            label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            label.ClipText = true;
            details.AddChild(label);
        }
        line.AddChild(iconSlot);
        line.AddChild(details);
        frame.AddChild(line);
        _rows.AddChild(frame);
        Update(row, icon, name, metrics);
        return (row, icon, name, metrics);
    }

    private static void Update(Row row, TextureRect icon, Label name, Label metrics)
    {
        var texture = EasyTierHudCharacterIcons.Get(row.Character);
        if (icon.Texture != texture) icon.Texture = texture;
        EasyTierNetworkHud.UpdateText(name, row.Name);
        EasyTierNetworkHud.UpdateText(metrics, $"{row.Delay} · 丢包 {row.Loss} · {row.Link}");
        metrics.AddThemeColorOverride("font_color", row.QualityColor);
    }
}
