using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace Sts2LanConnect.Scripts;

internal sealed class EasyTierFriendRoomBrowser
{
    private readonly NJoinFriendScreen _screen;
    private readonly HFlowContainer _cardList;
    private readonly Label _resumeStatus;
    private readonly Control _nativeButtons;
    private readonly Control? _nativeEmptyLayer;
    private readonly Action<EasyTierSteamInvites.FriendRoom> _join;
    private readonly Dictionary<EasyTierSteamInvites.FriendRoom, NJoinFriendButton> _cards = new();
    private List<EasyTierSteamInvites.FriendRoom> _rooms = new();
    private long _refreshAt;
    private bool _busy;
    private static Texture2D? _networkIcon;

    internal EasyTierFriendRoomBrowser(NJoinFriendScreen screen, Control panel,
        Action<EasyTierSteamInvites.FriendRoom> join)
    {
        _screen = screen;
        _join = join;
        _nativeButtons = screen.GetNode<Control>("%ButtonContainer");

        if (_nativeButtons.GetParent() is not Container margin)
            throw new InvalidOperationException("The native Steam room list is no longer in a container.");

        // The game's refresh deletes every direct child of ButtonContainer.
        // Keep the two lists as siblings in the original center panel so that
        // refreshing Steam rooms never destroys EasyTier cards or their focus.
        var scroll = new ScrollContainer
        {
            Name = "EasyTierCentralRoomScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            FollowFocus = true,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        var lists = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Pass
        };
        lists.AddThemeConstantOverride("separation", 12);
        _cardList = new HFlowContainer
        {
            Name = "EasyTierCentralRoomCards",
            Alignment = FlowContainer.AlignmentMode.Center,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Pass,
            Visible = false
        };
        _cardList.AddThemeConstantOverride("h_separation", 8);
        _cardList.AddThemeConstantOverride("v_separation", 10);

        margin.AddChild(scroll);
        scroll.AddChild(lists);
        _resumeStatus = new Label
        {
            Text = "正在确认原存档席位…（首次由房主绑定）",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false
        };
        EasyTierOverlayFont.Apply(_resumeStatus);
        lists.AddChild(_resumeStatus);
        lists.AddChild(_cardList);
        // The game positions the cards using floor(container height / card
        // height), but its custom container doesn't report a minimum size.
        // Give it a valid row height before moving it into the scroll.
        _nativeButtons.CustomMinimumSize = new Vector2(_nativeButtons.CustomMinimumSize.X, 101);
        _nativeButtons.Reparent(lists, keepGlobalTransform: false);
        _nativeButtons.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _nativeButtons.SizeFlagsVertical = Control.SizeFlags.ShrinkBegin;
        lists.Resized += () =>
        {
            if (GodotObject.IsInstanceValid(lists) && !lists.IsQueuedForDeletion())
                UpdateNativeListSpace(lists.Size.X);
        };
        _nativeButtons.ChildOrderChanged += () =>
        {
            if (GodotObject.IsInstanceValid(lists) && !lists.IsQueuedForDeletion())
                UpdateNativeListSpace(lists.Size.X);
        };
        UpdateNativeListSpace(lists.Size.X);

        // Don't let the native "no friends" text or its refresh spinner cover
        // successful EasyTier discovery. The native screen still controls each
        // child independently when there are no EasyTier rooms.
        var indicators = new[] { panel.GetNodeOrNull<Control>("LoadingIndicator"),
            panel.GetNodeOrNull<Control>("NoFriendsText") };
        if (indicators.Any(node => node is not null))
        {
            var layer = new Control { Name = "EasyTierNativeSteamIndicators", MouseFilter = Control.MouseFilterEnum.Ignore };
            panel.AddChild(layer);
            layer.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            foreach (Control? indicator in indicators)
            {
                if (indicator is null) continue;
                // A control's anchors remain relative to the same-sized panel.
                indicator.Reparent(layer, keepGlobalTransform: false);
                indicator.MouseFilter = Control.MouseFilterEnum.Ignore;
            }
            _nativeEmptyLayer = layer;
        }
    }

    private void UpdateNativeListSpace(float width)
    {
        if (!GodotObject.IsInstanceValid(_nativeButtons) || _nativeButtons.IsQueuedForDeletion()) return;
        var cards = _nativeButtons.GetChildren().OfType<Control>()
            .Where(card => !card.IsQueuedForDeletion()).ToArray();
        float cardWidth = 384, cardHeight = 100;
        if (cards.Length > 0)
        {
            var card = cards[0];
            var minimum = card.GetCombinedMinimumSize();
            cardWidth = Math.Max(1, Math.Max(card.Size.X, minimum.X));
            cardHeight = Math.Max(1, Math.Max(card.Size.Y, minimum.Y));
        }

        int columns = Math.Max(1, Mathf.FloorToInt(width / cardWidth));
        int rows = Math.Max(1, (cards.Length + columns - 1) / columns);
        var target = new Vector2(_nativeButtons.CustomMinimumSize.X, rows * cardHeight + 1);
        if (_nativeButtons.CustomMinimumSize != target) _nativeButtons.CustomMinimumSize = target;
        _nativeButtons.Visible = cards.Length > 0;
    }

