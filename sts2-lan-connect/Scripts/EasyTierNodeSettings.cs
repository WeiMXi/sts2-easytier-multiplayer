using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Godot;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierNodeSettings
{
    private static readonly Color MutedInk = new("#b4c9d1");
    private static readonly Color GoodInk = new("#77e6cf");
    private static readonly Color WarnInk = new("#ffc67c");
    private static readonly Color BadInk = new("#ff908a");
    private static ConfirmationDialog? _open;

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

        Vector2 view = tree.Root.GetVisibleRect().Size;
        int dialogWidth = Math.Clamp((int)(view.X * 0.90f), 480, 820);
        int dialogHeight = Math.Clamp((int)(view.Y * 0.88f), 420, 680);

        var enabled = selection.Enabled.Select(EasyTierPeerCatalog.Key).ToHashSet(StringComparer.Ordinal);
        var custom = selection.Custom.ToList();
        var probeLabels = new Dictionary<string, Label>(StringComparer.Ordinal);
        var probeResults = new Dictionary<string, (string Text, Color Color)>(StringComparer.Ordinal);
        CancellationTokenSource? probeCts = null;

        var dialog = new ConfirmationDialog
        {
            Title = "EasyTier 节点设置",
            OkButtonText = "保存",
            CancelButtonText = "取消",
            DialogHideOnOk = false
        };
        _open = dialog;
        var root = new VBoxContainer { CustomMinimumSize = new Vector2(Math.Max(440, dialogWidth - 36), 0) };
        root.AddThemeConstantOverride("separation", 8);
        root.Theme = new Theme { DefaultFont = EasyTierNetworkHud.CreateHudFont(), DefaultFontSize = 17 };
        root.AddChild(new Label
        {
            Text = (forRemotePlay ? "远程联机尚未启用节点。请选择并保存后，再重试创建或加入。\n" : "")
                + "跨网联机默认使用四个社区节点。节点运营方可能看到连接 IP，直连失败时也可能中继游戏流量。\n"
                + "可手动勾选或添加信任的节点。自建时请确保全队至少启用一个共同可达的节点。",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        });

        if (EasyTierSession.IsRunning)
        {
            var runningNote = new Label
            {
                Text = "当前正在联机中：修改会在下次创建或加入远程房间时生效，不影响当前对局。",
                AutowrapMode = TextServer.AutowrapMode.WordSmart
            };
            runningNote.AddThemeFontSizeOverride("font_size", 14);
            runningNote.AddThemeColorOverride("font_color", WarnInk);
            root.AddChild(runningNote);
        }

        static Label Subtitle(string text)
        {
            var label = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart };
            label.AddThemeFontSizeOverride("font_size", 14);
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
        root.AddChild(Subtitle("    默认优先较少跳数；开启后按路径延迟选路（不保证降低丢包），下次建房/入房生效。"));

        var recoveryGrace = new CheckBox
        {
            Text = "对局短时断流时多等一会（默认开启）",
            ButtonPressed = selection.RecoveryGrace,
            TooltipText = "仅延长本机作为成员时正在玩的 EasyTier 对局的 ENet 容错。房主保留原有预算。\n"
                + "不改变入房超时、快速 SL 或主动退出。真正断网时也会多等几秒。可取消勾选；下次新建或加入房间生效。"
        };
        root.AddChild(recoveryGrace);
        root.AddChild(Subtitle("    仅延长本机作为成员在 EasyTier 对局中的断流容错，房主不变；下次建房/入房生效。"));

        var scroll = new ScrollContainer
        {
            FollowFocus = true,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            CustomMinimumSize = new Vector2(0, Math.Clamp(dialogHeight - 340, 140, 350)),
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        var rows = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        rows.AddThemeConstantOverride("separation", 5);
        scroll.AddChild(rows);
        root.AddChild(scroll);

        var editor = new HBoxContainer();
        editor.AddThemeConstantOverride("separation", 6);
        var input = new LineEdit
        {
            PlaceholderText = "输入自定义地址，例如 tcp://127.0.0.1:11010",
            MaxLength = EasyTierPeerCatalog.MaxEndpointLength,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        var add = new Button { Text = "添加节点" };
        editor.AddChild(input);
        editor.AddChild(add);
        root.AddChild(editor);

        var presets = new HFlowContainer();
        presets.AddThemeConstantOverride("h_separation", 6);
        presets.AddThemeConstantOverride("v_separation", 6);
        var probe = new Button { Text = "测试连通性", TooltipText = "手动测试各节点 TCP/TLS 握手延迟（不会自动后台探测）" };
        var reset = new Button { Text = "恢复默认勾选" };
        var clear = new Button { Text = "取消全部勾选" };
        var exportBtn = new Button { Text = "复制已选", TooltipText = "把已勾选节点按行复制到剪贴板，便于分享给队友" };
        var importBtn = new Button { Text = "粘贴导入", TooltipText = "从剪贴板批量导入多行节点地址并勾选" };
        var openLogs = new Button { Text = "打开日志目录", TooltipText = "在文件管理器中打开 sts2-lan-connect-debug.log 所在目录" };
        presets.AddChild(probe);
        presets.AddChild(reset);
        presets.AddChild(clear);
        presets.AddChild(exportBtn);
        presets.AddChild(importBtn);
        presets.AddChild(openLogs);
        root.AddChild(presets);

        var status = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        root.AddChild(status);
        var footnote = Subtitle("公共节点与地区来自社区监控快照，不保证实时可达。只添加你信任的节点。");
        root.AddChild(footnote);
        dialog.AddChild(root);

        void Status(string? detail = null)
        {
            status.Text = $"已勾选 {enabled.Count} / {EasyTierPeerCatalog.MaxEnabled}"
                + (detail is null ? "" : $"  ·  {detail}");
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
                            Status($"最多同时启用 {EasyTierPeerCatalog.MaxEnabled} 个节点。");
                            return;
                        }
                        enabled.Add(key);
                    }
                    else enabled.Remove(key);
                    Status();
                };
                row.AddChild(toggle);
                var rttLabel = new Label
                {
                    CustomMinimumSize = new Vector2(88, 0),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                };
                rttLabel.AddThemeFontSizeOverride("font_size", 14);
                if (probeResults.TryGetValue(key, out var cached))
                {
                    rttLabel.Text = cached.Text;
                    rttLabel.AddThemeColorOverride("font_color", cached.Color);
                }
                else
                {
                    rttLabel.Text = "";
                    rttLabel.AddThemeColorOverride("font_color", MutedInk);
                }
                probeLabels[key] = rttLabel;
                row.AddChild(rttLabel);
                row.AddChild(new Label
                {
                    Text = (isDefault ? "默认 · " : "") + label,
                    CustomMinimumSize = new Vector2(Math.Min(240, Math.Max(150, dialogWidth / 3)), 0),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    ClipText = true,
                    TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
                });
                if (!builtIn)
                {
                    var remove = new Button { Text = "移除" };
                    remove.Pressed += () =>
                    {
                        custom.Remove(endpoint);
                        enabled.Remove(key);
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
            if (!known) scroll.ScrollVertical = 0;
            input.Clear();
            input.GrabFocus();
            Status(atLimit ? "该节点未启用；可取消其他节点再勾选。" : known ? "已勾选该节点。" : "已添加，保存后生效。");
        }

        void StartProbe()
        {
            probeCts?.Cancel();
            var cts = new CancellationTokenSource();
            probeCts = cts;
            CancellationToken token = cts.Token;
            probe.Disabled = true;
            var targets = custom.Concat(EasyTierPeerCatalog.Public.Select(p => p.Endpoint))
                .Select(ep => (Endpoint: ep, Key: EasyTierPeerCatalog.Key(ep)))
                .DistinctBy(x => x.Key)
                .ToArray();
            foreach (var item in targets)
            {
                probeResults[item.Key] = ("测试中…", MutedInk);
                if (probeLabels.TryGetValue(item.Key, out var lbl) && GodotObject.IsInstanceValid(lbl))
                {
                    lbl.Text = "测试中…";
                    lbl.AddThemeColorOverride("font_color", MutedInk);
                }
            }
            Status($"正在测试 {targets.Length} 个节点连通性…");

            _ = Task.Run(async () =>
            {
                try
                {
                    using var limiter = new SemaphoreSlim(6);
                    int reachable = 0;
                    var tasks = targets.Select(async item =>
                    {
                        await limiter.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            var (text, color, ok) = await ProbeEndpointAsync(item.Endpoint, token).ConfigureAwait(false);
                            if (ok) Interlocked.Increment(ref reachable);
                            Callable.From(() =>
                            {
                                if (token.IsCancellationRequested || !GodotObject.IsInstanceValid(dialog)) return;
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
                        if (token.IsCancellationRequested || !GodotObject.IsInstanceValid(dialog)) return;
                        probe.Disabled = false;
                        Status($"连通性测试完成：{reachable} 个 TCP/TLS 节点可达（结果仅供参考）。");
                    }).CallDeferred();
                }
                catch (OperationCanceledException) { }
                finally
                {
                    cts.Dispose();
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
                OS.ShellOpen(logDir);
                Status("已打开日志目录。");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Status("无法打开日志目录，请手动查看 user://logs。");
            }
        };
        dialog.Confirmed += () =>
        {
            try
            {
                string[] selected = EasyTierPeerCatalog.Public.Select(p => p.Endpoint).Concat(custom)
                    .Where(endpoint => enabled.Contains(EasyTierPeerCatalog.Key(endpoint))).ToArray();
                EasyTierPeerCatalog.SaveCurrent(new(selected, custom.ToArray(), latencyFirst.ButtonPressed, recoveryGrace.ButtonPressed));
                dialog.QueueFree();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Status(ex is InvalidOperationException ? ex.Message : "未能保存节点设置，请检查用户目录权限。");
            }
        };
        dialog.Canceled += dialog.QueueFree;
        dialog.CloseRequested += dialog.QueueFree;
        dialog.TreeExiting += () =>
        {
            probeCts?.Cancel();
            probeCts = null;
        };
        RefreshRows();
        Status(readFailed ? "无法读取原设置；当前未勾选任何节点。点击保存才会替换。" : null);
        tree.Root.AddChild(dialog);
        EasyTierOverlayFont.Apply(dialog);
        dialog.PopupCentered(new Vector2I(dialogWidth, dialogHeight));
    }

    private static async Task<(string Text, Color Color, bool Reachable)> ProbeEndpointAsync(string endpoint, CancellationToken ct)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri))
            return ("无效", BadInk, false);
        if (uri.Scheme is "udp" or "txt")
            return ("UDP/DNS", MutedInk, false);

        int port = uri.Port > 0 ? uri.Port : (uri.Scheme is "wss" or "https" ? 443 : 80);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(2500);
        var sw = Stopwatch.StartNew();
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(uri.IdnHost, port, timeout.Token).ConfigureAwait(false);
            sw.Stop();
            long ms = Math.Max(1, sw.ElapsedMilliseconds);
            Color color = ms <= 90 ? GoodInk : ms <= 180 ? WarnInk : BadInk;
            return ($"{ms} ms", color, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ("超时", BadInk, false);
        }
        catch
        {
            return ("不可达", BadInk, false);
        }
    }
}
