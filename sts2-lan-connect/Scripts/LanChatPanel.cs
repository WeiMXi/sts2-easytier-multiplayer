using Godot;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;

namespace Sts2LanConnect.Scripts;

internal sealed partial class LanChatPanel : PanelContainer
{
    private static readonly Vector2 ExpandedPanelSize = new(380f, 256f);
    private static readonly Vector2 RunExpandedPanelSize = new(396f, 288f);
    private static readonly Vector2 ProxyExpandedPanelSize = new(430f, 372f);
    private static readonly Vector2 CollapsedPanelSize = new(192f, 44f);
    private const float PanelMargin = 16f;
    // Dock button's 37px natural height plus a visual gap. Both overlays use
    // the same viewport-relative top margin, so UI scaling moves them together.
    internal const float GapFromNetworkDock = 49f;
    private const double TranscriptRefreshSeconds = 0.20d;
    // At a full log window, each old paragraph removal is a separate native
    // mutation. Batch a large rollover into one text replacement instead.
    private const int MaxIndividualEvictions = 24;
    // The native proceed button starts 316px above the bottom, plus its
    // 22px top decoration. Keep a small gap around the action column.
    private const float RunActionColumnWidth = 368f;
    private const float RunActionColumnHeight = 352f;
    private const long PotionDiscardConfirmMs = 4_000;

    private static int _visibleTranscriptCount;
    internal static bool IsAnyTranscriptVisible => _visibleTranscriptCount > 0;

    private RichTextLabel? _transcript;
    private RichTextLabel? _combatLog;
    private TeamInspectPage? _teamPage;
    private Control? _chatPage;
    private VBoxContainer? _loanPage;
    private Label? _loanStatusLabel;
    private OptionButton? _loanTargetPicker;
    private LineEdit? _loanAmountInput;
    private Button? _loanRequestButton;
    private VBoxContainer? _loanPendingBox;
    private RichTextLabel? _loanNoticesLabel;
    private VBoxContainer? _proxyPage;
    private OptionButton? _proxyPeerPicker;
    private Button? _proxyTakeoverButton;
    private Label? _proxyStatusLabel;
    private OptionButton? _proxyTargetPicker;
    private VBoxContainer? _proxyDynamicBox;
    private RichTextLabel? _proxyNoticesLabel;
    private Label? _titleLabel;
    private HBoxContainer? _tabBar;
    private Button? _chatTab;
    private Button? _combatLogTab;
    private Button? _teamTab;
    private Button? _loanTab;
    private Button? _proxyTab;
    private int _lastCombatLogVersion = -1;
    private int _lastLoanVersion = -1;
    private int _lastLoanProfileVersion = -1;
    private int _lastLoanIncomingCount = -1;
    private int _lastProxyPendingCount = -1;
    private bool _lastLoanInCombat;
    private bool _lastLoanFeatureEnabled;
    private bool _lastProxyFeatureEnabled;
    private bool _lastTeamEnabled;
    private string _lastProxySignature = string.Empty;
    private readonly List<ulong> _loanTargetIds = new();
    private readonly List<LanLoanPeerInfo> _renderedLoanPeers = new();
    private readonly HashSet<ulong> _respondedLoanRequestIds = new();
    private readonly List<ulong> _proxyPeerIds = new();
    private readonly List<LanProxyPeerInfo> _renderedProxyPeers = new();
    private readonly List<LanProxyTargetInfo> _proxyTargets = new();
    private readonly HashSet<int> _proxySelectedChoiceIndices = new();
    private uint _proxyChoiceTrackingId;
    private ulong _proxyArmedDiscardPeerId;
    private int _proxyArmedDiscardSlot = -1;
    private long _proxyArmedDiscardUntilMs;
    private IReadOnlyList<string>? _renderedLog;
    private IReadOnlyList<LanChatEntry>? _renderedChat;
    private Dictionary<ulong, string> _renderedNames = new();
    private bool _combatLogEnabled;
    private bool _collapsed = true;
    private Vector2? _savedPosition;
    private Godot.Timer? _transcriptTimer;
    private bool _transcriptCountedVisible;
    private Viewport? _layoutViewport;

    // Add the log only in the run, not to the setup lobbies. A surviving lobby
    // panel may be promoted in place when the run UI appears.
    internal void EnableCombatLog()
    {
        if (_combatLogEnabled)
            return;

        _combatLogEnabled = true;
        UpdateTabVisibility();
        if (IsNodeReady())
        {
            if (!_collapsed)
            {
                CustomMinimumSize = CurrentPanelSize();
                Size = CustomMinimumSize;
            }
            ApplyLayout();
        }
    }

    private Vector2 CurrentPanelSize() =>
        _collapsed ? CollapsedPanelSize
        : (_proxyPage?.Visible == true || _teamPage?.Visible == true) ? ProxyExpandedPanelSize
        : _combatLogEnabled ? RunExpandedPanelSize : ExpandedPanelSize;

    private void UpdateTabVisibility()
    {
        bool showTabs = _combatLogEnabled && !_collapsed;
        bool showLoan = showTabs && LanLoanSync.IsFeatureEnabled;
        bool showProxy = showTabs && LanProxySync.IsHostFeatureEnabled;
        if (_tabBar != null)
            _tabBar.Visible = showTabs;
        if (_chatTab != null)
            _chatTab.Visible = showTabs;
        if (_combatLogTab != null)
            _combatLogTab.Visible = showTabs;
        if (_teamTab != null)
        {
            _lastTeamEnabled = _combatLogEnabled && TeamInspect.Available;
            _teamTab.Visible = showTabs && _lastTeamEnabled;
            _teamTab.Text = TeamInspect.Chinese ? "队友" : "Team";
            _teamTab.TooltipText = TeamInspect.Chinese ? "查看队友手牌和药水 (F8)" : "View teammates' hands and potions (F8)";
            if (!_teamTab.Visible && _teamPage?.Visible == true)
                SelectTab(0);
        }
        if (_loanTab != null)
            _loanTab.Visible = showLoan;
        if (_proxyTab != null)
            _proxyTab.Visible = showProxy;
        if (!showLoan && _loanPage?.Visible == true)
            SelectTab(0);
        if (!showProxy && _proxyPage?.Visible == true)
            SelectTab(0);
    }
    private NMegaLineEdit? _input;
    private Control? _content;
    private Button? _toggleButton;
    private int _lastChatVersion = -1;
    private int _seenChatVersion = -1;
    private int _lastUnreadVersion = -1;
    private int _lastUnreadSeenVersion = -1;
    private int _lastProfileVersion = -1;
    private bool _isDragging;
    private bool _isTouchDragging;
    private Control? _titleBar;
    private Vector2 _dragPointerOffset;
    private readonly LanChatInputHistory _inputHistory = new();

    public override void _Ready()
    {
        Name = LanConnectConstants.ChatPanelName;
        ProcessMode = ProcessModeEnum.Always;
        MouseFilter = MouseFilterEnum.Stop;
        FocusMode = FocusModeEnum.None;
        AnchorLeft = 0f;
        AnchorTop = 0f;
        AnchorRight = 0f;
        AnchorBottom = 0f;
        _savedPosition = LanConnectConfig.ChatPanelPosition;
        _seenChatVersion = LanChatSync.Version;

        if (GetChildCount() == 0)
        {
            BuildUi();
        }

        _layoutViewport = GetViewport();
        _layoutViewport.SizeChanged += ApplyLayout;
        Resized += ApplyLayout;
        VisibilityChanged += UpdateTranscriptActivity;
        EasyTierNetworkHud.ChatObstacleChanged += ApplyLayout;
        SetProcess(false);
        ApplyCollapsedState(true);
        Callable.From(ApplyLayout).CallDeferred();
    }

    public override void _ExitTree()
    {
        if (GodotObject.IsInstanceValid(_layoutViewport))
            _layoutViewport!.SizeChanged -= ApplyLayout;
        EasyTierNetworkHud.ChatObstacleChanged -= ApplyLayout;
        Resized -= ApplyLayout;
        VisibilityChanged -= UpdateTranscriptActivity;
        SetTranscriptActivity(false);
        _transcriptTimer?.Stop();
        _layoutViewport = null;
    }

