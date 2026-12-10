using System.Diagnostics;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Godot;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierNodeSettings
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
        panel.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Panel(12));
        overlay.AddChild(panel);
        var shell = new VBoxContainer();
        shell.AddThemeConstantOverride("separation", 8);
        panel.AddChild(shell);
        var title = new Label { Text = "EasyTier 节点设置" };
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
                + $"跨网联机默认使用 {EasyTierPeerCatalog.Defaults.Length} 个社区节点。节点运营方可能看到连接 IP，直连失败时也可能中继游戏流量。\n"
                + "可手动勾选或添加信任的节点。自建时请确保全队至少启用一个共同可达的节点。",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        });

        if (EasyTierSession.IsRunning)
        {
            var runningNote = new Label
            {
                Text = "当前已有运行中的远程联机网络：保存后的节点和策略改动会在下次新建或加入 EasyTier 房间时生效。",
                AutowrapMode = TextServer.AutowrapMode.WordSmart
            };
            runningNote.AddThemeColorOverride("font_color", WarnInk);
            root.AddChild(runningNote);
        }

        static Label Hint(string text)
        {
            var label = new Label { Text = "    " + text, AutowrapMode = TextServer.AutowrapMode.WordSmart };
            label.AddThemeFontSizeOverride("font_size", 13);
            label.AddThemeColorOverride("font_color", MutedInk);
            return label;
        }

        var latencyFirst = new CheckBox
        {
            Text = "优先选择低延迟路径（实验）",
            ButtonPressed = selection.LatencyFirst,
            TooltipText = "默认优先较少跳数。开启后按 EasyTier 的路径延迟估计选路，不保证降低丢包。\n仅在下次新开或加入 EasyTier 房间生效，当前对局和复用原连接的快速 SL 不换路由策略。"
        };
        root.AddChild(latencyFirst);
        root.AddChild(Hint("默认优先最少跳数；开启后按估算延迟选路（下次新建或加入房间生效）。"));
        var recoveryGrace = new CheckBox
        {
            Text = "对局短时断流时多等一会（默认开启）",
            ButtonPressed = selection.RecoveryGrace,
            TooltipText = "仅延长本机作为成员时正在玩的 EasyTier 对局的 ENet 容错。房主保留原有预算。\n"
                + "不改变入房超时、快速 SL 或主动退出。真正断网时也会多等几秒。可取消勾选；下次新建或加入房间生效。"
        };
        root.AddChild(recoveryGrace);
        root.AddChild(Hint("仅延长客机对局中短时抖动的等待窗口，不改变入房超时、快速 SL 或主动退出。"));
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
            TooltipText = "手动测速：tcp/ws 仅测 TCP 端口连通，wss/https 额外验证 TLS 握手（不含 EasyTier 协议；udp/txt 跳过）"
        };
        var reset = new Button { Text = "恢复默认勾选" };
        var clear = new Button { Text = "取消全部勾选" };
        var exportBtn = new Button { Text = "复制已选", TooltipText = "把当前勾选的节点地址复制到剪贴板，方便发给队友保持一致" };
        var importBtn = new Button { Text = "粘贴导入", TooltipText = "从剪贴板批量导入并勾选节点地址（每行一个）" };
        var openLogs = new Button { Text = "打开日志目录", TooltipText = "打开 user://logs 以便查看或反馈诊断日志" };
        editor.AddChild(input);
        editor.AddChild(add);
        root.AddChild(editor);
        var presets = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        presets.AddThemeConstantOverride("h_separation", 6);
        presets.AddThemeConstantOverride("v_separation", 6);
        presets.AddChild(probe);
        presets.AddChild(reset);
        presets.AddChild(clear);
        presets.AddChild(exportBtn);
        presets.AddChild(importBtn);
        presets.AddChild(openLogs);
        root.AddChild(presets);
        root.AddChild(rows);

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
                        probeResults.Remove(key);
                        RefreshRows();
                        Status();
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
                Status("地址无效，请使用 tcp、udp、ws、wss、https 或 txt。");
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

        void StartProbe()
        {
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

            var targets = custom.Concat(EasyTierPeerCatalog.Public.Select(p => p.Endpoint))
                .Select(ep => (Endpoint: ep, Key: EasyTierPeerCatalog.Key(ep)))
                .DistinctBy(x => x.Key)
                .ToArray();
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
        reset.Pressed += () =>
        {
            enabled = EasyTierPeerCatalog.Defaults.Select(EasyTierPeerCatalog.Key).ToHashSet(StringComparer.Ordinal);
            RefreshRows();
            Status("已恢复默认勾选。点击保存后生效；自定义节点仍保留。");
        };
        clear.Pressed += () =>
        {
            enabled.Clear();
            RefreshRows();
            Status("保存后不使用任何 EasyTier 节点，局域网直连仍可用。");
        };
        exportBtn.Pressed += () =>
        {
            string[] selected = EasyTierPeerCatalog.Public.Select(p => p.Endpoint).Concat(custom)
                .Where(endpoint => enabled.Contains(EasyTierPeerCatalog.Key(endpoint))).ToArray();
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
                RefreshRows();
                if (added > 0) scroll.ScrollVertical = 0;
                Status($"已导入 {added} 个新节点，勾选 {checkedCount} 个" + (invalid > 0 ? $"（跳过 {invalid} 项无效/超限）" : "") + "；保存后生效。");
            }
            else
            {
                Status(invalid > 0 ? $"剪贴板中未找到有效节点地址（跳过 {invalid} 项）。" : "剪贴板中的节点均已勾选或已达上限。");
            }
        };
        openLogs.Pressed += () =>
        {
            try
            {
                string logDir = ProjectSettings.GlobalizePath("user://logs");
                Directory.CreateDirectory(logDir);
                Error err = OS.ShellOpen(logDir);
                Status(err == Error.Ok ? "已打开日志目录。" : "无法打开日志目录，请手动查看 user://logs。");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Status("无法打开日志目录，请手动查看 user://logs。");
            }
        };
        save.Pressed += () =>
        {
            try
            {
                string[] selected = EasyTierPeerCatalog.Public.Select(p => p.Endpoint).Concat(custom)
                    .Where(endpoint => enabled.Contains(EasyTierPeerCatalog.Key(endpoint))).ToArray();
                EasyTierPeerCatalog.SaveCurrent(new(selected, custom.ToArray(), latencyFirst.ButtonPressed, recoveryGrace.ButtonPressed));
                layer.QueueFree();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Status(ex is InvalidOperationException ? ex.Message : "未能保存节点设置，请检查用户目录权限。");
            }
        };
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

    private static async Task<(string Text, Color Color, ProbeKind Kind)> ProbeEndpointAsync(string endpoint, CancellationToken ct)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri))
            return ("无效", BadInk, ProbeKind.Failed);
        if (uri.Scheme is "udp" or "txt")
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
