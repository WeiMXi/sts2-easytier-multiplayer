using ManagedProof;
using System.Diagnostics;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Godot;

namespace Sts2LanConnect.Scripts;

internal static partial class EasyTierNodeSettings
{
    private enum ProbeKind { Skipped, Ok, Failed }

    private static readonly Color GoodInk = EasyTierOverlayStyle.Leaf;
    private static readonly Color WarnInk = new("#ffc67c");
    private static readonly Color BadInk = new("#ff908a");
    private static readonly Color MutedInk = EasyTierOverlayStyle.Muted;
    private static Control? _open;

    internal static bool IsOpen => GodotObject.IsInstanceValid(_open) && !_open!.IsQueuedForDeletion();

    internal static void Show(bool forRemotePlay = false)
    {
        if (Engine.GetMainLoop() is not SceneTree tree || !GodotObject.IsInstanceValid(tree.Root)) return;
        if (GodotObject.IsInstanceValid(_open) && !_open!.IsQueuedForDeletion()) return;
        Control? previousFocus = tree.Root.GuiGetFocusOwner();

        EasyTierPeerSelection selection;
        bool readFailed = false;
        try { selection = EasyTierPeerCatalog.LoadCurrent(); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            readFailed = true;
            selection = new([], []);
        }

        var enabled = selection.Enabled.Select(EasyTierPeerCatalog.Key).ToHashSet(StringComparer.Ordinal);
        var custom = selection.Custom.ToList();
        bool automatic=selection.AutoManage;
        var probeResults = new Dictionary<string, (string Text, Color Color)>(StringComparer.Ordinal);
        var probeLabels = new Dictionary<string, Label>(StringComparer.Ordinal);
        object probeGate = new();
        CancellationTokenSource? probeCts = null;
        int probeRunId = 0;
        bool probeClosed = false;

        // Embedded in the game's viewport; the footer never participates in
        // the scrolling content or in native window/dialog minimum sizing.
        var layer = new CanvasLayer { Layer = 125 };
        var overlay = new ColorRect
        {
            Name = "EasyTierNodeSettingsOverlay",
            Color = new Color(0, 0, 0, 0.72f),
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        _open = overlay;
        layer.AddChild(overlay);
        overlay.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var panel = new PanelContainer
        {
            Name = "NodeSettingsPanel",
            Theme = EasyTierOverlayStyle.Controls
        };
        panel.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.StonePanel(12));
        overlay.AddChild(panel);
        var shell = new VBoxContainer();
        shell.AddThemeConstantOverride("separation", 8);
        panel.AddChild(shell);
        var title = new Label { Text = "SpireLink · 四海联机" };
        title.AddThemeFontSizeOverride("font_size", 22);
        title.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Gold);
        shell.AddChild(title);
        var scroll = new ScrollContainer
        {
            Name = "NodeSettingsScroll", FollowFocus = true,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        shell.AddChild(scroll);
        var root = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        scroll.AddChild(root);
        root.AddThemeConstantOverride("separation", 10);
        root.AddChild(new Label
        {
            Text = (forRemotePlay ? "远程联机尚未启用节点。请选择并保存后，再重试创建或加入。\n" : "")
                + $"EasyTier 节点设置\n自动管理初始包含 {EasyTierPeerCatalog.Defaults.Length} 个社区来源。节点运营方可能看到连接 IP，直连失败时也可能中继游戏流量。\n"
                + $"自动管理最多使用 {EasyTierPeerCatalog.AutoLimit} 条中继，局内可临时增加 1 条验证勾选范围内的新线路。手动管理尝试所有已勾选来源解析出的中继。\n"
                + "可手动勾选或添加信任的节点。自建时请确保全队至少启用一个共同可达的节点。",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        });

        var guide = new Label
        {
            Name = "LanQuickGuide",
            Text = "第一次联机？全队使用同版游戏和模组，保留初始节点池即可。\n房主创建远程房间，队友从好友列表、Steam 邀请或房间码加入。连接不畅时先做联机体检，游戏中按 F9 看线路。",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        guide.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Gold);
        root.AddChild(guide);
        root.MoveChild(guide, 0);
        var pingOptions = LanConnectConfig.PingOptions;
        var pingToggle = new Button { Name = "ToggleTeamPing", ToggleMode = true,
            Text = "自定义 Ping    ·    结束回合下方按钮和 F7 短语    ▾" };
        root.AddChild(pingToggle);
        root.MoveChild(pingToggle, 1);
        var pingEditor = new VBoxContainer { Name = "TeamPingEditor", Visible = false };
        root.AddChild(pingEditor);
        root.MoveChild(pingEditor, 2);
        pingToggle.Toggled += open => pingEditor.Visible = open;
        pingEditor.AddChild(new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart,
            Text = "点击「结束回合」下方的 Ping，队友会看到你填写的气泡文字。留空使用角色原台词。每条最多 20 字。" });
        var endTurn = new LineEdit { Name = "EndTurnPingText", MaxLength = TeamPingOptions.Limit,
            Text = pingOptions.EndTurn, PlaceholderText = "回合 Ping 台词（留空使用原台词）" };
        pingEditor.AddChild(endTurn);
        pingEditor.AddChild(new Label { Text = "F7 位置标记和聊天栏 Ping 短语（留空恢复默认）" });
        LineEdit Phrase(int index, string value)
        {
            var row = new HBoxContainer();
            pingEditor.AddChild(row);
            row.AddChild(new Label { Text = $"短语 {index}" });
            var field = new LineEdit { Name = $"PingPhrase{index}", MaxLength = TeamPingOptions.Limit,
                Text = value, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            row.AddChild(field);
            return field;
        }
        var first = Phrase(1, pingOptions.First);
        var second = Phrase(2, pingOptions.Second);
        var third = Phrase(3, pingOptions.Third);
        var fourth = Phrase(4, pingOptions.Fourth);
        var showPings = new CheckBox { Name = "ShowTeamPings", Text = "显示屏幕标记（关闭后仍保留聊天消息）",
            ButtonPressed = pingOptions.ShowMarkers };
        pingEditor.AddChild(showPings);
        TeamPingOptions ReadPings() => new(first.Text, second.Text, third.Text, fourth.Text, showPings.ButtonPressed, endTurn.Text);

        var management = new OptionButton
        {
            Name="NodeManagement",
            TooltipText="切换模式保留勾选，取消勾选可禁用节点。自动管理排除标注不提供中转的来源。保存后下次建房或加入生效。"
        };
        management.AddItem("自动管理 · 测速择优（推荐）",0);
        management.AddItem("手动管理 · 使用所选中继",1);
        management.Select(automatic ? 0 : 1);
        root.AddChild(management);
        var advancedToggle = new Button { Name = "ToggleAdvanced", Text = "展开高级网络设置", ToggleMode = true };
        var advanced = new VBoxContainer { Name = "AdvancedOptions", Visible = false };
        advanced.AddThemeConstantOverride("separation", 6);
        advancedToggle.Toggled += open =>
        {
            advanced.Visible = open;
            advancedToggle.Text = open ? "收起高级网络设置" : "展开高级网络设置";
        };
        var strategy = new OptionButton
        {
            TooltipText = "入房后自动测速，局内定期复测。历史故障仅短时影响选路。\n自动优化综合往返延迟、抖动和探测超时。优先稳定会加重抖动和超时的影响。\n"
                + "优先直连会在直连质量严重下降时比较中继，稳定后再切回。关闭 P2P 后只比较中继。下次新建或加入房间生效。"
        };
        strategy.AddItem("选路策略 · 自动优化（推荐）", (int)RoutingMode.Automatic);
        strategy.AddItem("选路策略 · 优先稳定", (int)RoutingMode.Stable);
        strategy.AddItem("选路策略 · 优先直连", (int)RoutingMode.PreferDirect);
        strategy.AddItem("选路策略 · 优先低延迟", (int)RoutingMode.LowLatency);
        strategy.Select(Math.Max(0, strategy.GetItemIndex((int)selection.EffectiveMode)));
        if (strategy.GetPopup() is { } strategyPopup)
        {
            strategyPopup.AddThemeFontOverride("font", EasyTierOverlayFont.Regular);
            strategyPopup.AddThemeFontOverride("font_separator", EasyTierOverlayFont.Regular);
        }
        strategy.Name = "RouteStrategy";
        root.AddChild(strategy);
        root.AddChild(advancedToggle);
        root.AddChild(advanced);
        var recoveryGrace = new CheckBox
        {
            Text = "断流时保留连接，掉线后尝试自动归队（默认开启）",
            ButtonPressed = selection.RecoveryGrace,
            TooltipText = "已入房双方的 ENet 超时参数延长到 80–95 秒。实际等待取决于重传时机，永久断网时会等得更久。\n"
                + "标准对局异常掉线后，自动尝试通过 Steam 好友房主核验原席位，在地图上归队。可随时取消等待。\n"
                + "不改变入房超时、快速 SL 或主动退出。下次新建或加入房间生效。"
        };
        recoveryGrace.Name = "recoveryGrace";
        advanced.AddChild(recoveryGrace);
        var direct = new CheckBox
        {
            Text = "尝试 P2P 直连（关闭后仅中继）",
            ButtonPressed = selection.DirectEnabled,
            TooltipText = "双方启用后才尝试。参与直连的房主或队友会获得你的公网 UDP 地址；地址发现使用 EasyTier 上游已有的 STUN 服务。失败继续走中继，下次入房生效。"
        };
        direct.Name = "direct";
        advanced.AddChild(direct);
        var experimentalDirect = new CheckBox
        {
            Name = "ExperimentalDirect",
            Text = "实验性直连（多出口预测、TCP 和本机偏好学习）",
            ButtonPressed = selection.ExperimentalDirect,
            Disabled = !direct.ButtonPressed,
            TooltipText = "双方启用后才尝试。通过 STUN 测量映射，向对方提供额外公网出口及 TCP 端口。本机按 NAT 类型记录稳定协议偏好。下次入房生效。"
        };
        advanced.AddChild(experimentalDirect);
        direct.Toggled += enabled => experimentalDirect.Disabled = !enabled;
        var spectator = new CheckBox
        {
            Name = "ExperimentalSpectator",
            Text = "实验性：允许观战（地图安全点进入原生 3D 只读视角，默认关闭）",
            ButtonPressed = LanConnectConfig.ExperimentalSpectator,
            TooltipText = "支持标准和恐惧模式（不含自定义对局，仅房主侧生效，默认关闭）。开启后，其他玩家可在加入界面粘贴房间码以只读观战身份在选路地图接入当前对局观看实时 3D 画面，不占席位、不影响存档与锁步。"
        };
        advanced.AddChild(spectator);
        var teammateLoan = new CheckBox
        {
            Name = "ExperimentalTeammateLoan",
            Text = "实验性：允许队友之间借钱（仅非战斗时，默认关闭）",
            ButtonPressed = LanConnectConfig.ExperimentalTeammateLoan,
            TooltipText = "实验功能（仅房主侧生效，默认关闭）。开启后，非战斗期间队友可在局内聊天面板的「借钱」页签发起借款请求，经对方同意并由房主核验后全队同步转账。"
        };
        advanced.AddChild(teammateLoan);
        var loanTaxCurse = new CheckBox
        {
            Name = "ExperimentalLoanTaxCurse",
            Text = "实验性：借钱时塞入 [税务] 诅咒牌（总税额 5% 向 10 上取整，默认关闭）",
            ButtonPressed = LanConnectConfig.ExperimentalLoanTaxCurse,
            Disabled = !teammateLoan.ButtonPressed,
            TooltipText = "需先开启队友借钱（仅房主侧生效）。开启后，每次借款都会向借款人牌组塞入一张新的 [税务] 诅咒牌：回合结束仍在手牌中时扣 10 金币，总税额为借款的 5%（向 10 上取整，只多不少），收齐后从手牌与主牌组永久移除。"
        };
        teammateLoan.Toggled += enabledLoan =>
        {
            loanTaxCurse.Disabled = !enabledLoan;
            if (!enabledLoan) loanTaxCurse.ButtonPressed = false;
        };
        advanced.AddChild(loanTaxCurse);
        var hostProxy = new CheckBox
        {
            Name = "ExperimentalHostProxy",
            Text = "实验性：允许房主代操队友（代结束回合 / 代出牌 / 代选路，默认关闭）",
            ButtonPressed = LanConnectConfig.ExperimentalHostProxy,
            TooltipText = "实验功能（仅房主侧生效，默认关闭）。开启后，房主可在局内聊天面板的「代操」页签为暂时离开或忘记结束回合的队友代点结束回合、出牌、用药水、跟投选路、选宝箱遗物、代完成挂起选牌以及篝火/事件选项；队友端会收到提示并可随时一键收回控制权。"
        };
        advanced.AddChild(hostProxy);
        var relicRps = new CheckBox
        {
            Name = "ExperimentalRelicRps",
            Text = "实验性：抢遗物手动猜拳（宝箱多人抢同一遗物时手动出拳，默认关闭）",
            ButtonPressed = LanConnectConfig.ExperimentalRelicRps,
            TooltipText = "实验功能（仅房主侧生效，默认关闭）。开启后，宝箱房有两名及以上玩家选择同一件遗物时，由争夺者暗选石头/剪刀/布（支持快捷键 1/2/3，每轮 10 秒超时自动随机补拳），决出胜者后再按原版手势演出颁发遗物。"
        };
        advanced.AddChild(relicRps);
        var packets = new OptionButton { Name = "PacketPolicy",
            TooltipText = "加入房间时决定与房主之间的弱网发包与纠错策略。节省流量单路 1.2 倍；主备双发优先双路各 1.2 倍；智能加速（推荐）每路 2 倍起步并启用跨线路 GF(256) 前向纠错（SBT5），稳定后逐档降载、断流时自动升档；高可用固定每路 1.5–3 倍（最多三条已验证线路）。所有额外流量均受额度限制。" };
        packets.AddItem("节省流量 · 单路 1.2 倍", (int)PacketPolicy.Economy120);
        packets.AddItem("主备双发 · 每路 1.2 倍", (int)PacketPolicy.Dual120);
        packets.AddItem("智能加速 · 每路 2 倍起步，稳定后逐档降低（推荐）", (int)PacketPolicy.Smart);
        for (int q=6; q<=12; q++)
            packets.AddItem($"高可用 · 每路 {(q / 4.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} 倍",
                (int)PacketPolicy.Stable150 + q - 6);
        var savedPackets = selection.EffectivePackets switch
        {
            PacketPolicy.Stable => PacketPolicy.Stable200,
            PacketPolicy.Single => PacketPolicy.Economy120,
            PacketPolicy.DualPath => PacketPolicy.Dual120,
            _ => selection.EffectivePackets,
        };
        packets.Select(Math.Max(0, packets.GetItemIndex((int)savedPackets)));
        if (packets.GetPopup() is { } packetsPopup)
        {
            packetsPopup.AddThemeFontOverride("font", EasyTierOverlayFont.Regular);
            packetsPopup.AddThemeFontOverride("font_separator", EasyTierOverlayFont.Regular);
        }
        PacketPolicy Policy() => (PacketPolicy)packets.GetSelectedId();
        advanced.AddChild(packets);

        var privacy = new Label
        {
            Text = "工坊版仅在本次游戏中记住房间码。重启后，请房主继续存档，再邀请好友或分享新码。",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        privacy.AddThemeFontSizeOverride("font_size", 14);
        root.AddChild(privacy);

        var rows = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        rows.AddThemeConstantOverride("separation", 5);

        var editor = new HBoxContainer();
        editor.AddThemeConstantOverride("separation", 6);
        var input = new LineEdit
        {
            PlaceholderText = "输入自定义地址，例如 tcp://127.0.0.1:11010",
            MaxLength = EasyTierPeerCatalog.MaxEndpointLength,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        var add = new Button { Text = "添加节点" };
        var probe = new Button
        {
            Text = "测试连通性",
            TooltipText = "仅测试已勾选节点：通过 EasyTier 协议握手测真实往返延迟（支持 tcp/udp/wss；txt/srv/https 先展开再测）"
        };
        var reset = new Button { Name = "RestoreDefaults", Text = "恢复推荐设置",
            TooltipText = "恢复初始节点池、自动选路和断流等待，恢复智能加速。保留 P2P 选择、自定义节点和房间码设置。保存后生效。" };
        var clear = new Button { Text = "取消全部勾选" };
        var exportBtn = new Button { Text = "复制已选", TooltipText = "把当前勾选的节点地址复制到剪贴板，方便发给队友保持一致" };
        var importBtn = new Button { Text = "粘贴导入", TooltipText = "从剪贴板批量导入并勾选节点地址（每行一个）" };
        editor.AddChild(input);
        editor.AddChild(add);
        advanced.AddChild(editor);
        var presets = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        presets.AddThemeConstantOverride("h_separation", 6);
        presets.AddThemeConstantOverride("v_separation", 6);
        presets.AddChild(probe);
        var health = new Button { Name = "HealthCheck", Text = "联机体检" };
        presets.AddChild(health);
        presets.AddChild(reset);
        var fill = new Button { Name="EnableRelayPool", Text="补全中继候选", Visible=automatic,
            TooltipText="重新勾选所有适合中继的内置来源，也会重新启用之前取消的内置项。保留自定义节点和其他网络设置。" };
        presets.AddChild(fill);
        var tools = new HFlowContainer();
        advanced.AddChild(tools);
        tools.AddChild(clear);
        tools.AddChild(exportBtn);
        tools.AddChild(importBtn);
        root.AddChild(presets);
        root.AddChild(rows);
        direct.Toggled += _ => UpdateSummary();
        recoveryGrace.Toggled += _ => UpdateSummary();
        packets.ItemSelected += _ => UpdateSummary();
        advancedToggle.Toggled += _ => UpdateSummary();
        void UpdateSummary()
        {
            if (!advanced.Visible)
            {
                int packetIdx = packets.Selected;
                string packetLabel = packetIdx >= 0 && packetIdx < packets.ItemCount
                    ? packets.GetItemText(packetIdx).Split(" · ")[0]
                    : "智能加速";
                advancedToggle.Text = $"高级网络设置  ·  P2P {(direct.ButtonPressed ? "开" : "关")}  ·  断流等待 {(recoveryGrace.ButtonPressed ? "开" : "关")}  ·  {packetLabel}  ▾";
            }
        }
        UpdateSummary();

        root.AddChild(new Label
        {
            Text = "节点来自社区监控快照，不保证实时可达。只添加你信任的节点。",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        });

        shell.AddChild(EasyTierOverlayStyle.Divider());
        var status = new Label
        {
            Name = "NodeSettingsStatus",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MaxLinesVisible = 2,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        shell.AddChild(status);
        var footer = new HBoxContainer { Name = "NodeSettingsFooter", Alignment = BoxContainer.AlignmentMode.End };
        var cancel = new Button
        {
            Name = "CancelNodes", Text = "取消", CustomMinimumSize = new Vector2(80, 38),
            Shortcut = new Shortcut { Events = [new InputEventKey { Keycode = Key.Escape }] }
        };
        var save = new Button { Name = "SaveNodes", Text = "保存", CustomMinimumSize = new Vector2(96, 38) };
        var version = typeof(EasyTierNodeSettings).Assembly.GetName().Version?.ToString(3);
        var signature = new Label
        {
            Text = $"四海之内，皆可爬塔。    SpireLink v{version}",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = true,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        signature.AddThemeFontSizeOverride("font_size", 15);
        signature.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Gold);
        footer.AddChild(signature);
        footer.AddChild(cancel);
        footer.AddChild(save);
        shell.AddChild(footer);

        void Status(string? detail = null)
        {
            status.Text = (automatic ? $"自动 · 最多 {EasyTierPeerCatalog.AutoLimit} 条中继" : "手动") + $" · 已勾选 {enabled.Count} / {EasyTierPeerCatalog.MaxEnabled}"
                + (detail is null ? "" : $"  ·  {detail}");
            status.TooltipText = detail ?? "";
        }

        void RefreshRows()
        {
            probeLabels.Clear();
            foreach (Node child in rows.GetChildren())
            {
                rows.RemoveChild(child);
                child.QueueFree();
            }

            void AddRow(string endpoint, string label, bool builtIn, bool isDefault)
            {
                string key = EasyTierPeerCatalog.Key(endpoint);
                var row = new HBoxContainer();
                row.AddThemeConstantOverride("separation", 6);
                var toggle = new CheckBox
                {
                    Text = endpoint,
                    TooltipText = $"{endpoint}\n{label}",
                    ButtonPressed = enabled.Contains(key),
                    Disabled = automatic && !EasyTierPeerCatalog.AutoEligible(endpoint),
                    SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                    TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
                };
                toggle.Toggled += selected =>
                {
                    if (selected)
                    {
                        if (!enabled.Contains(key) && enabled.Count >= EasyTierPeerCatalog.MaxEnabled)
                        {
                            toggle.SetPressedNoSignal(false);
                            Status($"最多同时启用 {EasyTierPeerCatalog.MaxEnabled} 个节点，请先取消其他勾选。");
                            return;
                        }
                        enabled.Add(key);
                    }
                    else
                    {
                        enabled.Remove(key);
                    }
                    InvalidateProbeResults();
                    Status();
                };
                row.AddChild(toggle);
                row.AddChild(new Label
                {
                    Text = (isDefault ? "兼容旧版 · " : "") + label,
                    SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                    TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
                    TooltipText = label + "\n启用后加入候选池，入房自动测速，局内持续复测。",
                    HorizontalAlignment = HorizontalAlignment.Right
                });
                var probeLabel = new Label
                {
                    CustomMinimumSize = new Vector2(88, 0),
                    HorizontalAlignment = HorizontalAlignment.Right
                };
                probeLabel.AddThemeFontSizeOverride("font_size", 15);
                if (probeResults.TryGetValue(key, out var cached))
                {
                    probeLabel.Text = cached.Text;
                    probeLabel.AddThemeColorOverride("font_color", cached.Color);
                }
                else
                {
                    probeLabel.Text = "";
                    probeLabel.AddThemeColorOverride("font_color", MutedInk);
                }
                probeLabels[key] = probeLabel;
                row.AddChild(probeLabel);
                if (!builtIn)
                {
                    var remove = new Button { Text = "移除" };
                    remove.Pressed += () =>
                    {
                        custom.Remove(endpoint);
                        enabled.Remove(key);
                        InvalidateProbeResults();
                        RefreshRows();
                        Status();
                        advancedToggle.ButtonPressed = true;
                        input.GrabFocus();
                    };
                    row.AddChild(remove);
                }
                rows.AddChild(row);
            }

            if (custom.Count != 0)
            {
                rows.AddChild(new Label { Text = "自定义" });
                foreach (string endpoint in custom) AddRow(endpoint, "自定义节点", false, false);
            }
            rows.AddChild(new Label { Text = $"内置节点（{EasyTierPeerCatalog.Public.Count} 个）" });
            foreach (EasyTierPublicPeer peer in EasyTierPeerCatalog.Public)
                AddRow(peer.Endpoint, peer.Label, true, peer.Default);
        }

        void AddCustom()
        {
            if (!EasyTierPeerCatalog.TryEndpoint(input.Text, out string endpoint))
            {
                Status("地址无效，请使用 tcp、udp、wss、https、txt 或 srv。ws 仅限本机。");
                return;
            }
            string key = EasyTierPeerCatalog.Key(endpoint);
            bool known = EasyTierPeerCatalog.Public.Any(p => EasyTierPeerCatalog.Key(p.Endpoint) == key)
                || custom.Any(p => EasyTierPeerCatalog.Key(p) == key);
            if(automatic && !EasyTierPeerCatalog.AutoEligible(endpoint))
            {
                Status("该来源不提供中转，自动管理已排除。");
                return;
            }
            if (!known && custom.Count >= EasyTierPeerCatalog.MaxCustom)
            {
                Status($"最多可保存 {EasyTierPeerCatalog.MaxCustom} 个自定义节点。");
                return;
            }
            if (!known) custom.Insert(0, endpoint);
            bool atLimit = enabled.Count >= EasyTierPeerCatalog.MaxEnabled && !enabled.Contains(key);
            if (!atLimit) enabled.Add(key);
            RefreshRows();
            if (!known) Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(scroll)) scroll.EnsureControlVisible(rows);
            }).CallDeferred();
            input.Clear();
            InvalidateProbeResults();
            input.GrabFocus();
            Status(atLimit ? "该节点未启用；可取消其他节点再勾选。" : known ? "已勾选该节点。" : "已添加，保存后生效。");
        }

        // Synchronize Cancel and Dispose on probeGate so a finished or cancelled
        // CTS is detached before Dispose and Cancel never runs on a disposed CTS.
        void CancelActiveProbe(bool closing = false)
        {
            lock (probeGate)
            {
                if (closing) probeClosed = true;
                Interlocked.Increment(ref probeRunId);
                if (probeCts is { } active)
                {
                    probeCts = null;
                    active.Cancel();
                }
            }
        }

        string[] SelectedEndpoints() =>
            EasyTierPeerCatalog.Public.Select(p => p.Endpoint).Concat(custom)
                .Where(endpoint => enabled.Contains(EasyTierPeerCatalog.Key(endpoint)))
                .DistinctBy(EasyTierPeerCatalog.Key)
                .ToArray();

        void InvalidateProbeResults()
        {
            CancelActiveProbe();
            probe.Disabled = false;
            probeResults.Clear();
            foreach (var lbl in probeLabels.Values)
            {
                if (GodotObject.IsInstanceValid(lbl)) lbl.Text = "";
            }
        }

        void StartProbe()
        {
            var allowed=EasyTierPeerCatalog.DiscoveryFilter(SelectedEndpoints(),custom);
            var targets = SelectedEndpoints()
                .Select(ep => (Endpoint: ep, Key: EasyTierPeerCatalog.Key(ep)))
                .ToArray();
            if (targets.Length == 0)
            {
                Status("没有已勾选的节点可测试。");
                return;
            }

            var cts = new CancellationTokenSource();
            CancellationToken token = cts.Token;
            int runId;
            lock (probeGate)
            {
                if (probeClosed)
                {
                    cts.Dispose();
                    return;
                }
                if (probeCts is { } prev)
                {
                    probeCts = null;
                    prev.Cancel();
                }
                probeCts = cts;
                runId = Interlocked.Increment(ref probeRunId);
            }

            probe.Disabled = true;
            foreach (var t in targets)
            {
                probeResults[t.Key] = ("测试中", MutedInk);
                if (probeLabels.TryGetValue(t.Key, out var lbl) && GodotObject.IsInstanceValid(lbl))
                {
                    lbl.Text = "测试中";
                    lbl.AddThemeColorOverride("font_color", MutedInk);
                }
            }
            Status($"正在测试 {targets.Length} 个节点（EasyTier 握手测速）…");

            _ = Task.Run(async () =>
            {
                int ok = 0, fail = 0;
                try
                {
                    using var limiter = new SemaphoreSlim(EasyTierPeerCatalog.AutoLimit);
                    using var sockets = new SemaphoreSlim(EasyTierPeerCatalog.AutoLimit);
                    var tasks = targets.Select(async item =>
                    {
                        await limiter.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            var (text, color, kind) = await ProbeEndpointAsync(item.Endpoint, token, allowed:allowed, sockets:sockets).ConfigureAwait(false);
                            switch (kind)
                            {
                                case ProbeKind.Ok: Interlocked.Increment(ref ok); break;
                                case ProbeKind.Failed: Interlocked.Increment(ref fail); break;
                            }
                            Callable.From(() =>
                            {
                                if (runId != Volatile.Read(ref probeRunId) || token.IsCancellationRequested
                                    || !GodotObject.IsInstanceValid(layer)) return;
                                probeResults[item.Key] = (text, color);
                                if (probeLabels.TryGetValue(item.Key, out var lbl) && GodotObject.IsInstanceValid(lbl))
                                {
                                    lbl.Text = text;
                                    lbl.AddThemeColorOverride("font_color", color);
                                }
                            }).CallDeferred();
                        }
                        finally { limiter.Release(); }
                    }).ToArray();

                    await Task.WhenAll(tasks).ConfigureAwait(false);

                    Callable.From(() =>
                    {
                        if (runId != Volatile.Read(ref probeRunId) || token.IsCancellationRequested
                            || !GodotObject.IsInstanceValid(layer)) return;
                        if (GodotObject.IsInstanceValid(probe)) probe.Disabled = false;
                        Status($"测试完成：{ok} 个可用，{fail} 个不可达（真实 EasyTier 握手延迟，仅供参考）。");
                    }).CallDeferred();
                }
                catch (OperationCanceledException) { }
                catch (Exception)
                {
                    Callable.From(() =>
                    {
                        if (runId != Volatile.Read(ref probeRunId) || token.IsCancellationRequested
                            || !GodotObject.IsInstanceValid(layer)) return;
                        if (GodotObject.IsInstanceValid(probe)) probe.Disabled = false;
                        Status("连通性测试中断，请重试。");
                    }).CallDeferred();
                }
                finally
                {
                    lock (probeGate)
                    {
                        if (ReferenceEquals(probeCts, cts))
                            probeCts = null;
                        cts.Dispose();
                    }
                }
            });
        }

