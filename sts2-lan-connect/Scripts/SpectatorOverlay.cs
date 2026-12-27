using Godot;
using MegaCrit.Sts2.Core.Helpers;

namespace Sts2LanConnect.Scripts;

// Lightweight top-center banner shown only while the local client is in
// experimental read-only spectator mode.
internal static class SpectatorOverlay
{
    private static CanvasLayer? _layer;
    private static PanelContainer? _panel;
    private static Label? _label;
    private static Button? _switchBtn;
    private static Button? _exitBtn;
    private static LanChatPanel? _waitingChat;

    internal static void Tick()
    {
        bool spectating = SpectatorSession.IsSpectating;
        bool waiting = !spectating && SpectatorSession.IsWaiting;
        if (!spectating && !waiting)
        {
            if (GodotObject.IsInstanceValid(_panel)) _panel!.Visible = false;
            ClearWaitingChat();
            return;
        }
        if (!GodotObject.IsInstanceValid(_panel))
        {
            if (Engine.GetMainLoop() is not SceneTree tree) return;
            Build(tree);
        }
        if (!GodotObject.IsInstanceValid(_panel) || !GodotObject.IsInstanceValid(_label)) return;
        RefreshLabel();
        FitWidth();
        if (GodotObject.IsInstanceValid(_switchBtn)) _switchBtn!.Visible = spectating && !SpectatorSession.IsConnecting;
        if (GodotObject.IsInstanceValid(_exitBtn))
        {
            _exitBtn!.Text = waiting ? "取消等待" : "退出观战";
            _exitBtn.Disabled = SpectatorSession.IsLeaving || SpectatorSession.IsCancelRequested;
        }
        if (waiting)
        {
            if (!GodotObject.IsInstanceValid(_waitingChat) && GodotObject.IsInstanceValid(_layer))
            {
                _waitingChat = new LanChatPanel();
                _layer!.AddChild(_waitingChat);
            }
        }
        else
        {
            ClearWaitingChat();
        }
        _panel!.Visible = true;
    }

    private static void ClearWaitingChat()
    {
        if (GodotObject.IsInstanceValid(_waitingChat))
        {
            _waitingChat!.Hide();
            _waitingChat.QueueFree();
        }
        _waitingChat = null;
    }

    internal static void Clear()
    {
        ClearWaitingChat();
        if (GodotObject.IsInstanceValid(_layer)) _layer!.QueueFree();
        _layer = null;
        _panel = null;
        _label = null;
        _switchBtn = null;
        _exitBtn = null;
    }

    private static void RefreshLabel()
    {
        if (!GodotObject.IsInstanceValid(_label)) return;
        string text = SpectatorSession.IsSpectating
            ? $"👁 观战模式（实验性 · 只读）· 当前视角：{SpectatorSession.WatchedPlayerName()}"
            : "👁 已连入房间与聊天室 · 等待房主进入选路地图后自动切入观战";
        if (_label!.Text != text) _label.Text = text;
    }

    private static void FitWidth()
    {
        if (!GodotObject.IsInstanceValid(_panel) || !_panel!.IsInsideTree()) return;
        float width = Math.Clamp(_panel.GetViewportRect().Size.X - 24f, 240f, 600f);
        _panel.OffsetLeft = -width / 2f;
        _panel.OffsetRight = width / 2f;
    }

    private static void Build(SceneTree tree)
    {
        if (GodotObject.IsInstanceValid(_layer)) _layer!.QueueFree();
        var layer = new CanvasLayer { Name = "SpireLinkSpectatorLayer", Layer = 55 };
        var panel = new PanelContainer
        {
            Name = "SpireLinkSpectatorBanner",
            Theme = EasyTierOverlayStyle.Controls,
            AnchorLeft = 0.5f,
            AnchorRight = 0.5f,
            OffsetLeft = -300,
            OffsetRight = 300,
            OffsetTop = 74,
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        panel.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Box(new Color("#14202be0"), new Color("#5b7489"), 10, 6));
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        var label = new Label
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        var switchBtn = new Button { Text = "切换视角", FocusMode = Control.FocusModeEnum.None };
        switchBtn.Pressed += () =>
        {
            SpectatorSession.CycleWatchedSeat();
            RefreshLabel();
        };
        var exitBtn = new Button { Text = "退出观战", FocusMode = Control.FocusModeEnum.None };
        exitBtn.Pressed += () =>
        {
            exitBtn.Disabled = true;
            if (SpectatorSession.IsWaiting && !SpectatorSession.IsSpectating)
                SpectatorSession.CancelWaiting();
            else
                TaskHelper.RunSafely(SpectatorSession.LeaveSpectateAsync());
        };

        row.AddChild(label);
        row.AddChild(switchBtn);
        row.AddChild(exitBtn);
        panel.AddChild(row);
        layer.AddChild(panel);
        EasyTierOverlayFont.Apply(panel);
        tree.Root.AddChild(layer);
        _layer = layer;
        _panel = panel;
        _label = label;
        _switchBtn = switchBtn;
        _exitBtn = exitBtn;
    }
}
