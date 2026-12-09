using System;
using Godot;
using CameraVector = System.Numerics.Vector2;

namespace Sts2LanConnect.Scripts;

internal sealed partial class EasyTierTopologyViewport : VBoxContainer
{
    private EasyTierGraphCamera _camera = null!;
    private Font _font = null!;
    private Panel _frame = null!;
    private Label _zoom = null!;
    private EasyTierTopologyView? _graph;
    private MouseButton _drag;
    private Vector2 _previous;
    private int _lastZoomPercent = -1;

    public EasyTierTopologyViewport() { }

    internal EasyTierTopologyViewport(EasyTierGraphCamera camera, Font font)
    {
        _camera = camera;
        _font = font;
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        MouseFilter = MouseFilterEnum.Ignore;
    }

    public override void _Ready()
    {
        if (_camera is null) return;
        var toolbar = new HBoxContainer();
        toolbar.AddThemeConstantOverride("separation", 5);
        _zoom = EasyTierNetworkHud.MakeLabel(_font, "100%", 14, new Color("#b4c9d1"));
        _zoom.CustomMinimumSize = new Vector2(46, 0);
        _zoom.HorizontalAlignment = HorizontalAlignment.Center;
        _zoom.VerticalAlignment = VerticalAlignment.Center;
        toolbar.AddChild(ControlButton("−", () => ZoomAtCenter(1 / 1.2f)));
        toolbar.AddChild(ControlButton("+", () => ZoomAtCenter(1.2f)));
        toolbar.AddChild(_zoom);
        toolbar.AddChild(ControlButton("100%", () => { if (_camera.Zoom > 0) ZoomAtCenter(1f / _camera.Zoom); }));
        toolbar.AddChild(ControlButton("适应", () => { _camera.Reset(); Present(); }));
        AddChild(toolbar);
        _frame = new Panel
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            ClipContents = true,
            MouseFilter = MouseFilterEnum.Stop,
            MouseForcePassScrollEvents = false,
            MouseDefaultCursorShape = CursorShape.PointingHand
        };
        _frame.AddThemeStyleboxOverride("panel", EasyTierNetworkHud.Box(new Color("#0c141f"), new Color("#304158"), 7, 0));
        _frame.GuiInput += CanvasInput;
        _frame.Resized += UpdateLayout;
        _frame.MouseExited += () =>
        {
            if (_drag != MouseButton.None && !Input.IsMouseButtonPressed(_drag)) EndDrag();
        };
        VisibilityChanged += () =>
        {
            if (!IsVisibleInTree() && _drag != MouseButton.None) EndDrag();
        };
        AddChild(_frame);
    }

    internal void SetHeight(float height)
    {
        if (_frame is null) return;
        _frame.CustomMinimumSize = new Vector2(0, Math.Max(64, height - 43));
    }

    internal void SetGraph(EasyTierTopologyView next)
    {
        if (_frame is null) return;
        if (_graph is not null)
        {
            _frame.RemoveChild(_graph);
            _graph.QueueFree();
        }
        _graph = next;
        _frame.AddChild(next);
        next.Size = next.CustomMinimumSize;
        UpdateLayout();
    }

    private Button ControlButton(string title, Action action)
    {
        var b = new Button { Text = title, FocusMode = FocusModeEnum.None, CustomMinimumSize = new Vector2(34, 30) };
        b.AddThemeFontOverride("font", _font);
        b.AddThemeFontSizeOverride("font_size", 15);
        b.AddThemeColorOverride("font_color", new Color("#dbebff"));
        b.AddThemeStyleboxOverride("normal", EasyTierNetworkHud.Box(new Color("#1a2a3d"), new Color("#3a516c"), 6, 4));
        b.AddThemeStyleboxOverride("hover", EasyTierNetworkHud.Box(new Color("#263e55"), new Color("#79aee2"), 6, 4));
        b.AddThemeStyleboxOverride("pressed", EasyTierNetworkHud.Box(new Color("#2e5462"), new Color("#8bcee5"), 6, 4));
        b.Pressed += action;
        return b;
    }

    private void CanvasInput(InputEvent input)
    {
        if (input is InputEventMouseButton button)
        {
            switch (button.ButtonIndex)
            {
                case MouseButton.WheelUp or MouseButton.WheelDown when button.Pressed:
                    _camera.ZoomAt(ToCamera(button.Position), button.ButtonIndex == MouseButton.WheelUp ? 1.14f : 1 / 1.14f);
                    Present();
                    _frame.AcceptEvent();
                    break;
                case MouseButton.Left or MouseButton.Middle:
                    if (button.Pressed && _drag == MouseButton.None)
                    {
                        _drag = button.ButtonIndex;
                        _previous = button.Position;
                        _frame.MouseDefaultCursorShape = CursorShape.Move;
                    }
                    else if (!button.Pressed && _drag == button.ButtonIndex) EndDrag();
                    _frame.AcceptEvent();
                    break;
            }
        }
        else if (input is InputEventMouseMotion motion && _drag != MouseButton.None)
        {
            var mask = _drag == MouseButton.Left ? MouseButtonMask.Left : MouseButtonMask.Middle;
            if ((motion.ButtonMask & mask) == 0) EndDrag();
            else
            {
                _camera.Pan(ToCamera(motion.Position - _previous));
                _previous = motion.Position;
                Present();
            }
            _frame.AcceptEvent();
        }
        else if (input is InputEventMagnifyGesture pinch)
        {
            _camera.ZoomAt(ToCamera(pinch.Position), pinch.Factor);
            Present();
            _frame.AcceptEvent();
        }
        else if (input is InputEventPanGesture pan)
        {
            _camera.Pan(ToCamera(-pan.Delta * 30f));
            Present();
            _frame.AcceptEvent();
        }
    }

    private void EndDrag()
    {
        _drag = MouseButton.None;
        _frame.MouseDefaultCursorShape = CursorShape.PointingHand;
    }

    private void ZoomAtCenter(float factor)
    {
        _camera.ZoomAt(ToCamera(_frame.Size / 2f), factor);
        Present();
    }

    private void UpdateLayout()
    {
        if (_graph is null) return;
        _camera.Resize(ToCamera(_frame.Size), ToCamera(_graph.Size));
        Present();
    }

    private void Present()
    {
        if (_graph is not null)
        {
            _graph.Scale = new Vector2(_camera.Zoom, _camera.Zoom);
            _graph.Position = new Vector2(_camera.Offset.X, _camera.Offset.Y);
        }
        int percent = Mathf.RoundToInt(_camera.Zoom * 100);
        if (_lastZoomPercent != percent)
        {
            _lastZoomPercent = percent;
            _zoom.Text = $"{percent}%";
        }
    }

    private static CameraVector ToCamera(Vector2 point) => new(point.X, point.Y);
}