    // No per-frame work unless the player is physically dragging the header.
    public override void _Process(double delta)
    {
        if (!_isDragging)
            return;

        if (_isTouchDragging)
            return;

        if (Input.IsMouseButtonPressed(MouseButton.Left))
            Position = ConstrainPosition(GetLocalMousePosition() + Position - _dragPointerOffset, GetViewportRect().Size);
        else
            FinishDrag();
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (@event is InputEventKey { Pressed: true, Echo: false, Keycode: Key.F7,
                AltPressed: false, CtrlPressed: false, MetaPressed: false, ShiftPressed: false }
            && IsVisibleInTree() && GetViewport().GuiGetFocusOwner() is not (LineEdit or TextEdit)
            && !EasyTierNodeSettings.IsOpen)
        {
            TeamPingUi.Open(this, GetViewport().GetMousePosition());
            GetViewport().SetInputAsHandled();
            return;
        }
        if (@event is not InputEventKey { Pressed: true, Echo: false, Keycode: Key.F8,
                AltPressed: false, CtrlPressed: false, MetaPressed: false, ShiftPressed: false }
            || !_combatLogEnabled || !IsVisibleInTree() || _teamPage == null || !TeamInspect.Available
            || GetViewport().GuiGetFocusOwner() is LineEdit or TextEdit)
            return;

        if (!_collapsed && _teamPage.Visible)
            ApplyCollapsedState(true);
        else
        {
            // Select before expanding so F8 doesn't mark unseen chat as read.
            SelectTab(4);
            if (_collapsed) ApplyCollapsedState(false);
        }
        GetViewport().SetInputAsHandled();
    }

    private void RefreshVisibleTranscript()
    {
        if (!IsVisibleInTree())
            return;

        bool loanEnabled = LanLoanSync.IsFeatureEnabled;
        bool proxyEnabled = LanProxySync.IsHostFeatureEnabled;
        if (loanEnabled != _lastLoanFeatureEnabled || proxyEnabled != _lastProxyFeatureEnabled ||
            _lastTeamEnabled != (_combatLogEnabled && TeamInspect.Available))
        {
            _lastLoanFeatureEnabled = loanEnabled;
            _lastProxyFeatureEnabled = proxyEnabled;
            UpdateTabVisibility();
        }

        if (_collapsed)
        {
            UpdateUnreadTitle();
            return;
        }

        if (_teamPage?.IsVisibleInTree() == true)
        {
            _teamPage.Refresh();
            UpdateUnreadTitle();
        }
        else if (_proxyPage?.IsVisibleInTree() == true)
        {
            RefreshProxyPage();
            UpdateUnreadTitle();
        }
        else if (_loanPage?.IsVisibleInTree() == true)
        {
            RefreshLoanPage();
            UpdateUnreadTitle();
        }
        else if (_combatLog?.IsVisibleInTree() == true)
        {
            RefreshCombatLog();
            UpdateUnreadTitle();
        }
        else
        {
            RefreshTranscript();
        }
    }

    private void UpdateUnreadTitle()
    {
        if (_titleLabel == null)
            return;

        int chatVersion = LanChatSync.Version;
        int loanIncoming = LanLoanSync.PendingIncomingCount;
        int proxyPending = LanProxySync.PendingChoiceCount;
        if (_loanTab != null)
        {
            string tabText = loanIncoming > 0 ? $"借钱 ({loanIncoming})" : "借钱";
            if (_loanTab.Text != tabText)
                _loanTab.Text = tabText;
        }
        if (_proxyTab != null)
        {
            string proxyText = proxyPending > 0 ? $"代操 ({proxyPending})" : "代操";
            if (_proxyTab.Text != proxyText)
                _proxyTab.Text = proxyText;
        }

        if (chatVersion == _lastUnreadVersion && _seenChatVersion == _lastUnreadSeenVersion &&
            loanIncoming == _lastLoanIncomingCount && proxyPending == _lastProxyPendingCount)
            return;

        if (chatVersion < _seenChatVersion)
            _seenChatVersion = chatVersion;

        int unread = 0;
        if (chatVersion > _seenChatVersion)
        {
            int count = LanChatSync.EntryCount;
            if (count == 0)
                _seenChatVersion = chatVersion;
            else
                unread = Math.Min(chatVersion - _seenChatVersion, count);
        }

        _lastUnreadVersion = chatVersion;
        _lastUnreadSeenVersion = _seenChatVersion;
        _lastLoanIncomingCount = loanIncoming;
        _lastProxyPendingCount = proxyPending;
        string text = unread > 0 ? $"队内聊天 ({Math.Min(unread, 99)}{(unread > 99 ? "+" : "")})" : "队内聊天";
        if (loanIncoming > 0)
            text += $" · 借钱({loanIncoming})";
        if (proxyPending > 0)
            text += $" · 代选({proxyPending})";
        if (_titleLabel.Text != text)
            _titleLabel.Text = text;
    }

    private void BuildUi()
    {
        VBoxContainer root = new()
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        root.AddThemeConstantOverride("separation", 4);

        HBoxContainer titleBar = new()
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseDefaultCursorShape = CursorShape.Move
        };
        _titleBar = titleBar;
        titleBar.AddThemeConstantOverride("separation", 6);

        titleBar.Connect(Control.SignalName.GuiInput, Callable.From<InputEvent>(OnTitleBarGuiInput));

        _titleLabel = new Label
        {
            Text = "队内聊天",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            MouseFilter = MouseFilterEnum.Ignore
        };

