using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes;

namespace Sts2LanConnect.Scripts;

internal sealed partial class EasyTierNetworkHud : CanvasLayer
{
    private static EasyTierNetworkHud? _placementHud;
    private Rect2? _chatObstacle;
    internal static event Action? ChatObstacleChanged;
    internal static Rect2? ChatObstacle(Viewport viewport) => _placementHud is { } hud &&
        IsInstanceValid(hud) && hud.IsInsideTree() && hud.GetViewport() == viewport ? hud._chatObstacle : null;

    private static readonly Color Ink = EasyTierOverlayStyle.Ink;
    private static readonly Color Muted = EasyTierOverlayStyle.Muted;
    private static readonly Color Teal = EasyTierOverlayStyle.Leaf;
    private static readonly Color Amber = new("#ffc67c");
    private const string Notes = "累计全部链路流量（中继 + 直连 + Steam 备用，含协议流量）。— 表示未上报。好友昵称在本机查询。";
    private Font _hudFont = null!;
    private readonly Button[] _tabs = new Button[3];
    private Control _root = null!;
    private VBoxContainer _dock = null!;
    private Label _dragHandle = null!;
    private Vector2? _dockPlacement, _dockGrabOffset;
    private Vector2 _touchPressRootPos;
    private long _lastTouchTapMs;
    private float _dockWidth;
    private Button _toggle = null!;
    private Button _closeMini = null!;
    private Button _invite = null!;
    private const int DetailCardGutter = 7;
    private const int DetailCardMinWidth = 218;
    private GridContainer? _detailGrid;
    private readonly HashSet<uint> _expandedConnectionDetails = [];
    private EasyTierTopologyViewport? _graphViewport;
    private readonly EasyTierGraphCamera _graphCamera = new();
    private static readonly Color Blue = EasyTierOverlayStyle.Blue;
    private static readonly Color Violet = EasyTierOverlayStyle.Violet;
    private PanelContainer _panel = null!;
    private EasyTierPlayerCards _mini = null!;
    private float _miniBlend;
    private float _miniDelay;
    private bool _wantsMini;
    private Label _status = null!;
    private Label _recovery = null!;
    private Button _cancelRecovery = null!;
    private HBoxContainer _dockButtons = null!;
    private Label _hostQuality = null!;
    private Label _footer = null!;
    private ScrollContainer _scroll = null!;
    private VBoxContainer _body = null!;
    private readonly VBoxContainer[] _views = new VBoxContainer[3];
    private readonly string?[] _layouts = new string?[3];
    private readonly List<Action<IReadOnlyDictionary<uint, EasyTierHudPeer>>>[] _metricRefresh = [[], [], []];
    private EasyTierTopologyView? _graph;
    private double _paintAfter = -1;
    private EasyTierGameQuality? _paintedGameQuality;
    private EasyTierHudEndpoint? _source;
    private EasyTierHudEndpoint? _jobSource;
    private EasyTierHudSnapshot? _snapshot;
    private long? _snapshotAt;
    private Task<EasyTierHudSnapshot>? _job;
    private readonly EasyTierHudPollCadence _poll = new();
    private double _untilState;
    private bool _open, _stale;
    private string? _readFailureHint;
    private string? _lastSteamStatus;
    private Viewport? _layoutViewport;
    private Window? _layoutWindow;
    private int _tab = 2;

    internal bool IsExpanded => _open && _source is not null && _miniBlend < 1;
    internal static Font CreateHudFont() => EasyTierOverlayFont.Regular;

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always;
        Layer = 45;
        _hudFont = CreateHudFont();
        _root = new Control { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false,
            Theme = EasyTierOverlayStyle.Controls, TextureFilter = CanvasItem.TextureFilterEnum.Linear };
        AddChild(_root);
        _root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _mini = new EasyTierPlayerCards { Visible = false };
        _mini.Setup(_hudFont);
        _root.AddChild(_mini);
        _dock = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _dock.AddThemeConstantOverride("separation", 6);
        _root.AddChild(_dock);

