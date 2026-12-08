using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace Sts2LanConnect.Scripts;

internal static class JoinFriendScreenPatches
{
    private const string SidebarName = "Sts2EasyTierJoinSidebar";
    private const string NarrowSidebarButton = "Sts2EasyTierNarrowSidebarButton";
    private const string RejoinButtonName = "Sts2RejoinLastEasyTierRoom";
    private static EasyTierRoom? LastJoinedRoom => EasyTierRememberedRooms.Current.Guests.FirstOrDefault();
    private static bool _joiningRemote;
    private static readonly ConditionalWeakTable<NJoinFriendScreen, FriendRoomControls> FriendRoomRows = new();

    private sealed class FriendRoomControls
    {
        internal readonly OptionButton Select = new()
        {
            Name = "EasyTierFriendRooms",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, 32),
            FitToLongestItem = false,
            ClipText = true
        };
        internal readonly Button Join = new()
        {
            Name = "EasyTierJoinFriendRoom", Text = "加入好友房间", CustomMinimumSize = new Vector2(0, 32)
        };
        private List<EasyTierSteamInvites.FriendRoom> _rooms = new();
        private long _refreshAt;
        private bool? _wasSteamOnline;

        internal FriendRoomControls(NJoinFriendScreen screen, VBoxContainer container)
        {
            container.AddChild(new Label { Text = "EasyTier 好友房间" });
            container.AddChild(Select);
            container.AddChild(Join);
            Select.ItemSelected += _ => UpdateButtons();
            Join.Pressed += () =>
            {
                if (Join.Disabled || !LanExpandedLobby.CheckAvailable() || SelectedRoom() is not { } room) return;
                SaveCurrentPlayerName(screen);
                if (room.Resume)
                {
                    if (EasyTierSteamInvites.ResolveFriendResume(room) is { } known)
                        TaskHelper.RunSafely(JoinRemoteAsync(screen, null, null, known));
                    else
                        LanConnectPopupUtil.ShowInfo("该好友续局已变化或关闭，请重新选择。");
                }
                else EasyTierSteamInvites.JoinFriendRoom(screen, room);
                UpdateButtons();
            };
        }

        internal void Refresh()
        {
            long now = System.Environment.TickCount64;
            if (now >= _refreshAt)
            {
                _refreshAt = now + 1000;
                bool online = EasyTierSteamInvites.SteamAvailable;
                var rooms = EasyTierSteamInvites.GetFriendRooms();
                if (_wasSteamOnline != online || !_rooms.SequenceEqual(rooms))
                {
                    _wasSteamOnline = online;
                    var previouslySelected = SelectedRoom();
                    _rooms = rooms;
                    Select.Clear();
                    Select.AddItem(!online ? "EasyTier 好友房间（Steam 未在线）" :
                        rooms.Count == 0 ? "暂无可加入的 EasyTier 好友房间" : "选择 EasyTier 好友房间");
                    foreach (var room in rooms)
                        Select.AddItem(room.Name + (room.Resume ? " · EasyTier 续局" : room.Dread ? " · EasyTier 恐惧" : " · EasyTier")
                            + (room.ViaMember ? "（经好友加入）" : ""));
                    int selection = previouslySelected is null ? -1
                        : rooms.FindIndex(r => r.Host == previouslySelected.Host && r.Marker == previouslySelected.Marker && r.Resume == previouslySelected.Resume && r.ViaMember == previouslySelected.ViaMember);
                    Select.Select(selection + 1);
                    Select.TooltipText = "这里列出等待玩家的 Steam 好友房间；续局可从房主或已回房的好友加入，仅显示本机记住的房间。";
                }
            }
            UpdateButtons();
        }

        private EasyTierSteamInvites.FriendRoom? SelectedRoom()
            => Select.Selected > 0 && Select.Selected <= _rooms.Count ? _rooms[Select.Selected - 1] : null;

