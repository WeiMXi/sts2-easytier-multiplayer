using Godot;
using ManagedProof;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace Sts2LanConnect.Scripts;

internal static partial class EasyTierNodeSettings
{
    // Only classified results and local ordinal numbers can enter a report.
    private sealed record Result(string Summary, string Details, string LocalOnly = "");

    private static async Task<Result> Diagnose(string[] selected, string[]? keys, bool stun, CancellationToken ct, Func<Uri,bool> allowed)
    {
        var lines = new List<string>();
        bool local = false;
        try
        {
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            local = true;
        }
        catch (SocketException) { }
        lines.Add(local ? "本机 UDP 临时端口可绑定" : "本机 UDP 绑定失败，请检查系统网络权限");
        if (stun)
        {
            try
            {
                using var socket = ManagedStun.Bind();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(5000);
                var result = await ManagedStun.Discover(socket, timeout.Token);
                lines.Add("STUN · " + result.Hint + (result.V6 is null ? "" : " · IPv6 有响应"));
            }
            catch (Exception) when (!ct.IsCancellationRequested) { lines.Add("STUN 未完成，仍可尝试中继"); }
        }
        ct.ThrowIfCancellationRequested();
        var resolved = (await RelayDiscovery.ResolveFiltered(selected, ct, allowed)).DistinctBy(x => EasyTierSession.RelayKey(x.Uri)).ToArray();
        var targets = resolved.Where(x => keys is null || keys.Contains(EasyTierSession.RelayKey(x.Uri))).ToArray();
        lines.Add($"已选 {selected.Length} 个来源，解析出 {resolved.Length} 个中继");
        if (keys is not null) lines.Add($"房间包含 {keys.Length} 个中继，共同中继 {targets.Length} 个");
        using var limit = new SemaphoreSlim(4);
        var results = await Task.WhenAll(targets.Select(async (target, i) =>
        {
            await limit.WaitAsync(ct);
            try
            {
                var (text, _, kind) = await ProbeEndpointAsync(target.Uri.AbsoluteUri, ct, target.Discovered);
                string note = kind == ProbeKind.Skipped ? "该协议暂不支持主动握手测速" : text;
                return (Line: $"中继 {i+1} · {note}", Kind: kind);
            }
            finally { limit.Release(); }
        }));
        lines.AddRange(results.Select(r => r.Line));
        int ok = results.Count(r => r.Kind == ProbeKind.Ok);
        string summary = !local ? "本机 UDP 异常，请检查网络权限"
            : selected.Length == 0 ? "未勾选节点，请先选择信任的节点"
            : resolved.Length == 0 ? "没有解析出中继，请检查节点来源和 DNS"
            : keys is { Length: 0 } ? "旧房间码缺少中继信息，请向房主索取新版房间码"
            : targets.Length == 0 ? "没有共同中继，请和房主核对已勾选节点"
            : ok > 0 ? $"{ok} 个节点通过 EasyTier 握手检查，可尝试联机"
            : results.Any(r => r.Kind == ProbeKind.Skipped) ? "尚未确认可达线路，所选节点需实际联机验证"
            : "节点连接失败，请检查网络或更换节点";
        string localNames = string.Join("\n", targets.Select((e,i) => $"中继 {i+1} · {e.Uri.Authority}"));
        return new(summary, string.Join("\n", lines), localNames);
    }

    private static void ShowHealth(PanelContainer panel, VBoxContainer shell, string[] selected,
        string strategy, bool direct) =>
        ShowFilteredHealth(panel,shell,selected,strategy,direct,EasyTierPeerCatalog.DiscoveryFilter(selected,[]));

