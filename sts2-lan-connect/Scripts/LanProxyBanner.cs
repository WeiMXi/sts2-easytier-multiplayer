using System;
using Godot;

namespace Sts2LanConnect.Scripts;

// Lightweight top-center banner shown on a client while the host is actively taking over control.
// Provides a one-click "收回控制权" button so the returning teammate immediately regains control.
internal static class LanProxyBanner
{
    private const string LayerName = "Sts2LanProxyTakeoverBannerLayer";
    private const float BannerTopOffset = 74f;
    private static CanvasLayer? _layer;
    private static PanelContainer? _panel;
    private static Viewport? _viewport;
    private static Action? _resizeHandler;

    internal static void Tick()
    {
        if (!LanProxySync.IsLocallyTakenOver)
        {
            Clear();
            return;
        }

        bool blocked = EasyTierNetworkHud.NativeTransitionBlocksHud();
        if (GodotObject.IsInstanceValid(_layer))
        {
            if (GodotObject.IsInstanceValid(_panel))
            {
                if (_panel!.Visible == blocked) _panel.Visible = !blocked;
                if (!blocked) FitWidth(_panel);
                return;
            }
            Clear();
        }
        if (blocked)
            return;
        if (Engine.GetMainLoop() is not SceneTree tree || tree.Root == null)
            return;

        var layer = new CanvasLayer
        {
            Name = LayerName,
            Layer = 56
        };
        var panel = new PanelContainer
        {
            Name = "Sts2LanProxyTakeoverBanner",
            AnchorLeft = 0.5f,
            AnchorRight = 0.5f,
            AnchorTop = 0f,
            AnchorBottom = 0f,
            OffsetLeft = -230f,
            OffsetRight = 230f,
            OffsetTop = BannerTopOffset,
            Theme = EasyTierOverlayStyle.Controls,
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
            VerticalAlignment = VerticalAlignment.Center,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        label.AddThemeColorOverride("font_color", new Color("#f3cf68"));
        var reclaim = new Button
        {
            Text = "收回控制权",
            FocusMode = Control.FocusModeEnum.None,
            CustomMinimumSize = new Vector2(108f, 28f)
        };
        reclaim.Pressed += () =>
        {
            LanProxySync.ReclaimLocalControl();
            if (!LanProxySync.IsLocallyTakenOver) Clear();
        };

        row.AddChild(label);
        row.AddChild(reclaim);
        panel.AddChild(row);
        EasyTierOverlayFont.Apply(panel);
        layer.AddChild(panel);
        tree.Root.AddChild(layer);

        Viewport? viewport = panel.GetViewport();
        Action? onResize = null;
        if (viewport is not null && GodotObject.IsInstanceValid(viewport))
        {
            onResize = () => FitWidth(panel);
            viewport.SizeChanged += onResize;
        }
        layer.TreeExiting += () =>
        {
            if (onResize is not null && viewport is not null && GodotObject.IsInstanceValid(viewport))
                viewport.SizeChanged -= onResize;
            if (ReferenceEquals(_resizeHandler, onResize))
            {
                _resizeHandler = null;
                _viewport = null;
            }
        };

        _layer = layer;
        _panel = panel;
        _viewport = viewport;
        _resizeHandler = onResize;
        FitWidth(panel);
    }

    private static void FitWidth(PanelContainer panel)
    {
        if (!GodotObject.IsInstanceValid(panel) || !panel.IsInsideTree()) return;
        float width = EasyTierHudText.ResponsiveWidth(panel.GetViewportRect().Size.X, 24f, 240f, 460f);
        float half = width * 0.5f;
        panel.OffsetLeft = -half;
        panel.OffsetRight = half;
    }

    internal static void Clear()
    {
        if (_resizeHandler is not null && _viewport is not null && GodotObject.IsInstanceValid(_viewport))
            _viewport.SizeChanged -= _resizeHandler;
        _resizeHandler = null;
        _viewport = null;
        if (GodotObject.IsInstanceValid(_layer))
            _layer!.QueueFree();
        _layer = null;
        _panel = null;
    }
}
