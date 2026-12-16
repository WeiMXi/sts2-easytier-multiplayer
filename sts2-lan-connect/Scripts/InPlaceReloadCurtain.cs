using Godot;

namespace Sts2LanConnect.Scripts;

// The native fade can be instant (or mouse-only). Use a separate, request-owned
// input barrier; do not pause the scene tree or stop the native ENet pump.
internal sealed partial class InPlaceReloadCurtain : CanvasLayer
{
    private Label? message;
    private Control? guard;
    private string text="正在同步读档…";
    public override void _Ready()
    {
        Layer=100;
        ProcessMode=ProcessModeEnum.Always;
        guard=new ColorRect { Color=new Color(0.08f,0.06f,0.065f,.96f), MouseFilter=Control.MouseFilterEnum.Stop };
        AddChild(guard);
        guard.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var center=new CenterContainer { MouseFilter=Control.MouseFilterEnum.Ignore };
        guard.AddChild(center);
        center.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        message=new Label { Text=text, HorizontalAlignment=HorizontalAlignment.Center,
            MouseFilter=Control.MouseFilterEnum.Ignore };
        message.AddThemeFontOverride("font",EasyTierOverlayFont.Regular);
        message.AddThemeFontSizeOverride("font_size",24);
        message.AddThemeColorOverride("font_color",EasyTierOverlayStyle.Gold);
        center.AddChild(message);
    }

    internal void Status(string next)
    {
        text=next;
        if(message is not null && IsInstanceValid(message))message.Text=next;
    }

    internal void Release()
    {
        SetProcessInput(false);
        if(guard is not null && IsInstanceValid(guard))guard.Hide();
        QueueFree();
    }

    public override void _Input(InputEvent input)
    {
        if(IsInsideTree() && guard is { Visible:true }) GetViewport().SetInputAsHandled();
    }
}
