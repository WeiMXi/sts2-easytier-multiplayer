using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

// Centered SpireLink overlay shown while contenders manually throw Rock/Paper/Scissors
// for a contested Treasure Room relic. Automatically reveals the cursor while open and
// supports keyboard shortcuts 1 (Rock), 2 (Scissors), 3 (Paper).
internal static partial class LanRelicRpsOverlay
{
    private const string LayerName = "Sts2LanRelicRpsOverlayLayer";
    private static readonly Color WarnInk = new("#ffc67c");
    private static readonly Color LoseInk = new("#ff908a");

    private static CanvasLayer? _layer;
    private static Control? _backdrop;
    private static PanelContainer? _panel;
    private static Label? _timerLabel;
    private static VBoxContainer? _body;
    private static int _renderedVersion = -1;
    private static int _renderedProxyVersion = -1;
    private static int _renderedSeconds = -1;
    private static bool _wideLayout;
    private static bool _cursorForcedVisible;

    internal static void Tick()
    {
        LanRelicRpsViewSnapshot? view = LanRelicRpsSync.SnapshotView();
        if (view == null || view.Phase == LanRelicRpsPhase.Idle)
        {
            Clear();
            return;
        }

        bool blocked = EasyTierNetworkHud.NativeTransitionBlocksHud() || EasyTierNodeSettings.IsOpen;
        if (!EnsureOverlay())
            return;

        if (_backdrop != null && GodotObject.IsInstanceValid(_backdrop))
        {
            bool wantVisible = !blocked;
            if (_backdrop.Visible != wantVisible)
            {
                _backdrop.Visible = wantVisible;
                if (wantVisible) EnsureCursorVisible();
            }
            if (!wantVisible) return;
        }

        EnsureCursorVisible();
        FitPanel();

        int remainingSec = Math.Max(0, (int)Math.Ceiling((view.LocalDeadlineMs - System.Environment.TickCount64) / 1000.0));
        int proxyVersion = LanProxySync.Version;
        if (_renderedVersion != view.Version || _renderedProxyVersion != proxyVersion)
        {
            RebuildBody(view, remainingSec);
            _renderedVersion = view.Version;
            _renderedProxyVersion = proxyVersion;
            _renderedSeconds = remainingSec;
        }
        else if (_renderedSeconds != remainingSec)
        {
            UpdateTimerLabel(view, remainingSec);
            _renderedSeconds = remainingSec;
        }
    }

    internal static void Clear()
    {
        if (_layer != null && GodotObject.IsInstanceValid(_layer))
            _layer.QueueFree();
        _layer = null;
        _backdrop = null;
        _panel = null;
        _timerLabel = null;
        _body = null;
        _renderedVersion = -1;
        _renderedProxyVersion = -1;
        _renderedSeconds = -1;
        _wideLayout = false;

        if (_cursorForcedVisible)
        {
            _cursorForcedVisible = false;
            RestoreCursorAfterClose();
        }
    }

