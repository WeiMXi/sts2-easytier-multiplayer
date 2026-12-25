using System;
using Godot;
using CameraVector = System.Numerics.Vector2;

namespace Sts2LanConnect.Scripts;

internal sealed partial class EasyTierTopologyViewport : VBoxContainer
{
    private EasyTierGraphCamera _camera = null!;
    private Font _font = null!;
    private Panel _frame = null!;
    private Control _grid = null!;
    private static readonly Color GridInk = new("#657f9524");
    private Label _zoom = null!;
    private readonly Label[] _legend = new Label[3];
    private EasyTierTopologyView? _graph;
    private MouseButton _drag;
    private uint? _dragNodeId;
    internal Action<EasyTierHudPeer>? PlayerClicked;
    private Vector2 _pressed;
    private bool _moved;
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
        _zoom = EasyTierNetworkHud.MakeLabel(_font, "100%", 14, EasyTierOverlayStyle.Muted);
        _zoom.CustomMinimumSize = new Vector2(48, 0);
        _zoom.HorizontalAlignment = HorizontalAlignment.Center;
        toolbar.AddChild(ControlButton("−", () => ZoomAtCenter(1 / 1.2f)));
        toolbar.AddChild(ControlButton("+", () => ZoomAtCenter(1.2f)));
        toolbar.AddChild(_zoom);
        toolbar.AddChild(ControlButton("100%", () => ZoomAtCenter(1f / Math.Max(_camera.Zoom, 0.01f))));
        toolbar.AddChild(ControlButton("适应", () => { _camera.Reset(); _graph?.ResetNodePositions(); Present(); }));
        AddChild(toolbar);
        // Keep labels in their own untransformed row above the camera viewport.
        var legend = new HBoxContainer { Name = "EasyTierTopologyLegend", MouseFilter = MouseFilterEnum.Ignore };
        legend.AddThemeConstantOverride("separation", 18);
        _legend[0] = LegendLabel(EasyTierOverlayStyle.Blue);
        _legend[1] = LegendLabel(EasyTierOverlayStyle.Violet);
        _legend[2] = LegendLabel(EasyTierOverlayStyle.Leaf);
        foreach (var entry in _legend) legend.AddChild(entry);
        AddChild(legend);
        _frame = new Panel
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            ClipContents = true,
            MouseFilter = MouseFilterEnum.Stop,
            MouseForcePassScrollEvents = false,
            MouseDefaultCursorShape = CursorShape.PointingHand
        };
        _frame.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Box(EasyTierOverlayStyle.Recess, EasyTierOverlayStyle.Hairline, 4, 0));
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
        // Camera transforms apply only to the graph, never to this cached grid.
        _grid = new Control { Name = "EasyTierTopologyBackground", MouseFilter = MouseFilterEnum.Ignore };
        _frame.AddChild(_grid);
        _grid.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _grid.Draw += DrawGrid;
        _grid.Resized += _grid.QueueRedraw;
    }

    private Label LegendLabel(Color color)
    {
        var label = EasyTierNetworkHud.MakeLabel(_font, "", 15, color);
        label.MouseFilter = MouseFilterEnum.Ignore;
        return label;
    }

    private void DrawGrid()
    {
        Vector2 size = _grid.Size;
        for (int x = 24; x < size.X; x += 64)
            _grid.DrawLine(new Vector2(x, 0), new Vector2(x, size.Y), GridInk);
        for (int y = 24; y < size.Y; y += 64)
            _grid.DrawLine(new Vector2(0, y), new Vector2(size.X, y), GridInk);
    }

    internal void SetHeight(float height)
    {
        if (_frame is null) return;
        _frame.CustomMinimumSize = new Vector2(0, Math.Max(64, height - 69));
    }

    internal void SetGraph(EasyTierTopologyView next)
    {
        if (_frame is null) return;
        if (_drag != MouseButton.None) EndDrag();
        if (_graph is not null)
        {
            _frame.RemoveChild(_graph);
            _graph.QueueFree();
        }
        _graph = next;
        var counts = next.LegendCounts;
        _legend[0].Text = $"● 本机 {counts.Local}";
        _legend[1].Text = $"● 中继 {counts.Relay}";
        _legend[2].Text = $"● 玩家 {counts.Player}";
        _frame.AddChild(next);
        next.Size = next.CustomMinimumSize;
        UpdateLayout();
    }

    private Button ControlButton(string title, Action action)
    {
        var b = new Button { Text = title, FocusMode = FocusModeEnum.None, CustomMinimumSize = new Vector2(34, 30) };
        b.AddThemeFontOverride("font", _font);
        b.AddThemeFontSizeOverride("font_size", 15);
        b.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Ink);
        b.Pressed += action;
        return b;
    }

    private static bool TryToGraphPoint(Vector2 screenPoint, EasyTierTopologyView graph, out Vector2 graphPoint)
    {
        if (EasyTierGraphCamera.TryScreenToGraph(ToCamera(screenPoint), ToCamera(graph.Position), ToCamera(graph.Scale), out var mapped))
        {
            graphPoint = new Vector2(mapped.X, mapped.Y);
            return true;
        }
        graphPoint = Vector2.Zero;
        return false;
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
                        _previous = _pressed = button.Position;
                        _moved = false;
                        _dragNodeId = button.ButtonIndex == MouseButton.Left && _graph is { } g &&
                            TryToGraphPoint(button.Position, g, out var pressPoint)
                            ? g.NodeAt(pressPoint)
                            : null;
                        _frame.MouseDefaultCursorShape = CursorShape.Move;
                    }
                    else if (!button.Pressed && _drag == button.ButtonIndex)
                    {
                        uint? clickedNode = _dragNodeId;
                        EndDrag();
                        if (!_moved && button.ButtonIndex == MouseButton.Left && _graph is { } graph &&
                            clickedNode is uint nodeId &&
                            TryToGraphPoint(button.Position, graph, out var releasePoint) &&
                            graph.NodeAt(releasePoint) == nodeId &&
                            graph.PlayerAt(releasePoint) is { } player && player.Id == nodeId)
                            PlayerClicked?.Invoke(player);
                    }
                    _frame.AcceptEvent();
                    break;
            }
        }
        else if (input is InputEventMouseMotion motion && _drag != MouseButton.None)
        {
            var mask = _drag == MouseButton.Left ? MouseButtonMask.Left : MouseButtonMask.Middle;
            if ((motion.ButtonMask & mask) == 0) EndDrag();
            else if (EasyTierGraphCamera.TryConsumeDragDelta(
                ToCamera(_pressed), ToCamera(_previous), ToCamera(motion.Position), ref _moved, out var delta))
            {
                if (_dragNodeId is uint nodeId && _graph is { } graph)
                {
                    if (EasyTierGraphCamera.TryScreenDeltaToGraph(delta, ToCamera(graph.Scale), out var graphDelta))
                        graph.MoveNode(nodeId, new Vector2(graphDelta.X, graphDelta.Y));
                }
                else
                {
                    _camera.Pan(delta);
                }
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
        _dragNodeId = null;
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
