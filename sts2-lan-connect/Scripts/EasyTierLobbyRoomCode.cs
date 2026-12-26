using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.CustomRun;
using MegaCrit.Sts2.Core.Nodes.Screens.DailyRun;
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierLobbyRoomCode
{
    internal const string ButtonName = "EasyTierCopyCurrentRoomCode";
    private const string CopyText = "复制房间码";
    private const string CopyTip = "请只把房间码私下分享给要邀请的队友。";
    private static readonly FieldInfo? DailyLobby = typeof(NDailyRunScreen)
        .GetField("_lobby", BindingFlags.Instance | BindingFlags.NonPublic);

    private static NSubmenu? _screen;
    private static INetGameService? _service;
    private static Button? _button;

    internal static void Tick()
    {
        NSubmenu? screen = CurrentScreen();
        INetGameService? service = FindService(screen);
        if (screen is null || service is null || CurrentRoom(service) is null)
        {
            Clear();
            return;
        }

        if (ReferenceEquals(screen, _screen) && ReferenceEquals(service, _service) &&
            GodotObject.IsInstanceValid(_button) && !_button!.IsQueuedForDeletion()) return;

        Clear();
        _screen = screen;
        _service = service;
        // Resolve the live lease again on click, not the room displayed by a
        // dismissed popup or copied from configuration. Check the active
        // screen as well so a late click cannot copy a departed room.
        _button = Install(screen, () =>
            ReferenceEquals(screen, CurrentScreen()) && ReferenceEquals(service, FindService(screen))
                ? CurrentRoom(service)
                : null);
    }

    private static NSubmenu? CurrentScreen()
    {
        if (RunManager.Instance is { IsInProgress: true }) return null;
        var menu = NGame.Instance?.MainMenu;
        return GodotObject.IsInstanceValid(menu) && menu!.IsNodeReady() && menu.IsVisibleInTree() &&
               menu.SubmenuStack.Peek() is { } screen && screen.IsVisibleInTree()
            ? screen : null;
    }

    internal static INetGameService? FindService(NSubmenu? screen) => screen switch
    {
        NCharacterSelectScreen standard => standard.Lobby?.NetService,
        NDreadScreen dread => dread.Lobby?.NetService,
        NCustomRunScreen custom => custom.Lobby?.NetService,
        NDailyRunScreen daily => (DailyLobby?.GetValue(daily) as StartRunLobby)?.NetService,
        _ => EasyTierResumeLobby.ReadLobby(screen)?.NetService
    };

    private static EasyTierRoom? CurrentRoom(INetGameService service) => service switch
    {
        NetHostGameService { IsConnected: true } host => EasyTierSession.GetRoomForService(host, true),
        NetClientGameService { IsConnected: true } guest => EasyTierSession.GetRoomForService(guest, false),
        _ => null
    };

    internal static Button Install(Control screen, Func<EasyTierRoom?> getCurrentRoom)
    {
        var button = new Button
        {
            Name = ButtonName,
            Text = CopyText,
            TooltipText = CopyTip,
            Theme = EasyTierOverlayStyle.Controls,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            CustomMinimumSize = new Vector2(152, 36),
            ZIndex = 1
        };

        screen.AddChild(button);
        // Standard and loaded lobbies reserve the bottom corners for their
        // native Back and Ready/Embark buttons. Do not alter their layout.
        button.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.CenterBottom, Control.LayoutPresetMode.KeepSize);
        button.OffsetLeft = -76;
        button.OffsetRight = 76;
        button.OffsetTop = -58;
        button.OffsetBottom = -22;

        int feedback = 0;
        button.Pressed += () =>
        {
            if (!button.IsVisibleInTree() || button.IsQueuedForDeletion() ||
                getCurrentRoom() is not { } room) return;
            string code = room.Encode();
            if (EasyTierUi.TryCopyToClipboard(code))
            {
                button.Text = "已复制";
                button.TooltipText = CopyTip;
            }
            else
            {
                button.Text = "已展开房间码";
                button.TooltipText = "剪贴板暂不可用，已在弹窗显示完整房间码。";
                bool isResume = screen is NSubmenu sub && EasyTierResumeLobby.ReadLobby(sub) is not null;
                EasyTierUi.ShowRoomCode(room, continuing: isResume, sameCode: isResume,
                    dread: screen is NDreadScreen, revealCode: true);
            }

            int version = ++feedback;
            button.GetTree().CreateTimer(1.6).Timeout += () =>
            {
                if (version != feedback || !GodotObject.IsInstanceValid(button) ||
                    button.IsQueuedForDeletion()) return;
                button.Text = CopyText;
                button.TooltipText = CopyTip;
            };
        };
        return button;
    }

    internal static void Clear()
    {
        if (GodotObject.IsInstanceValid(_button) && !_button!.IsQueuedForDeletion())
        {
            _button.Hide();
            _button.QueueFree();
        }
        _button = null;
        _screen = null;
        _service = null;
    }
}