    private static bool EnsureOverlay()
    {
        if (GodotObject.IsInstanceValid(_layer) &&
            GodotObject.IsInstanceValid(_backdrop) &&
            GodotObject.IsInstanceValid(_panel) &&
            GodotObject.IsInstanceValid(_body))
            return true;

        Clear();
        if (Engine.GetMainLoop() is not SceneTree tree || tree.Root == null)
            return false;

        var layer = new CanvasLayer
        {
            Name = LayerName,
            Layer = 58
        };
        var backdrop = new ColorRect
        {
            Name = "LanRelicRpsBackdrop",
            Color = new Color(0f, 0f, 0f, 0.42f),
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        backdrop.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        var panel = new PanelContainer
        {
            Name = "LanRelicRpsPanel",
            Theme = EasyTierOverlayStyle.Controls,
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        panel.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.StonePanel(16));

        var body = new VBoxContainer();
        body.AddThemeConstantOverride("separation", 10);
        panel.AddChild(body);
        backdrop.AddChild(panel);
        layer.AddChild(backdrop);
        layer.AddChild(new LanRelicRpsShortcutNode { Name = "LanRelicRpsShortcutTrap" });

        EasyTierOverlayFont.Apply(panel);
        tree.Root.AddChild(layer);

        _layer = layer;
        _backdrop = backdrop;
        _panel = panel;
        _body = body;
        _renderedVersion = -1;
        _renderedProxyVersion = -1;
        _renderedSeconds = -1;
        return true;
    }

    private static void RebuildBody(LanRelicRpsViewSnapshot view, int remainingSec)
    {
        if (_body == null || !GodotObject.IsInstanceValid(_body)) return;

        foreach (Node child in _body.GetChildren())
        {
            _body.RemoveChild(child);
            child.QueueFree();
        }
        _timerLabel = null;

        ulong localId = LanRelicRpsSync.LocalNetId;
        LanRelicRpsSync.TryGetRelicDisplayInfo(view.RelicIndex, out string relicTitle, out Texture2D? relicIcon);

        // 1. Header row: Title + Contest/Round badge + Countdown
        var header = new HBoxContainer();
        header.AddThemeConstantOverride("separation", 10);
        var title = new Label
        {
            Text = $"抢遗物猜拳 · 第 {view.ContestIndex + 1}/{view.TotalContests} 件 · 第 {view.FightRound + 1} 轮",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        title.AddThemeFontSizeOverride("font_size", 20);
        title.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Gold);
        header.AddChild(title);

        var timer = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        timer.AddThemeFontSizeOverride("font_size", 17);
        _timerLabel = timer;
        UpdateTimerLabel(view, remainingSec);
        header.AddChild(timer);
        _body.AddChild(header);

        // 2. Contested relic banner
        var relicBox = new PanelContainer();
        relicBox.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Box(
            new Color("#192530d8"), EasyTierOverlayStyle.Hairline, 6, 8));
        var relicRow = new HBoxContainer();
        relicRow.AddThemeConstantOverride("separation", 10);
        if (relicIcon != null && GodotObject.IsInstanceValid(relicIcon))
        {
            var iconRect = new TextureRect
            {
                Texture = relicIcon,
                CustomMinimumSize = new Vector2(44f, 44f),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered
            };
            relicRow.AddChild(iconRect);
        }
        var relicCol = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        relicCol.AddThemeConstantOverride("separation", 2);
        var relicName = new Label
        {
            Text = $"争夺遗物：{relicTitle}",
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        relicName.AddThemeFontSizeOverride("font_size", 18);
        relicName.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Ink);
        relicCol.AddChild(relicName);

        var ruleHint = new Label
        {
            Text = "石头胜剪刀 · 剪刀胜布 · 布胜石头（仅剩 1 人胜出，全相同或三招齐出则平局重赛）",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        ruleHint.AddThemeFontSizeOverride("font_size", 13);
        ruleHint.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Muted);
        relicCol.AddChild(ruleHint);

        relicRow.AddChild(relicCol);
        relicBox.AddChild(relicRow);
        _body.AddChild(relicBox);

        // 3. Contender grid
        _wideLayout = view.PlayerIds.Length > 6;
        int cols = _wideLayout ? 3 : 2;
        var grid = new GridContainer { Columns = cols };
        grid.AddThemeConstantOverride("h_separation", 8);
        grid.AddThemeConstantOverride("v_separation", 6);

        LanRelicRpsRoundOutcome? revealOutcome = view.Phase == LanRelicRpsPhase.Revealing
            ? LanRelicRpsRules.EvaluateRound(view.PlayerIds, view.RevealedMoves)
            : null;
        HashSet<ulong>? eliminatedThisRound = revealOutcome is { EliminatedIds.Length: > 0 }
            ? new HashSet<ulong>(revealOutcome.EliminatedIds)
            : null;

        int activeCount = 0;
        int submittedCount = 0;

        for (int i = 0; i < view.PlayerIds.Length; i++)
        {
            ulong pid = view.PlayerIds[i];
            bool active = i < view.ActiveMask.Length && view.ActiveMask[i];
            bool submitted = i < view.SubmittedMask.Length && view.SubmittedMask[i];
            if (active)
            {
                activeCount++;
                if (submitted) submittedCount++;
            }

            string name = LanPlayerProfileRegistry.Resolve(pid);
            if (pid == localId && !SpectatorSession.IsSpectating) name += " (你)";

            string statusText;
            Color statusColor;
            Color borderColor = EasyTierOverlayStyle.Hairline;

            if (view.Phase == LanRelicRpsPhase.Revealing)
            {
                LanRelicRpsMove thrown = i < view.RevealedMoves.Length ? view.RevealedMoves[i] : LanRelicRpsMove.None;
                if (!LanRelicRpsRules.IsValidPlayableMove(thrown))
                {
                    statusText = "已淘汰";
                    statusColor = EasyTierOverlayStyle.Muted;
                }
                else
                {
                    string moveText = $"{LanRelicRpsRules.MoveEmoji(thrown)} {LanRelicRpsRules.MoveDisplayName(thrown)}";
                    if (view.WinnerNetId == pid)
                    {
                        statusText = $"🏆 {moveText} · 胜出";
                        statusColor = EasyTierOverlayStyle.Gold;
                        borderColor = EasyTierOverlayStyle.Gold;
                    }
                    else if (eliminatedThisRound != null && eliminatedThisRound.Contains(pid))
                    {
                        statusText = $"{moveText} · 淘汰";
                        statusColor = LoseInk;
                        borderColor = LoseInk;
                    }
                    else if (view.IsTie)
                    {
                        statusText = $"{moveText} · 平局";
                        statusColor = EasyTierOverlayStyle.Blue;
                    }
                    else
                    {
                        statusText = $"{moveText} · 晋级";
                        statusColor = EasyTierOverlayStyle.Leaf;
                        borderColor = EasyTierOverlayStyle.Leaf;
                    }
                }
            }
            else if (!active)
            {
                statusText = "已淘汰";
                statusColor = EasyTierOverlayStyle.Muted;
            }
            else if (submitted)
            {
                statusText = pid == localId && LanRelicRpsRules.IsValidPlayableMove(view.LocalSelectedMove)
                    ? $"✅ 已选 {LanRelicRpsRules.MoveEmoji(view.LocalSelectedMove)} {LanRelicRpsRules.MoveDisplayName(view.LocalSelectedMove)}"
                    : "✅ 已出拳";
                statusColor = EasyTierOverlayStyle.Leaf;
                borderColor = EasyTierOverlayStyle.Leaf;
            }
            else
            {
                statusText = "思考中…";
                statusColor = WarnInk;
            }

            var card = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            card.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Box(
                new Color("#223240e0"), borderColor, 5, 7));
            var row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", 6);
            var nameLbl = new Label
            {
                Text = name,
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                ClipText = true,
                TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
            };
            nameLbl.AddThemeFontSizeOverride("font_size", 15);
            nameLbl.AddThemeColorOverride("font_color", active ? EasyTierOverlayStyle.Ink : EasyTierOverlayStyle.Muted);
            var stLbl = new Label { Text = statusText, HorizontalAlignment = HorizontalAlignment.Right };
            stLbl.AddThemeFontSizeOverride("font_size", 15);
            stLbl.AddThemeColorOverride("font_color", statusColor);
            row.AddChild(nameLbl);
            row.AddChild(stLbl);
            card.AddChild(row);
            grid.AddChild(card);
        }
        _body.AddChild(grid);
        _body.AddChild(EasyTierOverlayStyle.Divider());

