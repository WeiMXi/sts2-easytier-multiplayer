using System;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.addons.mega_text;

namespace Sts2LanConnect.Scripts;

internal static class MultiplayerSubmenuPatches
{
    private const int DuplicateWithoutSignals = 14;
    private const string HookedMetaKey = "sts2_lan_connect_multiplayer_hooks";
    private const string LoadFailedNotifiedMetaKey = "sts2_lan_connect_load_failed_notified";
    private static readonly FieldInfo? LoadingOverlayField = typeof(NMultiplayerSubmenu).GetField("_loadingOverlay", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? HostButtonField = typeof(NMultiplayerSubmenu).GetField("_hostButton", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? LoadButtonField = typeof(NMultiplayerSubmenu).GetField("_loadButton", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? StackField = typeof(NSubmenu).GetField("_stack", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static void ScheduleEnsureLanCreateButton(NMultiplayerSubmenu submenu, string source)
    {
        if (!GodotObject.IsInstanceValid(submenu))
        {
            return;
        }

        if (!submenu.HasMeta(HookedMetaKey))
        {
            submenu.SetMeta(HookedMetaKey, true);
            submenu.Connect(Node.SignalName.TreeEntered, Callable.From(() => QueueEnsureLanCreateButton(submenu, "tree_entered")));
            submenu.Connect(Node.SignalName.Ready, Callable.From(() => QueueEnsureLanCreateButton(submenu, "ready")));
            submenu.Connect(CanvasItem.SignalName.VisibilityChanged, Callable.From(() => QueueEnsureLanCreateButton(submenu, "visibility_changed")));
        }

        Callable.From(() => TryEnsureLanCreateButton(submenu, source)).CallDeferred();
    }

    private static void QueueEnsureLanCreateButton(NMultiplayerSubmenu submenu, string source)
    {
        Callable.From(() => TryEnsureLanCreateButton(submenu, source)).CallDeferred();
    }

    private static void TryEnsureLanCreateButton(NMultiplayerSubmenu submenu, string source)
    {
        if (!GodotObject.IsInstanceValid(submenu) || !submenu.IsInsideTree() || !submenu.IsNodeReady())
        {
            return;
        }

        bool hadCreateButton = FindLanCreateButton(submenu) != null;
        bool hadContinueButton = FindLanContinueButton(submenu) != null;
        EnsureLanButtons(submenu);
        EnsurePlayerNameControls(submenu);
        if ((!hadCreateButton && FindLanCreateButton(submenu) != null) || (!hadContinueButton && FindLanContinueButton(submenu) != null))
        {
            NSubmenuButton? hostButton = ResolveButton(submenu, HostButtonField, "ButtonContainer/HostButton");
            Node? parent = hostButton?.GetParent();
            Log.Info($"sts2_lan_connect injected LAN multiplayer buttons via {source}; hostButton={hostButton?.GetPath().ToString() ?? "<null>"}, parentType={parent?.GetType().FullName ?? "<null>"}");
        }
    }

    internal static void EnsureLanButtons(NMultiplayerSubmenu submenu)
    {
        try
        {
            NSubmenuButton? hostButton = ResolveButton(submenu, HostButtonField, "ButtonContainer/HostButton");
            NSubmenuButton? loadButton = ResolveButton(submenu, LoadButtonField, "ButtonContainer/LoadButton");
            if (hostButton == null || loadButton == null)
            {
                Log.Error($"sts2_lan_connect failed to resolve multiplayer submenu buttons. hostNull={hostButton == null} loadNull={loadButton == null}");
                return;
            }

            NSubmenuButton? lanButton = FindLanCreateButton(submenu);
            if (lanButton == null)
            {
                Node parent = hostButton.GetParent();
                lanButton = hostButton.Duplicate(DuplicateWithoutSignals) as NSubmenuButton;
                if (lanButton == null)
                {
                    Log.Error("sts2_lan_connect failed to duplicate HostButton for LAN create button.");
                    return;
                }

                lanButton.Name = LanConnectConstants.MultiplayerLanCreateButtonName;
                ConfigureLanCreateButton(lanButton);
                lanButton.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ => OnLanCreatePressed(submenu)));
                parent.AddChild(lanButton);
                parent.MoveChild(lanButton, hostButton.GetIndex() + 1);
            }

            lanButton.Visible = hostButton.Visible;
            lanButton.SetEnabled(hostButton.IsEnabled);
            EnsureRemoteButtons(submenu, hostButton, loadButton);

            NSubmenuButton? lanContinueButton = FindLanContinueButton(submenu);
            if (lanContinueButton == null)
            {
                Node parent = loadButton.GetParent();
                lanContinueButton = loadButton.Duplicate(DuplicateWithoutSignals) as NSubmenuButton;
                if (lanContinueButton == null)
                {
                    Log.Error("sts2_lan_connect failed to duplicate LoadButton for LAN continue button.");
                    return;
                }

                lanContinueButton.Name = LanConnectConstants.MultiplayerLanContinueButtonName;
                ConfigureLanContinueButton(lanContinueButton);
                lanContinueButton.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ => OnLanContinuePressed(submenu)));
                parent.AddChild(lanContinueButton);
                parent.MoveChild(lanContinueButton, loadButton.GetIndex() + 1);
            }

            bool hasMultiplayerSave = loadButton.Visible && SaveManager.Instance.HasMultiplayerRunSave;
            lanContinueButton.Visible = loadButton.Visible;
            lanContinueButton.SetEnabled(hasMultiplayerSave);
            NotifyIfVanillaLoadRejectedLanSave(loadButton, hasMultiplayerSave);
        }
        catch (Exception ex)
        {
            Log.Error($"sts2_lan_connect failed to inject LAN multiplayer buttons: {ex}");
        }
    }

