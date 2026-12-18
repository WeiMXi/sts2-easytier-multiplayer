using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

internal static class LanLobbyCharacterAssignmentUi
{
    private static readonly FieldInfo? NativeButtons = typeof(NCharacterSelectScreen).GetField("_charButtonContainer",
        BindingFlags.Instance | BindingFlags.NonPublic);
    private static NCharacterSelectScreen? _screen;
    private static StartRunLobby? _lobby;
    private static LanLobbyCharacterAssignmentSession? _session;
    private static Control? _panel;
    private static OptionButton? _playerOptions, _characterOptions;
    private static Button? _send;
    private static Label? _status;
    private static ulong[] _players = [];
    private static ulong[] _seats = [];
    private static byte _currentOptions;
    private static int _rosterVersion = -1;

    internal static void Tick()
    {
        try
        {
            var screen = NGame.Instance?.MainMenu?.SubmenuStack.Peek() as NCharacterSelectScreen;
            var lobby = GodotObject.IsInstanceValid(screen) && screen!.IsVisibleInTree() ? screen.Lobby : null;
            if (lobby is null || !Current(screen!, lobby))
            {
                Clear();
                return;
            }
            if (!ReferenceEquals(_screen, screen) || !ReferenceEquals(_lobby, lobby))
            {
                Clear();
                _screen = screen;
                _lobby = lobby;
                _session = new(lobby, () => Current(screen!, lobby), () => LocalOptions(screen!),
                    choice => SelectCharacter(screen!, lobby, choice));
                if (_session.IsHost) Build(screen!);
            }
            long now = System.Environment.TickCount64;
            _session!.Tick(now);
            if (_session.IsHost && _panel?.Visible == true) Refresh(now);
        }
        catch (Exception ex)
        {
            Clear();
            Log.Warn($"sts2_lan_connect character assignment UI unavailable: {ex.GetType().Name}");
        }
    }

    private static bool Current(NCharacterSelectScreen screen, StartRunLobby lobby) =>
        GodotObject.IsInstanceValid(screen) && screen.IsVisibleInTree() && ReferenceEquals(screen.Lobby, lobby) &&
        !RunManager.Instance.IsInProgress && LanLobbyCharacterAssignmentSession.IsStaging(lobby) &&
        (lobby.NetService is NetHostGameService { IsConnected: true } host && EasyTierSession.GetRoomForService(host, true) is not null ||
         lobby.NetService is NetClientGameService { IsConnected: true } guest && EasyTierSession.GetRoomForService(guest, false) is not null);

    private static IEnumerable<NCharacterSelectButton> ValidButtons(NCharacterSelectScreen screen) =>
        (NativeButtons?.GetValue(screen) as Control)?.GetChildren().OfType<NCharacterSelectButton>()
            .Where(b => b.IsVisibleInTree() && !b.IsLocked && !b.IsRandom && b.Character is not null) ?? [];

    private static byte LocalOptions(NCharacterSelectScreen screen)
    {
        byte result = 0;
        foreach (var button in ValidButtons(screen))
            result |= LanLobbyCharacterAssignmentSession.CharacterBit(button.Character.Id.Entry);
        return result;
    }

    private static bool SelectCharacter(NCharacterSelectScreen screen, StartRunLobby lobby, byte choice)
    {
        if (!Current(screen, lobby) || lobby.LocalPlayer.isReady) return false;
        var option = ValidButtons(screen).FirstOrDefault(b =>
            LanLobbyCharacterAssignmentSession.CharacterBit(b.Character.Id.Entry) == choice);
        if (option is null || !option.IsEnabled) return false;
        if (lobby.LocalPlayer.character?.Id != option.Character.Id) option.Select();
        return lobby.LocalPlayer.character?.Id == option.Character.Id;
    }