    private static void ShowFilteredHealth(PanelContainer panel, VBoxContainer shell, string[] selected,
        string strategy, bool direct, Func<Uri,bool> allowed)
    {
        if (panel.FindChild("HealthPanel", false, false) is Node existing && !existing.IsQueuedForDeletion()) return;
        const string exportButtonLabel = "复制脱敏报告 · 含当前或最近一次连接摘要";
        shell.Hide();
        var box = new VBoxContainer { Name = "HealthPanel" };
        panel.AddChild(box);
        box.AddThemeConstantOverride("separation", 10);
        var heading = new Label { Text = "联机体检" };
        heading.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Gold);
        heading.AddThemeFontSizeOverride("font_size", 22);
        box.AddChild(heading);
        var code = new LineEdit { Name = "RoomCheck", Secret = true,
            PlaceholderText = "可选 · 粘贴完整房间码，仅在本机匹配共同中继" };
        box.AddChild(code);
        var stun = new CheckBox { Text = "同时联系公共 STUN 服务检查 UDP 映射", Disabled = !direct };
        box.AddChild(stun);
        var run = new Button { Name = "StartCheck", Text = $"开始检查 · 已勾选 {selected.Length} 个来源" };
        box.AddChild(run);
        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        box.AddChild(scroll);
        var body = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        scroll.AddChild(body);
        Label Line(string value)
        {
            var label = new Label { Text = value, AutowrapMode = TextServer.AutowrapMode.WordSmart };
            body.AddChild(label);
            return label;
        }
        var summary = Line("检查本机 UDP 绑定与所选节点的 EasyTier 握手连通性（支持 tcp/udp/wss）。握手成功仅说明节点可达，不保证房间存在或直连成功。");
        var more = new Button { Text = "查看检查明细", ToggleMode = true, Visible = false };
        body.AddChild(more);
        var details = Line("");
        details.Hide();
        more.Toggled += on => { details.Visible = on; more.Text = on ? "收起明细" : "查看检查明细"; };
        Result? finished = null;
        var saved = Line("");
        saved.Name = "HealthReport";
        var export = new Button { Name = "ExportHealth", Text = exportButtonLabel, Disabled = true };
        var save = new Button { Name = "SaveHealth", Text = "保存脱敏报告和近期日志到游戏存储", Disabled = true };
        box.AddChild(export);
        box.AddChild(save);
        var back = new Button { Text = "返回节点设置", Name = "HealthBack",
            Shortcut = new Shortcut { Events = [new InputEventKey { Keycode = Key.Escape }] } };
        box.AddChild(back);
        var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        var lifetimeGate = new object();
        int activeDiagnoses = 0;
        bool lifetimeClosed = false;
        box.TreeExiting += () =>
        {
            bool disposeNow;
            lock (lifetimeGate)
            {
                lifetimeClosed = true;
                try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
                disposeNow = activeDiagnoses == 0;
            }
            if (disposeNow) lifetime.Dispose();
        };
        back.Pressed += () =>
        {
            box.Hide();
            if (box.GetParent() == panel) panel.RemoveChild(box);
            box.QueueFree();
            shell.Show();
            if (shell.FindChild("HealthCheck", true, false) is Control healthButton)
                EasyTierUi.RestoreFocusDeferred(healthButton);
        };
        run.GrabFocus();
        void Reset()
        {
            finished = null;
            export.Disabled = save.Disabled = true;
            export.Text = exportButtonLabel;
            more.ButtonPressed = more.Visible = false;
            details.Text = saved.Text = summary.Text = "";
        }
        code.TextChanged += _ => Reset();
        stun.Toggled += _ => Reset();
        run.Pressed += () =>
        {
            Reset();
            string[]? keys;
            try { keys = string.IsNullOrWhiteSpace(code.Text) ? null : EasyTierRoom.Decode(code.Text).RelayKeys; }
            catch (InvalidOperationException) { summary.Text = "无法识别房间码，请粘贴完整的新房间码。"; return; }
            lock (lifetimeGate)
            {
                if (lifetimeClosed) return;
                activeDiagnoses++;
            }
            run.Disabled = stun.Disabled = true;
            code.Editable = false;
            bool checkMapping = stun.ButtonPressed;
            summary.Text = "正在检查… 返回可取消";
            _ = Task.Run(async () =>
            {
                Result result;
                try { result = await Diagnose(selected, keys, checkMapping, token, allowed); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch { result = new("体检未完成，请检查网络或节点配置", "节点检查中断"); }
                finally
                {
                    bool disposeNow;
                    lock (lifetimeGate)
                    {
                        activeDiagnoses--;
                        disposeNow = lifetimeClosed && activeDiagnoses == 0;
                    }
                    if (disposeNow) lifetime.Dispose();
                }
                if (token.IsCancellationRequested) return;
                Callable.From(() =>
                {
                    if (token.IsCancellationRequested || !GodotObject.IsInstanceValid(box)) return;
                    run.Disabled = export.Disabled = save.Disabled = false;
                    stun.Disabled = !direct;
                    code.Editable = more.Visible = true;
                    summary.Text = result.Summary;
                    finished = result;
                    details.Text = result.Details + "\n" + result.LocalOnly;
                }).CallDeferred();
            });
        };
        export.Pressed += () => Export(false);
        save.Pressed += () => Export(true);
        async void Export(bool persist)
        {
            try
            {
                using var file = new System.IO.StringWriter();
                file.WriteLine($"Mod {typeof(EasyTierNodeSettings).Assembly.GetName().Version} · 游戏程序集 {typeof(MegaCrit.Sts2.Core.Nodes.NGame).Assembly.GetName().Version} · {System.Environment.OSVersion.Platform}");
                file.WriteLine($"当前勾选 {strategy} · P2P {direct}");
                if (EasyTierSession.DiagnosticsBond is { } bond)
                    file.WriteLine($"当前会话 · 副本 {bond.RedundantPackets} · 校验 {bond.ParitySent} · 额外入队 {bond.ExtraBytes} B · 恢复 {bond.Recovered} · 去重 {bond.DuplicatesBeforeEnet} · 忙碌或失败 {bond.Suppressed} · 限流 {bond.Limited} · 过期 {bond.Expired}\n中继附加发送 {bond.RelayExtras} 包 · 预算估算 {bond.RelayCost} B（含预留封装，不含底层重传）");
                file.WriteLine(EasyTierSession.LocalStatistics());
                file.WriteLine(EasyTierDiagnostics.Summary());
                file.WriteLine(finished!.Summary);
                file.WriteLine(finished.Details);
                int player = 0;
                foreach (var h in EasyTierSession.ReportHistory())
                {
                    var values = h.Delay.OfType<double>().ToArray();
                    file.WriteLine($"连接 {++player} · 主 {h.Current} · 备用 {h.Backup} · ↑ {h.Up} B ↓ {h.Down} B");
                    if (values.Length > 0) file.WriteLine($"近 60 秒 RTT 均值 {values.Average():F0} ms 峰值 {values.Max():F0} ms");
                    file.WriteLine(h.Summary);
                    foreach (string entry in h.Events) file.WriteLine(entry);
                }
                if (persist)
                {
                    save.Disabled = true;
                    await EasyTierDiagnostics.SaveReportAsync(file.ToString());
                    if (!GodotObject.IsInstanceValid(saved) || !GodotObject.IsInstanceValid(scroll)) return;
                    saved.Text = "已保存到游戏模组存储 " + EasyTierDiagnostics.ReportName + "，下次保存将覆盖。";
                }
                else
                {
                    string reportText = file.ToString();
                    saved.Text = reportText;
                    DisplayServer.ClipboardSet(reportText);
                    string actual = DisplayServer.ClipboardGet() ?? "";
                    bool copied = string.Equals(
                        actual.Replace("\r\n", "\n"),
                        reportText.Replace("\r\n", "\n"),
                        StringComparison.Ordinal);
                    export.Text = copied ? "已复制脱敏报告" : "复制失败 · 请查看下方报告";
                }
                scroll.SetDeferred("scroll_vertical", int.MaxValue);
            }
            catch (Exception) { if (GodotObject.IsInstanceValid(saved)) saved.Text = persist ? "保存失败，请改用复制脱敏报告。" : "复制失败，请查看游戏内体检详情。"; }
            finally { if (persist && GodotObject.IsInstanceValid(save)) save.Disabled = false; }
        }
    }
}