        var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End, MouseFilter = Control.MouseFilterEnum.Ignore };
        _dockButtons = row;
        _toggle = Action("网络 · F9", Toggle);
        _toggle.CustomMinimumSize = new Vector2(0, 36);
        _invite = Action("邀请好友", EasyTierUi.ShowSteamFriends);
        _invite.Visible = false;
        row.AddChild(_invite);
        row.AddChild(_toggle);
        _closeMini = MakeCloseButton("EasyTierMiniClose");
        _closeMini.Visible = false;
        row.AddChild(_closeMini);
        _dock.AddChild(row);
        _recovery = Text("", 16, Amber);
        _recovery.HorizontalAlignment = HorizontalAlignment.Right;
        _recovery.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _recovery.MouseFilter = Control.MouseFilterEnum.Ignore;
        _recovery.Visible = false;
        _dock.AddChild(_recovery);
        _cancelRecovery = Action("取消重连并离开对局", () =>
        {
            if (_source is null) EasyTierSteamInvites.CancelAuto();
            else EasyTierRunRecovery.CancelGuestRecovery(_source);
        });
        _cancelRecovery.FocusMode = Control.FocusModeEnum.None;
        _cancelRecovery.TooltipText = "结束这次等待，以原版退出流程离开当前对局。";
        _cancelRecovery.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        _cancelRecovery.Visible = false;
        _dock.AddChild(_cancelRecovery);

        _panel = new PanelContainer { Visible = false };
        _panel.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.StonePanel());
        _dock.AddChild(_panel);
        var frame = new VBoxContainer();
        frame.AddThemeConstantOverride("separation", 8);
        _panel.AddChild(frame);
        _dragHandle = Text("SpireLink · 网络状态", 22, EasyTierOverlayStyle.Gold);
        _dragHandle.HorizontalAlignment = HorizontalAlignment.Center;
        _dragHandle.VerticalAlignment = VerticalAlignment.Center;
        _dragHandle.CustomMinimumSize = new Vector2(0, 28);
        _dragHandle.AddThemeConstantOverride("outline_size", 3);
        _dragHandle.AddThemeColorOverride("font_outline_color", new Color("#4a3419"));
        _dragHandle.Name = "EasyTierNetworkDragHandle";
        _dragHandle.MouseFilter = Control.MouseFilterEnum.Stop;
        _dragHandle.MouseDefaultCursorShape = Control.CursorShape.Drag;
        _dragHandle.TooltipText = "拖动标题移动窗口 · 双击还原位置";
        _dragHandle.GuiInput += DragDock;
        // Keep the full-width hit area, but place the glyphs away from the cracked
        // corners and bevel of the game stone panel.
        var heading = new MarginContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        heading.AddThemeConstantOverride("margin_top", 8);
        var headingRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        var close = MakeCloseButton("EasyTierNetworkClose");
        var balance = new Control { CustomMinimumSize = close.CustomMinimumSize, MouseFilter = Control.MouseFilterEnum.Ignore };
        _dragHandle.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        headingRow.AddChild(balance);
        headingRow.AddChild(_dragHandle);
        headingRow.AddChild(close);
        heading.AddChild(headingRow);
        frame.AddChild(heading);
        _panel.VisibilityChanged += EndDockDrag;
        _root.VisibilityChanged += PublishChatObstacle;
        _placementHud = this;
        _layoutWindow = GetWindow();
        if (IsInstanceValid(_layoutWindow)) _layoutWindow.FocusExited += EndDockDrag;
        _dock.MinimumSizeChanged += () => Callable.From(FitDock).CallDeferred();
        var bar = new HBoxContainer();
        bar.AddThemeConstantOverride("separation", 7);
        string[] tabs = { "拓扑图", "连接列表", "精简" };
        for (int i = 0; i < tabs.Length; i++)
        {
            int index = i;
            _tabs[i] = Action(tabs[i], () => SetView(index), toggle: true);
            bar.AddChild(_tabs[i]);
        }
        frame.AddChild(bar);
        frame.AddChild(EasyTierOverlayStyle.Divider());
        _status = Text("EasyTier", 16, Teal);
        _status.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        frame.AddChild(_status);
        _hostQuality = Text("", 16, Blue);
        _hostQuality.Visible = false;
        _hostQuality.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        frame.AddChild(_hostQuality);
        _scroll = new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Auto };
        var views = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        for (int i = 0; i < _views.Length; i++)
        {
            _views[i] = new VBoxContainer { Visible = i == _tab, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            _views[i].AddThemeConstantOverride("separation", 6);
            views.AddChild(_views[i]);
        }
        _body = _views[_tab];
        _scroll.AddChild(views);
        frame.AddChild(_scroll);
        _footer = Text(Notes, 15, Muted);
        _footer.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        var footerMargin = new MarginContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        footerMargin.AddThemeConstantOverride("margin_left", 9);
        footerMargin.AddThemeConstantOverride("margin_right", 9);
        footerMargin.AddThemeConstantOverride("margin_bottom", 12);
        footerMargin.AddChild(_footer);
        frame.AddChild(footerMargin);
        _layoutViewport = GetViewport();
        if (IsInstanceValid(_layoutViewport)) _layoutViewport.SizeChanged += Layout;
        Layout();
        SyncTabs();
    }

    public override void _ExitTree()
    {
        if (ReferenceEquals(_placementHud, this))
        {
            _placementHud = null;
            ChatObstacleChanged?.Invoke();
        }
        if (_layoutViewport is not null && IsInstanceValid(_layoutViewport)) _layoutViewport.SizeChanged -= Layout;
        _layoutViewport = null;
        if (_layoutWindow is not null && IsInstanceValid(_layoutWindow)) _layoutWindow.FocusExited -= EndDockDrag;
        _layoutWindow = null;
        if (_job is not null) _ = _job.ContinueWith(t => _ = t.Exception,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (_source is null || @event is not InputEventKey { Pressed: true, Echo: false, Keycode: Key.F9 }
            || NativeTransitionBlocksHud()) return;
        Toggle();
        GetViewport().SetInputAsHandled();
    }

    public override void _Process(double delta)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        try { UpdateHud(delta); }
        finally { RuntimeTimings.Mark("hud", start); }
    }

    private void UpdateHud(double delta)
    {
        _untilState -= delta;
        var endpoint = _source;
        if (_untilState <= 0)
        {
            _untilState = 0.25;
            endpoint = EasyTierSession.GetHudEndpoint();
            var notice = endpoint is null ? EasyTierSteamInvites.AutoNotice ?? EasyTierRunRecovery.TerminalNotice
                : EasyTierRunRecovery.Notice;
            if (_dockButtons.Visible != (endpoint is not null)) _dockButtons.Visible = endpoint is not null;
            bool invite = endpoint is not null && EasyTierSteamInvites.CanInvite;
            if (_invite.Visible != invite) _invite.Visible = invite;
            if (_recovery.Visible != (notice is not null)) _recovery.Visible = notice is not null;
            if (notice is not null && _recovery.Text != notice) _recovery.Text = notice;
            long? cancelIn = endpoint is not null ? EasyTierRunRecovery.SecondsUntilCancel : null;
            bool auto = endpoint is null && EasyTierSteamInvites.CanCancelAuto;
            bool canCancel = cancelIn.HasValue || auto;
            if (_cancelRecovery.Visible != canCancel) _cancelRecovery.Visible = canCancel;
            if (auto)
            {
                _cancelRecovery.Text = "取消自动归队";
                _cancelRecovery.Disabled = false;
                _cancelRecovery.TooltipText = "停止查找原房间，留在菜单。";
            }
            if (cancelIn is long seconds)
            {
                _cancelRecovery.TooltipText = "结束这次等待，以原版退出流程离开当前对局。";
                string title = seconds > 0 ? $"取消重连（{seconds} 秒后可用）" : "取消重连并离开对局";
                if (_cancelRecovery.Text != title) _cancelRecovery.Text = title;
                if (_cancelRecovery.Disabled != (seconds > 0)) _cancelRecovery.Disabled = seconds > 0;
            }
            string? steamStatus = endpoint is not null ? SteamBackupSession.HudStatus() : null;
            if (steamStatus != _lastSteamStatus)
            {
                _lastSteamStatus = steamStatus;
                if (_open && endpoint is not null) RequestPaint();
            }
        }
        // F9 draws above the game's normal canvas so it can be dragged anywhere.
        // Honor native fades on this existing UI frame, not on the slower data
        // sampling clock. The separate connection / Quick SL progress overlays
        // are intentionally unaffected.
        bool show = (endpoint is not null || _recovery.Visible) && !NativeTransitionBlocksHud();
        if (_root.Visible != show)
        {
            _root.Visible = show;
            if (!show) EndDockDrag();
            else if (_open && endpoint is not null) RequestPaint();
        }
        if (!ReferenceEquals(_source, endpoint))
        {
            CloseHistory();
            _source = endpoint;
            _snapshot = null;
            _snapshotAt = null;
            _expandedConnectionDetails.Clear();
            Vector2 resetView = GetViewport().GetVisibleRect().Size;
            _mini.ShowRows([], resetView.Y, resetView.X);
            ResetCompactPresentation();
            _graphCamera.Reset();
            _stale = false;
            _readFailureHint = null;
            _poll.Reset();
            _paintedGameQuality = null;
            PaintDock(null);
            // Never show another room's cached controls after changing the connection.
            for (int i = 0; i < _views.Length; i++) ClearView(i);
            SyncTabs();
            if (_open && endpoint is not null) RequestPaint();
        }

        UpdateCompactPresentation(delta);

        if (_job is { IsCompleted: true } finished)
        {
            _job = null;
            if (finished.IsCompletedSuccessfully && ReferenceEquals(_jobSource, _source))
            {
                _snapshot = finished.Result;
                _snapshotAt = System.Environment.TickCount64;
                _stale = false;
                _readFailureHint = null;
                if (_open && _source is not null) RequestPaint();
            }
            else if (finished.IsFaulted)
            {
                _ = finished.Exception;
                if (ReferenceEquals(_jobSource, _source))
                {
                    _stale = true;
                    _readFailureHint = (finished.Exception?.GetBaseException() as EasyTierHudReadException)?.StatusHint;
                    if (_open && _source is not null) RequestPaint();
                }
            }
        }

        var gameQuality = GameQuality;
        if (!ReferenceEquals(gameQuality, _paintedGameQuality))
        {
            _paintedGameQuality = gameQuality;
            PaintDock(gameQuality);
            // Coalesce with any pending snapshot refresh instead of forcing
            // back-to-back full HUD renders on the same tick window.
            if (show && _open && _source is not null)
                _paintAfter = _poll.PaintDelay(_paintAfter, _layouts[_tab] != null, _job != null);
        }
        _poll.Advance(delta);
        if (_source is null) return;
        if (show && _open && _paintAfter >= 0 && (_paintAfter -= delta) <= 0)
        {
            _paintAfter = -1;
            Render();
        }
        if (_poll.TryTake(show && _open, pending: _job is not null))
        {
            _jobSource = _source;
            _job = EasyTierHudReader.ReadAsync(_source);
        }
    }

    internal static bool NativeTransitionBlocksHud()
    {
        var game = NGame.Instance;
        if (!IsInstanceValid(game)) return false;
        var transition = game.Transition;
        if (!IsInstanceValid(transition) || !transition.IsInsideTree()) return false;
        // Fade-in can clear InTransition before the last frames finish.
        // The stock screen continues blocking input until that fade is done.
        return transition.InTransition ||
            (transition.MouseFilter == Control.MouseFilterEnum.Stop && transition.IsVisibleInTree());
    }

    private void Toggle()
    {
        if (_source is null || NativeTransitionBlocksHud()) return;
        if (_open && _tab == 2 && (_wantsMini || _miniBlend > 0))
        {
            _wantsMini = false;
            _miniDelay = 1.25f;
            UpdateCompactPresentation(0);
            RequestPaint();
            return;
        }
        if (_open)
        {
            ClosePanel();
            return;
        }
        CloseHistory();
        _open = true;
        ResetCompactPresentation();
        SyncTabs();
        RequestPaint();
    }

    private Button MakeCloseButton(string nodeName)
    {
        var button = Action("×", ClosePanel);
        button.Name = nodeName;
        button.TooltipText = "关闭网络面板";
        button.CustomMinimumSize = new Vector2(48, 40);
        button.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
        const string mark = "res://images/atlases/compressed_atlas.sprites/back_button_x.tres";
        if (!ResourceLoader.Exists(mark) || GD.Load<Texture2D>(mark) is not { } icon)
        {
            button.AddThemeFontSizeOverride("font_size", 30);
            return button;
        }

        button.Text = "";
        foreach (var state in new[] { "normal", "hover", "pressed", "hover_pressed", "focus" })
            button.AddThemeStyleboxOverride(state, new StyleBoxEmpty());
        void Art(string name, Texture2D texture, float insetX, float insetY)
        {
            var layer = new TextureRect { Name = name, Texture = texture,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = Control.MouseFilterEnum.Ignore };
            button.AddChild(layer);
            layer.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            layer.OffsetLeft = insetX;
            layer.OffsetRight = -insetX;
            layer.OffsetTop = insetY;
            layer.OffsetBottom = -insetY;
        }
        Art("NativeCloseMark", icon, 9, 6);
        void Tint(Color color)
        {
            foreach (var node in button.GetChildren())
                if (node is TextureRect sprite) sprite.SelfModulate = color;
        }
        button.MouseEntered += () => Tint(new Color(1.12f, 1.12f, 1.12f));
        button.MouseExited += () => Tint(Colors.White);
        button.ButtonDown += () => Tint(new Color(.86f, .86f, .86f));
        button.ButtonUp += () => Tint(button.IsHovered() ? new Color(1.12f, 1.12f, 1.12f) : Colors.White);
        return button;
    }

    private void ClosePanel()
    {
        if (!_open) return;
        CloseHistory();
        EndDockDrag();
        _open = false;
        _paintAfter = -1;
        ResetCompactPresentation();
        SyncTabs();
    }

    private void ResetCompactPresentation()
    {
        _wantsMini = false;
        _miniDelay = 1.25f;
        _miniBlend = 0;
        if (_mini is not null) _mini.Visible = false;
        if (_closeMini is not null) _closeMini.Visible = false;
        if (_panel is not null) _panel.Modulate = Colors.White;
    }

    private void UpdateCompactPresentation(double delta)
    {
        if (!_open || _tab != 2 || _source is null || !_root.Visible) return;
        bool over = _miniBlend < 1 && _dock.GetGlobalRect().HasPoint(_dock.GetGlobalMousePosition());
        if (_wantsMini && _miniBlend < 1 && over)
        {
            _wantsMini = false;
            _miniDelay = 0.24f;
        }
        if (!_wantsMini && _miniBlend <= 0f)
        {
            if (over || _dockGrabOffset.HasValue)
                _miniDelay = 0.24f;
            else if ((_miniDelay -= (float)delta) <= 0) _wantsMini = true;
        }
        _miniBlend = Mathf.MoveToward(_miniBlend, _wantsMini ? 1 : 0, (float)delta * 5f);
        bool showPanel = _miniBlend < 1;
        bool showCards = _miniBlend > 0 && _mini.Size.Y > 0;
        bool changed = _panel.Visible != showPanel || _mini.Visible != showCards;
        if (_panel.Visible != showPanel) _panel.Visible = showPanel;
        if (_mini.Visible != showCards) _mini.Visible = showCards;
        if (_closeMini.Visible == showPanel) _closeMini.Visible = !showPanel;
        if (_panel.Modulate.A != 1 - _miniBlend) _panel.Modulate = new Color(1, 1, 1, 1 - _miniBlend);
        if (showCards && _mini.Modulate.A != _miniBlend) _mini.Modulate = new Color(1, 1, 1, _miniBlend);
        if (changed) Layout();
    }

    private void SetView(int index)
    {
        if (_tab == index) { SyncTabs(); return; }
        CloseHistory();
        _tab = index;
        ResetCompactPresentation();
        _body = _views[index];
        _scroll.ScrollVertical = 0;
        _scroll.ScrollHorizontal = 0;
        SyncTabs();
        RequestPaint();
    }

    private void SyncTabs()
    {
        if (_panel is null) return;
        _panel.Visible = _open && _source is not null && _miniBlend < 1;
        for (int i = 0; i < _tabs.Length; i++)
        {
            _tabs[i].SetPressedNoSignal(i == _tab);
            _views[i].Visible = i == _tab;
        }
        Layout();
    }

    private EasyTierGameQuality? GameQuality => EasyTierGameQuality.Current is { } frame
        && ReferenceEquals(frame.Endpoint, _source) ? frame : null;

    private void PaintDock(EasyTierGameQuality? frame)
    {
        string title = "网络 · F9", hint = "F9 展开或收起网络面板";
        string? hostSummary = null;
        if (frame is { } game)
        {
            int online = game.Peers.Count;
            title = EasyTierHudText.DockQuality(game.Host, online, game.WorstRtt, game.WorstLoss) + "  ·  F9";
            if (game.Host) hostSummary = EasyTierHudText.HostSummary(online, game.WorstRtt, game.WorstLoss);
            hint = game.Host ? "房主与已连接玩家之间的最高可用游戏 RTT" : "到房主的游戏心跳往返时间和丢包估计";
        }
        if (_toggle.Text != title) _toggle.Text = title;
        if (_toggle.TooltipText != hint) _toggle.TooltipText = hint;
        bool show = hostSummary is not null;
        if (_hostQuality.Visible != show) _hostQuality.Visible = show;
        if (show && _hostQuality.Text != hostSummary) _hostQuality.Text = hostSummary!;
    }

    private void Layout()
    {
        if (!IsInstanceValid(this) || !IsInsideTree() || !IsInstanceValid(_dock) || !IsInstanceValid(_scroll)) return;
        Vector2 view = GetViewport().GetVisibleRect().Size;
        float width = Math.Min(_open && _miniBlend < 1 ? (_tab == 2 ? 430 : 1004) : 0, Math.Max(260, view.X - 32));
        float top = DefaultDockTop(view.Y);
        _dockWidth = width;
        float preferredHeight = _tab == 2 ? 190 : 545;
        if (_tab == 1)
        {
            if (_detailGrid is not null && IsInstanceValid(_detailGrid))
            {
                // Reserve the hidden scrollbar's width too: the number of
                // columns must not oscillate when a reflow toggles that bar.
                float inside = width - _panel.GetThemeStylebox("panel").GetMinimumSize().X
                    - _scroll.GetVScrollBar().GetCombinedMinimumSize().X;
                int columns = DetailColumns(inside, _detailGrid.GetChildCount());
                if (_detailGrid.Columns != columns) _detailGrid.Columns = columns;
                preferredHeight = Math.Clamp(_detailGrid.GetCombinedMinimumSize().Y + 3, 100, 500);
            }
            else preferredHeight = 100;
        }
        _scroll.CustomMinimumSize = new Vector2(0,
            Math.Max(_tab == 1 ? 100 : 114, Math.Min(preferredHeight, view.Y - top - 229)));
        _scroll.HorizontalScrollMode = _tab != 2 ? ScrollContainer.ScrollMode.Disabled : ScrollContainer.ScrollMode.Auto;
        _scroll.VerticalScrollMode = _tab == 0 ? ScrollContainer.ScrollMode.Disabled : ScrollContainer.ScrollMode.Auto;
        if (_graphViewport is not null && IsInstanceValid(_graphViewport)) _graphViewport.SetHeight(_scroll.CustomMinimumSize.Y);
        _mini.Fit(view.Y, view.X);
        PositionHistory(view);
        FitDock();
    }

    internal static int DetailColumns(float inside, int cardCount) =>
        Math.Clamp((int)MathF.Floor((inside + DetailCardGutter) / (DetailCardMinWidth + DetailCardGutter)),
            1, Math.Max(1, cardCount));

    private void FitDock()
    {
        if (!IsInstanceValid(this) || !IsInsideTree() || !IsInstanceValid(_dock)) return;
        // Reset a former larger height after a resize or tab switch. Moving
        // the dock bypasses layout and never runs this size calculation.
        Vector2 min = _dock.GetCombinedMinimumSize();
        Vector2 intended = new(Math.Max(_dockWidth, min.X), min.Y);
        if (_dock.Size != intended) _dock.Size = intended;
        PlaceDock();
        PublishChatObstacle();
    }

    private void PublishChatObstacle()
    {
        if (!IsInstanceValid(this) || !IsInstanceValid(_panel) || !IsInstanceValid(_dock) || !IsInstanceValid(_mini)) return;
        Rect2? obstacle = _panel.IsVisibleInTree() ? _dock.GetGlobalRect()
            : _mini.IsVisibleInTree() ? _mini.GetGlobalRect() : null;
        if (_chatObstacle == obstacle) return;
        _chatObstacle = obstacle;
        ChatObstacleChanged?.Invoke();
    }

    internal static float DefaultDockTop(float height) => MathF.Round(Math.Clamp(height * 0.09f, 36f, 96f));

    private void PlaceDock()
    {
        if (!IsInstanceValid(this) || !IsInsideTree() || !IsInstanceValid(_dock)) return;
        Vector2 view = GetViewport().GetVisibleRect().Size;
        Vector2 size = _dock.Size;
        Vector2 rightDock = new(view.X - size.X - 16f, DefaultDockTop(view.Y));
        // Reuse the dragged position when expanded. Keep the collapsed F9
        // button and recovery notices in the original top-right dock.
        Vector2 desired = _open && _miniBlend < 1 ? _dockPlacement ?? rightDock : rightDock;
        Vector2 max = new(Math.Max(8, view.X - size.X - 8), Math.Max(8, view.Y - size.Y - 8));
        Vector2 position = desired.Clamp(new Vector2(8, 8), max).Round();
        if (_dock.Position != position) _dock.Position = position;
        Vector2 cardPosition = new(Math.Max(8, view.X - _mini.Size.X - 16),
            DefaultDockTop(view.Y) + _dockButtons.Size.Y + 6
                + (_recovery.Visible ? _recovery.Size.Y + 6 : 0)
                + (_cancelRecovery.Visible ? _cancelRecovery.Size.Y + 6 : 0));
        if (_mini.Position != cardPosition) _mini.Position = cardPosition;
    }

    private Vector2 DockPointer(Vector2 local) =>
        _root.GetGlobalTransformWithCanvas().AffineInverse() * (_dragHandle.GetGlobalTransformWithCanvas() * local);

    private void DragDock(InputEvent input)
    {
        if (input is InputEventMouseButton { ButtonIndex: MouseButton.Left } b)
        {
            if (!b.Pressed) EndDockDrag();
            else if (b.DoubleClick)
            {
                _dockPlacement = null;
                EndDockDrag();
                PlaceDock();
                PublishChatObstacle();
            }
            else
            {
                _dockGrabOffset = DockPointer(b.Position) - _dock.Position;
                _dragHandle.MouseDefaultCursorShape = Control.CursorShape.Move;
            }
            _dragHandle.AcceptEvent();
        }
        else if (input is InputEventMouseMotion m && _dockGrabOffset is Vector2 offset)
        {
            if ((m.ButtonMask & MouseButtonMask.Left) == 0) EndDockDrag();
            else
            {
                _dockPlacement = DockPointer(m.Position) - offset;
                PlaceDock();
            }
            _dragHandle.AcceptEvent();
        }
        else if (input is InputEventScreenTouch { Index: 0 } touch)
        {
            if (!touch.Pressed) EndDockDrag();
            else
            {
                long now = System.Environment.TickCount64;
                if (now - _lastTouchTapMs is > 0 and <= 320)
                {
                    _lastTouchTapMs = 0;
                    _dockPlacement = null;
                    EndDockDrag();
                    PlaceDock();
                    PublishChatObstacle();
                }
                else
                {
                    Vector2 rootPointer = DockPointer(touch.Position);
                    _lastTouchTapMs = now;
                    _touchPressRootPos = rootPointer;
                    _dockGrabOffset = rootPointer - _dock.Position;
                }
            }
            _dragHandle.AcceptEvent();
        }
        else if (input is InputEventScreenDrag { Index: 0 } drag && _dockGrabOffset is Vector2 touchOffset)
        {
            Vector2 rootPointer = DockPointer(drag.Position);
            if (rootPointer.DistanceTo(_touchPressRootPos) > 8f)
                _lastTouchTapMs = 0;
            _dockPlacement = rootPointer - touchOffset;
            PlaceDock();
            _dragHandle.AcceptEvent();
        }
    }

    private void EndDockDrag()
    {
        bool moved = _dockGrabOffset.HasValue;
        _dockGrabOffset = null;
        if (IsInstanceValid(_dragHandle)) _dragHandle.MouseDefaultCursorShape = Control.CursorShape.Drag;
        if (moved && IsInstanceValid(this) && IsInsideTree()) PublishChatObstacle();
    }

    private static string DescribeNodes(EasyTierHudSnapshot snapshot, EasyTierHudEndpoint? endpoint)
    {
        if (snapshot.Peers.Count == 0 && snapshot.OverviewIssue == EasyTierHudIssue.RpcFailed)
            return "暂时无法读取本机网络状态，正在重试…";
        int relays = snapshot.Peers.Count(peer => peer.Public && !peer.Local);
        string selected = endpoint is { RoomRelayCount: > 0 }
            ? $" · 房间选用 {endpoint.RoomRelayCount} 条"
            : "";
        string enabled = endpoint is { EnabledSourceCount: > 0 }
            ? $" · 设置启用 {endpoint.EnabledSourceCount} 项"
            : "";
        string attempted = endpoint is not null && endpoint.ConfiguredPeerCount != endpoint.RoomRelayCount
            ? $" · 本机尝试 {endpoint.ConfiguredPeerCount} 条" : "";
        string partial = snapshot.DetailIssue != EasyTierHudIssue.None ? " · 仅基本信息，连接路径或计数暂缺"
            : snapshot.OverviewIssue != EasyTierHudIssue.None ? " · 本机概况暂缺" : "";
        return $"EasyTier · 已连 {relays} 个中继{selected}{enabled}{attempted}{partial}";
    }

    private void RequestPaint()
    {
        // Reopen immediately with the last rendered view; first population happens after the next frames.
        _paintAfter = _poll.PaintDelay(_paintAfter, qualityOnly: false, pending: false);
    }

    private void ClearView(int tab)
    {
        foreach (Node child in _views[tab].GetChildren())
        {
            _views[tab].RemoveChild(child);
            child.QueueFree();
        }
        _metricRefresh[tab].Clear();
        _layouts[tab] = null;
        if (tab == 0) { _graphViewport = null; _graph = null; }
        if (tab == 1) _detailGrid = null;
    }

    private bool LinkSampleOld => _stale || _snapshotAt is long taken &&
        System.Environment.TickCount64 - taken >= 2 * EasyTierHudPollCadence.RefreshMs;

    private void Render()
    {
        string status = _snapshot is null
            ? (_stale ? "暂时读不到本机 EasyTier 数据，正在重试" : "正在读取本机 EasyTier 数据…")
            : (_stale ? "线路采集暂不可用 · 显示上次线路记录"
                : LinkSampleOld ? "线路正在刷新 · 显示上次线路记录" : DescribeNodes(_snapshot, _source));
        var frame = GameQuality;
        if (_tab == 2) PaintMiniCards(frame);
        var hostQualityMap = _tab == 2 && frame is { Host: false, Service: NetClientGameService }
            ? RoomTopologySession.ReadHostQualityMap(frame.Service)
            : null;
        bool useGameCompact = _tab == 2 && EasyTierHudText.ShouldUseGameCompact(
            frame is not null, frame?.Host ?? false, _snapshot is not null, hostQualityMap is not null);
        if (_stale && _readFailureHint is { } reason) status += $" · {reason}";
        if (useGameCompact) status += " · 下方显示游戏实测";
        if (SteamBackupSession.HudStatus() is { } steam) status += " · " + steam;
        if (_status.Text != status) _status.Text = status;
        string footer = _tab switch
        {
            0 => "点击玩家查看详情 · 拖动节点调位 · 拖动画布平移 · 滚轮缩放。实线＝直连，虚线＝下一跳，数字为链路 RTT。",
            1 => Notes + " 路径仅展示可识别的节点，多于两跳时可能省略。",
            _ => EasyTierHudText.CompactFooter(useGameCompact, frame?.Host ?? false, hostQualityMap is not null)
        };
        if (_footer.Text != footer) _footer.Text = footer;
        if (useGameCompact)
        {
            PaintGameCompact(frame!, hostQualityMap);
            return;
        }
        if (_snapshot is not { Peers.Count: > 0 } snapshot)
        {
            string emptyKey = _stale ? "empty-reader-error" : "empty";
            if (_layouts[_tab] == emptyKey) return;
            ClearView(_tab);
            _layouts[_tab] = emptyKey;
            _body.AddChild(Text(_stale
                ? "这是本机网络面板读取失败，不代表游戏已断开。"
                : "等待 EasyTier 提供节点数据。", 15, Muted));
            return;
        }
        var endpoint = _source;
        var gameService = _tab is 0 or 1 ? frame?.Service ?? EasyTierSession.GetHudGameService() : null;
        var characters = _tab is 0 or 1 ? EasyTierHudCharacterIcons.Read(gameService) : null;
        var rows = snapshot.Peers.Select(peer =>
        {
            var member = endpoint is null ? null : EasyTierHudRoster.Find(endpoint, peer);
            if (member is not null) return peer with { Name = member.Name, SteamId = member.SteamId, GameId = member.GameId };
            if (!peer.Public && !peer.Local && peer.GameId == 0 && peer.Ip == EasyTierRoom.HostIp &&
                gameService is NetClientGameService { HostNetId: not 0 } guest)
                return peer with { GameId = guest.HostNetId };
            return peer;
        }).ToList();
        if (_tab == 1 && characters is { Count: > 0 })
        {
            // Keep the authoritative roster visible while route identity is
            // still pending. Never borrow a different player's network stats.
            var present = rows.Where(p => !p.Public && !p.Local && p.GameId != 0).Select(p => p.GameId).ToHashSet();
            var usedIds = rows.Select(p => p.Id).ToHashSet();
            uint nextDisplayId = uint.MaxValue;
            foreach (ulong id in characters.Keys.Order())
            {
                if (id == 0 || id == gameService?.NetId || present.Contains(id)) continue;
                while (usedIds.Contains(nextDisplayId)) nextDisplayId--;
                string fallback = gameService is NetClientGameService client && client.HostNetId == id
                    ? "房主" : $"玩家 {present.Count + 1}";
                rows.Add(new(nextDisplayId--, LanPlayerProfileRegistry.GetKnownName(id) ?? fallback,
                    0, id, null, null, false, false, 0, 0, null, null, null, null, null)
                    { ManagedDetail = "角色来自游戏阵容，EasyTier 路径尚未匹配。" });
                present.Add(id);
            }
        }
        var shared = _tab == 0 ? RoomTopologySession.Read(gameService) : null;
        if (shared is not null)
            UpdateText(_footer, "房间拓扑 · 房主视角 · 未验证的线路不画连线。拖动节点调位，拖动画布平移，滚轮缩放。");
        else if (_tab == 0 && gameService is NetClientGameService)
            UpdateText(_footer, "房主拓扑尚未收到或已过期 · 显示本机视角。拖动节点调位，拖动画布平移，滚轮缩放。");
        var shown = new EasyTierHudSnapshot(shared ?? rows.ToArray());
        var displayNames = shown.Peers.ToDictionary(p => p.Id, p => shared is not null && p.Local
            ? LanPlayerProfileRegistry.GetKnownName(p.GameId) ?? "房主" : PlayerName(p));
        string Nickname(EasyTierHudPeer peer) => displayNames[peer.Id];
        var byId = shown.Peers.ToDictionary(p => p.Id);
        string? Character(EasyTierHudPeer peer) => !peer.Public && characters is not null &&
            characters.TryGetValue(peer.Local && shared is null ? gameService?.NetId ?? 0 : peer.GameId, out var key) ? key : null;
        // Shared IDs identify graph nodes only. Resolve clicks against the latest
        // metrics and never use a synthetic ID to index local transport history.
        void InspectPlayer(EasyTierHudPeer node)
        {
            if (!byId.TryGetValue(node.Id, out var current) || current.GameId != node.GameId) return;
            ShowHistory(current, shared is not null);
        }
        bool isHostService = gameService is NetHostGameService;
        ulong clientHostNetId = (gameService as NetClientGameService)?.HostNetId ?? 0;
        var layoutPeers = _tab == 2 ? shown.Peers.Where(p => !p.Public) : shown.Peers;
        string layout = (shared is null ? "" : "room\n") + string.Join("\n", layoutPeers.Select(p => _tab == 2
            ? $"{p.Id}|{Nickname(p)}"
            : $"{p.Id}|{p.GameId}|{p.Local}|{p.Public}|{p.Hops}|{p.ManagedFirstHop}|{p.NextHop}|{p.BackupHop}|{p.Ip}|{p.Name}|{Nickname(p)}|{p.Version}|{p.Nat}|{p.Tunnel}|{Character(p)}|{p.TxBytes is not null || p.RxBytes is not null || p.TxPackets is not null || p.RxPackets is not null}|{EasyTierHudText.SupportsSteamBackupDisplay(p.Local, p.Public, isHostService, p.GameId, clientHostNetId)}"));
        if (_layouts[_tab] == layout)
        {
            if (_tab == 0)
            {
                _graph?.RefreshMetrics(byId);
                if (_graphViewport != null) _graphViewport.PlayerClicked = InspectPlayer;
            }
            else foreach (var update in _metricRefresh[_tab]) update(byId);
            return;
        }

        int y = _scroll.ScrollVertical, x = _scroll.ScrollHorizontal, viewTab = _tab;
        ClearView(_tab);
        _layouts[_tab] = layout;
        if (_tab == 0)
        {
            _graphViewport = new EasyTierTopologyViewport(_graphCamera, _hudFont);
            _body.AddChild(_graphViewport);
            EasyTierNetworkHud.Quality GraphQuality(EasyTierHudPeer peer) =>
                shared is null ? QualityForPeer(peer) : new(peer.LinkMs, peer.LinkLoss, !peer.Public && !peer.Local);
            _graphCamera.BindPlayers(shown.Peers.Where(p => !p.Public).ToDictionary(p => p.Id, p => p.GameId));
            _graph = new EasyTierTopologyView(shown, _hudFont, Nickname, GraphQuality, Character,
                shared is not null, gameService?.NetId ?? 0, _graphCamera.NodeOffsets);
            _graphViewport.PlayerClicked = InspectPlayer;
            _graphViewport.SetGraph(_graph);
            Layout();
        }
        else if (_tab == 1)
        {
            _detailGrid = new GridContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            _detailGrid.AddThemeConstantOverride("h_separation", DetailCardGutter);
            _detailGrid.AddThemeConstantOverride("v_separation", DetailCardGutter);
            _body.AddChild(_detailGrid);
            Layout();
            foreach (var peer in shown.Peers) AddDetails(peer, shown, Nickname, Character(peer), gameService);
            _detailGrid.MinimumSizeChanged += () => Callable.From(Layout).CallDeferred();
            Layout();
        }
        else
        {
            CompactRow("玩家", "延迟", header: true);
            foreach (var peer in shown.Peers.Where(p => !p.Public))
            {
                var delay = CompactRow(Nickname(peer), CompactLatency(peer));
                uint id = peer.Id;
                _metricRefresh[2].Add(peers => UpdateText(delay, CompactLatency(peers[id])));
            }
        }
        Callable.From(() =>
        {
            if (!IsInstanceValid(_scroll) || viewTab != _tab) return;
            _scroll.ScrollVertical = y;
            _scroll.ScrollHorizontal = x;
        }).CallDeferred();
    }

    private readonly List<Label> _gameCompactDelays = [];

    private void PaintMiniCards(EasyTierGameQuality? frame)
    {
        var service = frame?.Service ?? EasyTierSession.GetHudGameService();
        ulong self = service?.NetId ?? 0;
        var characters = EasyTierHudCharacterIcons.Read(service);
        var rows = new List<EasyTierPlayerCards.Row>();
        var mapped = new Dictionary<ulong, EasyTierHudPeer>();
        if (_snapshot is { } snapshot)
            foreach (var peer in snapshot.Peers)
                if (!peer.Local && !peer.Public)
                {
                    var member = _source is { } source ? EasyTierHudRoster.Find(source, peer) : null;
                    ulong id = member?.GameId ?? peer.GameId;
                    if (id == 0 && peer.Ip == EasyTierRoom.HostIp && service is NetClientGameService { HostNetId: not 0 } guestClient)
                        id = guestClient.HostNetId;
                    if (id != 0) mapped.TryAdd(id, member is null ? peer with { GameId = id } :
                        peer with { Name = member.Name, SteamId = member.SteamId, GameId = id });
                }
        string localName = EasyTierHudText.LocalDisplayName(LanPlayerProfileSync.ResolveLocalName());
        var hostQualityMap = service is NetClientGameService
            ? RoomTopologySession.ReadHostQualityMap(service)
            : null;
        Dictionary<ulong, EasyTierHudPeer>? sharedByGameId = null;
        if (service is NetClientGameService && RoomTopologySession.Read(service) is { } sharedTopology)
        {
            sharedByGameId = new Dictionary<ulong, EasyTierHudPeer>(sharedTopology.Length);
            foreach (var sp in sharedTopology)
                if (!sp.Local && !sp.Public && sp.GameId != 0)
                    sharedByGameId.TryAdd(sp.GameId, sp);
        }
        if (hostQualityMap is not null && hostQualityMap.TryGetValue(self, out var selfQuality))
            rows.Add(new("local", localName, characters.GetValueOrDefault(self),
                selfQuality.Delay(), selfQuality.Drop, "本机", selfQuality.Color));
        else
            rows.Add(new("local", localName, characters.GetValueOrDefault(self),
                "—", "—", "本机", Muted));
        foreach (ulong id in (frame?.Peers.Keys ?? []).Concat(characters.Keys).Concat(mapped.Keys)
            .Concat(hostQualityMap is null ? [] : hostQualityMap.Keys)
            .Where(id => id != 0 && id != self).Distinct())
        {
            var peer = mapped.GetValueOrDefault(id);
            var sharedPeer = sharedByGameId?.GetValueOrDefault(id);
            string name = LanPlayerProfileRegistry.GetKnownName(id) ?? (peer is not null ? PlayerName(peer) :
                service is NetClientGameService client && client.HostNetId == id ? "房主" : $"玩家 {rows.Count}");
            var quality = frame?.Peers.ContainsKey(id) == true ? frame.For(id) :
                hostQualityMap is not null && hostQualityMap.TryGetValue(id, out var reported) ? reported :
                peer is null ? new(null, null, false) : QualityForPeer(peer);
            rows.Add(new($"player:{id}", name, characters.GetValueOrDefault(id), quality.Delay(), quality.Drop,
                MiniLink(peer, id, sharedPeer, service), quality.Color));
        }
        Vector2 miniView = GetViewport().GetVisibleRect().Size;
        _mini.ShowRows(rows, miniView.Y, miniView.X);
        PlaceDock();
        PublishChatObstacle();
    }

    private string MiniLink(EasyTierHudPeer? peer, ulong gameId = 0, EasyTierHudPeer? sharedPeer = null,
        MegaCrit.Sts2.Core.Multiplayer.Game.INetGameService? service = null)
    {
        ulong id = gameId != 0 ? gameId : peer?.GameId ?? 0;
        bool allowSteam = EasyTierHudText.SupportsSteamBackupDisplay(
            isLocal: false, isPublic: false,
            isHost: service is NetHostGameService,
            peerGameId: id,
            clientHostNetId: (service as NetClientGameService)?.HostNetId ?? 0);
        string steamSuffix = allowSteam && SteamBackupSession.PeerStatus(id) is { Ready: true } ? " + Steam" : "";
        string? hostRoute = sharedPeer is null
            ? null
            : EasyTierHudText.HostReportedMiniLink(sharedPeer.Hops, sharedPeer.NextHop, sharedPeer.ManagedFirstHop);
        if (peer is null) return (hostRoute ?? "链路未知") + steamSuffix;
        string link;
        if (peer.Tunnel is "P2P UDP/IPv6") link = "IPv6 直连";
        else if (peer.Tunnel is "P2P TCP") link = "TCP 直连";
        else if (peer.Tunnel is "P2P UDP") link = "IPv4 直连";
        else if (peer.NextHop != 0 && (peer.ManagedFirstHop || peer.Hops > 1))
        {
            var hop = _snapshot?.Peers.FirstOrDefault(p => p.Id == peer.NextHop);
            link = hop?.Tunnel is "tcp" or "udp" or "wss" or "ws" ? $"{hop.Tunnel.ToUpperInvariant()} 中继" : "中继";
        }
        else if (peer.Hops == 1) link = "直连";
        else return (hostRoute ?? "链路未知") + steamSuffix;
        return (LinkSampleOld ? "上次" + link : link) + steamSuffix;
    }

    private void PaintGameCompact(EasyTierGameQuality frame, Dictionary<ulong, Quality>? hostQualityMap)
    {
        ulong self = frame.Service.NetId;
        var rows = new List<(ulong Id, string Name, string Delay)>
        {
            (0, EasyTierHudText.LocalDisplayName(LanPlayerProfileSync.ResolveLocalName()),
                hostQualityMap is not null && hostQualityMap.TryGetValue(self, out var selfQ) ? selfQ.Delay() : "本机")
        };
        var added = new HashSet<ulong> { self };
        foreach (var (id, quality) in frame.Peers)
        {
            if (!added.Add(id)) continue;
            string name = LanPlayerProfileRegistry.GetKnownName(id) ?? (!frame.Host ? "房主" : $"玩家 {rows.Count}");
            rows.Add((id, name, quality.Delay()));
        }
        if (hostQualityMap is not null)
        {
            foreach (var (id, quality) in hostQualityMap.OrderBy(kv => kv.Key))
            {
                if (!added.Add(id)) continue;
                string name = LanPlayerProfileRegistry.GetKnownName(id) ?? $"玩家 {rows.Count}";
                rows.Add((id, name, quality.Delay()));
            }
        }
        string signature = "native-compact\n" + string.Join("\n", rows.Select(x => $"{x.Id}|{x.Name}"));
        if (_layouts[2] != signature)
        {
            ClearView(2);
            _layouts[2] = signature;
            _gameCompactDelays.Clear();
            CompactRow("玩家", "延迟", header: true);
            foreach (var row in rows) _gameCompactDelays.Add(CompactRow(row.Name, row.Delay));
        }
        else
        {
            for (int i = 0; i < rows.Count; ++i) UpdateText(_gameCompactDelays[i], rows[i].Delay);
        }
    }

    internal static void UpdateText(Label label, string text)
    {
        if (label.Text != text) label.Text = text;
    }

    private static string PlayerName(EasyTierHudPeer peer)
    {
        if (peer.Public) return "—";
        string? name = peer.GameId != 0 ? LanPlayerProfileRegistry.GetKnownName(peer.GameId) : null;
        if (!string.IsNullOrEmpty(name)) return name;
        string fallback = peer.Local ? LanPlayerProfileSync.ResolveLocalName()
            : LanPlayerProfileSync.ResolveFriendName(peer.SteamId);
        if (fallback.Length != 0) return fallback;
        return peer.Local ? "本机" : peer.Ip == EasyTierRoom.HostIp ? "房主" :
            ulong.TryParse(peer.Name,out _) || peer.Name.Equals("Test Host",StringComparison.OrdinalIgnoreCase)
                ? "队友" : peer.Name;
    }

    internal readonly record struct Quality(double? Rtt, double? Loss, bool Game, bool StaleLink = false)
    {
        internal string Delay(bool local = false) => Game && !local
            ? EasyTierHudText.GameDelay(Rtt) : EasyTierHudText.Latency(local, Rtt, null);
        internal string Drop => EasyTierHudText.Loss(Loss);
        internal string Source => Game ? "游戏心跳" : !Known ? "" : StaleLink ? "上次直连链路" : "直连链路";
        internal string Detail => Delay() + "  ·  丢包 " + Drop;
        internal string Card => Delay() + " / " + Drop
            + (Game ? "  ·  游戏" : !Known ? "" : StaleLink ? "  ·  上次链路" : "  ·  链路");
        internal bool Known => Rtt is not null || Loss is not null;
        internal Color Color => !Known ? Muted : Rtt is > 160 || Loss is > 0.06 ? new("#ff908a")
            : Rtt is > 90 || Loss is > 0.02 ? Amber : Teal;
    }

    internal static Quality SampleGame(MegaCrit.Sts2.Core.Multiplayer.Game.INetGameService service, ulong id, long now) =>
        ReadGameStats(service,id,now,out _);

    internal static Quality ReadGameStats(MegaCrit.Sts2.Core.Multiplayer.Game.INetGameService service,
        ulong id,long now,out long heartbeatAge)
    {
        heartbeatAge = -1;
        try
        {
            var sample = service.GetStatsForPeer(id);
            if (sample?.LastReceivedTime is ulong at && at <= (ulong)now)
                heartbeatAge = now-(long)at;
            // Heartbeat receive timestamps use Godot's monotonic clock, as in recovery.
            if (sample?.LastReceivedTime is ulong when && when <= (ulong)now &&
                now - (long)when < EasyTierRunRecoveryState.HeartbeatSilenceMs)
            {
                double? rtt = EasyTierHudText.ValidDelay(sample.PingMsec) ? sample.PingMsec : null;
                double? loss = EasyTierHudText.ValidLoss(sample.PacketLoss) ? sample.PacketLoss : null;
                return new Quality(rtt, loss, true);
            }
        }
        catch (InvalidOperationException) { }
        catch (KeyNotFoundException) { }
        return new(null, null, true);
    }

    private Quality QualityForPeer(EasyTierHudPeer peer)
    {
        if (!peer.Local && !peer.Public && peer.GameId != 0)
        {
            var frame = GameQuality;
            if (frame is not null &&
                (frame.Host || frame.Service is NetClientGameService client && client.HostNetId == peer.GameId))
                // A missing native heartbeat isn't interchangeable with a direct EasyTier link sample.
                return frame.For(peer.GameId);
            var service = frame?.Service ?? EasyTierSession.GetHudGameService();
            if (service is NetClientGameService guest && guest.HostNetId != peer.GameId &&
                RoomTopologySession.ReadHostQualityForPlayer(guest, peer.GameId) is { } reported)
                return reported;
        }
        return new Quality(peer.LinkMs, peer.LinkLoss, false, StaleLink: LinkSampleOld);
    }

    private string CompactLatency(EasyTierHudPeer peer)
    {
        var quality = QualityForPeer(peer);
        string source = quality.Source;
        return quality.Delay(peer.Local) + (peer.Local || source.Length == 0 ? "" : "  ·  " + source);
    }

    private Label CompactRow(string id, string delay, bool header = false)
    {
        var row = new HBoxContainer();
        var left = Text(id, 17, header ? Muted : Ink);
        left.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        left.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        var right = Text(delay, 17, header ? Muted : Teal);
        right.HorizontalAlignment = HorizontalAlignment.Right;
        right.CustomMinimumSize = new Vector2(85, 0);
        row.AddChild(left);
        row.AddChild(right);
        _body.AddChild(row);
        return right;
    }

    private PanelContainer? _history;
    private void CloseHistory()
    {
        if (IsInstanceValid(_history)) _history!.QueueFree();
        _history = null;
    }

    private void PositionHistory(Vector2 view)
    {
        if (!IsInstanceValid(_history)) return;
        var (width, height, x, y) = EasyTierHudText.ClampCenteredModal(view.X, view.Y, 380f, 400f, 10f);
        _history!.Size = new Vector2(width, height);
        _history.Position = new Vector2(x, y);
    }

    private void ShowHistory(EasyTierHudPeer peer, bool shared)
    {
        CloseHistory();
        var panel = _history = new PanelContainer { Name = "PlayerDiagnostics" };
        panel.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.StonePanel(12));
        _root.AddChild(panel);
        var box = new VBoxContainer();
        panel.AddChild(box);
        var row = new HBoxContainer();
        var title = Text(PlayerName(peer), 17, Teal);
        title.ClipText = true;
        title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        row.AddChild(title);
        row.AddChild(Action("关闭", CloseHistory));
        box.AddChild(row);
        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        box.AddChild(scroll);
        if (shared)
        {
            string route = peer.Hops switch { 1 => "直连", 2 => "中继", _ => "线路未确认" };
            var quality = new Quality(peer.LinkMs, peer.LinkLoss, true);
            var summary = Text($"房主视角 · 点击时快照\n{route} · 游戏心跳\n{quality.Detail}", 16, Ink);
            summary.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            summary.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            scroll.AddChild(summary);
        }
        else
            scroll.AddChild(new EasyTierPeerHistory(peer.Id, _hudFont) { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        Vector2 view = _root.Size.X > 0 && _root.Size.Y > 0 ? _root.Size : GetViewport().GetVisibleRect().Size;
        PositionHistory(view);
    }

    private void AddDetails(EasyTierHudPeer peer, EasyTierHudSnapshot all, Func<EasyTierHudPeer, string> nickname,
        string? character, MegaCrit.Sts2.Core.Multiplayer.Game.INetGameService? gameService)
    {
        var card = new PanelContainer
        {
            Name = "EasyTierConnectionCard", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkBegin, MouseFilter = Control.MouseFilterEnum.Pass
        };
        var roleColor = peer.Public ? Violet : peer.Local ? Blue : Teal;
        card.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Box(new Color("#19242ded"),
            new Color("#3e5363"), 7, 7));
        var stack = new VBoxContainer();
        stack.AddThemeConstantOverride("separation", 3);
        card.AddChild(stack);

        Label Short(string value, int size, Color color)
        {
            var label = Text(value, size, color);
            label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            label.ClipText = true;
            return label;
        }

        var header = new HBoxContainer();
        header.AddThemeConstantOverride("separation", 5);
        if (!peer.Public && EasyTierHudCharacterIcons.Get(character) is { } texture)
            header.AddChild(new TextureRect
            {
                Name = "EasyTierPlayerCharacterIcon", Texture = texture,
                CustomMinimumSize = new Vector2(22, 21),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = Control.MouseFilterEnum.Ignore
            });
        else
        {
            // An explicit role mark, not a borrowed portrait for an unknown class.
            header.AddChild(Text(peer.Public ? "▣" : peer.Local ? "▰" : "●", 16, roleColor));
        }
        string nodeName = peer.Public ? peer.Name : nickname(peer);
        var title = Short(nodeName, 15, Ink);
        title.TooltipText = nodeName;
        title.MouseFilter = Control.MouseFilterEnum.Pass;
        title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        header.AddChild(title);
        header.AddChild(ConnectBadge(peer.Local ? "本机" : peer.Public ? "中继" : "玩家", roleColor,
            peer.Public ? new Color("#443657") : peer.Local ? new Color("#29495b") : new Color("#294540")));
        Quality quality = QualityForPeer(peer);
        Label? ping = null, loss = null;
        var detailsToggle = new Button { Name = "EasyTierConnectionDetailsToggle",
            Flat = true, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter, FocusMode = Control.FocusModeEnum.None };
        detailsToggle.AddThemeFontSizeOverride("font_size", 12);
        foreach (string state in new[] { "normal", "hover", "pressed", "focus" })
            detailsToggle.AddThemeStyleboxOverride(state, new StyleBoxEmpty());
        header.AddChild(detailsToggle);
        stack.AddChild(header);
        if (!peer.Local)
        {
            var link = new HBoxContainer { Name = "EasyTierConnectionQuality" };
            ping = Text(quality.Delay(), 13, quality.Color);
            ping.Name = "Delay";
            loss = Text("丢包 " + quality.Drop, 13, quality.Color);
            loss.Name = "Loss";
            loss.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            loss.HorizontalAlignment = HorizontalAlignment.Right;
            link.AddChild(ping);
            link.AddChild(loss);
            stack.AddChild(link);
        }
        Label? policy = null;
        Label? steamBackup = null;
        Color lastSteamColor = Muted;
        if (!peer.Public)
        {
            policy = Text("发包 " + (peer.PacketStrategy ?? "—"), 12, Teal);
            policy.ClipText = true;
            policy.TooltipText = peer.PacketStrategy ?? "";
            policy.MouseFilter = Control.MouseFilterEnum.Pass;
            policy.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            stack.AddChild(policy);
            bool showSteamBackup = EasyTierHudText.SupportsSteamBackupDisplay(
                peer.Local, peer.Public,
                gameService is NetHostGameService,
                peer.GameId,
                (gameService as NetClientGameService)?.HostNetId ?? 0);
            if (showSteamBackup)
            {
                var initialSteam = SteamBackupSession.PeerStatus(peer.GameId);
                lastSteamColor = initialSteam is null ? Muted : initialSteam.Value.Ready ? Teal : Amber;
                steamBackup = Text("Steam 备用 " + (initialSteam?.Text ?? "—"), 12, lastSteamColor);
                steamBackup.Name = "EasyTierSteamBackupStatus";
                steamBackup.ClipText = true;
                steamBackup.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
                stack.AddChild(steamBackup);
            }
        }
        stack.AddChild(EasyTierOverlayStyle.Divider());

        Label? txBytes = null, rxBytes = null, txPackets = null, rxPackets = null;
        static string Exact(ulong? count) => count is ulong n ? n.ToString("N0", CultureInfo.InvariantCulture) : "—";
        static string Compact(ulong? count, bool bytes)
        {
            if (count is not ulong n) return "—";
            if (bytes && n < 1024UL * 1024 * 1024 * 1024 * 1024) return EasyTierHudPeer.FormatBytes(n);
            if (!bytes && n < 10_000) return Exact(n);
            ReadOnlySpan<string> units = bytes ? ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"]
                : ["", "k", "M", "G", "T", "P", "E"];
            double value = n, radix = bytes ? 1024 : 1000;
            int unit = 0;
            while (value >= radix && unit < units.Length - 1) { value /= radix; unit++; }
            return value.ToString("0.#", CultureInfo.InvariantCulture) + (bytes ? " " : "") + units[unit];
        }
        static void SetMeter(Label output, ulong? count, bool bytes)
        {
            UpdateText(output, Compact(count, bytes));
            string exact = count.HasValue ? Exact(count) + (bytes ? " B" : " 包") : "未上报";
            if (output.TooltipText != exact) output.TooltipText = exact;
        }
        if (peer.TxBytes is not null || peer.RxBytes is not null ||
            peer.TxPackets is not null || peer.RxPackets is not null)
        {
            var meters = new GridContainer { Name = "EasyTierConnectionTraffic", Columns = 2 };
            meters.AddThemeConstantOverride("h_separation", 8);
            meters.AddThemeConstantOverride("v_separation", 1);
            void Meter(string name, string kind, string hint, ulong? count, bool bytes, Color color, out Label output)
            {
                var row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                row.AddThemeConstantOverride("separation", 3);
                var caption = Text(kind, 11, Muted);
                caption.MouseFilter = Control.MouseFilterEnum.Pass;
                caption.TooltipText = hint;
                row.AddChild(caption);
                output = Text("", 12, color);
                output.Name = name;
                output.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
                output.HorizontalAlignment = HorizontalAlignment.Right;
                output.MouseFilter = Control.MouseFilterEnum.Pass;
                SetMeter(output, count, bytes);
                row.AddChild(output);
                meters.AddChild(row);
            }
            Meter("UploadBytes", "↑ 流量", peer.Local ? "本机全部链路累计上传" : "累计上传", peer.TxBytes, true, Blue, out txBytes);
            Meter("DownloadBytes", "↓ 流量", peer.Local ? "本机全部链路累计下载" : "累计下载", peer.RxBytes, true, Teal, out rxBytes);
            Meter("SentPackets", "↑ 包", peer.Local ? "本机全部链路发送包数" : "发送包数", peer.TxPackets, false, Blue, out txPackets);
            Meter("ReceivedPackets", "↓ 包", peer.Local ? "本机全部链路接收包数" : "接收包数", peer.RxPackets, false, Teal, out rxPackets);
            stack.AddChild(meters);
            stack.AddChild(EasyTierOverlayStyle.Divider());
        }

        void Meta(string label, string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            var row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", 5);
            row.AddChild(Text(label, 12, Ink));
            var content = Short(value, 12, Muted);
            content.TooltipText = value;
            content.MouseFilter = Control.MouseFilterEnum.Pass;
            content.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            row.AddChild(content);
            stack.AddChild(row);
        }
        Meta("主机", string.Equals(peer.Name, nodeName, StringComparison.Ordinal) ? null : peer.Name);
        Meta("虚拟 IP", peer.Ip);
        Meta("ET 版本", peer.Version);
        Meta("NAT", peer.Nat);
        Meta("隧道", peer.Tunnel);

        // Only draw hops actually observed; an ellipsis is not an invented route.
        var path = new HFlowContainer { Name = "EasyTierConnectionPath" };
        path.AddThemeConstantOverride("h_separation", 5);
        path.AddThemeConstantOverride("v_separation", 3);
        path.AddChild(Text("路径", 13, Ink));
        path.AddChild(ConnectBadge("本机", Blue, new Color("#26465d")));
        if (!peer.Local)
        {
            bool knowsPath = peer.Hops > 0 || peer.ManagedFirstHop && peer.NextHop != 0;
            path.AddChild(Text("›", 13, Muted));
            if (knowsPath)
            {
                if (peer.Hops > 1 || peer.ManagedFirstHop && peer.NextHop != 0)
                {
                    var hop = all.Peers.FirstOrDefault(p => p.Id == peer.NextHop);
                    if (peer.ManagedFirstHop) path.AddChild(Text("首跳中继", 12, Violet));
                    path.AddChild(ConnectBadge(hop?.Name ?? "未知下一跳", Violet, new Color("#3e3553"), 72));
                    path.AddChild(Text(peer.Hops > 2 || peer.ManagedFirstHop ? "› … ›" : "›", 13, Muted));
                }
                path.AddChild(ConnectBadge(nodeName, roleColor, new Color("#26465d"), 86));
            }
            else path.AddChild(Text("未上报", 13, Muted));
        }
        stack.AddChild(path);

        // Dense summary above; exact long strings and per-lane counters remain
        // accessible in place without opening another overlay.
        var detail = new VBoxContainer { Name = "EasyTierConnectionDetails", Visible = _expandedConnectionDetails.Contains(peer.Id) };
        detail.AddThemeConstantOverride("separation", 4);
        detail.AddChild(EasyTierOverlayStyle.Divider());
        Label Full(string value)
        {
            var label = Text(value, 13, Muted);
            label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            return label;
        }
        if (!peer.Local && !peer.Public)
        {
            detail.AddChild(new EasyTierPeerHistory(peer.Id, _hudFont));
            title.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
            title.TooltipText += " · 点击查看连接详情";
            title.GuiInput += e =>
            {
                if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true })
                    detailsToggle.EmitSignal(BaseButton.SignalName.Pressed);
            };
        }
        detail.AddChild(Full($"主机 {peer.Name} · 虚拟 IP {peer.Ip ?? "—"}"));
        if (!peer.Local) detail.AddChild(Full("路径：" + all.Path(peer)));
        Label? exact = null;
        static string ExactTraffic(EasyTierHudPeer p) =>
            $"发送 {Exact(p.TxBytes)} B / {Exact(p.TxPackets)} 包\n接收 {Exact(p.RxBytes)} B / {Exact(p.RxPackets)} 包";
        if (txBytes is not null)
        {
            exact = Full(ExactTraffic(peer));
            detail.AddChild(exact);
        }
        var diagnostic = Full(peer.ManagedDetail ?? "");
        diagnostic.Visible = peer.ManagedDetail is not null;
        detail.AddChild(diagnostic);
        stack.AddChild(detail);
        detailsToggle.Pressed += () =>
        {
            detail.Visible = !detail.Visible;
            if (detail.Visible) _expandedConnectionDetails.Add(peer.Id);
            else _expandedConnectionDetails.Remove(peer.Id);
            detailsToggle.Text = detail.Visible ? "收起" : "详情";
        };

        uint id = peer.Id;
        Color lastColor = quality.Color;
        _metricRefresh[1].Add(peers =>
        {
            var updated = peers[id];
            if (policy is not null)
            {
                UpdateText(policy, "发包 " + (updated.PacketStrategy ?? "—"));
                if (policy.TooltipText != (updated.PacketStrategy ?? "")) policy.TooltipText = updated.PacketStrategy ?? "";
            }
            if (steamBackup is not null)
            {
                var nextSteam = SteamBackupSession.PeerStatus(updated.GameId);
                UpdateText(steamBackup, "Steam 备用 " + (nextSteam?.Text ?? "—"));
                Color nextSteamColor = nextSteam is null ? Muted : nextSteam.Value.Ready ? Teal : Amber;
                if (nextSteamColor != lastSteamColor)
                {
                    lastSteamColor = nextSteamColor;
                    steamBackup.AddThemeColorOverride("font_color", lastSteamColor);
                }
            }
            if (ping is not null && loss is not null)
            {
                var next = QualityForPeer(updated);
                UpdateText(ping, next.Delay()); UpdateText(loss, "丢包 " + next.Drop);
                if (lastColor != next.Color)
                {
                    lastColor = next.Color;
                    ping.AddThemeColorOverride("font_color", lastColor);
                    loss.AddThemeColorOverride("font_color", lastColor);
                }
            }
            if (txBytes is not null) SetMeter(txBytes, updated.TxBytes, bytes: true);
            if (rxBytes is not null) SetMeter(rxBytes, updated.RxBytes, bytes: true);
            if (txPackets is not null) SetMeter(txPackets, updated.TxPackets, bytes: false);
            if (rxPackets is not null) SetMeter(rxPackets, updated.RxPackets, bytes: false);
            if (exact is not null) UpdateText(exact, ExactTraffic(updated));
            UpdateText(diagnostic, updated.ManagedDetail ?? "");
            if (diagnostic.Visible != (updated.ManagedDetail is not null)) diagnostic.Visible = updated.ManagedDetail is not null;
        });
        _detailGrid!.AddChild(card);
        detailsToggle.Text = detail.Visible ? "收起" : "详情";
    }

    private PanelContainer ConnectBadge(string text, Color color, Color background, int maxWidth = 175)
    {
        var badge = new PanelContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        badge.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Box(background, Colors.Transparent, 7, 3));
        var label = Text(text, 13, color);
        label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        label.ClipText = true;
        label.CustomMinimumSize = new Vector2(Math.Min(maxWidth, _hudFont.GetStringSize(text, fontSize: 13).X + 1), 0);
        if (maxWidth != 175)
        {
            badge.TooltipText = text;
            badge.MouseFilter = Control.MouseFilterEnum.Pass;
        }
        badge.AddChild(label);
        return badge;
    }

    private Label Text(string value, int size, Color color) => MakeLabel(_hudFont, value, size, color);

    internal static Label MakeLabel(Font font, string value, int size, Color color)
    {
        var result = new Label { MouseFilter = Control.MouseFilterEnum.Ignore };
        HudInitialText.Initialize(result, value);
        result.AddThemeFontOverride("font", font);
        result.AddThemeFontSizeOverride("font_size", size);
        result.AddThemeColorOverride("font_color", color);
        return result;
    }

    private Button Action(string name, Action handler, bool toggle = false)
    {
        var b = new Button { Text = name, ToggleMode = toggle, FocusMode = Control.FocusModeEnum.None };
        b.AddThemeFontOverride("font", _hudFont);
        b.AddThemeFontSizeOverride("font_size", 17);
        b.AddThemeColorOverride("font_color", Ink);
        b.Pressed += () => handler();
        return b;
    }


}

