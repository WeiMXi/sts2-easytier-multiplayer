using Godot;

namespace Sts2LanConnect.Scripts;

// Lightweight top-center banner shown on a client while the host is actively taking over control.
// Provides a one-click "收回控制权" button so the returning teammate immediately regains control.
internal static class LanProxyBanner
{
    private const string LayerName = "Sts2LanProxyTakeoverBannerLayer";
    private static CanvasLayer? _layer;

    internal static void Tick()
    {
        bool shouldShow = LanProxySync.IsLocallyTakenOver;
        if (!shouldShow)
        {
            Clear();
            return;
        }
        if (GodotObject.IsInstanceValid(_layer))
            return;
        if (Engine.GetMainLoop() is not SceneTree tree || tree.Root == null)
            return;

        var layer = new CanvasLayer
        {
            Name = LayerName,
            Layer = 105
        };
        var panel = new PanelContainer
        {
            AnchorLeft = 0.5f,
            AnchorRight = 0.5f,
            AnchorTop = 0f,
            AnchorBottom = 0f,
            OffsetLeft = -210f,
            OffsetRight = 210f,
            OffsetTop = 14f,
            OffsetBottom = 56f,
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        panel.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Box(
            new Color("#2d1f14eb"), new Color("#f3cf68cc"), 8, 8));

        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 12);
        var label = new Label
        {
            Text = "房主正在代你操作",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.AddThemeColorOverride("font_color", new Color("#f3cf68"));
        var reclaim = new Button
        {
            Text = "收回控制权",
            FocusMode = Control.FocusModeEnum.None,
            CustomMinimumSize = new Vector2(108f, 28f)
        };
        reclaim.Pressed += LanProxySync.ReclaimLocalControl;

        row.AddChild(label);
        row.AddChild(reclaim);
        panel.AddChild(row);
        EasyTierOverlayFont.Apply(panel);
        layer.AddChild(panel);
        tree.Root.AddChild(layer);
        _layer = layer;
    }

    internal static void Clear()
    {
        if (GodotObject.IsInstanceValid(_layer))
            _layer!.QueueFree();
        _layer = null;
    }
}