        _tabBar = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Visible = false
        };
        _tabBar.AddThemeConstantOverride("separation", 4);

        ButtonGroup tabs = new();
        _chatTab = new Button
        {
            Text = "聊天",
            ToggleMode = true,
            ButtonGroup = tabs,
            ButtonPressed = true,
            FocusMode = FocusModeEnum.None,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Visible = false
        };
        _combatLogTab = new Button
        {
            Text = "战斗日志",
            ToggleMode = true,
            ButtonGroup = tabs,
            FocusMode = FocusModeEnum.None,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Visible = false
        };
        _loanTab = new Button
        {
            Text = "借钱",
            ToggleMode = true,
            ButtonGroup = tabs,
            FocusMode = FocusModeEnum.None,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Visible = false
        };
        _teamTab = new Button
        {
            ToggleMode = true,
            ButtonGroup = tabs,
            FocusMode = FocusModeEnum.None,
            Visible = false
        };
        _proxyTab = new Button
        {
            Text = "代操",
            ToggleMode = true,
            ButtonGroup = tabs,
            FocusMode = FocusModeEnum.None,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Visible = false
        };
        _chatTab.Pressed += () => SelectTab(0);
        _combatLogTab.Pressed += () => SelectTab(1);
        _loanTab.Pressed += () => SelectTab(2);
        _proxyTab.Pressed += () => SelectTab(3);
        _teamTab.Pressed += () => SelectTab(4);

        _transcript = new RichTextLabel
        {
            Name = LanConnectConstants.ChatTranscriptName,
            Text = "暂无聊天消息。",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            FitContent = false,
            Threaded = true,
            ScrollFollowing = true,
            SelectionEnabled = true,
            FocusMode = FocusModeEnum.None,
            BbcodeEnabled = false,
            CustomMinimumSize = new Vector2(0f, 136f)
        };

        _combatLog = new RichTextLabel
        {
            Name = "LanCombatLogTranscript",
            Text = "暂无战斗日志。\n这里记录本局游戏可观测到的战斗事件。",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            FitContent = false,
            Threaded = true,
            ScrollFollowing = true,
            SelectionEnabled = true,
            FocusMode = FocusModeEnum.None,
            BbcodeEnabled = false,
            Visible = false,
            CustomMinimumSize = new Vector2(0f, 136f)
        };

        HBoxContainer inputRow = new()
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        inputRow.AddThemeConstantOverride("separation", 6);

        _chatPage = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        _chatPage.AddThemeConstantOverride("separation", 6);

        _content = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        _content.AddThemeConstantOverride("separation", 6);

        _input = new NMegaLineEdit
        {
            Name = LanConnectConstants.ChatInputName,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MaxLength = LanConnectConstants.MaxChatMessageLength,
            PlaceholderText = "输入消息后按回车发送（↑↓ 历史 · Esc 失焦）"
        };

        Button sendButton = new()
        {
            Name = LanConnectConstants.ChatSendButtonName,
            Text = "发送",
            FocusMode = FocusModeEnum.None,
            CustomMinimumSize = new Vector2(88f, 0f)
        };

        _toggleButton = new Button
        {
            Text = "展开",
            FocusMode = FocusModeEnum.None,
            CustomMinimumSize = new Vector2(72f, 0f)
        };

        _input.Connect(LineEdit.SignalName.TextSubmitted, Callable.From<string>(_ => SubmitMessage()));
        _input.Connect(Control.SignalName.GuiInput, Callable.From<InputEvent>(OnInputGuiInput));
        sendButton.Connect(Button.SignalName.Pressed, Callable.From(SubmitMessage));
        _toggleButton.Connect(Button.SignalName.Pressed, Callable.From(ToggleCollapsed));

        titleBar.AddChild(_titleLabel);
        titleBar.AddChild(_toggleButton);
        _tabBar.AddChild(_chatTab);
        _tabBar.AddChild(_combatLogTab);
        _tabBar.AddChild(_teamTab);
        _tabBar.AddChild(_loanTab);
        _tabBar.AddChild(_proxyTab);
        inputRow.AddChild(_input);
        var ping = new Button { Name = "TeamPing", Text = "Ping", FocusMode = FocusModeEnum.None,
            TooltipText = "发送队伍提示 · 按 F7 可标记鼠标位置 · 在四海联机设置编辑短语" };
        ping.Pressed += () => TeamPingUi.Open(this, null);
        inputRow.AddChild(ping);
        inputRow.AddChild(sendButton);
        _chatPage.AddChild(_transcript);
        _chatPage.AddChild(inputRow);
        _loanPage = BuildLoanPage();
        _proxyPage = BuildProxyPage();
        _teamPage = new TeamInspectPage { Visible = false };
        _content.AddChild(_chatPage);
        _content.AddChild(_combatLog);
        _content.AddChild(_loanPage);
        _content.AddChild(_proxyPage);
        _content.AddChild(_teamPage);
        root.AddChild(titleBar);
        root.AddChild(_tabBar);
        root.AddChild(_content);
        EasyTierOverlayFont.Apply(root);
        ApplyOptionPopupFont(_loanTargetPicker);
        ApplyOptionPopupFont(_proxyPeerPicker);
        ApplyOptionPopupFont(_proxyTargetPicker);
        AddChild(root);
        _transcriptTimer = new Godot.Timer { WaitTime = TranscriptRefreshSeconds };
        _transcriptTimer.Timeout += RefreshVisibleTranscript;
        AddChild(_transcriptTimer);
    }

    private static void ApplyOptionPopupFont(OptionButton? optionButton)
    {
        if (optionButton?.GetPopup() is not { } popup) return;
        popup.AddThemeFontOverride("font", EasyTierOverlayFont.Regular);
        popup.AddThemeFontOverride("font_separator", EasyTierOverlayFont.Regular);
    }

    private static void ClearChildren(Node container)
    {
        foreach (Node child in container.GetChildren())
        {
            container.RemoveChild(child);
            child.QueueFree();
        }
    }

    private void OnInputGuiInput(InputEvent inputEvent)
    {
        if (inputEvent is not InputEventKey { Pressed: true } keyEvent || _input == null)
            return;

        if (keyEvent.Keycode == Key.Escape && !keyEvent.Echo)
        {
            _input.ReleaseFocus();
            _input.AcceptEvent();
            return;
        }

        if (keyEvent.Keycode == Key.Up)
        {
            if (_inputHistory.TryMoveUp(_input.Text, out string prevText))
            {
                _input.Text = prevText;
                _input.CaretColumn = _input.Text.Length;
            }
            _input.AcceptEvent();
            return;
        }

        if (keyEvent.Keycode == Key.Down)
        {
            if (_inputHistory.TryMoveDown(_input.Text, out string nextText))
            {
                _input.Text = nextText;
                _input.CaretColumn = _input.Text.Length;
            }
            _input.AcceptEvent();
        }
    }

    private void RecordInputHistory(string message) => _inputHistory.Record(message);

    private void SubmitMessage()
    {
        if (_input == null)
        {
            return;
        }

        string sentText = _input.Text;
        if (!LanChatSync.TrySendLocalMessage(sentText, out string error))
        {
            if (!string.IsNullOrWhiteSpace(error))
            {
                LanConnectPopupUtil.ShowInfo(error);
            }

            return;
        }

        RecordInputHistory(sentText);
        _input.Text = string.Empty;
        _input.ReleaseFocus();
        RefreshTranscript();
    }

    private void OnTitleBarGuiInput(InputEvent inputEvent)
    {
        if (inputEvent is InputEventMouseButton { ButtonIndex: MouseButton.Left } mouseButton)
        {
            if (_isTouchDragging)
            {
                AcceptEvent();
                return;
            }
            if (mouseButton.Pressed)
            {
                _isDragging = true;
                _isTouchDragging = false;
                SetProcess(true);
                _dragPointerOffset = GetLocalMousePosition();
                AcceptEvent();
            }
            else if (_isDragging)
            {
                FinishDrag();
                AcceptEvent();
            }
            return;
        }

        if (inputEvent is InputEventScreenTouch { Index: 0 } touch)
        {
            if (touch.Pressed)
            {
                _isDragging = true;
                _isTouchDragging = true;
                SetProcess(false);
                Vector2 localInPanel = _titleBar != null
                    ? GetGlobalTransformWithCanvas().AffineInverse() * (_titleBar.GetGlobalTransformWithCanvas() * touch.Position)
                    : touch.Position;
                _dragPointerOffset = localInPanel;
                AcceptEvent();
            }
            else if (_isDragging)
            {
                FinishDrag();
                AcceptEvent();
            }
            return;
        }

        if (inputEvent is InputEventScreenDrag { Index: 0 } drag && _isDragging)
        {
            Vector2 pointerInViewport = _titleBar != null
                ? _titleBar.GetGlobalTransformWithCanvas() * drag.Position
                : Position + drag.Position;
            Vector2 parentOrigin = GetParent() is CanvasItem parentCanvas
                ? parentCanvas.GetGlobalTransformWithCanvas().AffineInverse() * pointerInViewport
                : pointerInViewport;
            Position = ConstrainPosition(parentOrigin - _dragPointerOffset, GetViewportRect().Size);
            AcceptEvent();
        }
    }

    private void FinishDrag()
    {
        _isDragging = false;
        _isTouchDragging = false;
        SetProcess(false);
        _savedPosition = Position;
        LanConnectConfig.SetChatPanelPosition(Position);
    }

    private void ToggleCollapsed() => ApplyCollapsedState(!_collapsed);

    private void ApplyCollapsedState(bool collapsed)
    {
        _collapsed = collapsed;
        if (_content != null)
            _content.Visible = !collapsed;
        if (collapsed)
        {
            _input?.ReleaseFocus();
            _loanAmountInput?.ReleaseFocus();
        }
        if (_toggleButton != null)
            _toggleButton.Text = collapsed ? "展开" : "收起";

        UpdateTabVisibility();
        CustomMinimumSize = CurrentPanelSize();
        Size = CustomMinimumSize;
        ApplyLayout();
        UpdateTranscriptActivity();
        if (!collapsed)
            RefreshVisibleTranscript();
        else
            UpdateUnreadTitle();
    }

    private void UpdateTranscriptActivity()
    {
        bool visible = IsVisibleInTree();
        if (!visible && _isDragging)
            FinishDrag();
        SetTranscriptActivity(!_collapsed && visible);
        if (_transcriptTimer == null)
            return;
        if (visible && _transcriptTimer.IsStopped())
            _transcriptTimer.Start();
        else if (!visible && !_transcriptTimer.IsStopped())
            _transcriptTimer.Stop();
    }

    private void SetTranscriptActivity(bool active)
    {
        if (_transcriptCountedVisible == active)
            return;

        _transcriptCountedVisible = active;
        if (active)
            _visibleTranscriptCount++;
        else
            _visibleTranscriptCount--;
    }

    private void ApplyLayout()
    {
        if (!IsInstanceValid(this) || !IsInsideTree() || IsQueuedForDeletion()) return;
        Vector2 viewportSize = GetViewportRect().Size;
        // Align right with the F9 network button and grow downward when opened.
        // An explicitly dragged position remains the user's choice.
        Vector2 requested = _savedPosition ?? new Vector2(
            viewportSize.X - Size.X - PanelMargin, EasyTierNetworkHud.DefaultDockTop(viewportSize.Y) + GapFromNetworkDock);
        Vector2 placed = ConstrainPosition(requested, viewportSize);
        if (_savedPosition is null && EasyTierNetworkHud.ChatObstacle(GetViewport()) is Rect2 global)
        {
            // Convert the overlay's viewport rectangle to this parent’s
            // coordinates. Dragging the HUD publishes only on release.
            var canvasToParent = GetTransform() * GetGlobalTransformWithCanvas().AffineInverse();
            var obstacle = new Rect2(canvasToParent * global.Position, canvasToParent * global.End - canvasToParent * global.Position).Abs();
            if (new Rect2(placed, Size).Intersects(obstacle))
            {
                const float gap = 8f;
                Vector2[] candidates =
                [
                    new(placed.X, obstacle.End.Y + gap),
                    new(obstacle.Position.X - Size.X - gap, placed.Y),
                    new(obstacle.End.X + gap, placed.Y)
                ];
                foreach (Vector2 candidate in candidates)
                {
                    Vector2 adjusted = ConstrainPosition(candidate, viewportSize);
                    if (new Rect2(adjusted, Size).Intersects(obstacle)) continue;
                    placed = adjusted;
                    break;
                }
            }
        }
        Position = placed;
    }

    private Vector2 ConstrainPosition(Vector2 requested, Vector2 viewport)
    {
        float maxX = Mathf.Max(PanelMargin, viewport.X - Size.X - PanelMargin);
        float x = Mathf.Clamp(requested.X, PanelMargin, maxX);
        float maxY = viewport.Y - Size.Y - PanelMargin;
        // Don't change a player's saved position. Constrain it only while
        // the panel is near the right-hand combat controls in the run.
        if (_combatLogEnabled && x + Size.X > viewport.X - RunActionColumnWidth)
        {
            float aboveActions = viewport.Y - Size.Y - RunActionColumnHeight;
            float leftOfActions = viewport.X - RunActionColumnWidth - Size.X;
            if (aboveActions < PanelMargin && leftOfActions >= PanelMargin)
                x = Mathf.Min(x, leftOfActions);
            else
                maxY = aboveActions;
        }
        return new Vector2(x, Mathf.Clamp(requested.Y, PanelMargin, Mathf.Max(PanelMargin, maxY)));
    }

    private void SelectTab(int tabIndex)
    {
        if (_chatPage == null || _combatLog == null || _loanPage == null || _proxyPage == null || _teamPage == null)
            return;

        if (tabIndex != 0)
            _input?.ReleaseFocus();
        if (tabIndex != 2)
            _loanAmountInput?.ReleaseFocus();

        _chatPage.Visible = tabIndex == 0;
        _combatLog.Visible = tabIndex == 1;
        _loanPage.Visible = tabIndex == 2;
        _proxyPage.Visible = tabIndex == 3;
        _teamPage.Visible = tabIndex == 4;
        if (_chatTab != null && tabIndex == 0) _chatTab.ButtonPressed = true;
        if (_combatLogTab != null && tabIndex == 1) _combatLogTab.ButtonPressed = true;
        if (_loanTab != null && tabIndex == 2) _loanTab.ButtonPressed = true;
        if (_proxyTab != null && tabIndex == 3) _proxyTab.ButtonPressed = true;
        if (_teamTab != null && tabIndex == 4) _teamTab.ButtonPressed = true;
        if (!_collapsed)
        {
            CustomMinimumSize = CurrentPanelSize();
            Size = CustomMinimumSize;
            ApplyLayout();
        }
        RefreshVisibleTranscript();
    }

    private VBoxContainer BuildProxyPage()
    {
        VBoxContainer page = new()
        {
            Name = "LanProxyPage",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            Visible = false
        };
        page.AddThemeConstantOverride("separation", 4);

        HBoxContainer peerRow = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        peerRow.AddThemeConstantOverride("separation", 6);
        _proxyPeerPicker = new OptionButton
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            FocusMode = FocusModeEnum.None
        };
        _proxyPeerPicker.ItemSelected += _ => RefreshProxyPage(force: true);
        _proxyTakeoverButton = new Button
        {
            Text = "开始代管",
            FocusMode = FocusModeEnum.None,
            CustomMinimumSize = new Vector2(82f, 0f)
        };
        _proxyTakeoverButton.Pressed += OnToggleProxyTakeover;
        peerRow.AddChild(_proxyPeerPicker);
        peerRow.AddChild(_proxyTakeoverButton);
        page.AddChild(peerRow);

        _proxyStatusLabel = new Label
        {
            Text = "请选择要代操的队友。",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        _proxyStatusLabel.AddThemeFontSizeOverride("font_size", 12);
        page.AddChild(_proxyStatusLabel);

        _proxyTargetPicker = new OptionButton
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            FocusMode = FocusModeEnum.None,
            Visible = false
        };
        page.AddChild(_proxyTargetPicker);

        ScrollContainer dynamicScroll = new()
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 88f)
        };
        _proxyDynamicBox = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _proxyDynamicBox.AddThemeConstantOverride("separation", 4);
        dynamicScroll.AddChild(_proxyDynamicBox);
        page.AddChild(dynamicScroll);

        _proxyNoticesLabel = new RichTextLabel
        {
            Text = "暂无代操记录。",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            FitContent = false,
            ScrollFollowing = true,
            SelectionEnabled = true,
            FocusMode = FocusModeEnum.None,
            BbcodeEnabled = false,
            CustomMinimumSize = new Vector2(0f, 38f)
        };
        page.AddChild(_proxyNoticesLabel);
        return page;
    }

    private ulong SelectedProxyPeerId()
    {
        if (_proxyPeerPicker == null) return 0;
        int idx = _proxyPeerPicker.Selected;
        return idx >= 0 && idx < _proxyPeerIds.Count ? _proxyPeerIds[idx] : 0;
    }

    private MegaCrit.Sts2.Core.Entities.Creatures.Creature? SelectedProxyTarget()
    {
        if (_proxyTargetPicker == null || !_proxyTargetPicker.Visible) return null;
        int idx = _proxyTargetPicker.Selected;
        return idx >= 0 && idx < _proxyTargets.Count ? _proxyTargets[idx].Creature : null;
    }

    private void OnToggleProxyTakeover()
    {
        ulong targetId = SelectedProxyPeerId();
        if (targetId == 0) return;
        bool next = !LanProxySync.IsPlayerTakenOver(targetId);
        if (!LanProxySync.TrySetTakeover(targetId, next, out string err) && !string.IsNullOrWhiteSpace(err))
            LanConnectPopupUtil.ShowInfo(err);
        RefreshProxyPage(force: true);
    }

    private void RefreshProxyPage(bool force = false)
    {
        if (_proxyPage == null || _proxyPeerPicker == null || _proxyTakeoverButton == null ||
            _proxyStatusLabel == null || _proxyTargetPicker == null || _proxyDynamicBox == null ||
            _proxyNoticesLabel == null)
            return;

        IReadOnlyList<LanProxyPeerInfo> peers = LanProxySync.GetTeammates();
        bool peerPopupOpen = _proxyPeerPicker.GetPopup()?.Visible == true;
        if (!peerPopupOpen && !ProxyPeersEqual(_renderedProxyPeers, peers))
        {
            ulong prevId = SelectedProxyPeerId();
            _proxyPeerPicker.Clear();
            _proxyPeerIds.Clear();
            _renderedProxyPeers.Clear();
            int restoreIdx = 0;
            for (int i = 0; i < peers.Count; i++)
            {
                var p = peers[i];
                _proxyPeerIds.Add(p.NetId);
                _renderedProxyPeers.Add(p);
                string tag = p.IsTakenOver ? " [代管]" : p.HasPendingChoice ? " [待选]" : "";
                _proxyPeerPicker.AddItem($"{p.DisplayName}{tag}");
                if (p.NetId == prevId) restoreIdx = i;
            }
            if (_proxyPeerIds.Count > 0)
                _proxyPeerPicker.Select(restoreIdx);
        }

        ulong targetId = SelectedProxyPeerId();
        LanProxyPeerInfo selectedPeer = targetId == 0 ? default : peers.FirstOrDefault(p => p.NetId == targetId);
        if (targetId == 0 || selectedPeer is not { NetId: > 0 } peer)
        {
            _proxyArmedDiscardPeerId = 0;
            _proxyArmedDiscardSlot = -1;
            _proxyArmedDiscardUntilMs = 0;
            _proxyTakeoverButton.Disabled = true;
            _proxyTargetPicker.Visible = false;
            _proxyStatusLabel.Text = "当前没有可代操的队友。";
            if (_lastProxySignature != "empty")
            {
                _lastProxySignature = "empty";
                ClearChildren(_proxyDynamicBox);
            }
            return;
        }

        _proxyTakeoverButton.Disabled = false;
        _proxyTakeoverButton.Text = peer.IsTakenOver ? "结束代管" : "开始代管";

        bool inCombatTurn = LanProxySync.IsInCombatPlayerTurn(targetId, out _);
        string turnState = !inCombatTurn ? "非战斗" : !peer.IsAlive ? "阵亡" : peer.HasEndedTurn ? "已结束回合" : "操作中";
        string status = $"{peer.DisplayName} · HP {peer.Hp}/{peer.MaxHp}" +
            (inCombatTurn ? $" · 格挡 {peer.Block} · 能量 {peer.Energy}/{peer.MaxEnergy}" : "") +
            $" · {turnState}";
        if (_proxyStatusLabel.Text != status)
            _proxyStatusLabel.Text = status;

        IReadOnlyList<LanProxyTargetInfo> targets = inCombatTurn
            ? LanProxySync.GetCombatTargets(targetId)
            : Array.Empty<LanProxyTargetInfo>();
        bool targetPopupOpen = _proxyTargetPicker.GetPopup()?.Visible == true;
        if (inCombatTurn && targets.Count > 0)
        {
            _proxyTargetPicker.Visible = true;
            if (!targetPopupOpen && !ProxyTargetsEqual(_proxyTargets, targets))
            {
                var prevCreature = SelectedProxyTarget();
                _proxyTargetPicker.Clear();
                _proxyTargets.Clear();
                int restoreTarget = 0;
                for (int i = 0; i < targets.Count; i++)
                {
                    _proxyTargets.Add(targets[i]);
                    _proxyTargetPicker.AddItem(targets[i].Label);
                    if (ReferenceEquals(targets[i].Creature, prevCreature)) restoreTarget = i;
                }
                _proxyTargetPicker.Select(restoreTarget);
            }
        }
        else
        {
            _proxyTargetPicker.Visible = false;
            _proxyTargets.Clear();
        }

        var cards = inCombatTurn ? LanProxySync.GetHandCards(targetId) : Array.Empty<LanProxyCardInfo>();
        var potions = LanProxySync.GetPotions(targetId);
        var pendingChoice = LanProxySync.GetPendingChoice(targetId);
        if (pendingChoice == null || pendingChoice.ChoiceId != _proxyChoiceTrackingId)
        {
            _proxyChoiceTrackingId = pendingChoice?.ChoiceId ?? 0;
            _proxySelectedChoiceIndices.Clear();
        }
        else
        {
            int maxAllowed = LanProxyBook.EffectiveMaxSelect(pendingChoice.MinSelect, pendingChoice.MaxSelect);
            _proxySelectedChoiceIndices.RemoveWhere(idx => idx < 0 || idx >= pendingChoice.Candidates.Count);
            if (_proxySelectedChoiceIndices.Count > maxAllowed)
            {
                var kept = _proxySelectedChoiceIndices.Order().Take(maxAllowed).ToList();
                _proxySelectedChoiceIndices.Clear();
                foreach (int idx in kept) _proxySelectedChoiceIndices.Add(idx);
            }
        }
        long nowMs = System.Environment.TickCount64;
        if (_proxyArmedDiscardPeerId != targetId || nowMs >= _proxyArmedDiscardUntilMs)
        {
            _proxyArmedDiscardPeerId = 0;
            _proxyArmedDiscardSlot = -1;
            _proxyArmedDiscardUntilMs = 0;
        }
        int armedDiscardSlot = _proxyArmedDiscardPeerId == targetId && nowMs < _proxyArmedDiscardUntilMs
            ? _proxyArmedDiscardSlot : -1;

        bool canFollowMap = LanProxySync.CanFollowHostMapVote(targetId, out string mapLabel);
        bool canNextAct = LanProxySync.CanVoteNextAct(targetId);
        var relicOpts = LanProxySync.GetTreasureRelicOptions(targetId);
        var restOpts = LanProxySync.GetRestSiteOptions(targetId);
        var eventOpts = LanProxySync.GetEventOptions(targetId, out bool isSharedEvent);

        var notices = LanProxySync.SnapshotNotices();
        string noticesText = notices.Count == 0 ? "暂无代操记录。" : string.Join('\n', notices);
        if (_proxyNoticesLabel.Text != noticesText)
            _proxyNoticesLabel.Text = noticesText;

        string sig = $"{targetId}|{LanProxySync.Version}|{inCombatTurn}|{peer.HasEndedTurn}|{peer.IsAlive}|{canFollowMap}|{mapLabel}|{canNextAct}|AD:{armedDiscardSlot}|" +
            $"C:{string.Join(',', cards.Select(c => $"{c.HandIndex}:{c.Title}:{c.CostText}:{c.Playable}"))}|" +
            $"P:{string.Join(',', potions.Select(p => $"{p.SlotIndex}:{p.Title}:{p.UsableNow}"))}|" +
            $"CH:{pendingChoice?.ChoiceId}:{pendingChoice?.Candidates.Count}:{string.Join(',', _proxySelectedChoiceIndices.Order())}|" +
            $"R:{string.Join(',', relicOpts.Select(r => r.Title))}|" +
            $"RS:{string.Join(',', restOpts.Select(r => $"{r.Title}:{r.Enabled}"))}|" +
            $"EV:{isSharedEvent}:{string.Join(',', eventOpts.Select(e => $"{e.Title}:{e.Enabled}"))}";
        if (!force && sig == _lastProxySignature)
            return;
        _lastProxySignature = sig;

        ClearChildren(_proxyDynamicBox);

        // 1. Quick unblock actions row (End Turn / Undo End Turn / Map Vote).
        HFlowContainer quickBar = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        quickBar.AddThemeConstantOverride("h_separation", 4);
        quickBar.AddThemeConstantOverride("v_separation", 4);
        if (inCombatTurn && peer.IsAlive)
        {
            Button endTurnBtn = new()
            {
                Text = peer.HasEndedTurn ? "取消结束回合" : "代结束回合",
                FocusMode = FocusModeEnum.None
            };
            bool undo = peer.HasEndedTurn;
            endTurnBtn.Pressed += () =>
            {
                bool ok = undo
                    ? LanProxySync.TryProxyUndoEndTurn(targetId, out string err)
                    : LanProxySync.TryProxyEndTurn(targetId, out err);
                if (!ok && !string.IsNullOrWhiteSpace(err)) LanConnectPopupUtil.ShowInfo(err);
                RefreshProxyPage(force: true);
            };
            quickBar.AddChild(endTurnBtn);
        }
        if (canFollowMap)
        {
            Button mapBtn = new() { Text = mapLabel, FocusMode = FocusModeEnum.None };
            mapBtn.Pressed += () =>
            {
                if (!LanProxySync.TryProxyMapVoteFollowHost(targetId, out string err) && !string.IsNullOrWhiteSpace(err))
                    LanConnectPopupUtil.ShowInfo(err);
                RefreshProxyPage(force: true);
            };
            quickBar.AddChild(mapBtn);
        }
        if (canNextAct)
        {
            Button nextActBtn = new() { Text = "代投进下一幕", FocusMode = FocusModeEnum.None };
            nextActBtn.Pressed += () =>
            {
                if (!LanProxySync.TryProxyNextActVote(targetId, out string err) && !string.IsNullOrWhiteSpace(err))
                    LanConnectPopupUtil.ShowInfo(err);
                RefreshProxyPage(force: true);
            };
            quickBar.AddChild(nextActBtn);
        }
        if (quickBar.GetChildCount() > 0)
            _proxyDynamicBox.AddChild(quickBar);

        // 2. Pending PlayerChoice section (Phase 2).
        if (pendingChoice != null)
        {
            int effectiveMax = LanProxyBook.EffectiveMaxSelect(pendingChoice.MinSelect, pendingChoice.MaxSelect);
            string rangeText = pendingChoice.MinSelect == effectiveMax
                ? $"选 {effectiveMax} 张"
                : $"选 {pendingChoice.MinSelect}~{effectiveMax} 张";
            Label choiceHeader = new()
            {
                Text = $"[挂起选牌] {pendingChoice.Prompt} ({rangeText})",
                AutowrapMode = TextServer.AutowrapMode.WordSmart
            };
            choiceHeader.AddThemeFontSizeOverride("font_size", 12);
            choiceHeader.AddThemeColorOverride("font_color", new Color("#f3cf68"));
            _proxyDynamicBox.AddChild(choiceHeader);

            HFlowContainer choiceRow = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            choiceRow.AddThemeConstantOverride("h_separation", 4);
            choiceRow.AddThemeConstantOverride("v_separation", 4);
            bool singleClick = pendingChoice.MinSelect == 1 && pendingChoice.MaxSelect == 1;
            bool atMax = !singleClick && !LanProxyBook.CanSelectAdditionalChoice(
                _proxySelectedChoiceIndices.Count, pendingChoice.MinSelect, pendingChoice.MaxSelect);
            for (int i = 0; i < pendingChoice.Candidates.Count; i++)
            {
                int cardIdx = i;
                var cand = pendingChoice.Candidates[i];
                bool isSelected = !singleClick && _proxySelectedChoiceIndices.Contains(cardIdx);
                Button btn = new()
                {
                    Text = cand.Title ?? cand.Id.Entry,
                    ToggleMode = !singleClick,
                    ButtonPressed = isSelected,
                    Disabled = !singleClick && !isSelected && atMax,
                    FocusMode = FocusModeEnum.None
                };
                btn.Pressed += () =>
                {
                    if (singleClick)
                    {
                        if (!LanProxySync.TryProxyResolveChoice(targetId, [cardIdx], out string err) && !string.IsNullOrWhiteSpace(err))
                            LanConnectPopupUtil.ShowInfo(err);
                    }
                    else
                    {
                        if (btn.ButtonPressed)
                        {
                            if (LanProxyBook.CanSelectAdditionalChoice(_proxySelectedChoiceIndices.Count, pendingChoice.MinSelect, pendingChoice.MaxSelect))
                                _proxySelectedChoiceIndices.Add(cardIdx);
                            else
                                btn.SetPressedNoSignal(false);
                        }
                        else
                        {
                            _proxySelectedChoiceIndices.Remove(cardIdx);
                        }
                    }
                    RefreshProxyPage(force: true);
                };
                choiceRow.AddChild(btn);
            }
            _proxyDynamicBox.AddChild(choiceRow);

            if (!singleClick || pendingChoice.CanSkip)
            {
                HBoxContainer confirmRow = new();
                confirmRow.AddThemeConstantOverride("separation", 6);
                if (!singleClick)
                {
                    var orderedSelection = _proxySelectedChoiceIndices.Order().ToList();
                    bool canConfirm = LanProxyBook.ValidateChoiceSelection(
                        pendingChoice.Candidates.Count, pendingChoice.MinSelect, pendingChoice.MaxSelect,
                        pendingChoice.CanSkip, orderedSelection, out string invalidReason);
                    Button submit = new()
                    {
                        Text = $"确认选择 ({_proxySelectedChoiceIndices.Count}/{effectiveMax})",
                        Disabled = !canConfirm,
                        TooltipText = canConfirm ? "" : invalidReason,
                        FocusMode = FocusModeEnum.None
                    };
                    submit.Pressed += () =>
                    {
                        if (!LanProxySync.TryProxyResolveChoice(targetId, _proxySelectedChoiceIndices.Order().ToList(), out string err) && !string.IsNullOrWhiteSpace(err))
                            LanConnectPopupUtil.ShowInfo(err);
                        RefreshProxyPage(force: true);
                    };
                    confirmRow.AddChild(submit);
                }
                if (pendingChoice.CanSkip)
                {
                    Button skip = new() { Text = "跳过选牌", FocusMode = FocusModeEnum.None };
                    skip.Pressed += () =>
                    {
                        if (!LanProxySync.TryProxyResolveChoice(targetId, Array.Empty<int>(), out string err) && !string.IsNullOrWhiteSpace(err))
                            LanConnectPopupUtil.ShowInfo(err);
                        RefreshProxyPage(force: true);
                    };
                    confirmRow.AddChild(skip);
                }
                _proxyDynamicBox.AddChild(confirmRow);
            }
        }

        // 3. Treasure relic options.
        if (relicOpts.Count > 0)
        {
            Label hdr = new() { Text = "宝箱遗物（代选）：" };
            hdr.AddThemeFontSizeOverride("font_size", 12);
            _proxyDynamicBox.AddChild(hdr);
            HFlowContainer row = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            row.AddThemeConstantOverride("h_separation", 4);
            row.AddThemeConstantOverride("v_separation", 4);
            foreach (var opt in relicOpts)
            {
                int idx = opt.Index;
                Button b = new() { Text = opt.Title, FocusMode = FocusModeEnum.None };
                b.Pressed += () =>
                {
                    if (!LanProxySync.TryProxyPickRelic(targetId, idx, out string err) && !string.IsNullOrWhiteSpace(err))
                        LanConnectPopupUtil.ShowInfo(err);
                    RefreshProxyPage(force: true);
                };
                row.AddChild(b);
            }
            Button skipRelic = new() { Text = "跳过遗物", FocusMode = FocusModeEnum.None };
            skipRelic.Pressed += () =>
            {
                if (!LanProxySync.TryProxyPickRelic(targetId, null, out string err) && !string.IsNullOrWhiteSpace(err))
                    LanConnectPopupUtil.ShowInfo(err);
                RefreshProxyPage(force: true);
            };
            row.AddChild(skipRelic);
            _proxyDynamicBox.AddChild(row);
        }

        // 4. Rest site options (Phase 2).
        if (restOpts.Count > 0)
        {
            Label hdr = new() { Text = "篝火选项（代选）：" };
            hdr.AddThemeFontSizeOverride("font_size", 12);
            _proxyDynamicBox.AddChild(hdr);
            HFlowContainer row = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            row.AddThemeConstantOverride("h_separation", 4);
            row.AddThemeConstantOverride("v_separation", 4);
            foreach (var opt in restOpts)
            {
                int idx = opt.Index;
                Button b = new() { Text = opt.Title, Disabled = !opt.Enabled, FocusMode = FocusModeEnum.None };
                b.Pressed += () =>
                {
                    if (!LanProxySync.TryProxyRestSiteOption(targetId, idx, out string err) && !string.IsNullOrWhiteSpace(err))
                        LanConnectPopupUtil.ShowInfo(err);
                    RefreshProxyPage(force: true);
                };
                row.AddChild(b);
            }
            Button skipRest = new() { Text = "跳过篝火", FocusMode = FocusModeEnum.None };
            skipRest.Pressed += () =>
            {
                if (!LanProxySync.TryProxyRestSiteOption(targetId, null, out string err) && !string.IsNullOrWhiteSpace(err))
                    LanConnectPopupUtil.ShowInfo(err);
                RefreshProxyPage(force: true);
            };
            row.AddChild(skipRest);
            _proxyDynamicBox.AddChild(row);
        }

        // 5. Event options (Phase 2).
        if (eventOpts.Count > 0)
        {
            Label hdr = new() { Text = isSharedEvent ? "共享事件投票（代投）：" : "事件选项（代选）：" };
            hdr.AddThemeFontSizeOverride("font_size", 12);
            _proxyDynamicBox.AddChild(hdr);
            HFlowContainer row = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            row.AddThemeConstantOverride("h_separation", 4);
            row.AddThemeConstantOverride("v_separation", 4);
            foreach (var opt in eventOpts)
            {
                int idx = opt.Index;
                Button b = new() { Text = opt.Title, Disabled = !opt.Enabled, FocusMode = FocusModeEnum.None };
                b.Pressed += () =>
                {
                    if (!LanProxySync.TryProxyEventOption(targetId, idx, out string err) && !string.IsNullOrWhiteSpace(err))
                        LanConnectPopupUtil.ShowInfo(err);
                    RefreshProxyPage(force: true);
                };
                row.AddChild(b);
            }
            _proxyDynamicBox.AddChild(row);
        }

        // 6. Combat hand cards.
        if (cards.Count > 0)
        {
            Label hdr = new() { Text = $"手牌 ({cards.Count})：" };
            hdr.AddThemeFontSizeOverride("font_size", 12);
            _proxyDynamicBox.AddChild(hdr);
            HFlowContainer cardFlow = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            cardFlow.AddThemeConstantOverride("h_separation", 4);
            cardFlow.AddThemeConstantOverride("v_separation", 4);
            foreach (var card in cards)
            {
                int handIndex = card.HandIndex;
                Button btn = new()
                {
                    Text = $"[{card.CostText}] {card.Title}",
                    Disabled = !card.Playable || peer.HasEndedTurn,
                    FocusMode = FocusModeEnum.None
                };
                btn.Pressed += () =>
                {
                    if (!LanProxySync.TryProxyPlayCard(targetId, handIndex, SelectedProxyTarget(), out string err) && !string.IsNullOrWhiteSpace(err))
                        LanConnectPopupUtil.ShowInfo(err);
                    RefreshProxyPage(force: true);
                };
                cardFlow.AddChild(btn);
            }
            _proxyDynamicBox.AddChild(cardFlow);
        }

        // 7. Potions.
        if (potions.Count > 0)
        {
            Label hdr = new() { Text = $"药水 ({potions.Count})：" };
            hdr.AddThemeFontSizeOverride("font_size", 12);
            _proxyDynamicBox.AddChild(hdr);
            HFlowContainer potFlow = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            potFlow.AddThemeConstantOverride("h_separation", 6);
            potFlow.AddThemeConstantOverride("v_separation", 4);
            foreach (var pot in potions)
            {
                int slotIdx = pot.SlotIndex;
                string potTitle = pot.Title;
                HBoxContainer pair = new();
                pair.AddThemeConstantOverride("separation", 2);
                Button useBtn = new()
                {
                    Text = $"用 {potTitle}",
                    TooltipText = pot.UsableNow ? $"代使用药水「{potTitle}」" : $"当前无法使用「{potTitle}」",
                    Disabled = !pot.UsableNow,
                    FocusMode = FocusModeEnum.None
                };
                useBtn.Pressed += () =>
                {
                    _proxyArmedDiscardPeerId = 0;
                    _proxyArmedDiscardSlot = -1;
                    _proxyArmedDiscardUntilMs = 0;
                    if (!LanProxySync.TryProxyUsePotion(targetId, slotIdx, SelectedProxyTarget(), out string err) && !string.IsNullOrWhiteSpace(err))
                        LanConnectPopupUtil.ShowInfo(err);
                    RefreshProxyPage(force: true);
                };
                bool armed = armedDiscardSlot == slotIdx;
                Button discardBtn = new()
                {
                    Text = armed ? "确认弃?" : "弃",
                    TooltipText = armed ? $"再次点击确认丢弃「{potTitle}」（不可撤销）" : $"丢弃药水「{potTitle}」（需点击两次确认）",
                    FocusMode = FocusModeEnum.None
                };
                if (armed)
                    discardBtn.AddThemeColorOverride("font_color", new Color("#ff908a"));
                discardBtn.Pressed += () =>
                {
                    long clickNow = System.Environment.TickCount64;
                    if (_proxyArmedDiscardPeerId != targetId || _proxyArmedDiscardSlot != slotIdx || clickNow >= _proxyArmedDiscardUntilMs)
                    {
                        _proxyArmedDiscardPeerId = targetId;
                        _proxyArmedDiscardSlot = slotIdx;
                        _proxyArmedDiscardUntilMs = clickNow + PotionDiscardConfirmMs;
                        RefreshProxyPage(force: true);
                        return;
                    }
                    _proxyArmedDiscardPeerId = 0;
                    _proxyArmedDiscardSlot = -1;
                    _proxyArmedDiscardUntilMs = 0;
                    if (!LanProxySync.TryProxyDiscardPotion(targetId, slotIdx, out string err) && !string.IsNullOrWhiteSpace(err))
                        LanConnectPopupUtil.ShowInfo(err);
                    RefreshProxyPage(force: true);
                };
                pair.AddChild(useBtn);
                pair.AddChild(discardBtn);
                potFlow.AddChild(pair);
            }
            _proxyDynamicBox.AddChild(potFlow);
        }

        EasyTierOverlayFont.Apply(_proxyDynamicBox);
    }

    private static bool ProxyPeersEqual(List<LanProxyPeerInfo> rendered, IReadOnlyList<LanProxyPeerInfo> current)
    {
        if (rendered.Count != current.Count) return false;
        for (int i = 0; i < rendered.Count; i++)
            if (rendered[i].NetId != current[i].NetId || rendered[i].DisplayName != current[i].DisplayName ||
                rendered[i].IsTakenOver != current[i].IsTakenOver || rendered[i].HasPendingChoice != current[i].HasPendingChoice)
                return false;
        return true;
    }

    private static bool ProxyTargetsEqual(List<LanProxyTargetInfo> rendered, IReadOnlyList<LanProxyTargetInfo> current)
    {
        if (rendered.Count != current.Count) return false;
        for (int i = 0; i < rendered.Count; i++)
            if (!ReferenceEquals(rendered[i].Creature, current[i].Creature) || rendered[i].Label != current[i].Label)
                return false;
        return true;
    }

    private VBoxContainer BuildLoanPage()
    {
        VBoxContainer page = new()
        {
            Name = "LanLoanPage",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            Visible = false
        };
        page.AddThemeConstantOverride("separation", 5);

        _loanStatusLabel = new Label
        {
            Text = "非战斗期间可向队友借钱。",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        _loanStatusLabel.AddThemeFontSizeOverride("font_size", 13);
        page.AddChild(_loanStatusLabel);

        HBoxContainer requestRow = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        requestRow.AddThemeConstantOverride("separation", 6);

        _loanTargetPicker = new OptionButton
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            FocusMode = FocusModeEnum.None
        };
        _loanAmountInput = new LineEdit
        {
            PlaceholderText = "金额",
            MaxLength = 5,
            CustomMinimumSize = new Vector2(74f, 0f)
        };
        _loanAmountInput.Connect(LineEdit.SignalName.TextSubmitted, Callable.From<string>(_ => SubmitLoanRequest()));
        _loanAmountInput.Connect(Control.SignalName.GuiInput, Callable.From<InputEvent>(OnLoanAmountGuiInput));
        _loanRequestButton = new Button
        {
            Text = "借钱",
            FocusMode = FocusModeEnum.None,
            CustomMinimumSize = new Vector2(64f, 0f)
        };
        _loanRequestButton.Pressed += SubmitLoanRequest;

        requestRow.AddChild(_loanTargetPicker);
        requestRow.AddChild(_loanAmountInput);
        requestRow.AddChild(_loanRequestButton);
        page.AddChild(requestRow);

        ScrollContainer pendingScroll = new()
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 54f)
        };
        _loanPendingBox = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _loanPendingBox.AddThemeConstantOverride("separation", 4);
        pendingScroll.AddChild(_loanPendingBox);
        page.AddChild(pendingScroll);

        _loanNoticesLabel = new RichTextLabel
        {
            Text = "暂无借贷记录。",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            FitContent = false,
            ScrollFollowing = true,
            SelectionEnabled = true,
            FocusMode = FocusModeEnum.None,
            BbcodeEnabled = false,
            CustomMinimumSize = new Vector2(0f, 52f)
        };
        page.AddChild(_loanNoticesLabel);
        return page;
    }

    private void SubmitLoanRequest()
    {
        if (_loanTargetPicker == null || _loanAmountInput == null)
            return;

        int selected = _loanTargetPicker.Selected;
        if (selected < 0 || selected >= _loanTargetIds.Count)
        {
            LanConnectPopupUtil.ShowInfo("当前没有可借款的队友。");
            return;
        }

        if (!int.TryParse(_loanAmountInput.Text.Trim(), out int amount) || amount <= 0)
        {
            LanConnectPopupUtil.ShowInfo("请输入有效的正整数借款金额。");
            return;
        }

        ulong lenderNetId = _loanTargetIds[selected];
        if (!LanLoanSync.TryRequestLoan(lenderNetId, amount, out string error))
        {
            if (!string.IsNullOrWhiteSpace(error))
                LanConnectPopupUtil.ShowInfo(error);
            return;
        }

        _loanAmountInput.Text = string.Empty;
        _loanAmountInput.ReleaseFocus();
        RefreshLoanPage(force: true);
    }

    private void RefreshLoanPage(bool force = false)
    {
        if (_loanPage == null || _loanStatusLabel == null || _loanTargetPicker == null ||
            _loanRequestButton == null || _loanPendingBox == null || _loanNoticesLabel == null)
            return;

        bool inCombat = LanLoanSync.IsCurrentlyInCombat;
        int version = LanLoanSync.Version;
        int profileVersion = LanPlayerProfileRegistry.Version;

        LanLoanPolicy policy = LanLoanSync.CurrentPolicy;
        string taxHint = policy.TaxCurseEnabled ? "附加 [税务] 诅咒（5% 向上取整至 10）" : "无 [税务] 诅咒";
        string statusText = inCombat
            ? $"战斗中暂不可借钱 · 当前 {LanLoanSync.GetLocalGold()} 金币"
            : $"非战斗可借钱 · {taxHint} · 你有 {LanLoanSync.GetLocalGold()} 金币";
        if (_loanStatusLabel.Text != statusText)
            _loanStatusLabel.Text = statusText;

        IReadOnlyList<LanLoanPeerInfo> teammates = LanLoanSync.GetTeammates();
        bool popupOpen = _loanTargetPicker.GetPopup()?.Visible == true;
        if (!popupOpen && !TeammatesEqual(_renderedLoanPeers, teammates))
        {
            ulong prevSelectedId = _loanTargetPicker.Selected >= 0 && _loanTargetPicker.Selected < _loanTargetIds.Count
                ? _loanTargetIds[_loanTargetPicker.Selected]
                : 0;
            _loanTargetPicker.Clear();
            _loanTargetIds.Clear();
            _renderedLoanPeers.Clear();
            int restoreIndex = 0;
            for (int i = 0; i < teammates.Count; i++)
            {
                LanLoanPeerInfo peer = teammates[i];
                _loanTargetIds.Add(peer.NetId);
                _renderedLoanPeers.Add(peer);
                _loanTargetPicker.AddItem($"{peer.DisplayName} ({peer.Gold} 金)");
                if (peer.NetId == prevSelectedId)
                    restoreIndex = i;
            }
            if (_loanTargetIds.Count > 0)
                _loanTargetPicker.Select(restoreIndex);
        }

        bool canSend = policy.Enabled && !inCombat && _loanTargetIds.Count > 0;
        _loanRequestButton.Disabled = !canSend;
        if (_loanAmountInput != null)
            _loanAmountInput.Editable = canSend;

        if (!force && version == _lastLoanVersion && inCombat == _lastLoanInCombat && profileVersion == _lastLoanProfileVersion)
            return;

        _lastLoanVersion = version;
        _lastLoanInCombat = inCombat;
        _lastLoanProfileVersion = profileVersion;

        ClearChildren(_loanPendingBox);

        ulong localId = LanLoanSync.LocalNetId;
        IReadOnlyList<LanLoanRequest> pending = LanLoanSync.GetPendingRequests();
        _respondedLoanRequestIds.RemoveWhere(id => pending.All(r => r.RequestId != id));
        int visibleRows = 0;
        foreach (LanLoanRequest req in pending)
        {
            if (req.LenderNetId == localId)
            {
                visibleRows++;
                HBoxContainer row = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
                row.AddThemeConstantOverride("separation", 4);
                string borrowerName = LanPlayerProfileRegistry.Resolve(req.BorrowerNetId);
                Label text = new()
                {
                    Text = $"{borrowerName} 请求借 {req.Amount} 金",
                    SizeFlagsHorizontal = SizeFlags.ExpandFill,
                    ClipText = true,
                    TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
                };
                ulong reqId = req.RequestId;
                bool responded = _respondedLoanRequestIds.Contains(reqId);
                Button accept = new()
                {
                    Text = "同意",
                    FocusMode = FocusModeEnum.None,
                    Disabled = inCombat || responded,
                    TooltipText = responded ? "已提交响应，等待房主处理" : ""
                };
                Button reject = new()
                {
                    Text = "拒绝",
                    FocusMode = FocusModeEnum.None,
                    Disabled = responded,
                    TooltipText = responded ? "已提交响应，等待房主处理" : ""
                };
                void Respond(bool accepted)
                {
                    _respondedLoanRequestIds.Add(reqId);
                    accept.Disabled = true;
                    reject.Disabled = true;
                    if (!LanLoanSync.TryRespondLoan(reqId, accept: accepted, out string err))
                    {
                        _respondedLoanRequestIds.Remove(reqId);
                        if (!string.IsNullOrWhiteSpace(err))
                            LanConnectPopupUtil.ShowInfo(err);
                        if (GodotObject.IsInstanceValid(accept))
                            accept.Disabled = LanLoanSync.IsCurrentlyInCombat;
                        if (GodotObject.IsInstanceValid(reject))
                            reject.Disabled = false;
                    }
                }
                accept.Pressed += () => Respond(true);
                reject.Pressed += () => Respond(false);
                row.AddChild(text);
                row.AddChild(accept);
                row.AddChild(reject);
                _loanPendingBox.AddChild(row);
            }
            else if (req.BorrowerNetId == localId)
            {
                visibleRows++;
                string lenderName = LanPlayerProfileRegistry.Resolve(req.LenderNetId);
                Label waiting = new()
                {
                    Text = $"等待 {lenderName} 同意你的 {req.Amount} 金币借款请求...",
                    ClipText = true,
                    TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
                };
                _loanPendingBox.AddChild(waiting);
            }
        }

        if (visibleRows == 0)
        {
            Label empty = new() { Text = "暂无待处理的借钱请求。" };
            empty.AddThemeFontSizeOverride("font_size", 12);
            _loanPendingBox.AddChild(empty);
        }

        EasyTierOverlayFont.Apply(_loanPendingBox);

        string[] notices = LanLoanSync.GetNoticesSnapshot();
        _loanNoticesLabel.Text = notices.Length == 0 ? "暂无借贷记录。" : string.Join('\n', notices);
    }

    private void OnLoanAmountGuiInput(InputEvent inputEvent)
    {
        if (inputEvent is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape } && _loanAmountInput != null)
        {
            _loanAmountInput.ReleaseFocus();
            _loanAmountInput.AcceptEvent();
        }
    }

    private static bool TeammatesEqual(List<LanLoanPeerInfo> rendered, IReadOnlyList<LanLoanPeerInfo> current)
    {
        if (rendered.Count != current.Count) return false;
        for (int i = 0; i < rendered.Count; i++)
        {
            if (rendered[i] != current[i]) return false;
        }
        return true;
    }

    private void RefreshCombatLog()
    {
        int version = LanCombatLog.Version;
        // Text mutations stop/join Godot's existing layout task. Leave a
        // busy worker alone and coalesce any newer events at the next tick.
        if (_combatLog == null || _lastCombatLogVersion == version || !_combatLog.IsFinished())
            return;

        var entries = LanCombatLog.VisibleSnapshot();
        UpdateBuffer(_combatLog, _renderedLog, entries,
            "暂无战斗日志。\n这里记录本局游戏可观测到的战斗事件。", static line => line);
        _renderedLog = entries;
        _lastCombatLogVersion = version;
    }

    private void RefreshTranscript()
    {
        int chatVersion = LanChatSync.Version;
        int profileVersion = LanPlayerProfileRegistry.Version;
        _seenChatVersion = chatVersion;
        UpdateUnreadTitle();
        if (_transcript == null || (chatVersion == _lastChatVersion && profileVersion == _lastProfileVersion) ||
            !_transcript.IsFinished())
            return;

        IReadOnlyList<LanChatEntry> entries = LanChatSync.GetEntriesSnapshot();
        Dictionary<ulong, string> names = new();
        foreach (LanChatEntry entry in entries)
        {
            if (!names.ContainsKey(entry.SenderNetId))
                names.Add(entry.SenderNetId, LanPlayerProfileRegistry.Resolve(entry.SenderNetId));
        }

        bool nameChanged = _renderedNames.Any(pair =>
            names.TryGetValue(pair.Key, out string? currentName) && currentName != pair.Value);
        UpdateBuffer(_transcript, nameChanged ? null : _renderedChat, entries,
            "暂无聊天消息。", entry => $"{names[entry.SenderNetId]}: {entry.Text}");
        _renderedChat = entries;
        _renderedNames = names;
        _lastChatVersion = chatVersion;
        // Resolving a newly seen sender can advance the registry version itself.
        _lastProfileVersion = LanPlayerProfileRegistry.Version;
    }

    private static void UpdateBuffer<T>(RichTextLabel label, IReadOnlyList<T>? oldEntries,
        IReadOnlyList<T> entries, string placeholder, Func<T, string> format) where T : class
    {
        if (entries.Count == 0)
        {
            if (oldEntries == null || oldEntries.Count != 0)
                label.Text = placeholder;
            return;
        }

        int kept = oldEntries == null ? 0 : LanChatTranscriptWindow.SuffixInNewWindow(oldEntries, entries);
        int evicted = (oldEntries?.Count ?? 0) - kept;
        if (kept == 0 || evicted > MaxIndividualEvictions)
        {
            // Keep the entire retained history without repeatedly shifting
            // hundreds of native paragraphs under a large event burst.
            label.Clear();
            kept = 0;
        }
        else
        {
            for (int i = 0; i < evicted; ++i)
                label.RemoveParagraph(0, noInvalidate: i < evicted - 1 || kept < entries.Count);
        }

        if (kept == entries.Count)
            return;

        // Append plain text, not BBCode: chat can contain brackets. Each
        // snapshot entry is a paragraph so the oldest can be removed in place.
        string appended = string.Join('\n', entries.Skip(kept).Select(entry => format(entry)
            .Replace('\r', ' ').Replace('\n', ' ').Replace('\u2028', ' ').Replace('\u2029', ' ')));
        label.AddText(kept > 0 ? "\n" + appended : appended);
    }
}