internal sealed partial class EasyTierTopologyView : Control
{
    private const float CardWidth = 240, CardHeight = 158, Gap = 73, SubColGap = 24, RowGap = 22, Left = 17;
    private const int MaxPerColumn = 5;
    private const int Top = 19;
    private enum WireKind { PrimaryDirect, PrimaryRelay, Backup }
    private readonly record struct PrimaryEdge(
        uint ParentId,
        uint PeerId,
        Vector2[] Points,
        Label? Label,
        int LabelSampleIndex,
        Vector2 LabelOffset);
    private readonly record struct BackupEdge(
        uint ParentId,
        uint PeerId,
        Vector2[] Points,
        Label Label,
        Vector2 LabelOffset);
    private static readonly Color Blue = EasyTierOverlayStyle.Blue, Violet = EasyTierOverlayStyle.Violet, Mint = EasyTierOverlayStyle.Leaf;
    private static readonly Color SolidTrail = new("#daba73"), RelayTrail = new("#9badce"), BackupTrail = new("#6fa8b8");
    private static StyleBoxFlat? _localCard, _playerCard, _relayCard;
    private readonly EasyTierHudSnapshot? _snapshot;
    private readonly Dictionary<uint, Rect2> _nodes = new();
    private readonly Dictionary<uint, Vector2> _basePositions = new();
    private readonly Dictionary<uint, List<Control>> _nodeControls = new();
    private readonly List<PrimaryEdge> _primaryEdges = new();
    private readonly List<BackupEdge> _backupEdges = new();
    private readonly List<Action<IReadOnlyDictionary<uint, EasyTierHudPeer>>> _edgeRefresh = new();
    private readonly List<(Vector2[] Points, WireKind Kind)> _wires = new();
    private readonly Font? _font;
    private readonly Func<EasyTierHudPeer, string>? _nickname;
    private readonly Func<EasyTierHudPeer, EasyTierNetworkHud.Quality>? _quality;
    private readonly Func<EasyTierHudPeer, string?>? _character;
    private readonly Dictionary<uint, System.Numerics.Vector2>? _nodeOffsets;
    private HashSet<uint> _primaryRelays = new();
    private HashSet<uint> _backupRelays = new();
    private int _firstCount;
    private EasyTierHudPeer? _local;

