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
    private enum ProbeKind { Skipped, Tcp, Tls, TlsFailed, Failed }

    private static readonly Color GoodInk = EasyTierOverlayStyle.Leaf;
    private static readonly Color WarnInk = new("#ffc67c");
    private static readonly Color BadInk = new("#ff908a");
    private static readonly Color MutedInk = EasyTierOverlayStyle.Muted;
    private static Control? _open;

    internal static void Show(bool forRemotePlay = false)
    {
        if (Engine.GetMainLoop() is not SceneTree tree || !GodotObject.IsInstanceValid(tree.Root)) return;
        if (GodotObject.IsInstanceValid(_open)) return;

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
                + $"EasyTier 节点设置\n跨网联机默认启用 {EasyTierPeerCatalog.Defaults.Length} 个社区节点。节点运营方可能看到连接 IP，直连失败时也可能中继游戏流量。\n"
                + "新房会尝试连接启用项解析出的各个中继，已连数量以网络面板为准。\n"
                + "可手动勾选或添加信任的节点。自建时请确保全队至少启用一个共同可达的节点。",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        });

        var guide = new Label
        {
            Name = "LanQuickGuide",
            Text = "第一次联机？全队使用同版游戏和模组，保留默认节点即可。\n房主创建远程房间，队友从好友列表、Steam 邀请或房间码加入。连接不畅时先做联机体检，游戏中按 F9 看线路。",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        guide.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Gold);
        root.AddChild(guide);
        root.MoveChild(guide, 0);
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
            TooltipText = "自动优化综合往返延迟、抖动和探测超时。优先稳定会加重抖动和超时的影响。\n"
                + "优先直连会在直连质量严重下降时比较中继，稳定后再切回。关闭 P2P 后只比较中继。下次新建或加入房间生效。"
        };
        strategy.AddItem("选路策略 · 自动优化（推荐）", (int)RoutingMode.Automatic);
        strategy.AddItem("选路策略 · 优先稳定", (int)RoutingMode.Stable);
        strategy.AddItem("选路策略 · 优先直连", (int)RoutingMode.PreferDirect);
        strategy.AddItem("选路策略 · 优先低延迟", (int)RoutingMode.LowLatency);
        strategy.Select(strategy.GetItemIndex((int)selection.EffectiveMode));
        strategy.Name = "RouteStrategy";
        root.AddChild(strategy);
        root.AddChild(advancedToggle);
        root.AddChild(advanced);
        var recoveryGrace = new CheckBox
        {
            Text = "大厅和对局短时断流时多等一会（默认开启）",
            ButtonPressed = selection.RecoveryGrace,
            TooltipText = "仅延长本机作为成员时已连接的 EasyTier 大厅和对局的 ENet 容错。房主保留原有预算。\n"
                + "不改变入房超时、快速 SL 或主动退出。真正断网时也会多等几秒。可取消勾选；下次新建或加入房间生效。"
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
        var packets = new OptionButton { Name = "PacketPolicy",
            TooltipText = "加入房间时决定与房主之间的往返策略。稳定模式优先走两条线路，单线路时延后补发。智能模式按探测丢包与抖动调整，拥塞时优先单发。极端弱网为相邻两包增加一份校验，可恢复其中一包。额外流量受限。" };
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
        packets.Select(packets.GetItemIndex((int)savedPackets));
        PacketPolicy Policy() => (PacketPolicy)packets.GetSelectedId();
        advanced.AddChild(packets);

        var rememberRooms = new CheckBox
        {
            Text = "用口令加密保存房间码（默认关闭）",
            ButtonPressed = selection.StoreRoomCodes,
            TooltipText = "每次重启后在这里解锁。口令不保存；关闭只会停止保存并锁定保险箱，不影响游戏存档。"
        };
        root.AddChild(rememberRooms);
        var vaultPassword = new LineEdit
        {
            Secret = true,
            MaxLength = 160,
            PlaceholderText = "房间码口令（至少 12 字符）",
            Visible = rememberRooms.ButtonPressed && EasyTierRememberedRooms.PersistenceLocked
        };
        root.AddChild(vaultPassword);
        var confirmPassword = new LineEdit
        {
            Secret = true,
            MaxLength = 160,
            PlaceholderText = "再输入一次新口令",
            Visible = false
        };
        root.AddChild(confirmPassword);
        bool existingVault = EasyTierRoomStore.HasVault;
        var vaultState = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        vaultState.AddThemeFontSizeOverride("font_size", 14);
        vaultState.AddThemeColorOverride("font_color", MutedInk);
        root.AddChild(vaultState);
        void RefreshVaultState()
        {
            vaultState.Visible = rememberRooms.ButtonPressed;
            vaultState.Text = !EasyTierRememberedRooms.PersistenceLocked ? "保险箱已解锁"
                : !existingVault ? "设置新口令并确认，保存后创建保险箱。"
                : selection.StoreRoomCodes ? "保险箱已锁定。输入原口令解锁，留空只保存节点设置。"
                : "已找到保险箱。输入原口令以重新启用保存。";
        }
        RefreshVaultState();
        var deleteRecords = new CheckBox
        {
            Text = "确认删除本机房间码记录（保存后不可恢复）",
            Visible = !rememberRooms.ButtonPressed && EasyTierRoomStore.HasRecords,
            TooltipText = "只删除磁盘上的房间码记录，不影响游戏存档。"
        };
        root.AddChild(deleteRecords);
        if (rememberRooms.ButtonPressed) confirmPassword.Visible = !existingVault && vaultPassword.Visible;
        rememberRooms.Toggled += enabled =>
        {
            RefreshVaultState();
            deleteRecords.ButtonPressed = false;
            deleteRecords.Visible = !enabled && EasyTierRoomStore.HasRecords;
            vaultPassword.Visible = enabled && EasyTierRememberedRooms.PersistenceLocked;
            confirmPassword.Visible = vaultPassword.Visible && !existingVault;
        };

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
            TooltipText = "仅测试已勾选节点：tcp/ws 仅测 TCP 端口连通，wss/https 额外验证 TLS 握手（不含 EasyTier 协议；udp/txt/srv 跳过）"
        };
        var reset = new Button { Name = "RestoreDefaults", Text = "恢复推荐设置",
            TooltipText = "恢复默认节点、自动选路和断流等待，恢复单发。保留 P2P 选择、自定义节点和房间码设置。保存后生效。" };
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
                advancedToggle.Text = $"高级网络设置  ·  P2P {(direct.ButtonPressed ? "开" : "关")}  ·  断流等待 {(recoveryGrace.ButtonPressed ? "开" : "关")}  ·  {packets.GetItemText(packets.Selected).Split(" · ")[0]}  ▾";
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
            status.Text = $"已勾选 {enabled.Count} / {EasyTierPeerCatalog.MaxEnabled}"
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
                    Text = (isDefault ? "默认 · " : "") + label,
                    SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                    TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
                    TooltipText = label,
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
            Status($"正在测试 {targets.Length} 个节点（TCP 端口 / TLS 握手）…");

            _ = Task.Run(async () =>
            {
                int tcpOk = 0, tlsOk = 0, tlsFail = 0;
                try
                {
                    using var limiter = new SemaphoreSlim(6);
                    var tasks = targets.Select(async item =>
                    {
                        await limiter.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            var (text, color, kind) = await ProbeEndpointAsync(item.Endpoint, token).ConfigureAwait(false);
                            switch (kind)
                            {
                                case ProbeKind.Tcp: Interlocked.Increment(ref tcpOk); break;
                                case ProbeKind.Tls: Interlocked.Increment(ref tlsOk); break;
                                case ProbeKind.TlsFailed: Interlocked.Increment(ref tlsFail); break;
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
                        Status($"测试完成：{tcpOk} 个 TCP 端口可达，{tlsOk} 个 TLS 握手成功"
                            + (tlsFail > 0 ? $"，{tlsFail} 个仅 TCP 通但 TLS 失败" : "") + "（仅供参考）。");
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
            ShowHealth(panel, shell, SelectedEndpoints(), strategy.GetItemText(strategy.Selected) + " · " + packets.GetItemText(packets.Selected),
                direct.ButtonPressed);
        };
        reset.Pressed += () =>
        {
            strategy.Select(strategy.GetItemIndex((int)RoutingMode.Automatic));
            packets.Select(packets.GetItemIndex((int)PacketPolicy.Smart));
            recoveryGrace.ButtonPressed = true;
            enabled = EasyTierPeerCatalog.Defaults.Select(EasyTierPeerCatalog.Key).ToHashSet(StringComparer.Ordinal);
            InvalidateProbeResults();
            RefreshRows();
            Status("已恢复推荐设置。保留 P2P 选择和自定义节点，点击保存后生效。");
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
            DisplayServer.ClipboardSet(string.Join("\n", selected));
            Status($"已复制 {selected.Length} 个已勾选节点到剪贴板。");
        };
        importBtn.Pressed += () =>
        {
            string raw = DisplayServer.ClipboardGet() ?? "";
            string[] lines = raw.Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            int added = 0, checkedCount = 0, invalid = 0;
            foreach (string line in lines)
            {
                if (line.StartsWith('#')) continue;
                if (!EasyTierPeerCatalog.TryEndpoint(line, out string endpoint)) { invalid++; continue; }
                string key = EasyTierPeerCatalog.Key(endpoint);
                bool known = EasyTierPeerCatalog.Public.Any(p => EasyTierPeerCatalog.Key(p.Endpoint) == key)
                    || custom.Any(p => EasyTierPeerCatalog.Key(p) == key);
                if (!known)
                {
                    if (custom.Count >= EasyTierPeerCatalog.MaxCustom) { invalid++; continue; }
                    custom.Insert(0, endpoint);
                    added++;
                }
                if (!enabled.Contains(key) && enabled.Count < EasyTierPeerCatalog.MaxEnabled)
                {
                    enabled.Add(key);
                    checkedCount++;
                }
            }
            if (added > 0 || checkedCount > 0)
            {
                InvalidateProbeResults();
                RefreshRows();
                if (added > 0) scroll.ScrollVertical = 0;
                Status($"已导入 {added} 个新节点，勾选 {checkedCount} 个" + (invalid > 0 ? $"（跳过 {invalid} 项无效/超限）" : "") + "；保存后生效。");
            }
            else
            {
                Status(invalid > 0 ? $"剪贴板中未找到有效节点地址（跳过 {invalid} 项）。" : "剪贴板中的节点均已勾选或已达上限。");
            }
        };
        save.Pressed += () =>
        {
            try
            {
                string[] selected = EasyTierPeerCatalog.Public.Select(p => p.Endpoint).Concat(custom)
                    .Where(endpoint => enabled.Contains(EasyTierPeerCatalog.Key(endpoint))).ToArray();
                var mode = (RoutingMode)strategy.GetSelectedId();
                EasyTierRememberedRooms.SaveSettings(selection, new(selected, custom.ToArray(), mode == RoutingMode.LowLatency,
                    recoveryGrace.ButtonPressed, Policy() == PacketPolicy.Dual120, rememberRooms.ButtonPressed, direct.ButtonPressed, mode, Policy()),
                    vaultPassword.Text, confirmPassword.Text, EasyTierPeerCatalog.SaveCurrent);
                vaultPassword.Text = confirmPassword.Text = "";
                if (!rememberRooms.ButtonPressed && deleteRecords.ButtonPressed)
                    EasyTierRememberedRooms.DeleteRecords();
                layer.QueueFree();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Status(ex is InvalidOperationException ? ex.Message : "未能保存节点设置，请检查用户目录权限。");
            }
        };
        vaultPassword.TextSubmitted += _ =>
        {
            if (confirmPassword.Visible) confirmPassword.GrabFocus();
            else save.EmitSignal(BaseButton.SignalName.Pressed);
        };
        confirmPassword.TextSubmitted += _ => save.EmitSignal(BaseButton.SignalName.Pressed);
        cancel.Pressed += layer.QueueFree;
        layer.TreeExiting += () => CancelActiveProbe(closing: true);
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
        tree.Root.AddChild(layer);
        Fit();
        cancel.GrabFocus();
    }

    private static async Task<(string Text, Color Color, ProbeKind Kind)> ProbeEndpointAsync(string endpoint, CancellationToken ct, bool discovered = false)
    {
        if (!EasyTierPeerCatalog.TryEndpoint(endpoint, out var valid) || !Uri.TryCreate(valid, UriKind.Absolute, out Uri? uri))
            return ("无效", BadInk, ProbeKind.Failed);
        if (uri.Scheme is "udp" or "txt" or "srv")
            return ("UDP/DNS", MutedInk, ProbeKind.Skipped);
        if (uri.Scheme is not ("tcp" or "ws" or "wss" or "https"))
            return ("不支持", MutedInk, ProbeKind.Skipped);

        int port = uri.Port > 0 ? uri.Port : (uri.Scheme is "wss" or "https" ? 443 : 80);
        bool useTls = uri.Scheme is "wss" or "https";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(2500);
        var sw = Stopwatch.StartNew();
        bool tcpConnected = false;
        try
        {
            string host = uri.IdnHost;
            using var client = new TcpClient();
            if (discovered)
            {
                var socket = await RelayDiscovery.OpenPublic(host, port, timeout.Token).ConfigureAwait(false);
                client.Client.Dispose();
                client.Client = socket;
            }
            else
                await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            tcpConnected = true;
            if (useTls)
            {
                using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host
                }, timeout.Token).ConfigureAwait(false);
            }
            sw.Stop();
            long ms = Math.Max(1, sw.ElapsedMilliseconds);
            Color color = ms <= 90 ? GoodInk : ms <= 180 ? WarnInk : BadInk;
            return useTls ? ($"TLS {ms} ms", color, ProbeKind.Tls) : ($"TCP {ms} ms", color, ProbeKind.Tcp);
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain)
        {
            return ("DNS 失败", BadInk, ProbeKind.Failed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return tcpConnected ? ("TLS 失败", BadInk, ProbeKind.TlsFailed) : ("超时", BadInk, ProbeKind.Failed);
        }
        catch
        {
            return tcpConnected ? ("TLS 失败", BadInk, ProbeKind.TlsFailed) : ("不可达", BadInk, ProbeKind.Failed);
        }
    }
}