    private static void Build(Control screen)
    {
        var root = new VBoxContainer { Name = "Sts2LobbyCharacterAssignment", Theme = EasyTierOverlayStyle.Controls,
            MouseFilter = Control.MouseFilterEnum.Ignore };
        var toggle = new Button { Text = "分配队友角色", TooltipText = "仅能为尚未准备的队友选择其已解锁角色。",
            CustomMinimumSize = new Vector2(150, 36), SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd };
        var stone = new PanelContainer { Visible = false, CustomMinimumSize = new Vector2(275, 0),
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd };
        stone.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.StonePanel(10));
        var form = new VBoxContainer();
        form.AddThemeConstantOverride("separation", 7);
        _playerOptions = new OptionButton { Text = "选择队友" };
        _characterOptions = new OptionButton { Text = "选择角色" };
        _send = new Button { Text = "分配此角色", Disabled = true };
        _status = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        form.AddChild(_playerOptions);
        form.AddChild(_characterOptions);
        form.AddChild(_send);
        form.AddChild(_status);
        stone.AddChild(form);
        root.AddChild(toggle);
        root.AddChild(stone);
        screen.AddChild(root);
        root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.CenterRight);
        root.OffsetLeft = -288;
        root.OffsetRight = -13;
        root.OffsetTop = 45;
        _panel = stone;
        toggle.Pressed += () =>
        {
            stone.Visible = !stone.Visible;
            toggle.Text = stone.Visible ? "收起角色分配" : "分配队友角色";
            if (stone.Visible) Refresh(System.Environment.TickCount64);
        };
        _playerOptions.ItemSelected += _ => Refresh(System.Environment.TickCount64);
        _send.Pressed += () =>
        {
            if (_playerOptions is null || _characterOptions is null || _send is null || _status is null || _session is null) return;
            int target = _playerOptions.Selected, item = _characterOptions.Selected;
            if (target <= 0 || target >= _players.Length || item < 0 || _send.Disabled) return;
            long now = System.Environment.TickCount64;
            bool requested = _session.Request(_players[target], (byte)_characterOptions.GetItemId(item), now);
            Refresh(now);
            if (!requested) _status.Text = "未发送：请检查准备状态或等待上次请求完成。";
        };
    }

    private static void Refresh(long now)
    {
        if (_session is null || _lobby is null || _playerOptions is null || _characterOptions is null || _send is null || _status is null)
            return;
        var candidates = _lobby.Players.Where(p => _session.GetOptions(p.id, now) != 0).Select(p => p.id).ToArray();
        int version = LanPlayerProfileRegistry.Version;
        bool reordered = _seats.Length != _lobby.Players.Count;
        for (int i = 0; !reordered && i < _seats.Length; ++i)
            reordered = _seats[i] != _lobby.Players[i].id;
        // Row zero is deliberately never a player. Do not retarget a pending click.
        if (reordered || _players.Length == 0 || !_players.AsSpan(1).SequenceEqual(candidates) || version != _rosterVersion)
        {
            ulong selected = _playerOptions.Selected >= 0 && _playerOptions.Selected < _players.Length
                ? _players[_playerOptions.Selected] : 0;
            _playerOptions.GetPopup().Hide();
            _playerOptions.Clear();
            _seats = _lobby.Players.Select(p => p.id).ToArray();
            _players = [0, .. candidates];
            _playerOptions.AddItem("请选择队友");
            foreach (ulong id in candidates)
            {
                int seat = _lobby.Players.FindIndex(p => p.id == id) + 1;
                string name = LanPlayerProfileRegistry.Resolve(id);
                _playerOptions.AddItem($"第 {seat} 位 · {name}");
            }
            _playerOptions.Select(Math.Max(0, Array.IndexOf(_players, selected)));
            _rosterVersion = LanPlayerProfileRegistry.Version;
        }
        int slot = _playerOptions.Selected;
        byte choices = slot > 0 && slot < _players.Length ? _session.GetOptions(_players[slot], now) : (byte)0;
        if (choices != _currentOptions)
        {
            _characterOptions.GetPopup().Hide();
            _characterOptions.Clear();
            for (int i = 0; i < LanLobbyCharacterAssignmentSession.CharacterLabels.Length; i++)
            {
                int bit = 1 << i;
                if ((choices & bit) != 0) _characterOptions.AddItem(LanLobbyCharacterAssignmentSession.CharacterLabels[i], bit);
            }
            _currentOptions = choices;
        }
        _send.Disabled = choices == 0;
        _status.Text = choices == 0 ? (candidates.Length == 0 ? "等待尚未准备的队友加入。" : "请先选择要分配角色的队友。") : _session.Status.Length > 0 ? _session.Status : $"已准备 {_lobby.Players.Count(p => p.isReady)}/{_lobby.Players.Count} · 仅显示已解锁角色。";
    }

    internal static void Clear()
    {
        _session?.Dispose();
        _session = null;
        _lobby = null;
        if (GodotObject.IsInstanceValid(_panel) && _panel!.GetParent() is { } panelOwner)
        {
            if (panelOwner is CanvasItem canvas) canvas.Visible = false;
            panelOwner.QueueFree();
        }
        _screen = null;
        _panel = null;
        _playerOptions = _characterOptions = null;
        _send = null;
        _status = null;
        _players = [];
        _seats = [];
        _currentOptions = 0;
        _rosterVersion = -1;
    }
}