    internal (int Local, int Relay, int Player) LegendCounts => _snapshot is null ? default :
        (_snapshot.Peers.Count(p => p.Local), _snapshot.Peers.Count(p => p.Public && !p.Local),
            _snapshot.Peers.Count(p => !p.Public && !p.Local));

    internal uint? NodeAt(Vector2 point)
    {
        if (_snapshot is null || !float.IsFinite(point.X) || !float.IsFinite(point.Y)) return null;
        for (int i = _snapshot.Peers.Count - 1; i >= 0; i--)
        {
            var peer = _snapshot.Peers[i];
            if (_nodes.TryGetValue(peer.Id, out var box) && box.HasPoint(point))
                return peer.Id;
        }
        return null;
    }

    internal EasyTierHudPeer? PlayerAt(Vector2 point)
    {
        if (_snapshot is null || !float.IsFinite(point.X) || !float.IsFinite(point.Y)) return null;
        for (int i = _snapshot.Peers.Count - 1; i >= 0; i--)
        {
            var peer = _snapshot.Peers[i];
            if (!peer.Public && !peer.Local && _nodes.TryGetValue(peer.Id, out var box) && box.HasPoint(point))
                return peer;
        }
        return null;
    }

    internal void MoveNode(uint id, Vector2 delta)
    {
        if (!float.IsFinite(delta.X) || !float.IsFinite(delta.Y) || !_nodes.TryGetValue(id, out var box)) return;
        var nextPos = box.Position + delta;
        if (_basePositions.TryGetValue(id, out var basePos))
        {
            var rawOffset = nextPos - basePos;
            if (!EasyTierGraphCamera.TrySanitizeNodeOffset(new System.Numerics.Vector2(rawOffset.X, rawOffset.Y), out var clean))
                return;
            nextPos = basePos + new Vector2(clean.X, clean.Y);
            if (_nodeOffsets is not null)
            {
                if (clean == System.Numerics.Vector2.Zero) _nodeOffsets.Remove(id);
                else _nodeOffsets[id] = clean;
            }
        }
        var appliedDelta = nextPos - box.Position;
        if (appliedDelta == Vector2.Zero) return;
        _nodes[id] = new Rect2(nextPos, box.Size);
        if (_nodeControls.TryGetValue(id, out var controls))
            foreach (var c in controls)
                if (IsInstanceValid(c)) c.Position += appliedDelta;
        UpdateWires();
        QueueRedraw();
    }

