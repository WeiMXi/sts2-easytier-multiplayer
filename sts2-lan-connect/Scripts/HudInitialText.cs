using Godot;

namespace Sts2LanConnect.Scripts;

internal static class HudInitialText
{
    // Before the control enters the tree Godot may shape CJK text with the
    // default font and search system fallbacks for every label. Ready runs
    // synchronously during AddChild, before the parent measures its contents.
    internal static void Initialize(Label label, string text)
    {
        if (text.Length == 0 || System.Text.Ascii.IsValid(text) || label.IsNodeReady())
        {
            label.Text = text;
            return;
        }

        label.Connect(Node.SignalName.Ready, Callable.From(() =>
        {
            if (label.Text.Length == 0) label.Text = text;
        }), (uint)GodotObject.ConnectFlags.OneShot);
    }

    // Only inspect the newly built settings panel, never the live scene.
    // OptionButton owns its caption and must keep its current selection.
    internal static void PreparePanel(Control panel)
    {
        foreach (var node in panel.GetChildren())
        {
            if (node is Control child && child.GetChildCount() > 0) PreparePanel(child);
            if (node is Label label && !System.Text.Ascii.IsValid(label.Text))
            {
                string text = label.Text;
                label.Text = "";
                Initialize(label, text);
            }
            else if (node is Button button and not OptionButton && !System.Text.Ascii.IsValid(button.Text))
            {
                string text = button.Text;
                button.Text = "";
                button.Connect(Node.SignalName.Ready, Callable.From(() =>
                {
                    if (button.Text.Length == 0) button.Text = text;
                }), (uint)GodotObject.ConnectFlags.OneShot);
            }
        }
    }
}
