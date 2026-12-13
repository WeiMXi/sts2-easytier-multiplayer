using Godot;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

// Native-screen modal, not a Godot Window: nothing draws behind the stone
// except the game's own full-screen modal backstop. Body fits the native
// vertical popup silhouette instead of flattening it into a short strip.
internal sealed partial class EasyTierRoomModePicker : Control, IScreenContext
{
    private static EasyTierRoomModePicker? _active;
    private Control? _owner;
    private NModalContainer? _host;
    private CanvasLayer? _fallbackLayer;
    private Action<GameMode>? _create;
    private Button _cancel = null!;
    private bool _closing;
    public Control DefaultFocusedControl => _cancel;

    internal static void Open(Control owner, bool dreadUnlocked, Action<GameMode> create)
    {
        if (!IsInstanceValid(owner) || !owner.IsVisibleInTree() || owner.GetTree() is not { } tree ||
            IsInstanceValid(_active)) return;
        var host = NModalContainer.Instance;
        if (IsInstanceValid(host) && host!.OpenModal is not null) return;
        var picker = new EasyTierRoomModePicker { Name = "Sts2EasyTierRoomModePicker", _owner = owner, _create = create };
        _active = picker;
        try
        {
            picker.Build(dreadUnlocked);
            if (IsInstanceValid(host))
            {
                picker._host = host;
                host!.Add(picker);
            }
            else
            {
                // Transition/test environment without the native modal host.
                var layer = new CanvasLayer { Layer = 70, Name = "Sts2EasyTierRoomModeLayer" };
                picker._fallbackLayer = layer;
                tree.Root.AddChild(layer);
                layer.AddChild(picker);
            }
        }
        catch (Exception ex)
        {
            picker.Close();
            Log.Warn($"sts2_lan_connect room mode picker unavailable: {ex.GetType().Name}");
            LanConnectPopupUtil.ShowInfo("无法打开房间模式选择，请返回多人菜单后重试。");
        }
    }

    private void Build(bool dreadUnlocked)
    {
        Theme = EasyTierOverlayStyle.Controls;
        MouseFilter = MouseFilterEnum.Stop;

        var center = new CenterContainer { Name = "RoomModeCenter", MouseFilter = MouseFilterEnum.Ignore };
        AddChild(center);
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        var stone = new PanelContainer
        {
            Name = "RoomModeStone",
            CustomMinimumSize = new Vector2(340, 378),
            MouseFilter = MouseFilterEnum.Stop
        };
        stone.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.StonePanel(26));
        center.AddChild(stone);

