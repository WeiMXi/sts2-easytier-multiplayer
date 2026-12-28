using Godot;
using MegaCrit.Sts2.Core.Nodes.Screens.Settings;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierSettingsEntrypoints
{
    private const string ButtonName = "Sts2EasyTierNodeSettingsButton";
    // Match the General tab's own layout so this entry hides with that tab.
    private const string GeneralRows = "ScrollContainer/Mask/Clipper/GeneralSettings/VBoxContainer";

    internal static Button MakeButton()
    {
        var button = new Button
        {
            Name = ButtonName,
            Text = "四海联机设置",
            TooltipText = "自定义队伍 Ping、联机体检、节点测速与 P2P 设置"
        };
        button.AddThemeFontOverride("font", EasyTierNetworkHud.CreateHudFont());
        foreach (string state in new[] { "normal", "hover", "pressed", "focus" })
        {
            bool focus = state == "focus";
            var box = EasyTierOverlayStyle.Box(focus ? Colors.Transparent :
                new Color(state == "hover" ? "#28616a" : state == "pressed" ? "#122937" : "#1b414c"),
                focus ? Colors.White : EasyTierOverlayStyle.Gold, 8, 6);
            box.SetBorderWidthAll(2);
            button.AddThemeStyleboxOverride(state, box);
        }
        button.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Gold);
        button.AddThemeColorOverride("font_hover_color", EasyTierOverlayStyle.Ink);
        button.Pressed += () => EasyTierNodeSettings.Show();
        return button;
    }

    internal static void EnsureSettingsButton(NSettingsScreen settings)
    {
        if (!settings.IsNodeReady() || !settings.IsVisibleInTree()
            || settings.GetNodeOrNull<VBoxContainer>(GeneralRows) is not { } rows) return;
        EnsureGeneralRow(rows, settings);
    }

    private static void EnsureGeneralRow(VBoxContainer rows, Control screen)
    {
        if (rows.GetNodeOrNull<Button>(ButtonName) is { } existing)
        {
            SettingsHint.TryPlay(screen, existing);
            return;
        }

        var button = MakeButton();
        button.CustomMinimumSize = new Vector2(0, 60);
        button.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        button.ClipText = true;
        void Caption() => button.Text = button.Size.X >= 520
            ? "四海联机设置    ·    队伍 Ping / 联机体检" : "四海联机设置";
        button.Resized += Caption;
        Caption();
        button.AddThemeFontSizeOverride("font_size", 24);
        rows.AddChild(button);
        rows.MoveChild(button, Math.Min(rows.GetChildCount() - 1, 1));

        // Wait for layout. The regular UI refresh retries if the tab starts hidden.
        Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(button) && GodotObject.IsInstanceValid(screen))
                SettingsHint.TryPlay(screen, button);
        }).CallDeferred();

        // Native controller links otherwise skip newly inserted rows.
        if (rows.GetNodeOrNull<Control>("LanguageLine/DisplayDropdownAnchor") is { } language)
        {
            if (language.GetNodeOrNull<Control>(language.FocusNeighborBottom) is { } next)
            {
                button.FocusNeighborBottom = next.GetPath();
                if (next.GetNodeOrNull<Control>(next.FocusNeighborTop) == language)
                    next.FocusNeighborTop = button.GetPath();
            }
            button.FocusNeighborTop = language.GetPath();
            language.FocusNeighborBottom = button.GetPath();
        }
    }
}