    internal void ResetNodePositions()
    {
        _nodeOffsets?.Clear();
        foreach (var (id, basePos) in _basePositions)
        {
            if (!_nodes.TryGetValue(id, out var box)) continue;
            var delta = basePos - box.Position;
            _nodes[id] = new Rect2(basePos, box.Size);
            if (_nodeControls.TryGetValue(id, out var controls))
                foreach (var c in controls)
                    if (IsInstanceValid(c)) c.Position += delta;
        }
        UpdateWires();
        QueueRedraw();
    }

    private readonly bool _hostPerspective;
    private readonly ulong _selfId;
    public EasyTierTopologyView() { }
    internal EasyTierTopologyView(EasyTierHudSnapshot snapshot, Font font,
        Func<EasyTierHudPeer, string> nickname, Func<EasyTierHudPeer, EasyTierNetworkHud.Quality> quality,
        Func<EasyTierHudPeer, string?>? character = null, bool hostPerspective = false, ulong selfId = 0,
        Dictionary<uint, System.Numerics.Vector2>? nodeOffsets = null)
    {
        _hostPerspective = hostPerspective;
        _selfId = selfId;
        _snapshot = snapshot;
        _font = font;
        _nickname = nickname;
        _quality = quality;
        _character = character;
        _nodeOffsets = nodeOffsets;
        MouseFilter = MouseFilterEnum.Ignore;
        ClipContents = false;
    }

