using System.Runtime.CompilerServices;
using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierResumeAutoOriginalUi
{
    internal const string ControlName = "LanResumeAutoOriginalClaim";
    private const string SeatsAreaName = "LanResumeSeats";
    private static readonly ConditionalWeakTable<LoadRunLobby, ClaimPreference> Preferences = new();

    private sealed class ClaimPreference(NetHostGameService host, EasyTierRoom room)
    {
        internal bool Enabled = true;
        internal readonly NetHostGameService Host = host;
        internal readonly EasyTierRoom Room = room;

        internal bool Matches(NetHostGameService host, EasyTierRoom room) =>
            ReferenceEquals(Host, host) && ReferenceEquals(Room, room);
    }

    private static EasyTierRoom? ResolveRoom(NetHostGameService host, LoadRunLobby lobby) =>
        host.IsConnected && ReferenceEquals(lobby.NetService, host)
            ? EasyTierSession.GetRoomForService(host, host: true)
            : null;

    internal static bool IsEnabled(NetHostGameService host, LoadRunLobby lobby) =>
        ResolveRoom(host, lobby) is { } room &&
        (!Preferences.TryGetValue(lobby, out var preference) || !preference.Matches(host, room) || preference.Enabled);

    internal static void Attach(NSubmenu screen, NetHostGameService host)
    {
        if (EasyTierResumeLobby.GetLobby(screen) is not { } lobby || ResolveRoom(host, lobby) is not { } room)
            return;

        if (!Preferences.TryGetValue(lobby, out var preference) || !preference.Matches(host, room))
        {
            Preferences.Remove(lobby);
            preference = new ClaimPreference(host, room);
            Preferences.Add(lobby, preference);
        }

        var seats = screen.GetNodeOrNull<Control>(SeatsAreaName);
        Control parent = seats ?? screen;
        if (parent.GetNodeOrNull<CheckBox>(ControlName) is { } previous)
        {
            parent.RemoveChild(previous);
            previous.QueueFree();
        }

        var toggle = new CheckBox
        {
            Name = ControlName,
            Text = "原队友自动认回角色",
            TooltipText = "身份已验证的原队友无需房主确认即可认回原角色；接手其他角色仍需房主确认。",
            ButtonPressed = preference.Enabled,
            CustomMinimumSize = new Vector2(0, 30),
            Theme = EasyTierOverlayStyle.Controls,
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand
        };
        toggle.AddThemeFontSizeOverride("font_size", 17);
        EasyTierOverlayFont.Apply(toggle);
        parent.AddChild(toggle);
        if (seats is BoxContainer)
            // Place it outside the existing collapsible seat details.
            parent.MoveChild(toggle, 1);
        else
        {
            toggle.Position = new Vector2(24, 135);
            toggle.ZIndex = 12;
        }

        bool IsCurrent() => GodotObject.IsInstanceValid(screen) &&
            ReferenceEquals(EasyTierResumeLobby.ReadLobby(screen), lobby) &&
            ReferenceEquals(ResolveRoom(host, lobby), room);

        void RemoveStale()
        {
            if (GodotObject.IsInstanceValid(toggle) && !toggle.IsQueuedForDeletion())
            {
                toggle.Hide();
                toggle.QueueFree();
            }
        }

        void CheckContext()
        {
            if (screen.IsVisibleInTree() && !IsCurrent()) RemoveStale();
        }

        void OnDisconnected(NetErrorInfo _) => RemoveStale();

        toggle.Toggled += enabled =>
        {
            if (toggle.IsVisibleInTree() && !toggle.IsQueuedForDeletion() && IsCurrent())
                preference.Enabled = enabled;
        };
        screen.VisibilityChanged += CheckContext;
        host.Disconnected += OnDisconnected;
        toggle.TreeExiting += () =>
        {
            if (GodotObject.IsInstanceValid(screen)) screen.VisibilityChanged -= CheckContext;
            host.Disconnected -= OnDisconnected;
        };
    }
}