        add.Pressed += AddCustom;
        input.TextSubmitted += _ => AddCustom();
        probe.Pressed += StartProbe;
        health.Pressed += () =>
        {
            InvalidateProbeResults(); Status();
            var selected=SelectedEndpoints();
            ShowFilteredHealth(panel,shell,selected,(strategy.Selected >= 0 && strategy.Selected < strategy.ItemCount ? strategy.GetItemText(strategy.Selected) : "") + " · " +
                (packets.Selected >= 0 && packets.Selected < packets.ItemCount ? packets.GetItemText(packets.Selected) : ""),
                direct.ButtonPressed,EasyTierPeerCatalog.DiscoveryFilter(selected,custom));
        };
        fill.Pressed += () =>
        {
            foreach(var endpoint in EasyTierPeerCatalog.Defaults)
                if(enabled.Count<EasyTierPeerCatalog.MaxEnabled) enabled.Add(EasyTierPeerCatalog.Key(endpoint));
            InvalidateProbeResults();
            RefreshRows();
            Status(EasyTierPeerCatalog.Defaults.All(e=>enabled.Contains(EasyTierPeerCatalog.Key(e)))
                ? "已补全内置中继候选，保存后生效。" : "已达到来源上限，保留已勾选的自定义节点。");
        };
        management.ItemSelected += index =>
        {
            automatic=index==0;
            fill.Visible=automatic;
            if(automatic)
                foreach(var peer in EasyTierPeerCatalog.Public.Where(p=>!p.RelayEligible))
                    enabled.Remove(EasyTierPeerCatalog.Key(peer.Endpoint));
            InvalidateProbeResults();
            RefreshRows();
            Status(automatic ? "保留已勾选的中继。可点击“补全中继候选”扩大范围。" : "手动管理将尝试所有已勾选来源。");
        };
        reset.Pressed += () =>
        {
            automatic=true;
            fill.Visible=true;
            management.Select(0);
            strategy.Select(Math.Max(0, strategy.GetItemIndex((int)RoutingMode.Automatic)));
            packets.Select(Math.Max(0, packets.GetItemIndex((int)PacketPolicy.Smart)));
            recoveryGrace.ButtonPressed = true;
            enabled = EasyTierPeerCatalog.Defaults.Select(EasyTierPeerCatalog.Key).ToHashSet(StringComparer.Ordinal);
            UpdateSummary();
            InvalidateProbeResults();
            RefreshRows();
            Status("已恢复推荐设置。保留 P2P 选择、自定义节点和实验性开关，点击保存后生效。");
        };
        clear.Pressed += () =>
        {
            enabled.Clear();
            InvalidateProbeResults();
            RefreshRows();
            Status("保存后不使用任何 EasyTier 节点，局域网直连仍可用。");
        };
        exportBtn.Pressed += () =>
        {
            string[] selected = SelectedEndpoints();
            if (selected.Length == 0)
            {
                Status("当前没有已勾选的节点可复制。");
                return;
            }
            Status(EasyTierUi.TryCopyToClipboard(string.Join("\n", selected))
                ? $"已复制 {selected.Length} 个已勾选节点到剪贴板。" : "无法复制节点，请检查剪贴板。");
        };
        importBtn.Pressed += () =>
        {
            bool TryParseNode(string rawToken, out string endpoint, out string key)
            {
                if (!EasyTierPeerCatalog.TryEndpoint(rawToken, out endpoint) ||
                    (automatic && !EasyTierPeerCatalog.AutoEligible(endpoint)))
                {
                    key = string.Empty;
                    return false;
                }
                key = EasyTierPeerCatalog.Key(endpoint);
                return true;
            }

            var result = EasyTierClipboardImport.Apply(
                EasyTierUi.TryReadClipboard(),
                EasyTierPeerCatalog.Public.Select(p => EasyTierPeerCatalog.Key(p.Endpoint)),
                custom,
                enabled,
                EasyTierPeerCatalog.MaxCustom,
                EasyTierPeerCatalog.MaxEnabled,
                TryParseNode);
            if (result.Kind == ClipboardImportKind.Imported)
            {
                InvalidateProbeResults();
                RefreshRows();
                if (result.Added > 0) scroll.ScrollVertical = 0;
            }
            Status(EasyTierClipboardImport.FormatStatus(result, EasyTierPeerCatalog.MaxCustom));
        };
        save.Pressed += () =>
        {
            try
            {
                string[] selected = EasyTierPeerCatalog.Public.Select(p => p.Endpoint).Concat(custom)
                    .Where(endpoint => enabled.Contains(EasyTierPeerCatalog.Key(endpoint))).ToArray();
                var mode = (RoutingMode)strategy.GetSelectedId();
                EasyTierPeerSelection nextSelection = EasyTierPeerCatalog.Validate(new(selected, custom.ToArray(),
                    mode == RoutingMode.LowLatency, recoveryGrace.ButtonPressed,
                    Policy() == PacketPolicy.Dual120, direct.ButtonPressed, mode, Policy(), AutoManage: automatic,
                    ExperimentalDirect: experimentalDirect.ButtonPressed));

                bool wantSpectator = spectator.ButtonPressed;
                bool wantLoan = teammateLoan.ButtonPressed;
                bool wantTaxCurse = wantLoan && loanTaxCurse.ButtonPressed;
                bool wantHostProxy = hostProxy.ButtonPressed;
                bool wantRelicRps = relicRps.ButtonPressed;
                if (!LanConnectConfig.TrySaveSettings(wantSpectator, wantLoan, wantTaxCurse, wantHostProxy,
                    () => EasyTierPeerCatalog.SaveCurrent(nextSelection), out string configError, ReadPings(), wantRelicRps))
                {
                    Status(configError);
                    return;
                }
                layer.QueueFree();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Status(ex is InvalidOperationException ? ex.Message : "未能保存节点设置，请检查模组存储空间。");
            }
        };
        cancel.Pressed += layer.QueueFree;
        layer.TreeExiting += () =>
        {
            CancelActiveProbe(closing: true);
            if (ReferenceEquals(_open, overlay)) _open = null;
            EasyTierUi.RestoreFocusDeferred(previousFocus);
        };
        RefreshRows();
        Status(readFailed ? "无法读取原设置；当前未勾选任何节点。点击保存才会替换。" : null);
        void Fit()
        {
            var view = overlay.Size;
            panel.Size = new Vector2(Math.Max(1, Math.Min(770, view.X - 24)),
                Math.Max(1, Math.Min(650, view.Y - 24)));
            panel.Position = (view - panel.Size) / 2;
        }
        overlay.Resized += Fit;
        HudInitialText.PreparePanel(panel);
        tree.Root.AddChild(layer);
        Fit();
        cancel.GrabFocus();
    }

    private static Color LatencyColor(long ms) => ms <= 90 ? GoodInk : ms <= 180 ? WarnInk : BadInk;

    private static async Task<(string Text, Color Color, ProbeKind Kind)> ProbeEndpointAsync(string endpoint, CancellationToken ct, bool discovered = false, Func<Uri,bool>? allowed=null, SemaphoreSlim? sockets=null)
    {
        if (!EasyTierPeerCatalog.TryEndpoint(endpoint, out var valid) || !Uri.TryCreate(valid, UriKind.Absolute, out Uri? uri))
            return ("无效", BadInk, ProbeKind.Failed);

        if (uri.Scheme is "txt" or "srv" or "https")
            return await ProbeDiscoverySourceAsync(valid, ct, allowed,sockets).ConfigureAwait(false);

        if (!RelayDiscovery.Direct(uri, configured: !discovered))
            return ("不支持", MutedInk, ProbeKind.Skipped);

        if(sockets!=null)await sockets.WaitAsync(ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(3000);
        try
        {
            long ms = await Peer.ProbeRelayRttAsync(uri, timeout.Token, discovered).ConfigureAwait(false);
            return ($"{ms} ms", LatencyColor(ms), ProbeKind.Ok);
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain)
        {
            return ("DNS 失败", BadInk, ProbeKind.Failed);
        }
        catch (InvalidDataException)
        {
            return ("协议不符", BadInk, ProbeKind.Failed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ("超时", BadInk, ProbeKind.Failed);
        }
        catch
        {
            return ("不可达", BadInk, ProbeKind.Failed);
        }
        finally { sockets?.Release(); }
    }

    private static async Task<(string Text, Color Color, ProbeKind Kind)> ProbeDiscoverySourceAsync(string source, CancellationToken ct, Func<Uri,bool>? allowed, SemaphoreSlim? sockets)
    {
        using var discoverBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        discoverBudget.CancelAfter(4500);
        RelayDiscovery.Endpoint[] resolved;
        try
        {
            resolved = await RelayDiscovery.ResolveFiltered([source], discoverBudget.Token,allowed).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ("发现超时", BadInk, ProbeKind.Failed);
        }
        catch
        {
            return ("发现失败", BadInk, ProbeKind.Failed);
        }

        if (resolved.Length == 0)
            return ("无可用节点", BadInk, ProbeKind.Failed);

        var sample = resolved.Take(6).ToArray();
        var results = await Task.WhenAll(sample.Select(async ep =>
        {
            if(sockets!=null)await sockets.WaitAsync(ct).ConfigureAwait(false);
            using var oneBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            oneBudget.CancelAfter(2500);
            try
            {
                return (long?)await Peer.ProbeRelayRttAsync(ep.Uri, oneBudget.Token, ep.Discovered).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return null;
            }
            finally { sockets?.Release(); }
        })).ConfigureAwait(false);

        int okCount = 0;
        long bestMs = long.MaxValue;
        foreach (var rtt in results)
        {
            if (rtt is not { } ms) continue;
            okCount++;
            if (ms < bestMs) bestMs = ms;
        }
        if (okCount == 0)
            return ($"0/{sample.Length} 不可达", BadInk, ProbeKind.Failed);
        return ($"可用 {okCount}/{sample.Length} · {bestMs} ms", LatencyColor(bestMs), ProbeKind.Ok);
    }
}
