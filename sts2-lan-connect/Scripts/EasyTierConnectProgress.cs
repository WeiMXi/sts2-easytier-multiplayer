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
            if (Volatile.Read(ref _current) is { } op)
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
                    if (_message!.Text != status) _message.Text = status;
                    if (_cancelButton!.Visible != op.CanCancel) _cancelButton.Visible = op.CanCancel;
                    float width = Math.Clamp(_panel!.GetViewportRect().Size.X - 24, 200, 550);
                    _panel.OffsetLeft = -width / 2;
                    _panel.OffsetRight = width / 2;
                    _panel.Show();
                    return;
                }
                if (!op.CanCancel) Interlocked.CompareExchange(ref _current, null, op);
            }
            if (GodotObject.IsInstanceValid(_panel)) _panel!.Hide();
        }
        catch { _unavailable = true; }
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
        panel.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Panel());
        var row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 8);
        var message = new Label
        {
            MouseFilter = Control.MouseFilterEnum.Ignore, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            HorizontalAlignment = HorizontalAlignment.Center, AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        var cancel = new Button { Text = "取消", FocusMode = Control.FocusModeEnum.None, Visible = false };
        cancel.Pressed += () => Volatile.Read(ref _current)?.Cancel();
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