        // 4. Interactive / Status footer
        if (view.WaitingForHost)
        {
            AddFooterLabel("正在同步房主开启猜拳，请稍候…", EasyTierOverlayStyle.Muted);
        }
        else if (view.Phase == LanRelicRpsPhase.Revealing)
        {
            string summary;
            Color color;
            if (view.WinnerNetId is ulong winId)
            {
                string winName = LanPlayerProfileRegistry.Resolve(winId);
                summary = view.WasAutoTiebreak
                    ? $"连续平局触发裁决：{winName} 赢得「{relicTitle}」！"
                    : $"{winName} 猜拳胜出，赢得「{relicTitle}」！";
                color = EasyTierOverlayStyle.Gold;
            }
            else if (view.IsTie)
            {
                summary = $"本轮平局！即将进入第 {view.FightRound + 2} 轮…";
                color = EasyTierOverlayStyle.Blue;
            }
            else
            {
                string losersText = revealOutcome is { EliminatedIds.Length: > 0 }
                    ? string.Join("、", Array.ConvertAll(revealOutcome.EliminatedIds, LanPlayerProfileRegistry.Resolve))
                    : "部分玩家";
                int left = revealOutcome?.SurvivorIds.Length ?? 0;
                summary = view.WasAutoTiebreak
                    ? $"连续平局触发裁决：淘汰 {losersText}，剩余 {left} 人进入第 {view.FightRound + 2} 轮…"
                    : $"淘汰 {losersText}！剩余 {left} 人进入第 {view.FightRound + 2} 轮…";
                color = EasyTierOverlayStyle.Leaf;
            }
            AddFooterLabel(summary, color, fontSize: 17);
        }
        else
        {
            int localSlot = Array.IndexOf(view.PlayerIds, localId);
            bool localActive = !SpectatorSession.IsSpectating &&
                               localSlot >= 0 &&
                               localSlot < view.ActiveMask.Length &&
                               view.ActiveMask[localSlot];
            bool localSubmitted = localActive &&
                                  localSlot < view.SubmittedMask.Length &&
                                  view.SubmittedMask[localSlot];

            if (localActive && LanProxySync.IsLocallyTakenOver)
            {
                AddFooterLabel("房主正在代你操作，本轮将由房主代选或倒计时结束自动出拳…", WarnInk);
            }
            else if (localActive)
            {
                var btnRow = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
                btnRow.AddThemeConstantOverride("separation", 12);

                AddMoveButton(btnRow, "✊ 石头 [1]", LanRelicRpsMove.Rock, localSubmitted, view.LocalSelectedMove);
                AddMoveButton(btnRow, "✌️ 剪刀 [2]", LanRelicRpsMove.Scissors, localSubmitted, view.LocalSelectedMove);
                AddMoveButton(btnRow, "✋ 布 [3]", LanRelicRpsMove.Paper, localSubmitted, view.LocalSelectedMove);
                _body.AddChild(btnRow);

                if (localSubmitted)
                {
                    string pick = LanRelicRpsRules.IsValidPlayableMove(view.LocalSelectedMove)
                        ? $"已锁定「{LanRelicRpsRules.MoveDisplayName(view.LocalSelectedMove)}」，"
                        : "已出拳，";
                    AddFooterLabel($"{pick}等待其他争夺者（{submittedCount}/{activeCount}）…", EasyTierOverlayStyle.Leaf);
                }
                else
                {
                    AddFooterLabel("请选择你的出拳（暗选保密，可按键盘 1 / 2 / 3；超时自动随机出拳）", EasyTierOverlayStyle.Muted);
                }
            }
            else
            {
                string watchMsg = SpectatorSession.IsSpectating
                    ? $"观战中：队友正在猜拳争夺遗物（已出拳 {submittedCount}/{activeCount}）…"
                    : $"正在围观队友猜拳争夺遗物（已出拳 {submittedCount}/{activeCount}）…";
                AddFooterLabel(watchMsg, EasyTierOverlayStyle.Muted);
            }

            // Host proxy strip: if host is taking over any active unsubmitted contender, let host throw for them.
            if (LanRelicRpsSync.IsHost && LanProxySync.IsHostFeatureEnabled)
            {
                for (int i = 0; i < view.PlayerIds.Length; i++)
                {
                    ulong pid = view.PlayerIds[i];
                    if (pid == localId) continue;
                    if (i >= view.ActiveMask.Length || !view.ActiveMask[i]) continue;
                    if (i < view.SubmittedMask.Length && view.SubmittedMask[i]) continue;
                    if (!LanProxySync.IsPlayerTakenOver(pid)) continue;

                    var proxyRow = new HBoxContainer();
                    proxyRow.AddThemeConstantOverride("separation", 6);
                    var proxyLbl = new Label
                    {
                        Text = $"代操 {LanPlayerProfileRegistry.Resolve(pid)}：",
                        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    proxyLbl.AddThemeFontSizeOverride("font_size", 14);
                    proxyLbl.AddThemeColorOverride("font_color", WarnInk);
                    proxyRow.AddChild(proxyLbl);

                    ulong capturedPid = pid;
                    foreach (var (text, mv) in new[]
                    {
                        ("✊ 石头", LanRelicRpsMove.Rock),
                        ("✌️ 剪刀", LanRelicRpsMove.Scissors),
                        ("✋ 布", LanRelicRpsMove.Paper)
                    })
                    {
                        var btn = new Button
                        {
                            Text = text,
                            FocusMode = Control.FocusModeEnum.None,
                            CustomMinimumSize = new Vector2(72f, 28f)
                        };
                        btn.Pressed += () => LanRelicRpsSync.TrySubmitProxyMove(capturedPid, mv);
                        proxyRow.AddChild(btn);
                    }
                    _body.AddChild(proxyRow);
                }
            }
        }

        EasyTierOverlayFont.Apply(_body);
        FitPanel();
    }