    private readonly List<Action<IReadOnlyDictionary<uint, EasyTierHudPeer>>> _refresh = [];

    internal void RefreshMetrics(IReadOnlyDictionary<uint, EasyTierHudPeer> peers)
    {
        foreach (var update in _refresh) update(peers);
        foreach (var update in _edgeRefresh) update(peers);
    }

    public override void _Ready()
    {
        if (_snapshot is null) return;
        if (_nodeOffsets is not null)
            EasyTierGraphCamera.PruneNodeOffsets(_nodeOffsets, _snapshot.Peers.Select(p => p.Id).ToHashSet());
        _local = _snapshot.Peers.FirstOrDefault(p => p.Local);
        var first = _snapshot.Peers.Where(p => !p.Local && p.Hops == 1).ToArray();
        var farther = _snapshot.Peers.Where(p => !p.Local && p.Hops != 1).ToArray();
        int firstCols = first.Length == 0 ? 0 : (first.Length + MaxPerColumn - 1) / MaxPerColumn;
        int firstRows = firstCols == 0 ? 0 : (first.Length + firstCols - 1) / firstCols;
        int fartherCols = farther.Length == 0 ? 0 : (farther.Length + MaxPerColumn - 1) / MaxPerColumn;
        int fartherRows = fartherCols == 0 ? 0 : (farther.Length + fartherCols - 1) / fartherCols;
        int rows = Math.Max(1, Math.Max(firstRows, fartherRows));
        float height = Top + rows * CardHeight + (rows - 1) * RowGap;
        float y = Top + MathF.Round((height - Top - CardHeight) / 2);
        if (_local is not null) PlaceAt(_local, Left, y);

        float firstStartX = Left + CardWidth + Gap;
        for (int i = 0; i < first.Length; i++)
        {
            int subCol = i / firstRows;
            int row = i % firstRows;
            PlaceAt(first[i], firstStartX + subCol * (CardWidth + SubColGap), Top + row * (CardHeight + RowGap));
        }

        // Sort multi-hop peers by their parent next-hop base Y (unaffected by drag offsets).
        if (farther.Length > 1)
        {
            Array.Sort(farther, (a, b) =>
            {
                float ay = _basePositions.TryGetValue(a.NextHop, out Vector2 ap) ? ap.Y : float.MaxValue;
                float by = _basePositions.TryGetValue(b.NextHop, out Vector2 bp) ? bp.Y : float.MaxValue;
                int cmp = ay.CompareTo(by);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });
        }
        float fartherStartX = firstCols > 0
            ? firstStartX + firstCols * CardWidth + (firstCols - 1) * SubColGap + Gap
            : firstStartX;
        for (int i = 0; i < farther.Length; i++)
        {
            int subCol = i / fartherRows;
            int row = i % fartherRows;
            PlaceAt(farther[i], fartherStartX + subCol * (CardWidth + SubColGap), Top + row * (CardHeight + RowGap));
        }

        float contentRight = _basePositions.Count > 0 ? _basePositions.Values.Max(p => p.X + CardWidth) : Left + CardWidth;
        float width = Math.Max(Left * 2 + CardWidth * 2 + Gap, contentRight + Left + 52);
        CustomMinimumSize = new Vector2(width, Math.Max(250, height + 18));
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _firstCount = first.Length;
        _primaryRelays = new HashSet<uint>();
        _backupRelays = new HashSet<uint>();
        foreach (var p in _snapshot.Peers.Where(p => !p.Local && !p.Public))
        {
            if (p.Hops != 1 && p.NextHop != 0) _primaryRelays.Add(p.NextHop);
            if (p.BackupHop != 0 && p.BackupHop != p.Id) _backupRelays.Add(p.BackupHop);
        }

        // Create edge labels before node controls so node text always stays above edge labels during drags.
        InitEdges();
        foreach (var peer in _snapshot.Peers)
        {
            if (!_nodes.TryGetValue(peer.Id, out Rect2 box)) continue;
            var q = _quality!(peer);
            string role;
            Color roleColor;
            if (peer.Local) { role = _hostPerspective ? "房主" : "本机"; roleColor = Blue; }
            else if (peer.Public)
            {
                bool isPrimary = _primaryRelays.Contains(peer.Id);
                bool isBackup = _backupRelays.Contains(peer.Id);
                role = isPrimary && isBackup ? "主/备" : isPrimary ? "主中继" : isBackup ? "备中继" : "中继";
                roleColor = isPrimary ? SolidTrail : isBackup ? BackupTrail : Violet;
            }
            else { role = _hostPerspective && peer.GameId == _selfId ? "你" : "玩家"; roleColor = Mint; }
            float x = box.Position.X + 12, y0 = box.Position.Y;
            float iconOffset = 0;
            if (!peer.Public && EasyTierHudCharacterIcons.Get(_character?.Invoke(peer)) is { } texture)
            {
                iconOffset = 28;
                var icon = new TextureRect
                {
                    Name = "EasyTierTopologyCharacterIcon",
                    ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                    StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                    Texture = texture,
                    Position = new Vector2(x, y0 + 8), Size = new Vector2(23, 23),
                    MouseFilter = MouseFilterEnum.Ignore
                };
                AddChild(icon);
                TrackNodeControl(peer.Id, icon);
            }
            PlaceNodeLabel(peer.Id, new Rect2(x + iconOffset, y0 + 5, CardWidth - 74 - iconOffset, 31),
                peer.Public ? peer.Name : _nickname!(peer), 17, roleColor);
            PlaceNodeLabel(peer.Id, new Rect2(box.End.X - 60, y0 + 7, 52, 27), role, 13, roleColor, centered: true);
            if (!_hostPerspective)
                PlaceNodeLabel(peer.Id, new Rect2(x, y0 + 43, CardWidth - 24, 20),
                    "IP  " + (peer.Ip ?? "—"), 15, EasyTierOverlayStyle.Ink);
            if (peer.Local)
            {
                PlaceNodeLabel(peer.Id, new Rect2(x, y0 + 67, CardWidth - 24, 20),
                    _hostPerspective ? "房间线路视图" : "本机", 15, Blue);
                var localStrategy = PlaceNodeLabel(peer.Id, new Rect2(x, y0 + 89, CardWidth - 24, 20),
                    peer.PacketStrategy ?? "发包状态未知", 13, EasyTierOverlayStyle.Muted);
                bool hasLocalTraffic = peer.TxBytes is not null || peer.RxBytes is not null ||
                    peer.TxPackets is not null || peer.RxPackets is not null;
                Label? localSent = hasLocalTraffic
                    ? PlaceNodeLabel(peer.Id, new Rect2(x, y0 + 111, CardWidth - 24, 20), "↑ " + peer.Sent, 14, EasyTierOverlayStyle.Ink)
                    : null;
                Label? localReceived = hasLocalTraffic
                    ? PlaceNodeLabel(peer.Id, new Rect2(x, y0 + 132, CardWidth - 24, 20), "↓ " + peer.Received, 14, EasyTierOverlayStyle.Ink)
                    : null;
                uint localId = peer.Id;
                _refresh.Add(peers =>
                {
                    var current = peers[localId];
                    EasyTierNetworkHud.UpdateText(localStrategy, current.PacketStrategy ?? "发包状态未知");
                    if (localSent is not null) EasyTierNetworkHud.UpdateText(localSent, "↑ " + current.Sent);
                    if (localReceived is not null) EasyTierNetworkHud.UpdateText(localReceived, "↓ " + current.Received);
                });
            }
            else
            {
                var qualityLabel = PlaceNodeLabel(peer.Id, new Rect2(x, y0 + 66, CardWidth - 24, 22),
                    q.Card, 16, q.Color);
                Label? strategy = !peer.Public
                    ? PlaceNodeLabel(peer.Id, new Rect2(x, y0 + 89, CardWidth - 24, 20), peer.PacketStrategy ?? "发包状态未知", 13, EasyTierOverlayStyle.Muted)
                    : null;
                var sent = PlaceNodeLabel(peer.Id, new Rect2(x, y0 + 111, CardWidth - 24, 20), "↑ " + peer.Sent, 14, EasyTierOverlayStyle.Ink);
                var received = PlaceNodeLabel(peer.Id, new Rect2(x, y0 + 132, CardWidth - 24, 20), "↓ " + peer.Received, 14, EasyTierOverlayStyle.Ink);
                uint id = peer.Id;
                Color last = q.Color;
                _refresh.Add(peers =>
                {
                    var current = peers[id];
                    var next = _quality!(current);
                    EasyTierNetworkHud.UpdateText(qualityLabel, next.Card);
                    if (strategy is not null) EasyTierNetworkHud.UpdateText(strategy, current.PacketStrategy ?? "发包状态未知");
                    EasyTierNetworkHud.UpdateText(sent, "↑ " + current.Sent);
                    EasyTierNetworkHud.UpdateText(received, "↓ " + current.Received);
                    if (last != next.Color)
                    {
                        last = next.Color;
                        qualityLabel.AddThemeColorOverride("font_color", last);
                    }
                });
            }
        }
        QueueRedraw();
    }