        var body = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center, MouseFilter = MouseFilterEnum.Ignore };
        body.AddThemeConstantOverride("separation", 11);
        stone.AddChild(body);

        var title = new Label
        {
            Name = "RoomModeTitle", Text = "创建远程房间", HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        title.AddThemeFontSizeOverride("font_size", 26);
        title.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Gold);
        body.AddChild(title);

        var description = new Label
        {
            Name = "RoomModeDescription",
            Text = "选择模式建房，再邀请 Steam 好友或分享房间码。",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        description.AddThemeFontSizeOverride("font_size", 16);
        description.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Muted);
        body.AddChild(description);

        body.AddChild(Spacer(7));
        var standard = ActionButton("StandardMode", "标准房间", 208, 46);
        standard.Pressed += () => Close(GameMode.Standard);
        body.AddChild(standard);

        var dread = ActionButton("DreadMode", "恐惧房间", 208, 46);
        dread.Disabled = !dreadUnlocked;
        dread.TooltipText = dreadUnlocked ? "" : "恐惧模式尚未在当前存档解锁。";
        dread.Pressed += () => { if (dreadUnlocked) Close(GameMode.Dread); };
        body.AddChild(dread);

        if (!dreadUnlocked)
        {
            var locked = new Label
            {
                Name = "DreadModeLocked", Text = "当前存档尚未解锁恐惧模式",
                HorizontalAlignment = HorizontalAlignment.Center, MouseFilter = MouseFilterEnum.Ignore
            };
            locked.AddThemeFontSizeOverride("font_size", 14);
            locked.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Muted);
            body.AddChild(locked);
        }

        body.AddChild(Spacer(dreadUnlocked ? 8 : 1));
        _cancel = ActionButton("CancelModePicker", "取消", 133, 40);
        _cancel.AddThemeFontSizeOverride("font_size", 17);
        EasyTierOverlayStyle.StylePopupCancel(_cancel);
        _cancel.Pressed += () => Close();
        body.AddChild(_cancel);
        var focusOrder = dreadUnlocked ? new[] { standard, dread, _cancel } : new[] { standard, _cancel };
        for (int i = 0; i < focusOrder.Length; i++)
        {
            var current = focusOrder[i];
            var previous = current.GetPathTo(focusOrder[(i + focusOrder.Length - 1) % focusOrder.Length]);
            var next = current.GetPathTo(focusOrder[(i + 1) % focusOrder.Length]);
            current.FocusNeighborTop = current.FocusPrevious = previous;
            current.FocusNeighborBottom = current.FocusNext = next;
        }
    }

    private static Control Spacer(float height) =>
        new() { CustomMinimumSize = new Vector2(0, height), MouseFilter = MouseFilterEnum.Ignore };

    private static Button ActionButton(string name, string text, float width, float height)
    {
        var button = new Button
        {
            Name = name, Text = text, CustomMinimumSize = new Vector2(width, height),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter, MouseDefaultCursorShape = CursorShape.PointingHand
        };
        button.AddThemeFontSizeOverride("font_size", 19);
        return button;
    }

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        if (IsInstanceValid(_fallbackLayer))
        {
            var dim = new ColorRect { Color = new Color(0.015f, 0.019f, 0.027f, .58f), MouseFilter = MouseFilterEnum.Ignore };
            AddChild(dim);
            MoveChild(dim, 0);
            dim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        }
        // Native context will focus on controller use; fallback also needs an
        // initial keyboard focus. Cancel is the safe default in either case.
        Callable.From(() =>
        {
            if (!_closing && IsInstanceValid(_cancel) && _cancel.IsVisibleInTree()) _cancel.GrabFocus();
        }).CallDeferred();
    }

    public override void _Process(double delta)
    {
        if (!IsInstanceValid(_owner) || !_owner!.IsVisibleInTree() || _owner.IsQueuedForDeletion()) Close();
    }

    public override void _Input(InputEvent input)
    {
        if (_closing || !IsVisibleInTree()) return;
        if (input is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape } ||
            (InputMap.HasAction(MegaInput.cancel) && input.IsActionPressed(MegaInput.cancel)) ||
            (InputMap.HasAction("ui_cancel") && input.IsActionPressed("ui_cancel")))
        {
            GetViewport().SetInputAsHandled();
            Close();
            return;
        }

        // The game binds controller confirmation to ui_select, not Godot's
        // generic ui_accept. Only dispatch it to a focused button inside the
        // picker and consume both edges so native gameplay does not also act.
        if (InputMap.HasAction(MegaInput.select) && input.IsAction(MegaInput.select) &&
            GetViewport().GuiGetFocusOwner() is Button { Disabled: false } focused && IsAncestorOf(focused))
        {
            GetViewport().SetInputAsHandled();
            if (input.IsActionReleased(MegaInput.select)) focused.EmitSignal(Button.SignalName.Pressed);
        }
    }

    internal void Close(GameMode? choice = null)
    {
        if (_closing) return;
        _closing = true;
        if (ReferenceEquals(_active, this)) _active = null;
        Hide();
        var callback = _create;
        _create = null;
        if (IsInstanceValid(_host) && ReferenceEquals(_host!.OpenModal, this))
            _host.ClearIfOpen(this);
        else if (IsInstanceValid(_fallbackLayer))
            _fallbackLayer!.QueueFree();
        else
            QueueFree();
        if (choice.HasValue) callback?.Invoke(choice.Value);
    }

    public override void _ExitTree()
    {
        if (ReferenceEquals(_active, this)) _active = null;
        _create = null;
    }
}
