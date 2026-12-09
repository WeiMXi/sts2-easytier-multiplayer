using System;
using System.Threading;
using Godot;

namespace Sts2LanConnect.Scripts;

/// <summary>One lightweight progress overlay; the native join flow still owns validation and its own cancellation.</summary>
internal static partial class EasyTierConnectProgress
{
    private static PanelContainer? _panel;
    private static Label? _message;
    private static Button? _cancelButton;
    private static bool _unavailable;

    internal static void Tick()
    {
        if (_unavailable) return;
        try
        {
            long now = System.Environment.TickCount64;
            if (_current is { } op)
            {
                op.CheckSource();
                if (op.IsVisible(now))
                {
                    if (!GodotObject.IsInstanceValid(_panel))
                    {
                        if (Engine.GetMainLoop() is not SceneTree tree) return;
                        Build(tree);
                    }
                    string status = op.Text(now);
                    float top = LanQuickReloadProgress.IsShowing ? 78 : 24;
                    bool resized = false;
                    if (_panel!.OffsetTop != top)
                    {
                        _panel.OffsetTop = top;
                        resized = true;
                    }
                    if (_message!.Text != status)
                    {
                        _message.Text = status;
                        resized = true;
                    }
                    if (_cancelButton!.Visible != op.CanCancel)
                    {
                        _cancelButton.Visible = op.CanCancel;
                        resized = true;
                    }
                    if (resized) _panel.OffsetBottom = top;
                    float width = Math.Clamp(_panel.GetViewportRect().Size.X - 24, 200, 550);
                    _panel.OffsetLeft = -width / 2;
                    _panel.OffsetRight = width / 2;
                    _panel.Show();
                    return;
                }
                if (!op.CanCancel) _current = null;
            }
            if (GodotObject.IsInstanceValid(_panel)) _panel!.Hide();
        }
        catch (Exception ex)
        {
            _unavailable = true;
            MegaCrit.Sts2.Core.Logging.Log.Warn($"sts2_lan_connect connect progress UI disabled: {ex.GetType().Name}");
        }
    }

    private static void Build(SceneTree tree)
    {
        var layer = new CanvasLayer { Name = "Sts2EasyTierConnectLayer", Layer = 60 };
        tree.Root.AddChild(layer);
        var panel = new PanelContainer
        {
            Name = "Sts2EasyTierConnectStatus", AnchorLeft = .5f, AnchorRight = .5f, OffsetTop = 24,
            MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false
        };
        var frame = new StyleBoxFlat
        {
            BgColor = new Color(.08f, .10f, .15f, .96f), BorderColor = new Color(.64f, .49f, .28f, .96f),
            ContentMarginLeft = 14, ContentMarginRight = 14, ContentMarginTop = 8, ContentMarginBottom = 8
        };
        frame.SetBorderWidthAll(1);
        frame.SetCornerRadiusAll(8);
        panel.AddThemeStyleboxOverride("panel", frame);
        var row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 8);
        var message = new Label
        {
            MouseFilter = Control.MouseFilterEnum.Ignore, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        var cancel = new Button { Text = "取消", FocusMode = Control.FocusModeEnum.None, Visible = false };
        cancel.AddThemeColorOverride("font_color", new Color("#e9f6f3"));
        cancel.AddThemeStyleboxOverride("normal", EasyTierNetworkHud.Box(new Color("#3d1f21"), new Color("#c96f6b"), 6, 6));
        cancel.AddThemeStyleboxOverride("hover", EasyTierNetworkHud.Box(new Color("#56292c"), new Color("#ff908a"), 6, 6));
        cancel.AddThemeStyleboxOverride("pressed", EasyTierNetworkHud.Box(new Color("#471f22"), new Color("#ff908a"), 6, 6));
        cancel.Pressed += () => _current?.Cancel();
        row.AddChild(message);
        row.AddChild(cancel);
        panel.AddChild(row);
        layer.AddChild(panel);
        EasyTierOverlayFont.Apply(panel);
        _panel = panel;
        _message = message;
        _cancelButton = cancel;
    }
}
