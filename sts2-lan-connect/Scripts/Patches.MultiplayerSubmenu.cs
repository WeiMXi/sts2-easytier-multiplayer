using System;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Platform.Steam;
using MegaCrit.Sts2.Core.Saves.Managers;
using Steamworks;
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
    private const string RemoteArtworkPath = "easytier-spire-art.webp";
    private static Texture2D? _remoteArtwork;
    private static bool _checkedRemoteArtwork;
    private static readonly FieldInfo? LoadingOverlayField = typeof(NMultiplayerSubmenu).GetField("_loadingOverlay", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? HostButtonField = typeof(NMultiplayerSubmenu).GetField("_hostButton", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? LoadButtonField = typeof(NMultiplayerSubmenu).GetField("_loadButton", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? JoinButtonField = typeof(NMultiplayerSubmenu).GetField("_joinButton", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? StackField = typeof(NSubmenu).GetField("_stack", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly FieldInfo? RunSaveManagerField = typeof(SaveManager).GetField(
        "_runSaveManager", BindingFlags.Instance | BindingFlags.NonPublic);

    private static bool _nativeLoadGuardInstalled;

    internal static void InstallNativeLoadGuard()
    {
        if (_nativeLoadGuardInstalled) return;
        var harmony = new Harmony("sts2_lan_connect.native_load_guard");
        try
        {
            var startLoad = AccessTools.Method(typeof(NMultiplayerSubmenu), "StartLoad", new[] { typeof(NButton) });
            if (RunSaveManagerField is null || startLoad is null) return;
            harmony.Patch(startLoad,
                prefix: new HarmonyMethod(typeof(MultiplayerSubmenuPatches), nameof(GuideWrongSteamLoad)));
            var onHost = AccessTools.Method(typeof(NMultiplayerSubmenu), "OnHostPressed", new[] { typeof(NButton) });
            if (onHost is not null)
                harmony.Patch(onHost,
                    prefix: new HarmonyMethod(typeof(MultiplayerSubmenuPatches), nameof(GuideNonSteamHost)));
            _nativeLoadGuardInstalled = true;
        }
        catch (Exception ex)
        {
            harmony.UnpatchAll("sts2_lan_connect.native_load_guard");
            Log.Warn($"sts2_lan_connect native load hint unavailable: {ex.GetType().Name}");
        }
    }

    internal static bool ShouldGuideNonSteamNativeAction(bool steamInitialized) => !steamInitialized;

    internal static bool ResolveLanCreateVisible(bool steamInitialized, bool hasSave, bool nativeHostVisible) =>
        steamInitialized ? nativeHostVisible : !hasSave;

    internal static bool ResolveLanCreateEnabled(bool steamInitialized, bool hasSave, bool nativeHostEnabled) =>
        steamInitialized ? nativeHostEnabled : !hasSave;

    private static bool GuideNonSteamHost()
    {
        if (!ShouldGuideNonSteamNativeAction(SteamInitializer.Initialized)) return true;
        LanConnectPopupUtil.ShowInfo("当前处于无 Steam / 移动端环境，原版 Steam 建房不可用。\n请选择「创建远程房间」（支持房间码跨端异地联机）或「局域网创建」（同 Wi-Fi 直连）。");
        return false;
    }

    // Native Steam load validates a Steam ID. LAN/ENet saves instead use the
    // reserved local host ID, independent of the number of original guests.
    internal static bool IsLanRosterForSteamLoad(IEnumerable<ulong> ids, ulong steamLocal)
    {
        ulong[] roster = ids.ToArray();
        return steamLocal > LanConnectConstants.LanHostNetId
            && roster.Count(p => p == LanConnectConstants.LanHostNetId) == 1
            && !roster.Contains(steamLocal) && !roster.Contains(0UL)
            && roster.Distinct().Count() == roster.Length;
    }

    private static ulong TryGetLocalSteamId()
    {
        if (!SteamInitializer.Initialized) return 0UL;
        try { return SteamUser.GetSteamID().m_SteamID; }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException
            or EntryPointNotFoundException or TypeInitializationException) { return 0UL; }
    }

    private static bool GuideWrongSteamLoad()
    {
        try
        {
            if (ShouldGuideNonSteamNativeAction(SteamInitializer.Initialized))
            {
                if (!SaveManager.Instance.HasMultiplayerRunSave) return true;
                LanConnectPopupUtil.ShowInfo("当前处于无 Steam / 移动端环境，请原房主选择「继续远程联机」或「局域网继续」。");
                return false;
            }
            if (!SaveManager.Instance.HasMultiplayerRunSave
                || RunSaveManagerField?.GetValue(SaveManager.Instance) is not RunSaveManager saves)
                return true;
            var result = saves.LoadMultiplayerRunSave();
            if (!result.Success || result.SaveData?.Players is not { } players
                || !IsLanRosterForSteamLoad(players.Select(p => p.NetId), TryGetLocalSteamId()))
                return true;
            LanConnectPopupUtil.ShowInfo("这是 LAN / EasyTier 多人存档，不适用原版 Steam 读档。请原房主选择「继续远程联机」或「局域网继续」。");
            return false;
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect native load hint failed: {ex.GetType().Name}");
            return true;
        }
    }

    // Basic file presence is independent of the native Steam button. Only the
    // existing LAN host flow validates the save after the player selects Continue.
    internal static bool CanUseRemoteSlot(bool active, bool hasSave, bool nativeHostEnabled)
        => active || hasSave || nativeHostEnabled;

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
            bool steamReady = SteamInitializer.Initialized;
            if (!steamReady && ResolveButton(submenu, JoinButtonField, "ButtonContainer/JoinButton") is { } joinButton)
            {
                joinButton.Visible = true;
                joinButton.SetEnabled(true);
            }
            // Mobile menus may not have constructed the native Load slot yet.
            if (hostButton?.GetParent() is not { } hostParent) return;

            NSubmenuButton? lanButton = FindLanCreateButton(submenu);
            if (lanButton == null)
            {
                Node parent = hostParent;
                lanButton = hostButton.Duplicate(DuplicateWithoutSignals) as NSubmenuButton;
                if (lanButton == null)
                {
                    Log.Error("sts2_lan_connect failed to duplicate HostButton for LAN create button.");
                    return;
                }

                lanButton.Name = LanConnectConstants.MultiplayerLanCreateButtonName;
                if (!ConfigureLanCreateButton(lanButton)) { lanButton.QueueFree(); return; }
                lanButton.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ => OnLanCreatePressed(submenu)));
                parent.AddChild(lanButton);
                parent.MoveChild(lanButton, hostButton.GetIndex() + 1);
            }

            bool hasSave = SaveManager.Instance.HasMultiplayerRunSave;
            lanButton.Visible = ResolveLanCreateVisible(steamReady, hasSave, hostButton.Visible);
            lanButton.SetEnabled(ResolveLanCreateEnabled(steamReady, hasSave, hostButton.IsEnabled));
            EnsureRemoteButtons(submenu, hostButton);

            if (loadButton?.GetParent() is not { } loadParent) return;

            NSubmenuButton? lanContinueButton = FindLanContinueButton(submenu);
            if (lanContinueButton == null)
            {
                Node parent = loadParent;
                lanContinueButton = loadButton.Duplicate(DuplicateWithoutSignals) as NSubmenuButton;
                if (lanContinueButton == null)
                {
                    Log.Error("sts2_lan_connect failed to duplicate LoadButton for LAN continue button.");
                    return;
                }

                lanContinueButton.Name = LanConnectConstants.MultiplayerLanContinueButtonName;
                if (!ConfigureLanContinueButton(lanContinueButton)) { lanContinueButton.QueueFree(); return; }
                lanContinueButton.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ => OnLanContinuePressed(submenu)));
                parent.AddChild(lanContinueButton);
                parent.MoveChild(lanContinueButton, loadButton.GetIndex() + 1);
            }

            lanContinueButton.Visible = hasSave;
            lanContinueButton.SetEnabled(hasSave);
        }
        catch (Exception ex)
        {
            Log.Error($"sts2_lan_connect failed to inject LAN multiplayer buttons: {ex}");
        }
    }

    private static void EnsureRemoteButtons(NMultiplayerSubmenu submenu, NSubmenuButton hostButton)
    {
        if (hostButton.GetParent() is not { } parent) return;
        NSubmenuButton? remote = parent.GetNodeOrNull<NSubmenuButton>("EasyTierHostButton");
        if (remote is null && hostButton.Duplicate(DuplicateWithoutSignals) is NSubmenuButton button)
        {
            remote = button;
            remote.Name = "EasyTierHostButton";
            remote.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ =>
            {
                if (!EasyTierSession.IsRunning)
                {
                    if (SaveManager.Instance.HasMultiplayerRunSave) ChooseRemoteResume(submenu);
                    else ChooseRemoteMode(submenu);
                    return;
                }

                EasyTierSteamInvites.ClearHost();
                bool stopped = EasyTierSession.DisconnectAndStop();
                EnsureRemoteButtons(submenu, hostButton);
                if (!stopped)
                    LanConnectPopupUtil.ShowInfo("正在关闭本机的 EasyTier 联机通道。关闭后可重新创建远程房间。");
            }));
            parent.AddChild(remote);
            parent.MoveChild(remote, hostButton.GetIndex() + 2);
        }
        if (remote is null) return;

        // Reuse the reachable remote-host slot. A separate standard Godot Button at the end
        // of the native game's list is easy to miss and may be outside the focus/visible area.
        const string runningMetaKey = "sts2_easytier_remote_active";
        bool active = EasyTierSession.IsRunning;
        bool continuing = SaveManager.Instance.HasMultiplayerRunSave;
        bool steamReady = SteamInitializer.Initialized;
        bool hostSlotReady = ResolveLanCreateEnabled(steamReady, continuing, hostButton.IsEnabled);
        int state = active ? 2 : continuing ? 1 : 0;
        if (!remote.HasMeta(runningMetaKey) || remote.GetMeta(runningMetaKey).AsInt32() != state)
        {
            if (remote.GetNodeOrNull<MegaLabel>("%Title") is not { } title ||
                remote.GetNodeOrNull<MegaRichTextLabel>("%Description") is not { } description)
            {
                remote.Visible = false;
                return;
            }
            title.SetTextAutoSize(active ? "断开远程联机" : continuing ? "继续远程联机" : "创建远程房间");
            description.Text = active
                ? "关闭本 MOD 启动的 EasyTier 网络。若仍在远程房间内，也会退出房间。"
                : continuing ? "通过 EasyTier 继续已有的多人存档，仅原队友可加入（支持跨端续局）。"
                    : "用 EasyTier 创建标准或恐惧房间，支持房间码跨端异地联机或 Steam 好友加入。";
            remote.SetMeta(runningMetaKey, state);
        }
        remote.Visible = active || ResolveLanCreateVisible(steamReady, continuing, hostButton.Visible) || continuing;
        remote.SetEnabled(CanUseRemoteSlot(active, continuing, hostSlotReady));
        ApplyRemoteArtwork(remote);
    }

    internal static void ApplyRemoteArtwork(NSubmenuButton remote)
    {
        // Leave native frame, tint, animation, lock icon and layout untouched.
        if (remote.GetNodeOrNull<TextureRect>("SubmenuPortrait") is not { } portrait) return;
        if (!_checkedRemoteArtwork)
        {
            _checkedRemoteArtwork = true;
            try
            {
                // build_pck packs raw assets, so decode directly from the mounted Mod PCK.
                if (WorkshopStorage.Data.PackFileExists(RemoteArtworkPath))
                {
                    using var pixels = new Image();
                    if (pixels.LoadWebpFromBuffer(WorkshopStorage.Data.ReadPackBytes(RemoteArtworkPath)) == Error.Ok)
                        _remoteArtwork = ImageTexture.CreateFromImage(pixels);
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"sts2_lan_connect remote menu artwork unavailable: {ex.GetType().Name}");
            }
        }
        if (_remoteArtwork is not null && !ReferenceEquals(portrait.Texture, _remoteArtwork))
            portrait.Texture = _remoteArtwork;
    }

    private static AcceptDialog? _resumeDialog;

    private static void ChooseRemoteResume(NMultiplayerSubmenu submenu)
    {
        if (EasyTierRememberedRooms.Current.Host is null)
        {
            OnLanContinuePressed(submenu, remote: true);
            return;
        }
        if (Engine.GetMainLoop() is not SceneTree tree || !GodotObject.IsInstanceValid(tree.Root) || !GodotObject.IsInstanceValid(submenu)) return;
        if (GodotObject.IsInstanceValid(_resumeDialog) && !_resumeDialog!.IsQueuedForDeletion()) return;

        Control? previousFocus = tree.Root.GuiGetFocusOwner();
        bool resuming = false;
        var dialog = new AcceptDialog
        {
            Title = "继续远程联机",
            DialogText = "通常复用原房间码。如果原队友连上中继却找不到房主路由，可以换新房间码，只重建 EasyTier 网络，不改变存档和原玩家名单。",
            DialogAutowrap = true,
            OkButtonText = "取消"
        };
        _resumeDialog = dialog;
        void Resume(bool renew)
        {
            resuming = true;
            dialog.Hide();
            dialog.QueueFree();
            if (GodotObject.IsInstanceValid(submenu) && submenu.IsVisibleInTree()
                && !EasyTierSession.IsRunning && SaveManager.Instance.HasMultiplayerRunSave)
                TaskHelper.RunSafely(ContinueAsync(submenu, remote: true, renewRoom: renew));
        }
        dialog.AddButton("用原房间码续局", true, "reuse").Pressed += () => Resume(false);
        dialog.AddButton("换新房间码续局", false, "renew").Pressed += () => Resume(true);
        dialog.Confirmed += dialog.QueueFree;
        dialog.CloseRequested += dialog.QueueFree;
        dialog.Canceled += dialog.QueueFree;
        dialog.TreeExiting += () =>
        {
            if (ReferenceEquals(_resumeDialog, dialog)) _resumeDialog = null;
            if (!resuming) EasyTierUi.RestoreFocusDeferred(previousFocus);
        };
        tree.Root.AddChild(dialog);
        EasyTierOverlayFont.Apply(dialog);
        dialog.PopupCentered(new Vector2I(525, 0));
    }

    private static void ChooseRemoteMode(NMultiplayerSubmenu submenu)
    {
        EasyTierRoomModePicker.Open(submenu, LanConnectHostFlow.DreadUnlocked(), mode =>
        {
            if (GodotObject.IsInstanceValid(submenu) && submenu.IsVisibleInTree() && !EasyTierSession.IsRunning)
                OnLanCreatePressed(submenu, remote: true, mode: mode);
        });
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
        EasyTierRoom? previousRoom = null, SerializableRun? checkpoint = null, bool autoReady = false,
        bool renewRoom = false)
    {
        if (checkpoint is null) SaveCurrentPlayerName(submenu);

        Control? loadingOverlay = LoadingOverlayField?.GetValue(submenu) as Control;
        NSubmenuStack? stack = StackField?.GetValue(submenu) as NSubmenuStack;
        if (loadingOverlay == null || stack == null)
        {
            LanConnectPopupUtil.ShowInfo("多人页面未就绪，请重新打开后选择继续。");
            return Task.CompletedTask;
        }

        return LanConnectHostFlow.StartLanContinueAsync(loadingOverlay, stack, remote, previousRoom, checkpoint, autoReady, renewRoom);
    }

    private static bool ConfigureLanCreateButton(NSubmenuButton button)
    {
        if (button.GetNodeOrNull<MegaLabel>("%Title") is not { } title ||
            button.GetNodeOrNull<MegaRichTextLabel>("%Description") is not { } description) return false;
        title.SetTextAutoSize("局域网创建");
        description.Text = "创建一个局域网房间，安装本 MOD 的电脑或移动端玩家可通过内网 IP 直连。";
        return true;
    }

    private static bool ConfigureLanContinueButton(NSubmenuButton button)
    {
        if (button.GetNodeOrNull<MegaLabel>("%Title") is not { } title ||
            button.GetNodeOrNull<MegaRichTextLabel>("%Description") is not { } description) return false;
        title.SetTextAutoSize("局域网继续");
        description.Text = "继续已保存的局域网多人存档。仅原房间成员可重新加入。";
        return true;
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
