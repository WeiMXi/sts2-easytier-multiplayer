using Godot;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;

namespace Sts2LanConnect.Scripts;

internal sealed partial class LanChatPanel : PanelContainer
{
    private static readonly Vector2 ExpandedPanelSize = new(380f, 256f);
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

    private static int _visibleTranscriptCount;
    internal static bool IsAnyTranscriptVisible => _visibleTranscriptCount > 0;

    private RichTextLabel? _transcript;
    private RichTextLabel? _combatLog;
    private Control? _chatPage;
    private VBoxContainer? _loanPage;
    private Label? _loanStatusLabel;
    private OptionButton? _loanTargetPicker;
    private LineEdit? _loanAmountInput;
    private Button? _loanRequestButton;
    private VBoxContainer? _loanPendingBox;
    private RichTextLabel? _loanNoticesLabel;
    private Label? _titleLabel;
    private Button? _chatTab;
    private Button? _combatLogTab;
    private Button? _loanTab;
    private int _lastCombatLogVersion = -1;
    private int _lastLoanVersion = -1;
    private int _lastLoanProfileVersion = -1;
    private int _lastLoanIncomingCount = -1;
    private bool _lastLoanInCombat;
    private bool _lastLoanFeatureEnabled;
    private readonly List<ulong> _loanTargetIds = new();
    private readonly List<LanLoanPeerInfo> _renderedLoanPeers = new();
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
            ApplyLayout();
    }

    private void UpdateTabVisibility()
    {
        bool showTabs = _combatLogEnabled && !_collapsed;
        bool showLoan = showTabs && LanLoanSync.IsFeatureEnabled;
        if (_chatTab != null)
            _chatTab.Visible = showTabs;
        if (_combatLogTab != null)
            _combatLogTab.Visible = showTabs;
        if (_loanTab != null)
            _loanTab.Visible = showLoan;
        if (!showLoan && _loanPage?.Visible == true)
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
    private Vector2 _dragPointerOffset;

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

        if (Input.IsMouseButtonPressed(MouseButton.Left))
            Position = ConstrainPosition(GetLocalMousePosition() + Position - _dragPointerOffset, GetViewportRect().Size);
        else
            FinishDrag();
    }

    private void RefreshVisibleTranscript()
    {
        if (!IsVisibleInTree())
            return;

        bool loanEnabled = LanLoanSync.IsFeatureEnabled;
        if (loanEnabled != _lastLoanFeatureEnabled)
        {
            _lastLoanFeatureEnabled = loanEnabled;
            UpdateTabVisibility();
        }

        if (_collapsed)
        {
            UpdateUnreadTitle();
            return;
        }

        if (_loanPage?.IsVisibleInTree() == true)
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
        if (_loanTab != null)
        {
            string tabText = loanIncoming > 0 ? $"借钱 ({loanIncoming})" : "借钱";
            if (_loanTab.Text != tabText)
                _loanTab.Text = tabText;
        }

        if (chatVersion == _lastUnreadVersion && _seenChatVersion == _lastUnreadSeenVersion &&
            loanIncoming == _lastLoanIncomingCount)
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
        string text = unread > 0 ? $"队内聊天 ({Math.Min(unread, 99)}{(unread > 99 ? "+" : "")})" : "队内聊天";
        if (loanIncoming > 0)
            text += $" · 借钱({loanIncoming})";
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

        HBoxContainer titleBar = new()
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseDefaultCursorShape = CursorShape.Move
        };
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

        ButtonGroup tabs = new();
        _chatTab = new Button
        {
            Text = "聊天",
            ToggleMode = true,
            ButtonGroup = tabs,
            ButtonPressed = true,
            FocusMode = FocusModeEnum.None,
            Visible = false
        };
        _combatLogTab = new Button
        {
            Text = "战斗日志",
            ToggleMode = true,
            ButtonGroup = tabs,
            FocusMode = FocusModeEnum.None,
            Visible = false
        };
        _loanTab = new Button
        {
            Text = "借钱",
            ToggleMode = true,
            ButtonGroup = tabs,
            FocusMode = FocusModeEnum.None,
            Visible = false
        };
        _chatTab.Pressed += () => SelectTab(0);
        _combatLogTab.Pressed += () => SelectTab(1);
        _loanTab.Pressed += () => SelectTab(2);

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
            PlaceholderText = "输入消息后按回车发送（Esc 失焦）"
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
        titleBar.AddChild(_chatTab);
        titleBar.AddChild(_combatLogTab);
        titleBar.AddChild(_loanTab);
        titleBar.AddChild(_toggleButton);
        inputRow.AddChild(_input);
        inputRow.AddChild(sendButton);
        _chatPage.AddChild(_transcript);
        _chatPage.AddChild(inputRow);
        _loanPage = BuildLoanPage();
        _content.AddChild(_chatPage);
        _content.AddChild(_combatLog);
        _content.AddChild(_loanPage);
        root.AddChild(titleBar);
        root.AddChild(_content);
        EasyTierOverlayFont.Apply(root);
        AddChild(root);
        _transcriptTimer = new Godot.Timer { WaitTime = TranscriptRefreshSeconds };
        _transcriptTimer.Timeout += RefreshVisibleTranscript;
        AddChild(_transcriptTimer);
    }

    private void OnInputGuiInput(InputEvent inputEvent)
    {
        if (inputEvent is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape } && _input != null)
        {
            _input.ReleaseFocus();
            _input.AcceptEvent();
        }
    }

    private void SubmitMessage()
    {
        if (_input == null)
        {
            return;
        }

        if (!LanChatSync.TrySendLocalMessage(_input.Text, out string error))
        {
            if (!string.IsNullOrWhiteSpace(error))
            {
                LanConnectPopupUtil.ShowInfo(error);
            }

            return;
        }

        _input.Text = string.Empty;
        _input.ReleaseFocus();
        RefreshTranscript();
    }

    private void OnTitleBarGuiInput(InputEvent inputEvent)
    {
        if (inputEvent is not InputEventMouseButton mouseButton || mouseButton.ButtonIndex != MouseButton.Left)
        {
            return;
        }

        if (mouseButton.Pressed)
        {
            _isDragging = true;
            SetProcess(true);
            _dragPointerOffset = GetLocalMousePosition();
            AcceptEvent();
        }
        else if (_isDragging)
        {
            FinishDrag();
            AcceptEvent();
        }
    }

    private void FinishDrag()
    {
        _isDragging = false;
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
        CustomMinimumSize = collapsed ? CollapsedPanelSize : ExpandedPanelSize;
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
        if (_chatPage == null || _combatLog == null || _loanPage == null)
            return;

        if (tabIndex != 0)
            _input?.ReleaseFocus();
        if (tabIndex != 2)
            _loanAmountInput?.ReleaseFocus();

        _chatPage.Visible = tabIndex == 0;
        _combatLog.Visible = tabIndex == 1;
        _loanPage.Visible = tabIndex == 2;
        if (_chatTab != null && tabIndex == 0) _chatTab.ButtonPressed = true;
        if (_combatLogTab != null && tabIndex == 1) _combatLogTab.ButtonPressed = true;
        if (_loanTab != null && tabIndex == 2) _loanTab.ButtonPressed = true;
        RefreshVisibleTranscript();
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

        foreach (Node child in _loanPendingBox.GetChildren())
            child.QueueFree();

        ulong localId = LanLoanSync.LocalNetId;
        IReadOnlyList<LanLoanRequest> pending = LanLoanSync.GetPendingRequests();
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
                Button accept = new()
                {
                    Text = "同意",
                    FocusMode = FocusModeEnum.None,
                    Disabled = inCombat
                };
                Button reject = new()
                {
                    Text = "拒绝",
                    FocusMode = FocusModeEnum.None
                };
                ulong reqId = req.RequestId;
                accept.Pressed += () =>
                {
                    if (!LanLoanSync.TryRespondLoan(reqId, accept: true, out string err) && !string.IsNullOrWhiteSpace(err))
                        LanConnectPopupUtil.ShowInfo(err);
                };
                reject.Pressed += () =>
                {
                    if (!LanLoanSync.TryRespondLoan(reqId, accept: false, out string err) && !string.IsNullOrWhiteSpace(err))
                        LanConnectPopupUtil.ShowInfo(err);
                };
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