    internal void Refresh(bool busy)
    {
        long now = System.Environment.TickCount64;
        if (now >= _refreshAt)
        {
            _refreshAt = now + 1000;
            var rooms = EasyTierSteamInvites.GetFriendRooms();
            if (!_rooms.SequenceEqual(rooms))
            {
                _rooms = rooms;
                ReplaceCards(rooms);
            }
        }

        bool live = EasyTierSteamInvites.WaitingLiveRejoin(_screen);
        _resumeStatus.Visible = live || EasyTierSteamInvites.WaitingResume(_screen);
        if (_resumeStatus.Visible)
            _resumeStatus.Text = live ? "正在核对原角色的 Steam 席位…" : "正在确认原存档席位…（首次由房主绑定）";
        if (_busy == busy) return;
        _busy = busy;
        foreach (var card in _cards.Values)
        {
            if (busy) card.Disable();
            else card.Enable();
        }
    }

    private void ReplaceCards(List<EasyTierSteamInvites.FriendRoom> rooms)
    {
        var current = rooms.ToHashSet();
        foreach (var old in _cards.Keys.Where(room => !current.Contains(room)).ToArray())
        {
            var card = _cards[old];
            _cards.Remove(old);
            _cardList.RemoveChild(card);
            card.QueueFree();
        }

        for (int index = 0; index < rooms.Count; ++index)
        {
            var room = rooms[index];
            if (!_cards.TryGetValue(room, out var button))
            {
                button = CreateCard(room);
                _cards.Add(room, button);
            }
            _cardList.MoveChild(button, index);
        }

        _cardList.Visible = rooms.Count > 0;
        if (_nativeEmptyLayer is not null) _nativeEmptyLayer.Visible = rooms.Count == 0;
    }

    private NJoinFriendButton CreateCard(EasyTierSteamInvites.FriendRoom room)
    {
        var button = NJoinFriendButton.Create(room.Host);
        string badge = "四海联机" + (room.Live ? " · 对局重连" : room.Resume ? " · 续局" : room.Dread ? " · 恐惧" : "")
            + (room.ViaMember ? " · 经好友加入" : "");
        button.TooltipText = $"{room.Name} · {badge}" + (room.Live ? "（仅原队员）" : room.Resume && !room.ViaMember && room.ResumeRequest is not null
            ? "（首次由房主绑定原存档席位）" : "");
        button.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ =>
        {
            if (!_busy && _cards.ContainsKey(room) && _screen.IsVisibleInTree()) _join(room);
        }));
        _cardList.AddChild(button);

        // Keep the native texture, focus/press effects and size. Draw the
        // already-cleaned persona as plain text rather than rendering its
        // brackets as BBCode; leave the vanilla Steam buttons unchanged.
        if (button.GetNodeOrNull<Control>("%Text") is { } nativeText)
            nativeText.Hide();
        var title = new Label
        {
            Text = room.Name, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        title.AddThemeFontSizeOverride("font_size", 25);
        button.AddChild(title);
        title.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopWide);
        title.OffsetLeft = 26; title.OffsetTop = 8;
        title.OffsetRight = -26; title.OffsetBottom = 48;

        var badgeLine = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        badgeLine.AddThemeConstantOverride("separation", 7);
        button.AddChild(badgeLine);
        badgeLine.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopWide);
        badgeLine.OffsetLeft = 12; badgeLine.OffsetTop = 50;
        badgeLine.OffsetRight = -12; badgeLine.OffsetBottom = 73;
        badgeLine.AddChild(CreateBadgeIcon());
        var tag = new Label { Text = badge, MouseFilter = Control.MouseFilterEnum.Ignore };
        tag.AddThemeFontSizeOverride("font_size", 15);
        tag.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Gold);
        badgeLine.AddChild(tag);
        EasyTierOverlayFont.Apply(title);
        EasyTierOverlayFont.Apply(badgeLine);
        if (_busy) button.Disable();
        return button;
    }

    private static TextureRect CreateBadgeIcon() => new()
        {
            Texture = _networkIcon ??= CreateIcon(),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            CustomMinimumSize = new Vector2(20, 20),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };

    private static Texture2D? CreateIcon()
    {
        // The PCK includes raw resources, not Godot's generated import cache.
        const string path = "easytier-app-icon.png";
        if (!WorkshopStorage.Data.PackFileExists(path)) return null;
        using var icon = new Image();
        return icon.LoadPngFromBuffer(WorkshopStorage.Data.ReadPackBytes(path)) == Error.Ok
            ? ImageTexture.CreateFromImage(icon) : null;
    }
}