        private void UpdateButtons()
        {
            bool busy = _joiningRemote || EasyTierSteamInvites.IsBusy || EasyTierSession.IsRunning;
            Select.Disabled = busy || _rooms.Count == 0;
            Join.Disabled = busy || SelectedRoom() is null;
            Join.Text = EasyTierSteamInvites.IsBusy ? "连接中…" : "加入好友房间";
        }
    }

    // Only successful joins are stored locally. Never log or publish credentials.
    internal static void RememberJoinedRoom(EasyTierRoom room) => EasyTierRememberedRooms.RememberGuest(room);
    internal static EasyTierRoom? FindRememberedRoomViaMember(ulong member, string? marker) =>
        EasyTierRememberedRooms.Current.Guests.FirstOrDefault(room => EasyTierResumeLobby.MatchesMember(room, member, marker));
    internal static EasyTierRoom? FindRememberedRoom(string? marker) =>
        EasyTierRememberedRooms.Current.Guests.FirstOrDefault(room => EasyTierResumeLobby.Matches(room, marker));

    private const string HookedMetaKey = "sts2_lan_connect_join_hooks";

    internal static void EnsureLanJoinControls(NJoinFriendScreen screen)
    {
        try
        {
            InstallLanJoinControls(screen);
            if (screen.IsVisibleInTree()) PlaceJoinSidebar(screen);
            RefreshStoredEndpoint(screen);
            RefreshStoredPlayerName(screen);
            if (screen.IsVisibleInTree() && FriendRoomRows.TryGetValue(screen, out var discovery))
                discovery.Refresh();
            if (FindJoinContainer(screen)?.GetNodeOrNull<Button>(RejoinButtonName) is { } recent)
            {
                recent.Visible = LastJoinedRoom is not null;
                recent.Disabled = _joiningRemote || EasyTierSteamInvites.IsBusy || EasyTierSession.IsRunning;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"sts2_lan_connect failed to set up LAN join UI: {ex}");
        }
    }

    internal static void ScheduleEnsureLanJoinControls(NJoinFriendScreen screen, string source)
    {
        if (!GodotObject.IsInstanceValid(screen))
        {
            return;
        }

        if (!screen.HasMeta(HookedMetaKey))
        {
            screen.SetMeta(HookedMetaKey, true);
            screen.Connect(Node.SignalName.TreeEntered, Callable.From(() => QueueEnsureLanJoinControls(screen, "tree_entered")));
            screen.Connect(Node.SignalName.Ready, Callable.From(() => QueueEnsureLanJoinControls(screen, "ready")));
            screen.Connect(CanvasItem.SignalName.VisibilityChanged, Callable.From(() =>
            {
                if (!screen.IsVisibleInTree()) EasyTierSteamInvites.CancelFriendRoom(screen);
                QueueEnsureLanJoinControls(screen, "visibility_changed");
            }));
        }

        Callable.From(() => TryEnsureLanJoinControls(screen, source)).CallDeferred();
    }

    private static void QueueEnsureLanJoinControls(NJoinFriendScreen screen, string source)
    {
        Callable.From(() => TryEnsureLanJoinControls(screen, source)).CallDeferred();
    }

    private static void TryEnsureLanJoinControls(NJoinFriendScreen screen, string source)
    {
        if (!GodotObject.IsInstanceValid(screen) || !screen.IsInsideTree() || !screen.IsNodeReady())
        {
            return;
        }

        bool alreadyInstalled = FindJoinContainer(screen) != null;
        EnsureLanJoinControls(screen);
        if (!alreadyInstalled && FindJoinContainer(screen) != null)
        {
            Control buttonContainer = screen.GetNode<Control>("%ButtonContainer");
            Node? parent = buttonContainer.GetParent();
            Log.Info($"sts2_lan_connect injected LAN join UI via {source}; buttonContainer={buttonContainer.GetPath()}, parentType={parent?.GetType().FullName ?? "<null>"}");
        }
    }

    private static void InstallLanJoinControls(NJoinFriendScreen screen)
    {
        if (FindJoinContainer(screen) != null)
        {
            return;
        }

        Control nativePanel = screen.GetNode<Control>("Panel");
        PanelContainer sidebar = new()
        {
            Name = SidebarName
        };
        var frame = new StyleBoxFlat
        {
            BgColor = new Color("#171f29f5"),
            BorderColor = new Color("#526576"),
            ContentMarginLeft = 14,
            ContentMarginRight = 14,
            ContentMarginTop = 14,
            ContentMarginBottom = 14
        };
        frame.SetBorderWidthAll(1);
        frame.SetCornerRadiusAll(8);
        sidebar.AddThemeStyleboxOverride("panel", frame);
        VBoxContainer container = new()
        {
            Name = LanConnectConstants.JoinContainerName,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkBegin
        };

        Label title = new()
        {
            Text = "LAN 直连",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };

        NMegaLineEdit endpointInput = new()
        {
            Name = LanConnectConstants.EndpointInputName,
            PlaceholderText = "输入 IPv4 或 IPv4:端口",
            TooltipText = "例如 192.168.1.20:33771",
            CustomMinimumSize = new Vector2(0, 32),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Text = LanConnectConfig.LastEndpoint
        };

        Button joinButton = new()
        {
            Name = LanConnectConstants.JoinButtonName,
            Text = "按 IP 加入",
            CustomMinimumSize = new Vector2(0, 32)
        };

        Label playerNameTitle = new()
        {
            Text = "联机昵称（可选）",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };

        NMegaLineEdit playerNameInput = new()
        {
            Name = LanConnectConstants.PlayerNameInputName,
            PlaceholderText = "留空则用默认名称",
            CustomMinimumSize = new Vector2(0, 32),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Text = LanConnectConfig.PreferredPlayerName
        };

        joinButton.Connect(Button.SignalName.Pressed, Callable.From(() => JoinByEndpoint(screen)));
        endpointInput.Connect(LineEdit.SignalName.TextSubmitted, Callable.From<string>(_ => JoinByEndpoint(screen)));
        playerNameInput.Connect(LineEdit.SignalName.TextSubmitted, Callable.From<string>(_ => SaveCurrentPlayerName(screen)));
        playerNameInput.Connect(Control.SignalName.FocusExited, Callable.From(() => SaveCurrentPlayerName(screen)));

        LineEdit roomCode = new()
        {
            PlaceholderText = "粘贴远程房间码",
            Secret = true,
            MaxLength = 96,
            CustomMinimumSize = new Vector2(0, 32),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        Button remoteJoin = new() { Text = "用房间码加入", CustomMinimumSize = new Vector2(0, 32) };
        remoteJoin.Pressed += () => TaskHelper.RunSafely(JoinRemoteAsync(screen, roomCode, remoteJoin));
        roomCode.TextSubmitted += _ => TaskHelper.RunSafely(JoinRemoteAsync(screen, roomCode, remoteJoin));
        container.AddThemeConstantOverride("separation", 7);
        FriendRoomRows.Add(screen, new FriendRoomControls(screen, container));
        container.AddChild(new HSeparator());
        container.AddChild(new Label { Text = "远程房间码" });
        container.AddChild(roomCode);
        container.AddChild(remoteJoin);
        Button rejoin = new() { Name = RejoinButtonName, Text = "重进上次远程房间", Visible = LastJoinedRoom is not null };
        rejoin.Pressed += () =>
        {
            if (LastJoinedRoom is { } room)
                TaskHelper.RunSafely(JoinRemoteAsync(screen, roomCode, remoteJoin, room));
        };
        container.AddChild(rejoin);
        container.AddChild(new HSeparator());
        container.AddChild(title);
        container.AddChild(endpointInput);
        container.AddChild(joinButton);
        container.AddChild(playerNameTitle);
        container.AddChild(playerNameInput);

        sidebar.AddChild(container);
        EasyTierOverlayFont.Apply(sidebar);
        // Existing Steam rows remain all the way inside the game's native panel.
        screen.AddChild(sidebar);
        screen.MoveChild(sidebar, nativePanel.GetIndex() + 1);
        var narrowButton = new Button
        {
            Name = NarrowSidebarButton,
            Text = "EasyTier / LAN",
            CustomMinimumSize = new Vector2(0, 32),
            Visible = false
        };
        EasyTierOverlayFont.Apply(narrowButton);
        screen.AddChild(narrowButton);
        screen.MoveChild(narrowButton, sidebar.GetIndex() + 1);
        narrowButton.Pressed += () =>
        {
            sidebar.SetMeta("narrow_expanded", !sidebar.Visible);
            PlaceJoinSidebar(screen);
        };
    }

    private static void PlaceJoinSidebar(NJoinFriendScreen screen)
    {
        if (screen.GetNodeOrNull<PanelContainer>(SidebarName) is not { } sidebar
            || screen.GetNodeOrNull<Control>("Panel") is not { } native
            || screen.GetNodeOrNull<Button>(NarrowSidebarButton) is not { } narrowButton)
            return;

        const float edge = 12, gap = 16, preferredWidth = 340, minDockedWidth = 220;
        Rect2 rect = native.GetRect();
        float available = screen.Size.X - rect.End.X - edge - gap;
        bool docked = available >= minDockedWidth;
        narrowButton.Visible = !docked;
        if (docked)
        {
            sidebar.Visible = true;
            sidebar.Position = new Vector2(rect.End.X + gap, rect.Position.Y);
            sidebar.Size = new Vector2(Mathf.Min(available, preferredWidth), sidebar.GetCombinedMinimumSize().Y);
        }
        else
        {
            // Only use an overlapping fallback when the user explicitly opens it on a very
            // narrow viewport. The regular Steam list remains unobstructed by default.
            float buttonWidth = narrowButton.GetCombinedMinimumSize().X;
            narrowButton.Position = new Vector2(screen.Size.X - edge - buttonWidth, edge);
            sidebar.Visible = sidebar.HasMeta("narrow_expanded") && sidebar.GetMeta("narrow_expanded").AsBool();
            float width = Mathf.Min(preferredWidth, screen.Size.X - 2 * edge);
            sidebar.Position = new Vector2(screen.Size.X - edge - width, narrowButton.Position.Y + narrowButton.Size.Y + 8);
            sidebar.Size = new Vector2(width, sidebar.GetCombinedMinimumSize().Y);
        }
    }

    private static void RefreshStoredEndpoint(NJoinFriendScreen screen)
    {
        NMegaLineEdit? endpointInput = FindEndpointInput(screen);
        if (endpointInput != null && string.IsNullOrWhiteSpace(endpointInput.Text))
        {
            endpointInput.Text = LanConnectConfig.LastEndpoint;
        }
    }

    private static void RefreshStoredPlayerName(NJoinFriendScreen screen)
    {
        NMegaLineEdit? playerNameInput = FindPlayerNameInput(screen);
        if (playerNameInput == null || playerNameInput.HasFocus())
        {
            return;
        }

        string preferredName = LanConnectConfig.PreferredPlayerName;
        if (!string.Equals(playerNameInput.Text, preferredName, StringComparison.Ordinal))
        {
            playerNameInput.Text = preferredName;
        }
    }

    private static void JoinByEndpoint(NJoinFriendScreen screen)
    {
        if (_joiningRemote || EasyTierSteamInvites.IsBusy || !LanExpandedLobby.CheckAvailable()) return;
        SaveCurrentPlayerName(screen);

        NMegaLineEdit? endpointInput = FindEndpointInput(screen);
        if (endpointInput == null)
        {
            LanConnectPopupUtil.ShowInfo("LAN 输入框未找到，请重新打开加入页面。");
            return;
        }

        string raw = endpointInput.Text.Trim();
        if (!LanConnectNetUtil.TryParseEndpoint(raw, out string ip, out ushort port, out string error))
        {
            LanConnectPopupUtil.ShowInfo(error);
            return;
        }

        LanConnectConfig.LastEndpoint = raw;
        ulong netId = LanConnectConfig.ClientNetId;
        ENetClientConnectionInitializer initializer = new(netId, ip, port);
        TaskHelper.RunSafely(screen.JoinGameAsync(initializer));
    }

    internal static async Task JoinQuickReloadAsync(NJoinFriendScreen screen, EasyTierRoom room, NSubmenuStack stack)
    {
        await Task.Yield();
        if (GodotObject.IsInstanceValid(screen) && screen.IsInsideTree() && screen.IsVisibleInTree())
        {
            await JoinRemoteAsync(screen, null, null, room, quickReload: true);
            if (GodotObject.IsInstanceValid(stack) && stack.IsInsideTree())
                EasyTierResumeLobby.AutoReadyGuest(stack.Peek(), room);
        }
    }

    private static async Task JoinRemoteAsync(NJoinFriendScreen screen, LineEdit? input, Button? button, EasyTierRoom? knownRoom = null, bool quickReload = false)
    {
        bool blockedByNetwork = quickReload && knownRoom is not null
            ? !EasyTierSession.CanStartQuickReload(knownRoom, host: false) : EasyTierSession.IsRunning;
        if (_joiningRemote || EasyTierSteamInvites.IsBusy || blockedByNetwork
            || button?.Disabled == true || (knownRoom is null && input is null) || !LanExpandedLobby.CheckAvailable()) return;
        _joiningRemote = true;
        if (button is not null) button.Disabled = true;
        EasyTierSession.Lease? lease = null;
        try
        {
            EasyTierRoom room = knownRoom ?? EasyTierRoom.Decode(input!.Text);
            SaveCurrentPlayerName(screen);
            lease = await EasyTierSession.StartAsync(room, host: false, quickReload: quickReload);
            if (!GodotObject.IsInstanceValid(screen) || !screen.IsInsideTree() || !screen.IsVisibleInTree())
            {
                EasyTierSession.Stop(lease);
                return;
            }

            // ENet owns the actual peer handshake; room codes are never saved as LAN addresses.
            if (input is not null) input.Text = "";
            EasyTierClientInitializer initializer = new(LanConnectConfig.ClientNetId, lease);
            await screen.JoinGameAsync(initializer);
            if (!GodotObject.IsInstanceValid(screen) || screen.IsVisibleInTree()) EasyTierSession.Stop(lease);
            else if (EasyTierSession.GetHudGameService() is { IsConnected: true } service
                && ReferenceEquals(room, EasyTierSession.GetRoomForService(service, host: false)))
                RememberJoinedRoom(room);
        }
        catch (OperationCanceledException)
        {
            if (lease is not null) EasyTierSession.DisconnectAndStop(lease);
        }
        catch (Exception ex)
        {
            if (lease is not null) EasyTierSession.DisconnectAndStop(lease);
            EasyTierUi.ShowFailure(ex);
        }
        finally
        {
            _joiningRemote = false;
            if (button is not null && GodotObject.IsInstanceValid(button)) button.Disabled = false;
        }
    }

    private static Control? FindJoinContainer(NJoinFriendScreen screen)
    {
        return screen.FindChild(LanConnectConstants.JoinContainerName, recursive: true, owned: false) as Control;
    }

    private static NMegaLineEdit? FindEndpointInput(NJoinFriendScreen screen)
    {
        return screen.FindChild(LanConnectConstants.EndpointInputName, recursive: true, owned: false) as NMegaLineEdit;
    }

    private static NMegaLineEdit? FindPlayerNameInput(NJoinFriendScreen screen)
    {
        return screen.FindChild(LanConnectConstants.PlayerNameInputName, recursive: true, owned: false) as NMegaLineEdit;
    }

    private static void SaveCurrentPlayerName(NJoinFriendScreen screen)
    {
        NMegaLineEdit? playerNameInput = FindPlayerNameInput(screen);
        if (playerNameInput == null)
        {
            return;
        }

        LanConnectConfig.PreferredPlayerName = playerNameInput.Text;
        if (!string.Equals(playerNameInput.Text, LanConnectConfig.PreferredPlayerName, StringComparison.Ordinal))
        {
            playerNameInput.Text = LanConnectConfig.PreferredPlayerName;
        }
    }
}
