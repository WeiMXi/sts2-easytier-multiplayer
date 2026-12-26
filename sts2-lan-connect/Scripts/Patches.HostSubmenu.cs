using System;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.addons.mega_text;

namespace Sts2LanConnect.Scripts;

internal static class HostSubmenuPatches
{
    private const int DuplicateWithoutSignals = 14;
    private const string HookedMetaKey = "sts2_lan_connect_host_hooks";
    private static readonly FieldInfo? LoadingOverlayField = typeof(NMultiplayerHostSubmenu).GetField("_loadingOverlay", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? StackField = typeof(NSubmenu).GetField("_stack", BindingFlags.Instance | BindingFlags.NonPublic);

    private const string RetryKey = "sts2_lan_host_retry_at";
    private const string MissingKey = "sts2_lan_template_missing";
    private static NSubmenuButton? Template(NMultiplayerHostSubmenu menu)
    {
        static bool Compatible(NSubmenuButton button) =>
            button.Name != LanConnectConstants.HostButtonName &&
            button.GetNodeOrNull<MegaLabel>("%Title") != null &&
            button.GetNodeOrNull<MegaRichTextLabel>("%Description") != null;
        if (menu.GetNodeOrNull<NSubmenuButton>("StandardButton") is {} direct && Compatible(direct)) return direct;
        if (menu.FindChild("StandardButton",true,false) is NSubmenuButton nested && Compatible(nested)) return nested;
        foreach (var item in menu.FindChildren("*","",true,false))
            if (item is NSubmenuButton button && Compatible(button)) return button;
        return null;
    }

    internal static void EnsureLanHostButton(NMultiplayerHostSubmenu submenu)
    {
        try
        {
            if (FindHostButton(submenu) != null || !submenu.IsVisibleInTree())
            {
                return;
            }

            if (submenu.HasMeta(RetryKey) && submenu.GetMeta(RetryKey).AsInt64() > System.Environment.TickCount64) return;
            submenu.SetMeta(RetryKey,System.Environment.TickCount64+2000);
            var template = Template(submenu);
            if (template?.GetParent() is not {} parent)
            {
                if (!submenu.HasMeta(MissingKey))
                {
                    submenu.SetMeta(MissingKey,true);
                    Log.Warn("SpireLink host menu is waiting for a compatible button.");
                }
                return;
            }
            NSubmenuButton? lanButton = template.Duplicate(DuplicateWithoutSignals) as NSubmenuButton;
            if (lanButton == null)
            {
                Log.Error("sts2_lan_connect failed to duplicate StandardButton for LAN host button.");
                return;
            }

            lanButton.Name = LanConnectConstants.HostButtonName;
            if (!ConfigureLanButton(lanButton)) { lanButton.QueueFree(); return; }
            lanButton.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ => OnLanHostPressed(submenu)));
            parent.AddChild(lanButton);
            parent.MoveChild(lanButton, template.GetIndex() + 1);
        }
        catch (Exception ex)
        {
            Log.Error($"sts2_lan_connect failed to inject LAN host button: {ex}");
        }
    }

    internal static void ScheduleEnsureLanHostButton(NMultiplayerHostSubmenu submenu, string source)
    {
        if (!GodotObject.IsInstanceValid(submenu))
        {
            return;
        }

        if (submenu.HasMeta(HookedMetaKey) && source=="runtime_monitor" && FindHostButton(submenu)!=null) return;
        if (!submenu.HasMeta(HookedMetaKey))
        {
            submenu.SetMeta(HookedMetaKey, true);
            submenu.Connect(Node.SignalName.TreeEntered, Callable.From(() => QueueEnsureLanHostButton(submenu, "tree_entered")));
            submenu.Connect(Node.SignalName.Ready, Callable.From(() => QueueEnsureLanHostButton(submenu, "ready")));
            submenu.Connect(CanvasItem.SignalName.VisibilityChanged, Callable.From(() => QueueEnsureLanHostButton(submenu, "visibility_changed")));
        }

        Callable.From(() => TryEnsureLanHostButton(submenu, source)).CallDeferred();
    }

    private static void QueueEnsureLanHostButton(NMultiplayerHostSubmenu submenu, string source)
    {
        Callable.From(() => TryEnsureLanHostButton(submenu, source)).CallDeferred();
    }

    private static void TryEnsureLanHostButton(NMultiplayerHostSubmenu submenu, string source)
    {
        if (!GodotObject.IsInstanceValid(submenu) || !submenu.IsInsideTree() || !submenu.IsNodeReady())
        {
            return;
        }

        bool alreadyInstalled = FindHostButton(submenu) != null;
        EnsureLanHostButton(submenu);
        if (!alreadyInstalled && FindHostButton(submenu) != null)
        {
            Log.Info($"sts2_lan_connect injected LAN host button via {source}");
        }
    }

    private static void OnLanHostPressed(NMultiplayerHostSubmenu submenu)
    {
        Control? loadingOverlay = LoadingOverlayField?.GetValue(submenu) as Control;
        NSubmenuStack? stack = StackField?.GetValue(submenu) as NSubmenuStack;
        if (loadingOverlay == null || stack == null)
        {
            Log.Error($"sts2_lan_connect could not resolve host flow dependencies. loadingOverlayNull={loadingOverlay == null} stackNull={stack == null}");
            LanConnectPopupUtil.ShowInfo("未能启动 LAN Host：页面上下文未就绪，请重新打开 Host 页面后再试。");
            return;
        }

        TaskHelper.RunSafely(LanConnectHostFlow.StartLanHostAsync(GameMode.Standard, loadingOverlay, stack));
    }

    private static bool ConfigureLanButton(NSubmenuButton button)
    {
        var title = button.GetNodeOrNull<MegaLabel>("%Title");
        var description = button.GetNodeOrNull<MegaRichTextLabel>("%Description");
        if (title == null || description == null) return false;
        title.SetTextAutoSize("Host LAN");
        description.Text = "创建一个局域网房间（标准模式），好友可通过 IP 直连。";
        return true;
    }

    private static Control? FindHostButton(NMultiplayerHostSubmenu submenu)
    {
        return submenu.FindChild(LanConnectConstants.HostButtonName, recursive: true, owned: false) as Control;
    }
}
