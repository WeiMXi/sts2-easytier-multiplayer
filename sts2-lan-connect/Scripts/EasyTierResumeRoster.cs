using Godot;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace Sts2LanConnect.Scripts;

internal static partial class EasyTierSteamInvites
{
    private static string CharacterName(string? entry) => entry switch
            {
                "IRONCLAD" => "铁甲战士", "SILENT" => "静默猎手", "REGENT" => "储君",
                "NECROBINDER" => "亡灵契约师", "DEFECT" => "故障机器人", "FOOL" => "愚者", var other => other ?? "角色未知"
            };

    internal static string SeatReport(LoadRunLobby lobby, Func<ulong, bool>? assigned)
    {
        var lines = new List<string>();
        foreach (var p in lobby.Run.Players)
        {
            var id = p.NetId;
            var present = lobby.Players.Any(x => x.id == id);
            string status = present
                ? (id == lobby.NetService.NetId ? "房主" : LanPlayerProfileRegistry.GetKnownName(id) ?? "已归队")
                    + (lobby.IsPlayerReady(id) ? " · 已准备" : " · 未准备")
                : assigned is null ? "空位 · 绑定状态未知"
                : assigned(id) ? "已绑定 · 等待原好友" : "空位 · 可申请接手";
            lines.Add($"{lines.Count+1}. {CharacterName(p.CharacterId?.Entry)}  HP {p.CurrentHp}/{p.MaxHp}  ·  {status}");
        }
        return string.Join("\n", lines);
    }

    private static void AttachSeatPanel(NSubmenu screen, NetHostGameService host)
    {
        if (screen.GetNodeOrNull<Control>("LanResumeSeats") is { } previous)
        {
            screen.RemoveChild(previous);
            previous.QueueFree();
        }
        var box = new VBoxContainer { Name = "LanResumeSeats", ZIndex = 12 };
        var toggle = new Button { Text = "续局席位", ToggleMode = true, FocusMode = Control.FocusModeEnum.None };
        var panel = new PanelContainer { Visible = false };
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(410, 230),
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        var list = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        list.AddThemeFontSizeOverride("font_size", 17);
        box.AddChild(toggle);
        box.AddChild(panel);
        panel.AddChild(scroll);
        scroll.AddChild(list);
        var timer = new Godot.Timer { WaitTime = .5 };
        box.AddChild(timer);
        screen.AddChild(box);
        box.Position = new Vector2(24, 92);
        EasyTierOverlayFont.Apply(box);
        void Refresh()
        {
            if (!host.IsConnected || EasyTierResumeLobby.GetLobby(screen) is not { } lobby ||
                !ReferenceEquals(lobby.NetService, host) || RunManager.Instance.IsInProgress)
            {
                box.Hide();
                timer.Stop();
                return;
            }
            string text;
            try
            {
                var scope = SteamAvailable ? SeatScope(lobby) : null;
                text = SeatReport(lobby, scope is null ? null : id => SeatBindings.Value.IsAssigned(scope, id));
            }
            catch (Exception) { text = SeatReport(lobby, null); }
            if (text != list.Text) list.Text = text;
        }
        toggle.Toggled += open =>
        {
            panel.Visible = open;
            if (open) { timer.Start(); Refresh(); }
            else { timer.Stop(); box.ResetSize(); }
        };
        timer.Timeout += Refresh;
        void TearDown()
        {
            if (!GodotObject.IsInstanceValid(box)) return;
            timer.Stop();
            box.Hide();
            box.QueueFree();
        }
        void OnDisconnected(MegaCrit.Sts2.Core.Entities.Multiplayer.NetErrorInfo _) => TearDown();
        void OnVisibilityChanged()
        {
            if (!GodotObject.IsInstanceValid(box)) return;
            if (!host.IsConnected || EasyTierResumeLobby.GetLobby(screen) is not { } lobby ||
                !ReferenceEquals(lobby.NetService, host) || RunManager.Instance.IsInProgress)
                TearDown();
        }
        host.Disconnected += OnDisconnected;
        screen.VisibilityChanged += OnVisibilityChanged;
        box.TreeExiting += () =>
        {
            host.Disconnected -= OnDisconnected;
            if (GodotObject.IsInstanceValid(screen)) screen.VisibilityChanged -= OnVisibilityChanged;
        };
    }
}
