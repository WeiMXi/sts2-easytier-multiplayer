using System;
using Godot;
using Steamworks;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierUi
{
    private static AcceptDialog? _roomCodeDialog;
    private static AcceptDialog? _friendsDialog;

    internal static void ShowRoomCode(EasyTierRoom room, bool continuing = false, bool sameCode = false, bool dread = false, bool renewed = false)
    {
        if (Engine.GetMainLoop() is not SceneTree tree) return;
        if (GodotObject.IsInstanceValid(_roomCodeDialog)) _roomCodeDialog!.QueueFree();
        AcceptDialog dialog = new()
        {
            Title = continuing ? "远程续局大厅已启动" : dread ? "远程恐惧房间已启动" : "远程房间已启动",
            DialogText = continuing
                ? (sameCode ? "原队友可在「多人 → 加入」选择标记为「续局」的好友房间，或点「重进上次远程房间」。" : "请把本次房间码私下发给原队友一次。")
                  + (renewed ? "\n已更换远程网络，继续的仍是同一份存档。旧码不能加入这次大厅。" : "")
                  + $"\n房间核对号：{room.CheckTag()}（仅用于诊断，不要复制这个号码来加入）。"
                  + "\n请保持续局大厅打开，等待所有原队友加入并就绪。可见的 Steam 好友能从加入页请求续局；首次可由房主绑定原席位，之后同一 Steam 账号可直接续局。"
                : "Steam 好友可接受邀请自动加入。也可以私下分享房间码。\n远程房间开放期间请保持游戏运行。",
            DialogAutowrap = true,
            OkButtonText = "关闭"
        };
        _roomCodeDialog = dialog;
        string fullCode = room.Encode();
        var fallback = new LineEdit { Editable = false, Visible = false, Text = fullCode };
        dialog.AddChild(fallback);
        Button copy = dialog.AddButton("复制完整房间码", false, "copy_room");
        Button reveal = dialog.AddButton("显示完整码", false, "reveal_room");
        void ShowFullCode()
        {
            fallback.Show();
            fallback.GrabFocus();
            fallback.SelectAll();
            reveal.Disabled = true;
            dialog.ResetSize();
        }
        copy.Pressed += () =>
        {
            DisplayServer.ClipboardSet(fullCode);
            if (DisplayServer.ClipboardGet() == fullCode)
                copy.Text = "已复制完整码";
            else
                ShowFullCode();
        };
        reveal.Pressed += ShowFullCode;
        if (!continuing && EasyTierSteamInvites.CanInvite)
        {
            Button invite = dialog.AddButton("邀请 Steam 好友", true, "invite_friend");
            invite.Pressed += ShowSteamFriends;
        }
        dialog.Confirmed += dialog.QueueFree;
        dialog.CloseRequested += dialog.QueueFree;
        tree.Root.AddChild(dialog);
        EasyTierOverlayFont.Apply(dialog);
        dialog.PopupCentered(new Vector2I(460, 0));
    }

    internal static void ShowSteamFriends()
    {
        if (!EasyTierSteamInvites.CanInvite || Engine.GetMainLoop() is not SceneTree tree)
        {
            LanConnectPopupUtil.ShowInfo("Steam 或远程房间未就绪，可以用手动房间码。");
            return;
        }
        if (GodotObject.IsInstanceValid(_friendsDialog)) return;

        const EFriendFlags flags = EFriendFlags.k_EFriendFlagImmediate;
        AppId_t currentApp = SteamUtils.GetAppID();
        var allFriends = new List<(CSteamID Id, string Name, string Label, int Rank)>();
        for (int i = 0, count = SteamFriends.GetFriendCount(flags); i < count; i++)
        {
            CSteamID friend = SteamFriends.GetFriendByIndex(i, flags);
            if (!friend.IsValid()) continue;
            string alias = EasyTierHudText.SteamName(SteamFriends.GetPlayerNickname(friend));
            string persona = EasyTierHudText.SteamName(SteamFriends.GetFriendPersonaName(friend));
            string name = alias.Length != 0 ? alias : persona.Length != 0 ? persona : EasyTierHudIdentity.Clean(SteamFriends.GetFriendPersonaName(friend) ?? "", 48);
            bool inGame = SteamFriends.GetFriendGamePlayed(friend, out FriendGameInfo_t game) && game.m_gameID.AppID() == currentApp;
            EPersonaState state = SteamFriends.GetFriendPersonaState(friend);
            int rank = inGame ? 0
                : state is EPersonaState.k_EPersonaStateOnline or EPersonaState.k_EPersonaStateLookingToPlay or EPersonaState.k_EPersonaStateLookingToTrade ? 1
                : state != EPersonaState.k_EPersonaStateOffline ? 2 : 3;
            string tag = rank switch { 0 => "[游戏中]", 1 => "[在线]", 2 => "[离开]", _ => "[离线]" };
            allFriends.Add((friend, name, $"{tag} {name}", rank));
        }
        if (allFriends.Count == 0)
        {
            LanConnectPopupUtil.ShowInfo("未读到 Steam 好友列表，可以用手动房间码。");
            return;
        }

        allFriends.Sort((a, b) =>
        {
            int cmp = a.Rank.CompareTo(b.Rank);
            return cmp != 0 ? cmp : StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name);
        });

        var shownIds = new List<CSteamID>(allFriends.Count);
        OptionButton chooser = new() { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        LineEdit filter = new()
        {
            PlaceholderText = "搜索好友昵称…",
            ClearButtonEnabled = true,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        AcceptDialog picker = new()
        {
            Title = "邀请 Steam 好友", OkButtonText = "关闭", DialogAutowrap = true
        };
        _friendsDialog = picker;
        VBoxContainer body = new() { CustomMinimumSize = new Vector2(400, 0) };
        body.AddThemeConstantOverride("separation", 6);
        Label result = new() { Text = "选择好友后再发送邀请（已按游戏中/在线排序）。", AutowrapMode = TextServer.AutowrapMode.WordSmart };
        Button send = new() { Text = "发送 Steam 邀请" };
        bool sending = false;

        void Populate(string query)
        {
            string trimmed = query.Trim();
            chooser.Clear();
            shownIds.Clear();
            foreach (var friend in allFriends)
            {
                if (trimmed.Length != 0 && !friend.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase)) continue;
                shownIds.Add(friend.Id);
                chooser.AddItem(friend.Label);
            }
            if (shownIds.Count > 0) chooser.Select(0);
            send.Disabled = sending || shownIds.Count == 0;
        }

        Populate("");
        filter.TextChanged += Populate;
        body.AddChild(result);
        body.AddChild(filter);
        body.AddChild(chooser);
        body.AddChild(send);
        picker.AddChild(body);
        send.Pressed += () =>
        {
            int selected = chooser.Selected;
            if (sending || selected < 0 || selected >= shownIds.Count) return;
            sending = true;
            send.Disabled = true;
            result.Text = "正在准备邀请…";
            EasyTierSteamInvites.Invite(shownIds[selected], message =>
            {
                sending = false;
                if (!GodotObject.IsInstanceValid(result) || !GodotObject.IsInstanceValid(send)) return;
                result.Text = message;
                send.Disabled = shownIds.Count == 0;
            });
        };
        picker.Confirmed += picker.QueueFree;
        picker.CloseRequested += picker.QueueFree;
        tree.Root.AddChild(picker);
        EasyTierOverlayFont.Apply(picker);
        picker.PopupCentered();
    }

    internal static void ShowFailure(Exception error)
    {
        if (error is EasyTierNodesNotConfiguredException)
        {
            EasyTierNodeSettings.Show(forRemotePlay: true);
            return;
        }
        // Do not log raw child output or include room credentials in logs/UI.
        LanConnectPopupUtil.ShowInfo(error is InvalidOperationException
            ? error.Message : "远程联机失败。请检查 EasyTier 文件存在且有执行权限。");
    }
}
