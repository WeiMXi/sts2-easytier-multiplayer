using Godot;

namespace Sts2LanConnect.Scripts;

// A separate compact background surface that shows every player card at once
// without scrollbars or intercepting game clicks/hover/scroll input.
internal sealed partial class EasyTierPlayerCards : GridContainer
{
    internal readonly record struct Row(string Key, string Name, string? Character, string Delay, string Loss,
        string Link, Color QualityColor);
    internal const int Width = 216;
    private const int Height = 40, Gap = 4;
    private readonly List<(Row Value, TextureRect Icon, Label Name, Label Metrics)> _cards = [];
    private Font _font = null!;

    internal void Setup(Font font)
    {
        _font = font;
        Name = "EasyTierCompactPlayerCards";
        Columns = 1;
        MouseFilter = MouseFilterEnum.Ignore;
        AddThemeConstantOverride("h_separation", Gap);
        AddThemeConstantOverride("v_separation", Gap);
    }

    internal static (int Columns, int Rows, float TotalWidth, float TotalHeight) ComputeGrid(
        int count, float viewportHeight, float viewportWidth = 1920f)
    {
        if (count <= 0) return (1, 0, 0f, 0f);
        // Stay within the upper-right safe band above the bottom hand / End Turn area.
        float safeHeight = Math.Max(Height, viewportHeight * 0.44f);
        int maxRowsPerColumn = Math.Max(1, (int)MathF.Floor((safeHeight + Gap) / (Height + Gap)));
        int maxColumns = Math.Max(1, (int)MathF.Floor((Math.Max(Width, viewportWidth * 0.45f) + Gap) / (Width + Gap)));
        int columns = Math.Clamp((count + maxRowsPerColumn - 1) / maxRowsPerColumn, 1, maxColumns);
        int rows = (count + columns - 1) / columns;
        float totalWidth = columns * Width + (columns - 1) * Gap;
        float totalHeight = rows * Height + (rows - 1) * Gap;
        return (columns, rows, totalWidth, totalHeight);
    }

    internal void ShowRows(IReadOnlyList<Row> rows, float viewportHeight, float viewportWidth = 1920f)
    {
        while (_cards.Count > rows.Count)
        {
            int index = _cards.Count - 1;
            var old = GetChild(index);
            RemoveChild(old);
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
        Fit(viewportHeight, viewportWidth);
    }

    internal void Fit(float viewportHeight, float viewportWidth = 1920f)
    {
        var (columns, _, totalWidth, totalHeight) = ComputeGrid(_cards.Count, viewportHeight, viewportWidth);
        if (Columns != columns) Columns = columns;
        Vector2 size = new(totalWidth, totalHeight);
        if (Size != size) Size = size;
    }

    private (Row, TextureRect, Label, Label) Create(Row row)
    {
        var frame = new PanelContainer
        {
            CustomMinimumSize = new Vector2(Width, Height),
            SizeFlagsHorizontal = SizeFlags.Fill, MouseFilter = MouseFilterEnum.Ignore
        };
        frame.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Box(
            new Color("#17232d8c"), new Color("#5b748966"), 6, 2));
        var line = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        line.AddThemeConstantOverride("separation", 6);
        var iconSlot = new PanelContainer
        {
            CustomMinimumSize = new Vector2(26, 26), SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        iconSlot.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Box(
            new Color("#14202b90"), new Color("#4a607366"), 4, 1));
        var icon = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore
        };
        iconSlot.AddChild(icon);
        var details = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        details.AddThemeConstantOverride("separation", 0);
        var name = EasyTierNetworkHud.MakeLabel(_font, "", 13, EasyTierOverlayStyle.Ink);
        var metrics = EasyTierNetworkHud.MakeLabel(_font, "", 11, EasyTierOverlayStyle.Muted);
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
        AddChild(frame);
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
