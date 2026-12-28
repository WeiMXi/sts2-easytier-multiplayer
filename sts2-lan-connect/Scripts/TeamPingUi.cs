using Godot;

namespace Sts2LanConnect.Scripts;

internal static class TeamPingUi
{
    private static CanvasLayer? menu;
    private static long nextSend;
    private static readonly Dictionary<ulong, (CanvasLayer Layer, PanelContainer Tag, long At)> markers = new();

    private static void Close()
    {
        if (GodotObject.IsInstanceValid(menu)) menu!.QueueFree();
        menu = null;
    }

    internal static void Clear()
    {
        Close();
        Interlocked.Increment(ref generation);
        nextSend = 0;
        foreach (var marker in markers.Values)
            if (GodotObject.IsInstanceValid(marker.Layer)) marker.Layer.QueueFree();
        markers.Clear();
    }

    internal static void Open(Control owner, Vector2? pointer)
    {
        if (GodotObject.IsInstanceValid(menu)) { Close(); return; }
        var viewport = owner.GetViewportRect().Size;
        if (viewport.X <= 0 || viewport.Y <= 0) return;
        var point = pointer / viewport;
        var options = LanConnectConfig.PingOptions;
        var layer = new CanvasLayer { Name = "TeamPingMenu", Layer = 119 };
        var previousFocus = owner.GetViewport().GuiGetFocusOwner();
        layer.TreeExiting += () =>
        {
            if (menu == layer) menu = null;
            if (menu == null) EasyTierUi.RestoreFocusDeferred(previousFocus);
        };
        menu = layer;
        var shade = new ColorRect { Color = new Color(0, 0, 0, .24f), MouseFilter = Control.MouseFilterEnum.Stop };
        layer.AddChild(shade);
        shade.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        shade.GuiInput += ev =>
        {
            if (ev is InputEventMouseButton { Pressed: true }) Close();
        };
        var center = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        shade.AddChild(center);
        center.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var panel = new PanelContainer { Theme = EasyTierOverlayStyle.Controls,
            CustomMinimumSize = new Vector2(Math.Min(400, viewport.X - 16), 0) };
        panel.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Panel());
        center.AddChild(panel);
        var rows = new VBoxContainer();
        panel.AddChild(rows);
        var heading = new Label { Text = point.HasValue ? "队伍 Ping  ·  标记指针位置" : "队伍 Ping  ·  发送提示" };
        heading.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Gold);
        rows.AddChild(heading);
        static int Percent(float value) => Math.Clamp((int)Math.Round(value * 100), 0, 100);
        int i = 0;
        foreach (string phrase in new[] { options.First, options.Second, options.Third, options.Fourth })
        {
            var send = new Button { Name = $"SendPing{++i}", Text = phrase, ClipText = true,
                TooltipText = phrase, CustomMinimumSize = new Vector2(0, 38) };
            rows.AddChild(send);
            send.Pressed += () =>
            {
                if (layer != menu) return;
                long now = System.Environment.TickCount64;
                if (now < nextSend) { heading.Text = "请稍候再发送"; return; }
                var ping = point is Vector2 p ? new TeamPingText(phrase, Percent(p.X), Percent(p.Y))
                    : new TeamPingText(phrase);
                if (!LanChatSync.TrySendLocalMessage(ping.Encode(), out string error))
                {
                    heading.Text = error;
                    return;
                }
                nextSend = now + 1500;
                Close();
            };
        }
        var cancel = new Button { Text = "取消", Shortcut = new Shortcut
            { Events = [new InputEventKey { Keycode = Key.Escape }] } };
        cancel.Pressed += Close;
        rows.AddChild(cancel);
        owner.AddChild(layer);
        rows.GetChild<Button>(1).GrabFocus();
    }

    // Handle chat delivery independently of the frame that owns the scene tree.
    internal static void Show(ulong sender, TeamPingText ping)
    {
        int session = Volatile.Read(ref generation);
        Callable.From(() =>
        {
            if (session == generation && LanConnectConfig.PingOptions.ShowMarkers
                && Engine.GetMainLoop() is SceneTree tree && GodotObject.IsInstanceValid(tree.Root))
                Draw(tree.Root, sender, ping);
        }).CallDeferred();
    }

    private static int generation;
    private static void Draw(Window root, ulong sender, TeamPingText ping)
    {
        long now = System.Environment.TickCount64;
        if (markers.TryGetValue(sender, out var old))
        {
            if (now - old.At < 1200) return;
            if (GodotObject.IsInstanceValid(old.Layer)) old.Layer.QueueFree();
        }
        else if (markers.Count >= 4) return;
        var layer = new CanvasLayer { Name = "TeamPingMarker", Layer = 106, ProcessMode = Node.ProcessModeEnum.Always };
        var canvas = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };
        layer.AddChild(canvas);
        canvas.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var tag = new PanelContainer { Name = "TeamPingTag", MouseFilter = Control.MouseFilterEnum.Ignore };
        tag.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Box(new Color("#102832ec"), EasyTierOverlayStyle.Gold, 7, 7));
        canvas.AddChild(tag);
        var label = new Label { Text = $"{LanPlayerProfileRegistry.Resolve(sender)}  ·  {ping.Phrase}",
            MouseFilter = Control.MouseFilterEnum.Ignore, ClipText = true };
        label.AddThemeFontOverride("font", EasyTierNetworkHud.CreateHudFont());
        label.AddThemeFontSizeOverride("font_size", 18);
        label.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Ink);
        tag.AddChild(label);
        var dot = new Panel { Visible = ping.X >= 0, Size = new Vector2(24, 24),
            MouseFilter = Control.MouseFilterEnum.Ignore };
        var ring = EasyTierOverlayStyle.Box(new Color("#efc95133"), EasyTierOverlayStyle.Gold, 12, 0, true);
        ring.SetBorderWidthAll(3);
        dot.AddThemeStyleboxOverride("panel", ring);
        canvas.AddChild(dot);
        void Place()
        {
            var size = root.GetVisibleRect().Size;
            var pos = ping.X < 0 ? new Vector2(size.X / 2, size.Y * .17f)
                : new Vector2(size.X * ping.X / 100, size.Y * ping.Y / 100);
            dot.Position = pos - dot.Size / 2;
            float width = label.GetThemeFont("font").GetStringSize(label.Text, fontSize: 18).X + 22;
            tag.Size = new Vector2(Math.Min(width, Math.Max(1, size.X - 8)), 42);
            // Keep the ring on target. Stack captions when several players ping the same spot.
            var bound = (size - tag.Size).Max(Vector2.Zero);
            float x = Math.Clamp(pos.X - tag.Size.X / 2, 0, bound.X);
            for (int i = 0; i < 8; i++)
            {
                float gap = 16 + i / 2 * (tag.Size.Y + 4);
                float y = i % 2 == 0 ? pos.Y - tag.Size.Y - gap : pos.Y + gap;
                tag.Position = new Vector2(x, Math.Clamp(y, 0, bound.Y));
                var area = tag.GetRect();
                if (!markers.Values.Any(other => other.Tag != tag && GodotObject.IsInstanceValid(other.Tag)
                    && area.Intersects(other.Tag.GetRect()))) break;
            }
        }
        root.SizeChanged += Place;
        layer.TreeExiting += () =>
        {
            root.SizeChanged -= Place;
            if (markers.TryGetValue(sender, out var current) && current.Layer == layer) markers.Remove(sender);
        };
        root.AddChild(layer);
        markers[sender] = (layer, tag, now);
        Place();
        var tween = canvas.CreateTween();
        tween.TweenInterval(2.5);
        tween.TweenProperty(canvas, "modulate:a", 0f, .5);
        tween.TweenCallback(Callable.From(layer.QueueFree));
    }
}
