using System;
using Godot;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Platform.Steam;
using Steamworks;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierUi
{
    internal static bool TryCopyToClipboard(string text)
    {
        try
        {
            DisplayServer.ClipboardSet(text);
            return DisplayServer.ClipboardGet() == text;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static string TryReadClipboard()
    {
        try { return DisplayServer.ClipboardGet() ?? string.Empty; }
        catch (Exception) { return string.Empty; }
    }

    private static Window? _roomCodeDialog;
    private static AcceptDialog? _steamFriendsDialog;

    internal static void RestoreFocusDeferred(Control? target)
    {
        if (target is null) return;
        Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(target) && target.IsInsideTree() && target.IsVisibleInTree()
                && target.FocusMode != Control.FocusModeEnum.None
                && target is not BaseButton { Disabled: true })
                target.GrabFocus();
        }).CallDeferred();
    }

    internal static void ShowRoomCode(EasyTierRoom room, bool continuing = false, bool sameCode = false, bool dread = false, bool renewed = false, bool revealCode = false)
    {
        if (Engine.GetMainLoop() is not SceneTree tree || !GodotObject.IsInstanceValid(tree.Root)) return;
        if (GodotObject.IsInstanceValid(_roomCodeDialog) && !_roomCodeDialog!.IsQueuedForDeletion()) return;

        Control? previousFocus = tree.Root.GuiGetFocusOwner();
        bool openingFriends = false;
        bool steamReady = SteamInitializer.Initialized;
        string title = continuing ? "远程续局大厅已启动" : dread ? "远程恐惧房间已启动" : "远程房间已启动";
        string description = continuing
            ? (sameCode
                ? (steamReady
                    ? "原队友可在「多人 → 加入」选择标记为「续局」的好友房间，或点「重进上次远程房间」（跨端队友可继续用原码或点重进）。"
                    : "原队友可在「多人 → 加入」点「重进上次远程房间」，或重新粘贴原房间码加入。")
                : "请把本次房间码私下发给原队友一次。")
              + (renewed ? "\n已更换远程网络，继续的仍是同一份存档。旧码不能加入这次大厅。" : "")
              + $"\n房间核对号：{room.CheckTag()}（仅用于诊断，不要复制这个号码来加入）。"
              + (steamReady
                  ? "\n请保持续局大厅打开，等待所有原队友加入并就绪。可见的 Steam 好友能从加入页请求续局；跨端队友可直接用房间码归队。"
                  : "\n请保持续局大厅打开，等待所有原队友通过房间码加入并就绪。")
            : (steamReady
                ? "Steam 好友可接受邀请自动加入；电脑或移动端跨端队友可私下复制房间码加入。\n远程房间开放期间请保持游戏运行。"
                : "请复制完整房间码私下发给队友（支持电脑端与移动端跨端异地联机）。\n远程房间开放期间请保持游戏运行。");
        var dialog = new Window
        {
            Title = title, Borderless = true, TransparentBg = true, Unresizable = true,
            Transient = true, Exclusive = true, WrapControls = false, Theme = EasyTierOverlayStyle.Controls
        };
        _roomCodeDialog = dialog;
        var stone = new PanelContainer();
        stone.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.StonePanel(24));
        dialog.AddChild(stone);
        stone.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var body = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        body.AddThemeConstantOverride("separation", 13);
        stone.AddChild(body);
        var heading = new Label { Text = title, HorizontalAlignment = HorizontalAlignment.Center };
        heading.AddThemeFontSizeOverride("font_size", 25);
        heading.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Gold);
        heading.AddThemeColorOverride("font_outline_color", new Color("#4a3419"));
        heading.AddThemeConstantOverride("outline_size", 4);
        body.AddChild(heading);
        body.AddChild(new Label { Text = description, AutowrapMode = TextServer.AutowrapMode.WordSmart,
            HorizontalAlignment = HorizontalAlignment.Center });
        string fullCode = room.Encode();
        var fallback = new NMegaLineEdit { Editable = false, Visible = false, Text = fullCode,
            ExpandToTextLength = false, CustomMinimumSize = new Vector2(0, 32) };
        body.AddChild(fallback);
        var buttons = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        buttons.AddThemeConstantOverride("separation", 8);
        body.AddChild(buttons);
        Button Add(string label, Action run)
        {
            var button = new Button { Text = label, CustomMinimumSize = new Vector2(70, 37) };
            button.Pressed += run;
            buttons.AddChild(button);
            return button;
        }

        Button? reveal = null;
        void ShowFullCode()
        {
            fallback.Show();
            fallback.GrabFocus();
            fallback.SelectAll();
            if (reveal is not null) reveal.Disabled = true;
        }
        reveal = Add("显示完整码", ShowFullCode);
        Button? copy = null;
        copy = Add("复制房间码", () =>
        {
            if (TryCopyToClipboard(fullCode))
                copy!.Text = "已复制";
            else
                ShowFullCode();
        });
        if (!continuing && EasyTierSteamInvites.CanInvite)
            Add("邀请 Steam 好友", () =>
            {
                openingFriends = true;
                dialog.Hide();
                dialog.QueueFree();
                Callable.From(() => ShowSteamFriends(previousFocus)).CallDeferred();
            });
        Button close = Add("关闭", dialog.QueueFree);
        dialog.CloseRequested += dialog.QueueFree;
        dialog.WindowInput += input =>
        {
            if (input is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape })
                dialog.QueueFree();
        };
        dialog.TreeExiting += () =>
        {
            if (ReferenceEquals(_roomCodeDialog, dialog)) _roomCodeDialog = null;
            if (!openingFriends) RestoreFocusDeferred(previousFocus);
        };
        dialog.Hide();
        tree.Root.AddChild(dialog);
        EasyTierOverlayFont.Apply(stone);
        Vector2 viewSize = tree.Root.GetVisibleRect().Size;
        int popupWidth = viewSize.X > 60 ? Math.Clamp((int)viewSize.X - 24, 280, 550) : 550;
        int targetHeight = continuing ? 355 : (revealCode ? 285 : 245);
        int popupHeight = viewSize.Y > 60 ? Math.Clamp(targetHeight, 200, Math.Max(200, (int)viewSize.Y - 24)) : targetHeight;
        dialog.PopupCentered(new Vector2I(popupWidth, popupHeight));
        if (revealCode) ShowFullCode();
        else close.GrabFocus();
    }

    internal static void ShowSteamFriends() => ShowSteamFriends(null);

    private static void ShowSteamFriends(Control? returnFocus)
    {
        if (!EasyTierSteamInvites.CanInvite || Engine.GetMainLoop() is not SceneTree tree || !GodotObject.IsInstanceValid(tree.Root))
        {
            LanConnectPopupUtil.ShowInfo("Steam 或远程房间未就绪，可以用手动房间码。");
            return;
        }
        if (GodotObject.IsInstanceValid(_steamFriendsDialog) && !_steamFriendsDialog!.IsQueuedForDeletion()) return;

        Control? previousFocus = returnFocus ?? tree.Root.GuiGetFocusOwner();
        const EFriendFlags flags = EFriendFlags.k_EFriendFlagImmediate;
        var friends = new List<CSteamID>();
        OptionButton chooser = new() { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        for (int i = 0, count = SteamFriends.GetFriendCount(flags); i < count; i++)
        {
            CSteamID friend = SteamFriends.GetFriendByIndex(i, flags);
            if (!friend.IsValid()) continue;
            friends.Add(friend);
            chooser.AddItem(SteamFriends.GetFriendPersonaName(friend));
        }
        if (friends.Count == 0)
        {
            LanConnectPopupUtil.ShowInfo("未读到 Steam 好友列表，可以用手动房间码。");
            return;
        }

        chooser.Select(0);
        AcceptDialog picker = new()
        {
            Title = "邀请 Steam 好友", OkButtonText = "关闭", DialogAutowrap = true
        };
        _steamFriendsDialog = picker;
        VBoxContainer body = new() { CustomMinimumSize = new Vector2(380, 0) };
        Label result = new() { Text = "选择好友后再发送邀请。", AutowrapMode = TextServer.AutowrapMode.WordSmart };
        Button send = new() { Text = "发送 Steam 邀请" };
        body.AddChild(result);
        body.AddChild(chooser);
        body.AddChild(send);
        picker.AddChild(body);
        send.Pressed += () =>
        {
            int selected = chooser.Selected;
            if (selected < 0 || selected >= friends.Count) return;
            send.Disabled = true;
            result.Text = "正在准备邀请…";
            EasyTierSteamInvites.Invite(friends[selected], message =>
            {
                if (!GodotObject.IsInstanceValid(result) || !GodotObject.IsInstanceValid(send)) return;
                result.Text = message;
                send.Disabled = false;
            });
        };
        picker.Confirmed += picker.QueueFree;
        picker.CloseRequested += picker.QueueFree;
        picker.Canceled += picker.QueueFree;
        picker.TreeExiting += () =>
        {
            if (ReferenceEquals(_steamFriendsDialog, picker)) _steamFriendsDialog = null;
            RestoreFocusDeferred(previousFocus);
        };
        tree.Root.AddChild(picker);
        EasyTierOverlayFont.Apply(picker);
        if (chooser.GetPopup() is { } popup)
        {
            popup.AddThemeFontOverride("font", EasyTierOverlayFont.Regular);
            popup.AddThemeFontOverride("font_separator", EasyTierOverlayFont.Regular);
        }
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
        LanConnectPopupUtil.ShowInfo(FailureHint(error));
    }

    internal static string FailureHint(Exception error) => error switch
    {
        System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.AddressAlreadyInUse }
            => "联机端口正在使用。请关闭重复启动的游戏，或等上个房间关闭后重试。",
        System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.HostNotFound }
            => "无法解析节点地址。请检查网络或在节点设置中恢复推荐设置。",
        System.Net.Sockets.SocketException => "网络暂时不可用。请检查网络连接，再从节点设置打开联机体检。",
        System.Text.Json.JsonException => "无法读取节点配置。请打开节点设置，核对自定义节点或恢复推荐设置后保存。",
        TimeoutException when HasLocalizedMessage(error.Message) => error.Message,
        TimeoutException => "连接超时。请确认房主仍在大厅，双方至少启用一个共同可达节点，再用当前房间码重试。",
        InvalidOperationException => error.Message,
        _ => "远程联机失败。请确认全队版本一致，在节点设置中运行联机体检。"
    };

    private static bool HasLocalizedMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        foreach (char c in message)
        {
            if (c is >= '\u4e00' and <= '\u9fff')
                return true;
        }
        return false;
    }

}