    private static void NotifyIfVanillaLoadRejectedLanSave(NSubmenuButton loadButton, bool hasMultiplayerSave)
    {
        if (!hasMultiplayerSave || loadButton.IsEnabled)
        {
            if (loadButton.HasMeta(LoadFailedNotifiedMetaKey) && loadButton.GetMeta(LoadFailedNotifiedMetaKey).AsBool())
            {
                loadButton.SetMeta(LoadFailedNotifiedMetaKey, false);
            }

            return;
        }

        if (loadButton.HasMeta(LoadFailedNotifiedMetaKey) && loadButton.GetMeta(LoadFailedNotifiedMetaKey).AsBool())
        {
            return;
        }

        loadButton.SetMeta(LoadFailedNotifiedMetaKey, true);
        var lanSave = SaveManager.Instance.LoadAndCanonicalizeMultiplayerRunSave(LanConnectConstants.LanHostNetId);
        if (lanSave.Success && lanSave.SaveData is not null)
        {
            LanConnectPopupUtil.ShowInfo("检测到当前多人存档为 LAN / EasyTier 联机存档（存档未损坏）。原版「继续」按钮仅校验 Steam ID，请直接点击「继续远程联机」或「局域网继续」加载。");
        }
    }

    private static void EnsureRemoteButtons(NMultiplayerSubmenu submenu, NSubmenuButton hostButton, NSubmenuButton loadButton)
    {
        Node parent = hostButton.GetParent();
        NSubmenuButton? remote = parent.GetNodeOrNull<NSubmenuButton>("EasyTierHostButton");
        if (remote is null && hostButton.Duplicate(DuplicateWithoutSignals) is NSubmenuButton button)
        {
            remote = button;
            remote.Name = "EasyTierHostButton";
            remote.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ =>
            {
                if (!EasyTierSession.IsRunning)
                {
                    if (loadButton.Visible) OnLanContinuePressed(submenu, remote: true);
                    else ChooseRemoteMode(submenu);
                    return;
                }

                EasyTierSteamInvites.ClearHost();
                bool stopped = EasyTierSession.DisconnectAndStop();
                EnsureRemoteButtons(submenu, hostButton, loadButton);
                if (!stopped)
                    LanConnectPopupUtil.ShowInfo("正在关闭本机的 EasyTier 联机进程。关闭后可重新创建远程房间。");
            }));
            parent.AddChild(remote);
            parent.MoveChild(remote, hostButton.GetIndex() + 2);
        }
        if (remote is null) return;

        // Reuse the reachable remote-host slot. A separate standard Godot Button at the end
        // of the native game's list is easy to miss and may be outside the focus/visible area.
        const string runningMetaKey = "sts2_easytier_remote_active";
        bool active = EasyTierSession.IsRunning;
        bool continuing = loadButton.Visible;
        bool canContinue = continuing && SaveManager.Instance.HasMultiplayerRunSave;
        int state = active ? 2 : continuing ? 1 : 0;
        if (!remote.HasMeta(runningMetaKey) || remote.GetMeta(runningMetaKey).AsInt32() != state)
        {
            remote.SetMeta(runningMetaKey, state);
            remote.GetNode<MegaLabel>("%Title").SetTextAutoSize(active ? "断开远程联机" : continuing ? "继续远程联机" : "创建远程房间");
            remote.GetNode<MegaRichTextLabel>("%Description").Text = active
                ? "关闭本 MOD 启动的 EasyTier 网络。若仍在远程房间内，也会退出房间。"
                : continuing ? "通过 EasyTier 继续已有的多人存档，仅原队友可加入。"
                    : "用 EasyTier 创建标准或恐惧房间，通过 Steam 好友列表或房间码加入。";
        }
        remote.Visible = active || hostButton.Visible || continuing;
        remote.SetEnabled(active || (continuing ? canContinue : hostButton.IsEnabled));
    }

    private static void ChooseRemoteMode(NMultiplayerSubmenu submenu)
    {
        if (Engine.GetMainLoop() is not SceneTree tree || !GodotObject.IsInstanceValid(submenu)) return;
        bool unlocked = LanConnectHostFlow.DreadUnlocked();
        var dialog = new AcceptDialog
        {
            Title = "创建远程房间",
            DialogText = unlocked ? "选择 EasyTier 房间的游戏模式。" : "恐惧模式尚未在当前存档解锁。",
            DialogAutowrap = true,
            OkButtonText = "取消"
        };
        void Create(GameMode mode)
        {
            dialog.QueueFree();
            if (GodotObject.IsInstanceValid(submenu) && submenu.IsVisibleInTree() && !EasyTierSession.IsRunning)
                OnLanCreatePressed(submenu, remote: true, mode: mode);
        }
        dialog.AddButton("标准房间", true, "normal").Pressed += () => Create(GameMode.Standard);
        var dread = dialog.AddButton("恐惧房间", false, "dread");
        dread.Disabled = !unlocked;
        dread.Pressed += () => Create(GameMode.Dread);
        dialog.Confirmed += dialog.QueueFree;
        dialog.CloseRequested += dialog.QueueFree;
        tree.Root.AddChild(dialog);
        EasyTierOverlayFont.Apply(dialog);
        dialog.PopupCentered(new Vector2I(430, 0));
    }

    private static void OnLanCreatePressed(NMultiplayerSubmenu submenu, bool remote = false,
        GameMode mode = GameMode.Standard)
    {
        SaveCurrentPlayerName(submenu);

        Control? loadingOverlay = LoadingOverlayField?.GetValue(submenu) as Control;
        NSubmenuStack? stack = StackField?.GetValue(submenu) as NSubmenuStack;
        if (loadingOverlay == null || stack == null)
        {
            Log.Error($"sts2_lan_connect could not resolve top-level host flow dependencies. loadingOverlayNull={loadingOverlay == null} stackNull={stack == null}");
            LanConnectPopupUtil.ShowInfo("未能启动 LAN Host：页面上下文未就绪，请重新打开多人页面后再试。");
            return;
        }

        TaskHelper.RunSafely(LanConnectHostFlow.StartLanHostAsync(mode, loadingOverlay, stack, remote));
    }

    private static void OnLanContinuePressed(NMultiplayerSubmenu submenu, bool remote = false) =>
        TaskHelper.RunSafely(ContinueAsync(submenu, remote));

    internal static Task ContinueAsync(NMultiplayerSubmenu submenu, bool remote,
        EasyTierRoom? previousRoom = null, SerializableRun? checkpoint = null, bool autoReady = false)
    {
        if (checkpoint is null) SaveCurrentPlayerName(submenu);

        Control? loadingOverlay = LoadingOverlayField?.GetValue(submenu) as Control;
        NSubmenuStack? stack = StackField?.GetValue(submenu) as NSubmenuStack;
        if (loadingOverlay == null || stack == null)
        {
            LanConnectPopupUtil.ShowInfo("多人页面未就绪，请重新打开后选择继续。");
            return Task.CompletedTask;
        }

        return LanConnectHostFlow.StartLanContinueAsync(loadingOverlay, stack, remote, previousRoom, checkpoint, autoReady);
    }

    private static void ConfigureLanCreateButton(NSubmenuButton button)
    {
        MegaLabel title = button.GetNode<MegaLabel>("%Title");
        MegaRichTextLabel description = button.GetNode<MegaRichTextLabel>("%Description");
        title.SetTextAutoSize("局域网创建");
        description.Text = "创建一个局域网房间，安装本 MOD 的玩家可通过内网 IP 直连。";
    }

    private static void ConfigureLanContinueButton(NSubmenuButton button)
    {
        MegaLabel title = button.GetNode<MegaLabel>("%Title");
        MegaRichTextLabel description = button.GetNode<MegaRichTextLabel>("%Description");
        title.SetTextAutoSize("局域网继续");
        description.Text = "继续已保存的局域网多人存档。仅原房间成员可重新加入。";
    }

    private static void EnsurePlayerNameControls(NMultiplayerSubmenu submenu)
    {
        if (FindPlayerNameContainer(submenu) != null)
        {
            RefreshStoredPlayerName(submenu);
            return;
        }

        NSubmenuButton? hostButton = ResolveButton(submenu, HostButtonField, "ButtonContainer/HostButton");
        Control? buttonContainer = hostButton?.GetParent<Control>();
        Control? parent = buttonContainer?.GetParent<Control>();
        if (buttonContainer == null || parent == null)
        {
            return;
        }

        VBoxContainer container = new()
        {
            Name = LanConnectConstants.PlayerNameContainerName,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkBegin
        };

        Label title = new()
        {
            Text = "联机昵称（可选）",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };

        NMegaLineEdit input = new()
        {
            Name = LanConnectConstants.PlayerNameInputName,
            PlaceholderText = "留空则使用默认 LAN 名称",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Text = LanConnectConfig.PreferredPlayerName
        };

        input.Connect(LineEdit.SignalName.TextSubmitted, Callable.From<string>(_ => SaveCurrentPlayerName(submenu)));
        input.Connect(Control.SignalName.FocusExited, Callable.From(() => SaveCurrentPlayerName(submenu)));

        HBoxContainer heading = new() { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        heading.AddChild(title);
        heading.AddChild(EasyTierSettingsEntrypoints.MakeButton());
        container.AddChild(heading);
        container.AddChild(input);

        parent.AddChild(container);
        parent.MoveChild(container, buttonContainer.GetIndex() + 1);
    }

    private static void RefreshStoredPlayerName(NMultiplayerSubmenu submenu)
    {
        NMegaLineEdit? input = FindPlayerNameInput(submenu);
        if (input == null || input.HasFocus())
        {
            return;
        }

        string preferredName = LanConnectConfig.PreferredPlayerName;
        if (!string.Equals(input.Text, preferredName, StringComparison.Ordinal))
        {
            input.Text = preferredName;
        }
    }

    private static NSubmenuButton? FindLanCreateButton(NMultiplayerSubmenu submenu)
    {
        return submenu.FindChild(LanConnectConstants.MultiplayerLanCreateButtonName, recursive: true, owned: false) as NSubmenuButton;
    }

    private static NSubmenuButton? FindLanContinueButton(NMultiplayerSubmenu submenu)
    {
        return submenu.FindChild(LanConnectConstants.MultiplayerLanContinueButtonName, recursive: true, owned: false) as NSubmenuButton;
    }

    private static Control? FindPlayerNameContainer(NMultiplayerSubmenu submenu)
    {
        return submenu.FindChild(LanConnectConstants.PlayerNameContainerName, recursive: true, owned: false) as Control;
    }

    private static NMegaLineEdit? FindPlayerNameInput(NMultiplayerSubmenu submenu)
    {
        return submenu.FindChild(LanConnectConstants.PlayerNameInputName, recursive: true, owned: false) as NMegaLineEdit;
    }

    private static void SaveCurrentPlayerName(NMultiplayerSubmenu submenu)
    {
        NMegaLineEdit? input = FindPlayerNameInput(submenu);
        if (input == null)
        {
            return;
        }

        LanConnectConfig.PreferredPlayerName = input.Text;
        if (!string.Equals(input.Text, LanConnectConfig.PreferredPlayerName, StringComparison.Ordinal))
        {
            input.Text = LanConnectConfig.PreferredPlayerName;
        }
    }

    private static NSubmenuButton? ResolveButton(NMultiplayerSubmenu submenu, FieldInfo? field, string fallbackPath)
    {
        return field?.GetValue(submenu) as NSubmenuButton ?? submenu.GetNodeOrNull<NSubmenuButton>(fallbackPath);
    }
}