    private static void AddMoveButton(
        HBoxContainer row,
        string label,
        LanRelicRpsMove move,
        bool alreadySubmitted,
        LanRelicRpsMove chosenMove)
    {
        bool isChosen = alreadySubmitted && chosenMove == move;
        var btn = new Button
        {
            Text = isChosen ? $"{label} ✅" : label,
            Disabled = alreadySubmitted,
            FocusMode = Control.FocusModeEnum.None,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(140f, 46f)
        };
        if (isChosen)
            btn.AddThemeColorOverride("font_disabled_color", EasyTierOverlayStyle.Gold);
        btn.Pressed += () => LanRelicRpsSync.TrySubmitLocalMove(move);
        row.AddChild(btn);
    }

    private static void AddFooterLabel(string text, Color color, int fontSize = 15)
    {
        if (_body == null) return;
        var lbl = new Label
        {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        lbl.AddThemeFontSizeOverride("font_size", fontSize);
        lbl.AddThemeColorOverride("font_color", color);
        _body.AddChild(lbl);
    }

    private static void UpdateTimerLabel(LanRelicRpsViewSnapshot view, int remainingSec)
    {
        if (_timerLabel == null || !GodotObject.IsInstanceValid(_timerLabel)) return;
        if (view.WaitingForHost)
        {
            _timerLabel.Text = "等待同步";
            _timerLabel.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Muted);
            return;
        }
        if (view.Phase == LanRelicRpsPhase.Revealing)
        {
            _timerLabel.Text = view.WinnerNetId.HasValue ? "已决胜" : "开拳中";
            _timerLabel.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Gold);
            return;
        }
        _timerLabel.Text = $"剩余 {remainingSec} 秒";
        _timerLabel.AddThemeColorOverride("font_color", remainingSec <= 3 ? LoseInk : WarnInk);
    }

    private static void FitPanel()
    {
        if (_backdrop == null || _panel == null ||
            !GodotObject.IsInstanceValid(_backdrop) || !GodotObject.IsInstanceValid(_panel))
            return;

        Vector2 view = _backdrop.Size;
        if (view.X <= 0 || view.Y <= 0) return;

        float maxW = _wideLayout ? 780f : 640f;
        float targetW = Math.Clamp(view.X - 48f, 360f, maxW);
        Vector2 minSize = _panel.GetCombinedMinimumSize();
        float targetH = Math.Clamp(minSize.Y, 220f, Math.Max(220f, view.Y - 48f));
        _panel.Size = new Vector2(targetW, targetH);
        _panel.Position = (view - _panel.Size) * 0.5f;
    }

    private static void EnsureCursorVisible()
    {
        try
        {
            NGame.Instance?.CursorManager?.SetCursorShown(true);
            _cursorForcedVisible = true;
        }
        catch (Exception) { }
    }

    private static void RestoreCursorAfterClose()
    {
        try
        {
            // Keep cursor visible when relic picking is done or spectating;
            // only hide cursor again if a multi-round treasure picking screen is still active.
            bool stillPicking = !SpectatorSession.IsSpectating &&
                                RunManager.Instance?.TreasureRoomRelicSynchronizer?.CurrentRelics is { Count: > 0 };
            NGame.Instance?.CursorManager?.SetCursorShown(!stillPicking);
        }
        catch (Exception) { }
    }

    private sealed partial class LanRelicRpsShortcutNode : Node
    {
        public override void _Input(InputEvent @event)
        {
            if (_backdrop == null || !GodotObject.IsInstanceValid(_backdrop) || !_backdrop.Visible)
                return;
            if (@event is not InputEventKey key || !key.Pressed || key.Echo)
                return;
            if (key.CtrlPressed || key.AltPressed || key.MetaPressed)
                return;
            if (GetViewport()?.GuiGetFocusOwner() is LineEdit or TextEdit)
                return;

            LanRelicRpsMove move = key.Keycode switch
            {
                Key.Key1 or Key.Kp1 => LanRelicRpsMove.Rock,
                Key.Key2 or Key.Kp2 => LanRelicRpsMove.Scissors,
                Key.Key3 or Key.Kp3 => LanRelicRpsMove.Paper,
                _ => LanRelicRpsMove.None
            };
            if (move == LanRelicRpsMove.None) return;

            if (LanRelicRpsSync.TrySubmitLocalMove(move))
                GetViewport()?.SetInputAsHandled();
        }
    }
}