    private void InitEdges()
    {
        if (_snapshot is null) return;
        _primaryEdges.Clear();
        _backupEdges.Clear();
        _edgeRefresh.Clear();
        _wires.Clear();

        foreach (var peer in _snapshot.Peers.Where(p => !p.Local))
        {
            if (peer.Hops != 1 && peer.NextHop == 0) continue; // Unknown, not the synthetic local node.
            uint parent = peer.Hops == 1 ? _local?.Id ?? 0 : peer.NextHop;
            if (parent == peer.Id || !_nodes.ContainsKey(parent) || !_nodes.ContainsKey(peer.Id)) continue;

            var points = new Vector2[25];
            var kind = peer.Hops == 1
                ? (peer.Public && !_primaryRelays.Contains(peer.Id) && _backupRelays.Contains(peer.Id)
                    ? WireKind.Backup : WireKind.PrimaryDirect)
                : WireKind.PrimaryRelay;
            _wires.Add((points, kind));

            Label? edgeLabel = null;
            int sampleIndex = 12;
            Vector2 labelOffset = Vector2.Zero;
            if (peer.Hops == 1 && !peer.Public)
            {
                static string DirectLabel(EasyTierHudPeer p) =>
                    p.LinkMs is > 0 ? "主用 · " + EasyTierHudText.Latency(false, null, p.LinkMs) : "主用直连";
                edgeLabel = PlaceLabel(new Rect2(0, 0, 104, 21), DirectLabel(peer), 12, SolidTrail, centered: true);
                sampleIndex = 12;
                labelOffset = new Vector2(-52, -26);
                uint id = peer.Id;
                var captured = edgeLabel;
                _edgeRefresh.Add(peers => EasyTierNetworkHud.UpdateText(captured, DirectLabel(peers[id])));
            }
            else if (peer.Hops == 1 && _firstCount <= 4)
            {
                edgeLabel = PlaceLabel(new Rect2(0, 0, 68, 21),
                    peer.LinkMs is > 0 ? EasyTierHudText.Latency(false, null, peer.LinkMs) : "", 13, Blue, centered: true);
                sampleIndex = 12;
                labelOffset = new Vector2(-34, -26);
                uint id = peer.Id;
                var captured = edgeLabel;
                _edgeRefresh.Add(peers => EasyTierNetworkHud.UpdateText(captured, peers[id].LinkMs is > 0
                    ? EasyTierHudText.Latency(false, null, peers[id].LinkMs) : ""));
            }
            else if (!peer.Public && peer.Hops != 1)
            {
                edgeLabel = PlaceLabel(new Rect2(0, 0, 48, 19), "主用", 12, SolidTrail, centered: true);
                sampleIndex = 11;
                labelOffset = new Vector2(-24, -22);
            }
            _primaryEdges.Add(new PrimaryEdge(parent, peer.Id, points, edgeLabel, sampleIndex, labelOffset));

            if (!peer.Public && peer.BackupHop != 0)
            {
                bool backupDirect = peer.BackupHop == peer.Id;
                uint backupParent = backupDirect ? (_local?.Id ?? 0) : peer.BackupHop;
                if (backupParent != 0 && backupParent != parent && _nodes.ContainsKey(backupParent))
                {
                    var bPoints = new Vector2[25];
                    _wires.Add((bPoints, WireKind.Backup));
                    var backupLabel = PlaceLabel(new Rect2(0, 0, 64, 19),
                        backupDirect ? "备用直连" : "备用", 12, BackupTrail, centered: true);
                    _backupEdges.Add(new BackupEdge(backupParent, peer.Id, bPoints, backupLabel, new Vector2(-32, 4)));
                }
            }
        }
        UpdateWires();
    }

