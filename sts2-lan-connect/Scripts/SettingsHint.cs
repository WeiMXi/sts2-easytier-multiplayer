using Godot;
using System.IO;

namespace Sts2LanConnect.Scripts;

internal static class SettingsHint
{
    private const string StorageKey = "settings-hint.txt";
    private const string VisitKey = "spirelink_settings_hint_seen";
    private const int Limit = 3;
    private static int shown = -1;

    internal static void TryPlay(Control screen, Button button)
    {
        if (shown >= Limit || screen.HasMeta(VisitKey) || !screen.IsVisibleInTree()
            || !button.IsVisibleInTree() || button.IsQueuedForDeletion() || button.Size.X < 1) return;
        var bounds = button.GetGlobalRect();
        if (!button.GetViewportRect().HasPoint(bounds.GetCenter())) return;
        for (var parent = button.GetParentControl(); parent != null; parent = parent.GetParentControl())
            if (parent.ClipContents && !parent.GetGlobalRect().HasPoint(bounds.GetCenter())) return;

        if (shown < 0)
        {
            try
            {
                int.TryParse(WorkshopStorage.Read(StorageKey, 16), out int previous);
                shown = Math.Clamp(previous, 0, Limit);
            }
            catch (IOException) { shown = Limit; } // Leave unreadable storage alone.
            if (shown >= Limit) return;
        }

        // Only leaving the whole settings screen starts a new visit.
        screen.SetMeta(VisitKey, true);
        screen.Connect(CanvasItem.SignalName.VisibilityChanged, Callable.From(() => screen.RemoveMeta(VisitKey)),
            (uint)GodotObject.ConnectFlags.OneShot);
        shown++;
        try { WorkshopStorage.Write(StorageKey, shown.ToString(), 16); }
        catch (IOException) { /* Keep the session cap even if storage is full. */ }
        Animate(button);
    }

    private static void Animate(Button button)
    {
        var glow = new Control
        {
            Name = "SettingsHint", MouseFilter = Control.MouseFilterEnum.Ignore,
            ClipContents = true, ProcessMode = Node.ProcessModeEnum.Always
        };
        button.AddChild(glow);
        glow.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var rim = EasyTierOverlayStyle.Box(Colors.Transparent, new Color("#fff3ac"), 8, 0);
        rim.SetBorderWidthAll(3);
        float progress = 0;
        var points = new Vector2[4];
        Color clear = new("#ffda7300"), bright = new("#fff3b853");
        Color[] left = [clear, bright, bright, clear], right = [bright, clear, clear, bright];
        glow.Draw += () =>
        {
            float w = glow.Size.X, h = glow.Size.Y;
            float band = Math.Min(104, w * .17f);
            float x = Mathf.Lerp(-band, w + band + 24, progress);
            void Half(float start, Color[] colors)
            {
                points[0] = new(start, 3);
                points[1] = new(start + band, 3);
                points[2] = new(start + band - 24, h - 3);
                points[3] = new(start - 24, h - 3);
                glow.DrawPolygon(points, colors);
            }
            Half(x - band, left);
            Half(x, right);
            glow.DrawStyleBox(rim, new Rect2(Vector2.Zero, glow.Size));
        };
        glow.VisibilityChanged += () => { if (!glow.IsVisibleInTree()) glow.QueueFree(); };
        glow.Modulate = new Color(1, 1, 1, 0);
        var tween = glow.CreateTween().SetParallel();
        tween.TweenProperty(glow, "modulate:a", 1f, .32);
        tween.TweenMethod(Callable.From<float>(t => { progress = t; glow.QueueRedraw(); }), 0f, 1f, 1.22)
            .SetDelay(.12).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.InOut);
        tween.TweenProperty(glow, "modulate:a", 0f, .4).From(1f).SetDelay(1.04);
        tween.Chain().TweenCallback(Callable.From(glow.QueueFree));
    }
}