    private void UpdateWires()
    {
        foreach (var edge in _primaryEdges)
        {
            if (!_nodes.TryGetValue(edge.ParentId, out Rect2 from) ||
                !_nodes.TryGetValue(edge.PeerId, out Rect2 to)) continue;
            bool leftToRight = from.GetCenter().X <= to.GetCenter().X;
            var a = leftToRight ? new Vector2(from.End.X, from.GetCenter().Y) : new Vector2(from.Position.X, from.GetCenter().Y);
            var b = leftToRight ? new Vector2(to.Position.X, to.GetCenter().Y) : new Vector2(to.End.X, to.GetCenter().Y);
            for (int i = 0; i < edge.Points.Length; i++)
                edge.Points[i] = Curve(a, b, i / 24f);
            if (edge.Label is not null && IsInstanceValid(edge.Label))
                edge.Label.Position = edge.Points[edge.LabelSampleIndex] + edge.LabelOffset;
        }

        foreach (var edge in _backupEdges)
        {
            if (!_nodes.TryGetValue(edge.ParentId, out Rect2 bFrom) ||
                !_nodes.TryGetValue(edge.PeerId, out Rect2 to)) continue;
            Vector2 tagPoint;
            if (MathF.Abs(bFrom.GetCenter().X - to.GetCenter().X) > CardWidth * 0.5f)
            {
                bool bLeftToRight = bFrom.GetCenter().X <= to.GetCenter().X;
                var ba = bLeftToRight ? new Vector2(bFrom.End.X, bFrom.GetCenter().Y + 8) : new Vector2(bFrom.Position.X, bFrom.GetCenter().Y + 8);
                var bb = bLeftToRight ? new Vector2(to.Position.X, to.GetCenter().Y + 8) : new Vector2(to.End.X, to.GetCenter().Y + 8);
                for (int i = 0; i < edge.Points.Length; i++)
                    edge.Points[i] = Curve(ba, bb, i / 24f);
                tagPoint = edge.Points[15];
            }
            else
            {
                // Same-column backup (e.g., player is direct in column 1 and backup relay is also in column 1).
                float edgeX = Math.Max(bFrom.End.X, to.End.X);
                var ba = new Vector2(bFrom.End.X, bFrom.GetCenter().Y);
                var bb = new Vector2(to.End.X, to.GetCenter().Y);
                var c1 = new Vector2(edgeX + 42, ba.Y);
                var c2 = new Vector2(edgeX + 42, bb.Y);
                for (int i = 0; i < edge.Points.Length; i++)
                {
                    float t = i / 24f, s = 1 - t;
                    edge.Points[i] = s * s * s * ba + 3 * s * s * t * c1 + 3 * s * t * t * c2 + t * t * t * bb;
                }
                tagPoint = edge.Points[12];
            }
            if (IsInstanceValid(edge.Label))
                edge.Label.Position = tagPoint + edge.LabelOffset;
        }
    }

    private void TrackNodeControl(uint id, Control control)
    {
        if (!_nodeControls.TryGetValue(id, out var list))
        {
            list = new List<Control>();
            _nodeControls[id] = list;
        }
        list.Add(control);
    }

    private void PlaceAt(EasyTierHudPeer peer, float x, float y)
    {
        var basePos = new Vector2(x, y);
        _basePositions[peer.Id] = basePos;
        Vector2 pos = basePos;
        if (_nodeOffsets is not null && _nodeOffsets.TryGetValue(peer.Id, out var saved))
        {
            if (EasyTierGraphCamera.TrySanitizeNodeOffset(saved, out var clean))
            {
                if (clean != saved) _nodeOffsets[peer.Id] = clean;
                pos = basePos + new Vector2(clean.X, clean.Y);
            }
            else
            {
                _nodeOffsets.Remove(peer.Id);
            }
        }
        _nodes[peer.Id] = new Rect2(pos, new Vector2(CardWidth, CardHeight));
    }

    private Label PlaceNodeLabel(uint id, Rect2 box, string text, int size, Color color, bool centered = false)
    {
        var label = PlaceLabel(box, text, size, color, centered);
        TrackNodeControl(id, label);
        return label;
    }

    private Label PlaceLabel(Rect2 box, string text, int size, Color color, bool centered = false)
    {
        var label = EasyTierNetworkHud.MakeLabel(_font!, text, size, color);
        label.HorizontalAlignment = centered ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        label.VerticalAlignment = VerticalAlignment.Center;
        label.ClipText = true;
        label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        AddChild(label);
        label.Position = box.Position;
        label.Size = box.Size;
        return label;
    }

    private static Vector2 Curve(Vector2 a, Vector2 b, float t)
    {
        float s = 1 - t;
        float bend = (b.X - a.X) * 0.53f;
        return s * s * s * a + 3 * s * s * t * (a + new Vector2(bend, 0)) +
            3 * s * t * t * (b - new Vector2(bend, 0)) + t * t * t * b;
    }

    public override void _Draw()
    {
        if (_snapshot is null) return;
        foreach (var wire in _wires)
        {
            var points = wire.Points;
            if (wire.Kind == WireKind.PrimaryDirect)
            {
                DrawPolyline(points, SolidTrail, 2.8f, true);
                DrawCircle(points[0], 4f, SolidTrail, antialiased: true);
                DrawCircle(points[^1], 4f, SolidTrail, antialiased: true);
            }
            else if (wire.Kind == WireKind.PrimaryRelay)
            {
                for (int i = 0; i < points.Length - 1; i += 3)
                    DrawLine(points[i], points[Math.Min(i + 2, points.Length - 1)], SolidTrail, 2.4f, true);
                DrawCircle(points[0], 4f, SolidTrail, antialiased: true);
                DrawCircle(points[^1], 4f, SolidTrail, antialiased: true);
            }
            else
            {
                for (int i = 0; i < points.Length - 1; i += 4)
                    DrawLine(points[i], points[Math.Min(i + 2, points.Length - 1)], BackupTrail, 1.6f, true);
                DrawCircle(points[0], 3f, BackupTrail, antialiased: true);
                DrawCircle(points[^1], 3f, BackupTrail, antialiased: true);
            }
        }
        foreach (var peer in _snapshot.Peers)
        {
            if (!_nodes.TryGetValue(peer.Id, out Rect2 box)) continue;
            var card = peer.Public
                ? (_relayCard ??= EasyTierOverlayStyle.Box(new Color("#2d354c"), RelayTrail, 5, 0))
                : peer.Local
                    ? (_localCard ??= EasyTierOverlayStyle.Box(new Color("#283e4d"), SolidTrail, 5, 0))
                    : (_playerCard ??= EasyTierOverlayStyle.Box(new Color("#273d40"), new Color("#88a69a"), 5, 0));
            DrawStyleBox(card, box);
            DrawLine(box.Position + new Vector2(9, 37),
                box.Position + new Vector2(box.Size.X - 9, 37), EasyTierOverlayStyle.Hairline);
        }
    }
}
